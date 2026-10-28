using System;
using System.Text.Json.Serialization;

namespace QuickAI.Models;

internal sealed record AiModel(string Id, string DisplayName);
// History holds earlier completed turns of the open conversation, oldest first. Memory only.
internal sealed record AiMessage(string Role, string Text);
internal sealed record AiRequest(string AccountId, AiModel Model, string Prompt, AiMessage[]? History = null);
internal enum AiFailureKind { Authentication, Authorization, AccountRestriction, UsageLimit, Unavailable, Timeout, Protocol, Disconnected, Incomplete }
internal sealed record AiFailure(AiFailureKind Kind)
{
    public bool CanManageUsage => Kind == AiFailureKind.UsageLimit;
    public string Message => Kind switch
    {
        AiFailureKind.Authentication => "Your ChatGPT session is unavailable or changed. Open Settings to check the active account or sign in again.",
        AiFailureKind.Authorization => "ChatGPT plan use is not authorized. Open Settings to check permissions.",
        AiFailureKind.AccountRestriction => "This account, workspace or policy does not allow this request. Check Settings.",
        AiFailureKind.UsageLimit => "A ChatGPT plan usage limit applies. Manage usage in ChatGPT; availability and reset time are not known.",
        AiFailureKind.Unavailable => "OpenAI is temporarily unavailable. Your saved credentials were preserved.",
        AiFailureKind.Timeout => "The request reached a local time limit. Any partial response is retained.",
        AiFailureKind.Protocol => "OpenAI returned an invalid or unsupported response.",
        AiFailureKind.Incomplete => "OpenAI ended the response before completion.",
        _ => "The connection ended before completion. Any partial response is retained.",
    };
}
internal sealed class AiException(AiFailure failure) : Exception(failure.Message)
{
    public AiFailure Failure { get; } = failure;
}
internal sealed record AiUpdate(string? Delta = null, bool Completed = false, AiFailure? Failure = null)
{
    public bool IsTerminal => Completed || Failure is not null;
}

internal sealed class ResponsesPayload
{
    public required string Model { get; init; }
    public required InputMessage[] Input { get; init; }
    public bool Store { get; init; }
    public bool Stream { get; init; } = true;
}
internal sealed class InputMessage
{
    public string Role { get; init; } = "user";
    public required string Content { get; init; }
}
[JsonSerializable(typeof(ResponsesPayload))]
[JsonSerializable(typeof(System.Collections.Generic.Dictionary<string, string>))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
internal sealed partial class InferenceJsonContext : JsonSerializerContext;
