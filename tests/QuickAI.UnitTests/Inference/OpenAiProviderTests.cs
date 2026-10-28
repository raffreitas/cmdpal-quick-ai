using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Models;
using QuickAI.Services.Inference;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Inference;

[TestClass]
public sealed class OpenAiProviderTests
{
    private static readonly string[] PayloadFields = ["model", "input", "store", "stream"];
    private static readonly string[] MessageFields = ["role", "content"];
    private static readonly string[] VisibleModelIds = ["b", "a"];
    private static readonly (string?, string?)[] ExpectedConversation =
    [
        ("user", "How do I sort a list in C#?"),
        ("assistant", "Use `List.Sort()`."),
        ("user", "And in Rust?"),
    ];

    [TestMethod]
    public async Task ModelCatalogKeepsVisibleModelsInServerOrder()
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var http = new HttpClient(new DelegateHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("https://api.openai.com/v1/models", request.RequestUri!.AbsoluteUri);
            AssertBearer(request);
            Assert.IsNull(request.Content);
            return Responses.Json("""
                {"models":[
                  {"slug":"b","display_name":"B","visibility":"list"},
                  {"slug":"hidden","display_name":"Hidden","visibility":"hide"},
                  {"slug":"a","display_name":"A","visibility":"list"}]}
                """);
        }));

        var models = await Provider(http, auth).GetModelsAsync(auth.AccountId, default);

        CollectionAssert.AreEqual(VisibleModelIds, models.Select(model => model.Id).ToArray());
        Assert.AreEqual("B", models[0].DisplayName);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"models":null}""")]
    [DataRow("""{"models":[{"visibility":"list"}]}""")]
    [DataRow("not json")]
    public async Task InvalidModelCatalogIsAProtocolFailure(string body)
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var http = new HttpClient(new DelegateHandler(_ => Responses.Json(body)));

        var error = await Assert.ThrowsExactlyAsync<AiException>(() => Provider(http, auth).GetModelsAsync(auth.AccountId, default));

        Assert.AreEqual(AiFailureKind.Protocol, error.Failure.Kind);
    }

    [TestMethod]
    public async Task QuestionIsSentStatelessAndUnchanged()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var request = TestRequests.For(auth.AccountId);
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler(async (message, token) =>
        {
            calls++;
            Assert.AreEqual(HttpMethod.Post, message.Method);
            Assert.AreEqual("https://api.openai.com/v1/responses", message.RequestUri!.AbsoluteUri);
            AssertBearer(message);
            Assert.AreEqual("text/event-stream", message.Headers.Accept.Single().MediaType);
            Assert.AreEqual("application/json", message.Content!.Headers.ContentType!.MediaType);

            using var json = JsonDocument.Parse(await message.Content.ReadAsStringAsync(token));
            var root = json.RootElement;
            CollectionAssert.AreEquivalent(PayloadFields, root.EnumerateObject().Select(field => field.Name).ToArray());
            Assert.AreEqual(TestRequests.Model.Id, root.GetProperty("model").GetString());
            Assert.IsFalse(root.GetProperty("store").GetBoolean(), "Responses must not be stored by OpenAI.");
            Assert.IsTrue(root.GetProperty("stream").GetBoolean());
            var input = root.GetProperty("input").EnumerateArray().Single();
            CollectionAssert.AreEquivalent(MessageFields, input.EnumerateObject().Select(field => field.Name).ToArray());
            Assert.AreEqual("user", input.GetProperty("role").GetString());
            Assert.AreEqual(TestRequests.UnusualPrompt, input.GetProperty("content").GetString());
            return Responses.EventStream(Responses.Completed);
        }));

        var updates = await Provider(http, auth).CollectAsync(request);

        Assert.IsTrue(updates.Single().Completed);
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public async Task FollowUpSendsTheHistoryBeforeTheQuestion()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var request = TestRequests.For(auth.AccountId, "And in Rust?") with
        {
            History = [new("user", "How do I sort a list in C#?"), new("assistant", "Use `List.Sort()`.")],
        };
        (string?, string?)[]? sent = null;
        using var http = new HttpClient(new DelegateHandler(async (message, token) =>
        {
            using var json = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            sent = [.. json.RootElement.GetProperty("input").EnumerateArray()
                .Select(input => (input.GetProperty("role").GetString(), input.GetProperty("content").GetString()))];
            return Responses.EventStream(Responses.Completed);
        }));

        await Provider(http, auth).CollectAsync(request);

        CollectionAssert.AreEqual(ExpectedConversation, sent);
    }

    [TestMethod]
    [DataRow("application/json")]
    [DataRow("text/plain")]
    [DataRow("Text/Event-Stream")]
    [DataRow(null)]
    public async Task EventStreamIsReadEvenWithAGenericOrMissingContentType(string? mediaType)
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var http = new HttpClient(new DelegateHandler(_ =>
        {
            var response = Responses.EventStream(Responses.Delta + Responses.Completed);
            response.Content.Headers.ContentType = mediaType is null ? null : new(mediaType);
            return response;
        }));

        var updates = await Provider(http, auth).CollectAsync(TestRequests.For(auth.AccountId));

        Assert.AreEqual("partial", updates[0].Delta);
        Assert.IsTrue(updates[^1].Completed);
    }

    [TestMethod]
    [DataRow("""{"status":"completed","output_text":"secret"}""", "application/json")]
    [DataRow("<html>secret error</html>", "text/html")]
    public async Task NonStreamingBodyIsNeverTreatedAsSuccess(string body, string mediaType)
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var http = new HttpClient(new DelegateHandler(_ =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) }));

        var update = (await Provider(http, auth).CollectAsync(TestRequests.For(auth.AccountId))).Single();

        Assert.IsFalse(update.Completed);
        Assert.AreEqual(AiFailureKind.Protocol, update.Failure!.Kind);
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(7)]
    [DataRow(4096)]
    public async Task TextAndRefusalDeltasAreStreamedAndOtherEventsIgnored(int chunk)
    {
        const string events =
            "data: {\"type\":\"response.created\"}\n\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ação 🚀\"}\n\n" +
            "data: {\"type\":\"response.refusal.delta\",\"delta\":\" refusal\"}\n\n" +
            Responses.Completed;

        var updates = await StreamAsync(events, chunk);

        Assert.HasCount(3, updates);
        Assert.AreEqual("ação 🚀 refusal", string.Concat(updates.Select(update => update.Delta)));
        Assert.IsTrue(updates[^1].Completed);
    }

    [TestMethod]
    [DataRow("", DisplayName = "end of stream")]
    [DataRow("data: [DONE]\n\n", DisplayName = "[DONE] sentinel")]
    [DataRow("data: {\"type\":\"response.completed\"}\n", DisplayName = "unterminated completion")]
    public async Task StreamEndingWithoutCompletionIsADisconnection(string ending)
    {
        var updates = await StreamAsync(Responses.Delta + ending);

        Assert.AreEqual("partial", updates[0].Delta);
        Assert.AreEqual(AiFailureKind.Disconnected, updates[^1].Failure!.Kind);
        Assert.IsFalse(updates.Any(update => update.Completed));
    }

    [TestMethod]
    [DataRow("""{"type":"response.failed","response":{"error":{"code":"subscription_sharing_usage_limit_exceeded"}}}""", nameof(AiFailureKind.UsageLimit))]
    [DataRow("""{"type":"response.failed","response":{"error":{"code":"subscription_sharing_usage_unavailable"}}}""", nameof(AiFailureKind.Unavailable))]
    [DataRow("""{"type":"response.failed","response":{}}""", nameof(AiFailureKind.Unavailable))]
    [DataRow("""{"type":"response.incomplete"}""", nameof(AiFailureKind.Incomplete))]
    [DataRow("""{"type":"error","code":"subscription_sharing_user_not_eligible"}""", nameof(AiFailureKind.AccountRestriction))]
    [DataRow("""{"type":"error","error":{"code":"subscription_sharing_invalid_user"}}""", nameof(AiFailureKind.Authentication))]
    [DataRow("""{"type":"response.output_text.delta"}""", nameof(AiFailureKind.Protocol))]
    [DataRow("{}", nameof(AiFailureKind.Protocol))]
    [DataRow("invalid JSON", nameof(AiFailureKind.Protocol))]
    public async Task FailureEventEndsTheStreamAndKeepsPartialText(string failureEvent, string expected)
    {
        var updates = await StreamAsync(Responses.Delta + "data: " + failureEvent + "\n\n" + Responses.Completed);

        Assert.HasCount(2, updates);
        Assert.AreEqual("partial", updates[0].Delta);
        Assert.AreEqual(expected, updates[1].Failure!.Kind.ToString());
    }

    [TestMethod]
    [DataRow(401, """{"detail":"secret"}""", nameof(AiFailureKind.Authentication))]
    [DataRow(403, "{}", nameof(AiFailureKind.AccountRestriction))]
    [DataRow(403, """{"error":{"code":"chatpass_v2_scope_not_authorized"}}""", nameof(AiFailureKind.Authorization))]
    [DataRow(400, """{"error":{"code":"subscription_sharing_unsupported_capability"}}""", nameof(AiFailureKind.Protocol))]
    [DataRow(429, "upstream secret", nameof(AiFailureKind.UsageLimit))]
    [DataRow(500, "", nameof(AiFailureKind.Unavailable))]
    [DataRow(503, """{"detail":"secret"}""", nameof(AiFailureKind.Unavailable))]
    public async Task HttpErrorIsMappedWithoutRetryLeakOrCredentialLoss(int status, string body, string expected)
    {
        using var auth = await AuthFixture.SignedInAsync();
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler(_ =>
        {
            calls++;
            return Responses.Status(status, body);
        }));

        var failure = (await Provider(http, auth).CollectAsync(TestRequests.For(auth.AccountId))).Single().Failure!;

        Assert.AreEqual(expected, failure.Kind.ToString());
        Assert.IsFalse(failure.Message.Contains("secret", StringComparison.Ordinal));
        Assert.AreEqual(1, calls, "Requests are never retried automatically.");
        Assert.AreEqual("refresh", (await auth.ReadVaultAsync()).Accounts.Single().RefreshToken);
    }

    [TestMethod]
    [DataRow("headers")]
    [DataRow("idle")]
    [DataRow("total")]
    public async Task LocalTimeoutClosesTheTransportAndKeepsPartialText(string stage)
    {
        using var auth = await AuthFixture.SignedInAsync();
        var clock = new ManualClock();
        var waitingForHeaders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new BlockingStream(Responses.Delta);
        using var http = new HttpClient(new DelegateHandler(async (_, token) =>
        {
            if (stage == "headers")
            {
                waitingForHeaders.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return Responses.EventStream(stream);
        })) { Timeout = Timeout.InfiniteTimeSpan };
        var provider = new OpenAiProvider(http, auth.Service, clock,
            headerTimeout: TimeSpan.FromSeconds(30), idleTimeout: TimeSpan.FromMinutes(2), totalTimeout: TimeSpan.FromMinutes(10));
        var run = provider.CollectAsync(TestRequests.For(auth.AccountId));
        await (stage == "headers" ? waitingForHeaders.Task : stream.Blocked.Task).WaitAsync(TimeSpan.FromSeconds(5));

        switch (stage)
        {
            case "headers":
                clock.Advance(TimeSpan.FromSeconds(30));
                break;
            case "idle":
                clock.Advance(TimeSpan.FromMinutes(2));
                break;
            case "total":
                // Heartbeats keep the stream from going idle until the total deadline.
                for (var minute = 1; minute < 10; minute++)
                {
                    clock.Advance(TimeSpan.FromMinutes(1));
                    await stream.HeartbeatAsync();
                }

                clock.Advance(TimeSpan.FromMinutes(1));
                break;
        }

        var updates = await run.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(AiFailureKind.Timeout, updates[^1].Failure!.Kind);
        if (stage != "headers")
        {
            Assert.AreEqual("partial", updates[0].Delta);
            Assert.IsTrue(stream.WasDisposed);
        }
    }

    [TestMethod]
    [DataRow(false, DisplayName = "account switch")]
    [DataRow(true, DisplayName = "sign-out")]
    public async Task AccountChangeInterruptsAStreamingAnswer(bool signOut)
    {
        using var auth = await AuthFixture.SignedInAsync();
        var accountId = auth.AccountId;
        var stream = new BlockingStream(Responses.Delta);
        using var http = new HttpClient(new DelegateHandler(_ => Responses.EventStream(stream)));
        var run = Provider(http, auth).CollectAsync(TestRequests.For(accountId));
        await stream.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await ChangeAccountAsync(auth, accountId, signOut);

        var updates = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("partial", updates[0].Delta);
        Assert.AreEqual(AiFailureKind.Authentication, updates[^1].Failure!.Kind);
        Assert.IsTrue(stream.WasDisposed);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "account switch")]
    [DataRow(true, DisplayName = "sign-out")]
    public async Task RequestPreparedForAnotherAccountIsNeverSent(bool signOut)
    {
        using var auth = await AuthFixture.SignedInAsync();
        var accountId = auth.AccountId;
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler(_ =>
        {
            calls++;
            return Responses.EventStream(Responses.Completed);
        }));
        await ChangeAccountAsync(auth, accountId, signOut);

        var updates = await Provider(http, auth).CollectAsync(TestRequests.For(accountId));

        Assert.AreEqual(AiFailureKind.Authentication, updates.Single().Failure!.Kind);
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public async Task SignOutDuringTokenRenewalPreventsTheRequest()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var accountId = auth.AccountId;
        auth.Clock.Advance(TimeSpan.FromHours(1));
        auth.Client.RefreshRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var http = new HttpClient(new DelegateHandler((_, _) =>
        {
            calls++;
            throw new InvalidOperationException("Must not send");
        }));
        var run = Provider(http, auth).CollectAsync(TestRequests.For(accountId));
        await auth.Client.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var signOut = auth.Service.SignOutAsync(accountId);
        auth.Client.RefreshRelease.TrySetResult();

        var updates = await run.WaitAsync(TimeSpan.FromSeconds(5));
        await signOut;
        Assert.AreEqual(0, calls);
        Assert.AreEqual(AiFailureKind.Authentication, updates.Single().Failure!.Kind);
    }

    private static OpenAiProvider Provider(HttpClient http, AuthFixture auth) => new(http, auth.Service, TimeProvider.System);

    private static async Task<AiUpdate[]> StreamAsync(string events, int chunk = 4096)
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var http = new HttpClient(new DelegateHandler(_ =>
            Responses.EventStream(new FragmentedStream(Encoding.UTF8.GetBytes(events), chunk))));
        return await Provider(http, auth).CollectAsync(TestRequests.For(auth.AccountId));
    }

    private static async Task ChangeAccountAsync(AuthFixture auth, string accountId, bool signOut)
    {
        if (signOut)
        {
            await auth.Service.SignOutAsync(accountId);
        }
        else
        {
            auth.Callback.ClientId = "second";
            await auth.Service.SignInAsync();
        }
    }

    private static void AssertBearer(HttpRequestMessage request)
    {
        Assert.AreEqual("Bearer", request.Headers.Authorization!.Scheme);
        Assert.AreEqual("access", request.Headers.Authorization.Parameter);
    }
}
