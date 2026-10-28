using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickAI.Services.Authentication;

internal enum AuthenticationState
{
    SignedOut,
    Authenticating,
    Authorized,
    PlanNotAuthorized,
    Expired,
    Failed,
}

// Only these snapshots may cross into the UI. Credential classes deliberately
// are not records, so generated ToString methods never disclose their contents.
internal sealed record AccountSummary(string Id, string Label, bool IsActive, AuthenticationState State);
internal sealed record AuthenticationSnapshot(AccountSummary[] Accounts, bool IsAuthenticating, string Message, bool ShowWelcome)
{
    public AuthenticationState State { get; init; } = AuthenticationState.SignedOut;
    public long SessionVersion { get; init; }
}

internal sealed class CredentialVault
{
    public string HostId { get; set; } = "urn:uuid:" + Guid.NewGuid().ToString("D");
    public string? ActiveId { get; set; }
    public bool WelcomeAcknowledged { get; set; }
    public List<AccountCredential> Accounts { get; set; } = [];
}

internal sealed class AccountCredential
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = string.Empty;
    public string Issuer { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public string? IdToken { get; set; }
    public string[] Scopes { get; set; } = [];
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? EarliestRefreshAt { get; set; }
    public bool Expired { get; set; }

    public void ClearTokens(bool expired = false)
    {
        AccessToken = RefreshToken = IdToken = null;
        Scopes = [];
        Expired = expired;
    }
}

internal sealed class TokenResponse
{
    public string AccessToken { get; set; } = string.Empty;
    public string? RefreshToken { get; set; }
    public string? IdToken { get; set; }
    public string TokenType { get; set; } = string.Empty;
    public int ExpiresIn { get; set; }
    public string? Scope { get; set; }
    public JsonElement EarliestRefreshAt { get; set; }
}

internal sealed record VerifiedIdentity(string Issuer, string Subject, string DisplayName);
internal sealed class AuthenticationException(string message) : Exception(message);

[JsonSerializable(typeof(CredentialVault))]
[JsonSerializable(typeof(TokenResponse))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
internal sealed partial class AuthenticationJsonContext : JsonSerializerContext;
