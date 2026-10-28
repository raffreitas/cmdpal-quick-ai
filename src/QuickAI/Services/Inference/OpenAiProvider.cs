using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Models;
using QuickAI.Services.Authentication;
using QuickAI.Services.Diagnostics;

namespace QuickAI.Services.Inference;

/// <summary>
/// Calls the OpenAI model catalog and the streaming Responses API with the active
/// ChatGPT account's OAuth token. Every failure is reduced to a safe <see cref="AiFailureKind"/>;
/// provider error text is never surfaced or logged.
/// </summary>
internal sealed class OpenAiProvider(HttpClient http, IAuthenticationService authentication, TimeProvider clock,
    TimeSpan? headerTimeout = null, TimeSpan? idleTimeout = null, TimeSpan? totalTimeout = null,
    DiagnosticLog? diagnostics = null) : IAiProvider
{
    private const string ApiBaseUrl = "https://api.openai.com/v1/";
    private const string DoneSentinel = "[DONE]";
    private const int MaxErrorBodyBytes = 16_384;

    private readonly TimeSpan _headerTimeout = headerTimeout ?? TimeSpan.FromSeconds(30);
    private readonly TimeSpan _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(2);
    private readonly TimeSpan _totalTimeout = totalTimeout ?? TimeSpan.FromMinutes(10);

    public async Task<AiModel[]> GetModelsAsync(string accountId, CancellationToken cancellationToken)
    {
        var operation = Guid.NewGuid();
        diagnostics?.Write(DiagnosticEvent.ModelsRequested, operation);
        try
        {
            var models = await GetModelsCoreAsync(accountId, operation, cancellationToken).ConfigureAwait(false);
            diagnostics?.Write(DiagnosticEvent.ModelsReceived, operation);
            return models;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            diagnostics?.Write(DiagnosticEvent.OperationCancelled, operation);
            throw;
        }
        catch (Exception ex)
        {
            var kind = ex switch
            {
                AiException ai => ai.Failure.Kind,
                AuthenticationException => AiFailureKind.Authentication,
                _ => AiFailureKind.Unavailable,
            };
            diagnostics?.Write(DiagnosticEvent.ModelsFailed, operation, failure: kind);
            throw;
        }
    }

    private async Task<AiModel[]> GetModelsCoreAsync(string accountId, Guid operation, CancellationToken cancellationToken)
    {
        var session = await AuthorizeAsync(accountId, operation, cancellationToken).ConfigureAwait(false);
        using var deadline = new CancellationTokenSource(_headerTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Invalidated, deadline.Token);
        try
        {
            using var request = CreateRequest(HttpMethod.Get, "models", session);
            linked.Token.ThrowIfCancellationRequested();
            using var response = await SendAsync(request, operation, linked.Token).ConfigureAwait(false);
            await EnsureSuccessAsync(response, linked.Token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(stream, cancellationToken: linked.Token).ConfigureAwait(false);
            var models = ParseModels(json.RootElement);
            linked.Token.ThrowIfCancellationRequested();
            return models;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AiException(new(session.Invalidated.IsCancellationRequested ? AiFailureKind.Authentication : AiFailureKind.Timeout));
        }
        catch (JsonException)
        {
            throw new AiException(new(AiFailureKind.Protocol));
        }
        catch (HttpRequestException)
        {
            throw new AiException(new(AiFailureKind.Disconnected));
        }
    }

    /// <summary>Keeps the models the account may list, in server order.</summary>
    private static AiModel[] ParseModels(JsonElement root)
    {
        if (!root.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
        {
            throw new AiException(new(AiFailureKind.Protocol));
        }

        var result = new List<AiModel>();
        foreach (var model in models.EnumerateArray())
        {
            if (Text(model, "visibility") != "list")
            {
                continue;
            }

            var slug = Text(model, "slug");
            var name = Text(model, "display_name");
            if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(name))
            {
                throw new AiException(new(AiFailureKind.Protocol));
            }

            result.Add(new(slug, name));
        }

        return [.. result];
    }

    /// <summary>
    /// Streams one response. Never throws for provider failures: the last update is
    /// either <see cref="AiUpdate.Completed"/> or carries a safe <see cref="AiFailure"/>.
    /// Only caller cancellation propagates as an exception.
    /// </summary>
    public async IAsyncEnumerable<AiUpdate> GenerateAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var operation = Guid.NewGuid();
        diagnostics?.Write(DiagnosticEvent.GenerationStarted, operation);
        var sessionVersion = authentication.Snapshot.SessionVersion;
        var firstDelta = true;
        await using var updates = StreamResponseAsync(request, operation, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            AiUpdate? update = null;
            AiFailure? failure = null;
            try
            {
                if (await updates.MoveNextAsync().ConfigureAwait(false))
                {
                    update = updates.Current;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                diagnostics?.Write(DiagnosticEvent.OperationCancelled, operation);
                throw;
            }
            catch (Exception ex)
            {
                failure = ToFailure(ex, sessionVersion);
            }

            if (failure is not null)
            {
                diagnostics?.Write(DiagnosticEvent.GenerationFailed, operation, failure: failure.Kind);
                yield return new(Failure: failure);
                yield break;
            }

            if (update is null)
            {
                yield break;
            }

            if (update.Delta is not null && firstDelta)
            {
                diagnostics?.Write(DiagnosticEvent.FirstDeltaReceived, operation);
                firstDelta = false;
            }

            if (update.IsTerminal)
            {
                diagnostics?.Write(update.Completed ? DiagnosticEvent.GenerationCompleted : DiagnosticEvent.GenerationFailed,
                    operation, failure: update.Failure?.Kind);
            }

            yield return update;
        }
    }

    /// <summary>Maps an exception raised while streaming to a safe failure category.</summary>
    private AiFailure ToFailure(Exception exception, long sessionVersion) => new(exception switch
    {
        AiException ai => ai.Failure.Kind,
        AuthenticationException => AiFailureKind.Authentication,
        // A local deadline expired, unless the account session changed underneath the request.
        OperationCanceledException => authentication.Snapshot.SessionVersion != sessionVersion
            ? AiFailureKind.Authentication : AiFailureKind.Timeout,
        JsonException or DecoderFallbackException => AiFailureKind.Protocol,
        HttpRequestException or IOException => AiFailureKind.Disconnected,
        _ => AiFailureKind.Unavailable,
    });

    private async IAsyncEnumerable<AiUpdate> StreamResponseAsync(AiRequest input, Guid operation,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var total = new CancellationTokenSource(_totalTimeout, clock);
        using var operationLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, total.Token);
        var session = await AuthorizeAsync(input.AccountId, operation, operationLifetime.Token).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(operationLifetime.Token, session.Invalidated);

        using var request = CreateResponsesRequest(input, session);
        using var headers = new CancellationTokenSource(_headerTimeout, clock);
        using var opening = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, headers.Token);
        linked.Token.ThrowIfCancellationRequested();
        using var response = await SendAsync(request, operation, opening.Token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, opening.Token).ConfigureAwait(false);

        // Some routes return SSE with a generic or missing Content-Type, so the framing is
        // validated from the events themselves. A plain JSON body never counts as success.
        var format = DiagnosticLog.ClassifyContentType(response.Content.Headers.ContentType?.MediaType);
        if (format != ResponseFormat.EventStream)
        {
            diagnostics?.Write(DiagnosticEvent.UnexpectedContentType, operation, format: format);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false);
        diagnostics?.Write(DiagnosticEvent.StreamOpened, operation);
        await using var events = SseReader.ReadAsync(stream, clock, _idleTimeout, linked.Token).GetAsyncEnumerator(linked.Token);
        var receivedEvent = false;
        while (true)
        {
            bool hasEvent;
            try
            {
                hasEvent = await events.MoveNextAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (session.Invalidated.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new AiException(new(AiFailureKind.Authentication));
            }

            linked.Token.ThrowIfCancellationRequested();
            if (!hasEvent || events.Current == DoneSentinel)
            {
                // Only response.completed establishes success; the stream ended without it.
                var kind = !receivedEvent && format != ResponseFormat.EventStream ? AiFailureKind.Protocol : AiFailureKind.Disconnected;
                yield return new(Failure: new(kind));
                yield break;
            }

            receivedEvent = true;
            if (ParseEvent(events.Current) is not { } update)
            {
                continue;
            }

            yield return update;
            if (update.IsTerminal)
            {
                yield break;
            }
        }
    }

    private static HttpRequestMessage CreateResponsesRequest(AiRequest input, AuthorizedSession session)
    {
        var payload = new ResponsesPayload
        {
            Model = input.Model.Id,
            Input =
            [
                .. (input.History ?? []).Select(message => new InputMessage { Role = message.Role, Content = message.Text }),
                new InputMessage { Content = input.Prompt },
            ],
        };
        var request = CreateRequest(HttpMethod.Post, "responses", session);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Content = new StringContent(JsonSerializer.Serialize(payload, InferenceJsonContext.Default.ResponsesPayload),
            Encoding.UTF8, "application/json");
        return request;
    }

    private async Task<AuthorizedSession> AuthorizeAsync(string accountId, Guid operation, CancellationToken cancellationToken)
    {
        diagnostics?.Write(DiagnosticEvent.TokenRequested, operation);
        var session = await authentication.GetAuthorizedSessionAsync(accountId, cancellationToken).ConfigureAwait(false)
            ?? throw new AiException(new(AiFailureKind.Authentication));
        diagnostics?.Write(DiagnosticEvent.TokenAcquired, operation);
        return session;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Guid operation, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        diagnostics?.Write(DiagnosticEvent.HttpRequestStarted, operation);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        diagnostics?.Write(DiagnosticEvent.HttpHeadersReceived, operation, status: (int)response.StatusCode,
            elapsedMilliseconds: (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
            format: DiagnosticLog.ClassifyContentType(response.Content.Headers.ContentType?.MediaType));
        return response;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string path, AuthorizedSession session)
    {
        var request = new HttpRequestMessage(method, ApiBaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        return request;
    }

    /// <summary>Maps one Responses stream event; returns <c>null</c> for events with no visible effect.</summary>
    internal static AiUpdate? ParseEvent(string data)
    {
        using var document = JsonDocument.Parse(data);
        var root = document.RootElement;
        var type = Text(root, "type") ?? throw new AiException(new(AiFailureKind.Protocol));
        return type switch
        {
            "response.output_text.delta" or "response.refusal.delta" =>
                new(Delta: Text(root, "delta") ?? throw new AiException(new(AiFailureKind.Protocol))),
            "response.completed" => new(Completed: true),
            "response.incomplete" => new(Failure: new(AiFailureKind.Incomplete)),
            "response.failed" => new(Failure: MapFailure(0, root.TryGetProperty("response", out var response) ? ErrorCode(response) : null)),
            "error" => new(Failure: MapFailure(0, ErrorCode(root) ?? Text(root, "code"))),
            _ => null,
        };
    }

    /// <summary>Throws a safe failure for a non-success status, reading only a bounded error code.</summary>
    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? code = null;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaxErrorBodyBytes];
            var used = 0;
            int read;
            while (used < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(used), cancellationToken).ConfigureAwait(false)) > 0)
            {
                used += read;
            }

            using var body = JsonDocument.Parse(buffer.AsMemory(0, used));
            code = ErrorCode(body.RootElement);
        }
        catch (JsonException)
        {
            // Not JSON: fall back to the status code.
        }

        throw new AiException(MapFailure((int)response.StatusCode, code));
    }

    private static string? ErrorCode(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error) ? Text(error, "code") : null;

    private static string? Text(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    /// <summary>Maps an OpenAI error code, or failing that an HTTP status, to a failure category.</summary>
    internal static AiFailure MapFailure(int status, string? code) => new(code switch
    {
        "subscription_sharing_usage_limit_exceeded" => AiFailureKind.UsageLimit,
        "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable" => AiFailureKind.Unavailable,
        "subscription_sharing_user_not_eligible" => AiFailureKind.AccountRestriction,
        "chatpass_v2_scope_not_authorized" or "chatpass_v2_invalid_authorization_context" => AiFailureKind.Authorization,
        "subscription_sharing_invalid_user" => AiFailureKind.Authentication,
        "subscription_sharing_unsupported_capability" or "subscription_sharing_route_not_supported" => AiFailureKind.Protocol,
        _ => status switch
        {
            401 => AiFailureKind.Authentication,
            403 => AiFailureKind.AccountRestriction,
            429 => AiFailureKind.UsageLimit,
            500 or 503 => AiFailureKind.Unavailable,
            >= 400 and < 500 => AiFailureKind.Protocol,
            _ => AiFailureKind.Unavailable,
        },
    });
}
