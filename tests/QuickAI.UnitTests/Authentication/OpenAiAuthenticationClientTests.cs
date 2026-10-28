using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Services.Authentication;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Authentication;

[TestClass]
public sealed class OpenAiAuthenticationClientTests
{
    private const string Metadata = """
        {
          "issuer": "https://auth.openai.com",
          "authorization_endpoint": "https://auth.openai.com/api/accounts/authorize",
          "token_endpoint": "https://auth.openai.com/api/accounts/oauth/token",
          "jwks_uri": "https://auth.openai.com/.well-known/jwks.json",
          "revocation_endpoint": "https://auth.openai.com/api/accounts/oauth/revoke",
          "id_token_signing_alg_values_supported": ["RS256"]
        }
        """;

    private const string TokenResponse = """
        {"access_token":"access","refresh_token":"refresh","token_type":"Bearer","expires_in":3600,"scope":"openid"}
        """;

    [TestMethod]
    public async Task ValidIdentityTokenYieldsSubjectAndEmail()
    {
        using var rsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
        var token = CreateIdToken(Descriptor(key));
        using var http = new HttpClient(OpenAiEndpoints(key));

        var identity = await new OpenAiAuthenticationClient(http, TimeProvider.System).VerifyIdentityAsync(token, "issued", "nonce", CancellationToken.None);

        Assert.AreEqual("subject", identity.Subject);
        Assert.AreEqual("user@example.com", identity.DisplayName);
    }

    [TestMethod]
    [DataRow("issuer")]
    [DataRow("audience")]
    [DataRow("expired")]
    [DataRow("no-expiration")]
    [DataRow("nonce")]
    [DataRow("subject")]
    [DataRow("signature")]
    [DataRow("unsigned")]
    public async Task IdentityTokenIsRejectedWhenAnyClaimOrTheSignatureIsWrong(string defect)
    {
        using var rsa = RSA.Create(2048);
        using var attackerRsa = RSA.Create(2048);
        var key = new RsaSecurityKey(rsa) { KeyId = "test-key" };
        var descriptor = Descriptor(defect == "signature" ? new RsaSecurityKey(attackerRsa) { KeyId = "test-key" } : key);
        switch (defect)
        {
            case "issuer": descriptor.Issuer = "https://attacker.invalid"; break;
            case "audience": descriptor.Audience = "wrong-client"; break;
            case "expired": descriptor.Expires = DateTime.UtcNow.AddHours(-1); break;
            case "no-expiration": descriptor.Expires = null; break;
            case "nonce": descriptor.Claims["nonce"] = "wrong"; break;
            case "subject": descriptor.Claims.Remove("sub"); break;
            case "unsigned": descriptor.SigningCredentials = null; break;
        }

        var token = CreateIdToken(descriptor);
        using var http = new HttpClient(OpenAiEndpoints(key));
        var client = new OpenAiAuthenticationClient(http, TimeProvider.System);

        await Assert.ThrowsExactlyAsync<AuthenticationException>(() => client.VerifyIdentityAsync(token, "issued", "nonce", CancellationToken.None));
    }

    [TestMethod]
    public async Task UnknownSigningKeyReloadsTheKeySetOnce()
    {
        using var rsa = RSA.Create(2048);
        using var previousRsa = RSA.Create(2048);
        var currentKey = new RsaSecurityKey(rsa) { KeyId = "new" };
        var previousKey = new RsaSecurityKey(previousRsa) { KeyId = "old" };
        var token = CreateIdToken(Descriptor(currentKey));
        var keyReads = 0;
        using var http = new HttpClient(new DelegateHandler(request =>
        {
            if (IsDiscovery(request))
            {
                return Responses.Json(Metadata);
            }

            keyReads++;
            return Responses.Json(KeySet(keyReads == 1 ? previousKey : currentKey));
        }));

        var identity = await new OpenAiAuthenticationClient(http, TimeProvider.System).VerifyIdentityAsync(token, "issued", "nonce", CancellationToken.None);

        Assert.AreEqual("subject", identity.Subject);
        Assert.AreEqual(2, keyReads);
    }

    [TestMethod]
    public async Task DiscoveryCannotPointKeysOrRevocationToAnotherHost()
    {
        var requests = 0;
        using var http = new HttpClient(new DelegateHandler(_ =>
        {
            requests++;
            return Responses.Json(Metadata.Replace("https://auth.openai.com/.well-known/jwks.json", "https://attacker.invalid/keys", StringComparison.Ordinal));
        }));
        var client = new OpenAiAuthenticationClient(http, TimeProvider.System);

        await Assert.ThrowsExactlyAsync<AuthenticationException>(() => client.VerifyIdentityAsync("token", "issued", "nonce", CancellationToken.None));
        Assert.AreEqual(1, requests, "The untrusted key URL must never be fetched.");
    }

