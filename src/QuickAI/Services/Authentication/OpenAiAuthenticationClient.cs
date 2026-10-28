using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace QuickAI.Services.Authentication;

internal interface IOpenAiAuthenticationClient
{
    Task<TokenResponse> ExchangeAsync(OAuthAttempt attempt, OAuthCallback callback, CancellationToken cancellationToken);
    Task<VerifiedIdentity> VerifyIdentityAsync(string token, string clientId, string nonce, CancellationToken cancellationToken);
    Task<TokenResponse> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellationToken);
    Task<bool> RevokeAsync(string clientId, string refreshToken, CancellationToken cancellationToken);
}

internal sealed class TokenEndpointException(bool terminal) : Exception
{
    public bool Terminal { get; } = terminal;
}

internal sealed class OpenAiAuthenticationClient(HttpClient http, TimeProvider clock) : IOpenAiAuthenticationClient
{
    private Uri? _revocationEndpoint;
    private Uri? _jwksUri;
    private IReadOnlyCollection<SecurityKey>? _keys;

    public Task<TokenResponse> ExchangeAsync(OAuthAttempt attempt, OAuthCallback callback, CancellationToken cancellationToken) =>
        RequestTokensAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = callback.ClientId,
            ["code"] = callback.Code,
            ["code_verifier"] = attempt.Verifier,
            ["redirect_uri"] = attempt.RedirectUri.AbsoluteUri,
            ["resource"] = OAuthAttempt.Resource,
        }, cancellationToken);

    public Task<TokenResponse> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellationToken) =>
        RequestTokensAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["resource"] = OAuthAttempt.Resource,
        }, cancellationToken);

    private async Task<TokenResponse> RequestTokensAsync(Dictionary<string, string> fields, CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync(OAuthAttempt.Issuer + "/api/accounts/oauth/token", form, cancellationToken).ConfigureAwait(false);
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                {
                    code = error.GetString();
                }
            }
            catch (JsonException)
            {
                // No untrusted HTTP response content is propagated into diagnostics.
            }

            throw new TokenEndpointException(code is "invalid_grant" or "invalid_refresh_token" or "token_expired" or
                "refresh_token_expired" or "refresh_token_invalidated" or "refresh_token_reused");
        }

        var tokens = JsonSerializer.Deserialize(json, AuthenticationJsonContext.Default.TokenResponse);
        if (tokens is null || string.IsNullOrWhiteSpace(tokens.AccessToken) ||
            !string.Equals(tokens.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase) || tokens.ExpiresIn <= 0)
        {
            throw new AuthenticationException("OpenAI returned an invalid token response. Please sign in again.");
        }

        return tokens;
    }

    public async Task<VerifiedIdentity> VerifyIdentityAsync(string token, string clientId, string nonce, CancellationToken cancellationToken)
    {
        var handler = new JsonWebTokenHandler { MapInboundClaims = false };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var keys = await GetKeysAsync(attempt > 0, cancellationToken).ConfigureAwait(false);
            var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidIssuer = OAuthAttempt.Issuer,
                ValidAudience = clientId,
                IssuerSigningKeys = keys,
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                RequireSignedTokens = true,
                RequireExpirationTime = true,
                ValidateIssuerSigningKey = true,
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(60),
                LifetimeValidator = (notBefore, expires, _, _) => expires is not null &&
                    expires.Value > clock.GetUtcNow().UtcDateTime.AddSeconds(-60) &&
                    (notBefore is null || notBefore.Value <= clock.GetUtcNow().UtcDateTime.AddSeconds(60)),
            }).ConfigureAwait(false);
            if (!result.IsValid)
            {
                if (attempt == 0 && result.Exception is SecurityTokenSignatureKeyNotFoundException)
                {
                    continue;
                }

                throw new AuthenticationException("The ChatGPT identity could not be verified. Your existing account is unchanged.");
            }

            var claims = result.ClaimsIdentity;
            var subject = claims.FindFirst("sub")?.Value;
            if (string.IsNullOrWhiteSpace(subject) || claims.FindFirst("nonce")?.Value != nonce)
            {
                throw new AuthenticationException("The ChatGPT identity does not match the pending sign-in.");
            }

            return new VerifiedIdentity(OAuthAttempt.Issuer, subject,
                claims.FindFirst("email")?.Value ?? claims.FindFirst("name")?.Value ?? "ChatGPT account");
        }

        throw new AuthenticationException("The ChatGPT signing key could not be verified.");
    }

    private async Task<IReadOnlyCollection<SecurityKey>> GetKeysAsync(bool reload, CancellationToken cancellationToken)
    {
        if (_keys is not null && !reload)
        {
            return _keys;
        }

        await LoadMetadataAsync(cancellationToken).ConfigureAwait(false);
        var json = await http.GetStringAsync(_jwksUri, cancellationToken).ConfigureAwait(false);
        _keys = new JsonWebKeySet(json).GetSigningKeys().ToArray();
        return _keys;
    }

    private async Task LoadMetadataAsync(CancellationToken cancellationToken)
    {
        if (_jwksUri is not null)
        {
            return;
        }

        var json = await http.GetStringAsync(OAuthAttempt.Issuer + "/.well-known/openid-configuration", cancellationToken).ConfigureAwait(false);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("issuer").GetString() != OAuthAttempt.Issuer ||
            root.GetProperty("authorization_endpoint").GetString() != OAuthAttempt.Issuer + "/api/accounts/authorize" ||
            root.GetProperty("token_endpoint").GetString() != OAuthAttempt.Issuer + "/api/accounts/oauth/token" ||
            !root.GetProperty("id_token_signing_alg_values_supported").EnumerateArray().Any(x => x.GetString() == "RS256"))
        {
            throw new AuthenticationException("The OpenAI authentication configuration could not be verified.");
        }

        var revocation = TrustedEndpoint(root.GetProperty("revocation_endpoint").GetString());
        var keys = TrustedEndpoint(root.GetProperty("jwks_uri").GetString());
        _revocationEndpoint = revocation;
        _jwksUri = keys;
    }

    private static Uri TrustedEndpoint(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != "auth.openai.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
        {
            throw new AuthenticationException("An untrusted authentication endpoint was rejected.");
        }

        return uri;
    }

    public async Task<bool> RevokeAsync(string clientId, string refreshToken, CancellationToken cancellationToken)
    {
        try
        {
            await LoadMetadataAsync(cancellationToken).ConfigureAwait(false);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = refreshToken,
                    ["token_type_hint"] = "refresh_token",
                    ["client_id"] = clientId,
                });
                try
                {
                    using var response = await http.PostAsync(_revocationEndpoint, form, cancellationToken).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        return true;
                    }

                    if ((int)response.StatusCode < 500)
                    {
                        return false;
                    }
                }
                catch (HttpRequestException) when (attempt == 0)
                {
                }

                if (attempt == 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (Exception)
        {
            // Local sign-out must still complete when remote revocation is unavailable.
        }

        return false;
    }
}
