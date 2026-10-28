using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Services.Authentication;

namespace QuickAI.UnitTests.Authentication;

[TestClass]
public sealed class OAuthProtocolTests
{
    private static readonly Uri Redirect = new("http://127.0.0.1:12345/auth/callback");

    [TestMethod]
    public void EachAttemptUsesFreshStateNonceAndPkceVerifier()
    {
        var first = new OAuthAttempt(Redirect);
        var second = new OAuthAttempt(Redirect);

        Assert.AreNotEqual(first.State, second.State);
        Assert.AreNotEqual(first.Nonce, second.Nonce);
        Assert.AreNotEqual(first.Verifier, second.Verifier);
        Assert.AreEqual(43, first.Verifier.Length, "32 random bytes, base64url without padding.");
        Assert.AreEqual(Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(first.Verifier))), first.Challenge);
    }

    [TestMethod]
    public void NewAccountAuthorizationUsesDynamicRegistrationAndS256()
    {
        var attempt = new OAuthAttempt(Redirect);

        var query = Query(attempt.AuthorizeUri("urn:uuid:test"));

        Assert.AreEqual("dynamic_agent_client", query["client_id"]);
        Assert.AreEqual("Quick AI", query["agent_name_hint"]);
        Assert.AreEqual("S256", query["code_challenge_method"]);
        Assert.AreEqual(Redirect.AbsoluteUri, query["redirect_uri"]);
        Assert.AreEqual(OAuthAttempt.Resource, query["resource"]);
        Assert.AreEqual(OAuthAttempt.RequestedScopes, query["scope"]);
        Assert.IsFalse(query.ContainsKey("prompt"));
    }

    [TestMethod]
    public void ReturningAccountUsesItsRegistrationAndRequestsConsentOnlyWhenAsked()
    {
        var attempt = new OAuthAttempt(Redirect, "issued-client");

        var query = Query(attempt.AuthorizeUri("host", "id-token", requestConsent: true));

        Assert.AreEqual("issued-client", query["client_id"]);
        Assert.AreEqual("id-token", query["id_token_hint"]);
        Assert.AreEqual("consent", query["prompt"]);
        Assert.IsFalse(query.ContainsKey("agent_name_hint"));
    }

    [TestMethod]
    [DataRow("/callback?state=a&code=b", DisplayName = "wrong path")]
    [DataRow("/auth/callback?state=a&state=a", DisplayName = "duplicate parameter")]
    [DataRow("/auth/callback?code=a&%63ode=b", DisplayName = "duplicate after unescaping")]
    [DataRow("/auth/callback?state=a#fragment", DisplayName = "fragment")]
    public void MalformedCallbackTargetsAreRejected(string target)
    {
        Assert.IsNull(OAuthCallback.ParseQuery(target));
    }

    [TestMethod]
    public void CallbackIsAcceptedWithMatchingStateCodeAndIssuedClient()
    {
        var attempt = new OAuthAttempt(Redirect);

        var callback = OAuthCallback.Validate(ValidQuery(attempt), attempt);

        Assert.AreEqual("issued", callback.ClientId);
        Assert.AreEqual("code", callback.Code);
    }

    [TestMethod]
    [DataRow("state", "wrong")]
    [DataRow("client_id", null)]
    [DataRow("client_id", "dynamic_agent_client")]
    [DataRow("error", "access_denied")]
    [DataRow("code", "")]
    public void CallbackIsRejectedWhenAnyRequirementFails(string parameter, string? value)
    {
        var attempt = new OAuthAttempt(Redirect);
        var query = ValidQuery(attempt);
        if (value is null)
        {
            query.Remove(parameter);
        }
        else
        {
            query[parameter] = value;
        }

        Assert.ThrowsExactly<AuthenticationException>(() => OAuthCallback.Validate(query, attempt));
    }

    [TestMethod]
    public void ReturningAccountCallbackCannotSwitchRegistration()
    {
        var attempt = new OAuthAttempt(Redirect, "saved");
        var query = new Dictionary<string, string> { ["state"] = attempt.State, ["code"] = "code" };

        Assert.AreEqual("saved", OAuthCallback.Validate(query, attempt).ClientId);

        query["client_id"] = "different";
        Assert.ThrowsExactly<AuthenticationException>(() => OAuthCallback.Validate(query, attempt));
    }

    [TestMethod]
    public async Task LoopbackRejectsWrongStateAndKeepsWaitingForTheRealCallback()
    {
        using var listener = new LoopbackCallbackListener();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var attempt = new OAuthAttempt(listener.RedirectUri);
        var wait = listener.WaitAsync(attempt, deadline.Token);

        using var forged = await http.GetAsync(listener.RedirectUri + "?state=wrong&code=code&client_id=issued", deadline.Token);

        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.IsFalse(wait.IsCompleted);

        using var genuine = await http.GetAsync(listener.RedirectUri + "?state=" + attempt.State + "&code=code&client_id=issued", deadline.Token);

        Assert.AreEqual(HttpStatusCode.OK, genuine.StatusCode);
        Assert.AreEqual("issued", (await wait).ClientId);
    }

    [TestMethod]
    public async Task DisposedLoopbackStopsListening()
    {
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        var listener = new LoopbackCallbackListener();

        listener.Dispose();

        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync(listener.RedirectUri));
    }

    [TestMethod]
    public async Task CancellingTheAttemptStopsWaitingForTheCallback()
    {
        using var listener = new LoopbackCallbackListener();
        using var cancellation = new CancellationTokenSource();
        var wait = listener.WaitAsync(new OAuthAttempt(listener.RedirectUri), cancellation.Token);

        await cancellation.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => wait);
    }

    internal static Dictionary<string, string> Query(Uri uri) => ParseForm(uri.Query.TrimStart('?'));

    internal static Dictionary<string, string> ParseForm(string text) => text
        .Split('&')
        .Select(pair => pair.Split('=', 2))
        .ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1].Replace('+', ' ')), StringComparer.Ordinal);

    private static Dictionary<string, string> ValidQuery(OAuthAttempt attempt) =>
        new() { ["state"] = attempt.State, ["code"] = "code", ["client_id"] = "issued" };

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
