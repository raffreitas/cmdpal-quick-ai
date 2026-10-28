using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace QuickAI.Services.Authentication;

internal sealed class OAuthAttempt(Uri redirectUri, string? clientId = null)
{
    public const string Issuer = "https://auth.openai.com";
    public const string Resource = "https://api.openai.com/v1";
    public const string RequestedScopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    public string State { get; } = RandomValue();
    public string Nonce { get; } = RandomValue();
    public string Verifier { get; } = RandomValue();
    public Uri RedirectUri { get; } = redirectUri;
    public string? ClientId { get; } = clientId;
    public string Challenge => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier)));

    public Uri AuthorizeUri(string hostId, string? idTokenHint = null, bool requestConsent = false)
    {
        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = ClientId ?? "dynamic_agent_client",
            ["ext_agent_host_id"] = hostId,
            ["response_type"] = "code",
            ["redirect_uri"] = RedirectUri.AbsoluteUri,
            ["scope"] = RequestedScopes,
            ["resource"] = Resource,
            ["state"] = State,
            ["nonce"] = Nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = Challenge,
        };
        if (ClientId is null)
        {
            parameters["agent_name_hint"] = "Quick AI";
        }
        else if (idTokenHint is not null)
        {
            parameters["id_token_hint"] = idTokenHint;
        }

        if (requestConsent)
        {
            parameters["prompt"] = "consent";
        }

        return new Uri(Issuer + "/api/accounts/authorize?" + string.Join("&", parameters.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value))));
    }

    public bool MatchesState(string state) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(State), Encoding.UTF8.GetBytes(state));
    private static string RandomValue() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal sealed class OAuthCallback
{
    public string Code { get; init; } = string.Empty;
    public string ClientId { get; init; } = string.Empty;

    public static Dictionary<string, string>? ParseQuery(string target)
    {
        var separator = target.IndexOf('?');
        if (separator < 0 || target[..separator] != "/auth/callback" || target.Contains('#', StringComparison.Ordinal))
        {
            return null;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in target[(separator + 1)..].Split('&'))
        {
            var pair = part.Split('=', 2);
            var key = Uri.UnescapeDataString(pair[0].Replace('+', ' '));
            var value = pair.Length == 2 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : string.Empty;
            if (!result.TryAdd(key, value))
            {
                return null;
            }
        }

        return result;
    }

    public static OAuthCallback Validate(Dictionary<string, string> query, OAuthAttempt attempt)
    {
        if (!query.TryGetValue("state", out var state) || !attempt.MatchesState(state))
        {
            throw new AuthenticationException("The sign-in callback could not be verified.");
        }

        if (query.ContainsKey("error"))
        {
            throw new AuthenticationException("Sign-in was declined or could not be completed. Your existing account is unchanged.");
        }

        query.TryGetValue("client_id", out var issuedClient);
        var client = issuedClient ?? attempt.ClientId;
        if (string.IsNullOrWhiteSpace(client) || client == "dynamic_agent_client" ||
            (attempt.ClientId is not null && client != attempt.ClientId) ||
            !query.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
        {
            throw new AuthenticationException("The sign-in callback is incomplete or belongs to another registration.");
        }

        return new OAuthCallback { Code = code, ClientId = client };
    }
}