    [TestMethod]
    public async Task CodeExchangeAndRefreshSendOnlyThePublicClientFormFields()
    {
        var forms = new List<Dictionary<string, string>>();
        using var http = new HttpClient(new DelegateHandler(async (request, token) =>
        {
            Assert.AreEqual(OAuthAttempt.Issuer + "/api/accounts/oauth/token", request.RequestUri!.AbsoluteUri);
            forms.Add(OAuthProtocolTests.ParseForm(await request.Content!.ReadAsStringAsync(token)));
            return Responses.Json(TokenResponse);
        }));
        var client = new OpenAiAuthenticationClient(http, TimeProvider.System);
        var attempt = new OAuthAttempt(new Uri("http://127.0.0.1:123/auth/callback"));

        await client.ExchangeAsync(attempt, new OAuthCallback { Code = "code", ClientId = "issued" }, CancellationToken.None);
        await client.RefreshAsync("issued", "refresh", CancellationToken.None);

        var (exchange, refresh) = (forms[0], forms[1]);
        Assert.AreEqual(attempt.Verifier, exchange["code_verifier"]);
        Assert.AreEqual(attempt.RedirectUri.AbsoluteUri, exchange["redirect_uri"]);
        Assert.AreEqual("issued", exchange["client_id"]);
        Assert.AreEqual(OAuthAttempt.Resource, refresh["resource"]);
        Assert.IsFalse(refresh.ContainsKey("scope"));
        Assert.IsFalse(forms.Any(form => form.ContainsKey("client_secret")));
    }

    [TestMethod]
    [DataRow(401, "invalid_grant", true)]
    [DataRow(400, "refresh_token_reused", true)]
    [DataRow(400, "refresh_token_invalidated", true)]
    [DataRow(400, "refresh_token_expired", true)]
    [DataRow(403, "invalid_client", false)]
    [DataRow(429, "slow_down", false)]
    [DataRow(500, "server_error", false)]
    [DataRow(503, "unavailable", false)]
    public async Task TokenErrorsAreClassifiedAsTerminalOrTemporaryWithoutLeakingTheBody(int status, string code, bool terminal)
    {
        using var http = new HttpClient(new DelegateHandler(_ =>
            Responses.Status(status, $$"""{"error":"{{code}}","error_description":"secret"}""")));
        var client = new OpenAiAuthenticationClient(http, TimeProvider.System);

        var error = await Assert.ThrowsExactlyAsync<TokenEndpointException>(() => client.RefreshAsync("client", "secret", CancellationToken.None));

        Assert.AreEqual(terminal, error.Terminal);
        Assert.IsFalse(error.ToString().Contains("secret", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow(200, true, 1)]
    [DataRow(400, false, 1)]
    [DataRow(503, false, 2)]
    public async Task RevocationUsesTheDiscoveredEndpointAndRetriesServerErrorsOnce(int status, bool confirmed, int expectedAttempts)
    {
        var attempts = 0;
        using var http = new HttpClient(new DelegateHandler(async (request, token) =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return Responses.Json(Metadata);
            }

            attempts++;
            Assert.AreEqual("https://auth.openai.com/api/accounts/oauth/revoke", request.RequestUri!.AbsoluteUri);
            var form = OAuthProtocolTests.ParseForm(await request.Content!.ReadAsStringAsync(token));
            Assert.AreEqual("refresh-secret", form["token"]);
            Assert.AreEqual("refresh_token", form["token_type_hint"]);
            Assert.AreEqual("issued", form["client_id"]);
            return Responses.Status(status);
        }));

        var result = await new OpenAiAuthenticationClient(http, TimeProvider.System).RevokeAsync("issued", "refresh-secret", CancellationToken.None);

        Assert.AreEqual(confirmed, result);
        Assert.AreEqual(expectedAttempts, attempts);
    }

    private static SecurityTokenDescriptor Descriptor(SecurityKey signingKey) => new()
    {
        Issuer = OAuthAttempt.Issuer,
        Audience = "issued",
        IssuedAt = DateTime.UtcNow.AddHours(-2),
        NotBefore = DateTime.UtcNow.AddHours(-2),
        Expires = DateTime.UtcNow.AddMinutes(5),
        Claims = new Dictionary<string, object> { ["sub"] = "subject", ["nonce"] = "nonce", ["email"] = "user@example.com" },
        SigningCredentials = new SigningCredentials(signingKey, SecurityAlgorithms.RsaSha256),
    };

    private static string CreateIdToken(SecurityTokenDescriptor descriptor) =>
        new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);

    /// <summary>Discovery and key-set endpoints publishing <paramref name="key"/>.</summary>
    private static DelegateHandler OpenAiEndpoints(RsaSecurityKey key) =>
        new(request => Responses.Json(IsDiscovery(request) ? Metadata : KeySet(key)));

    private static bool IsDiscovery(HttpRequestMessage request) =>
        request.RequestUri!.AbsolutePath.EndsWith("openid-configuration", StringComparison.Ordinal);

    private static string KeySet(RsaSecurityKey key) =>
        JsonSerializer.Serialize(new { keys = new[] { JsonWebKeyConverter.ConvertFromRSASecurityKey(key) } });
}
