using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Services.Authentication;
using QuickAI.Services.Storage;

namespace QuickAI.UnitTests.TestDoubles;

/// <summary>
/// A real <see cref="AuthenticationService"/> over a real DPAPI store in a temporary
/// directory, with fake OpenAI endpoints, browser and callback. No network is used.
/// </summary>
internal sealed class AuthFixture : IDisposable
{
    public AuthFixture()
    {
        Store = new DpapiCredentialStore(DirectoryPath);
        Service = CreateService();
    }

    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "QuickAI-tests-" + Guid.NewGuid().ToString("N"));
    public DpapiCredentialStore Store { get; }
    public FakeAuthenticationClient Client { get; } = new();
    public FakeBrowser Browser { get; } = new();
    public FakeCallback Callback { get; } = new();
    public ManualClock Clock { get; } = new();
    public AuthenticationService Service { get; }

    /// <summary>The id of the only saved account.</summary>
    public string AccountId => Service.Snapshot.Accounts.Single().Id;

    /// <summary>A fixture with one signed-in account that may use the ChatGPT plan.</summary>
    public static async Task<AuthFixture> SignedInAsync()
    {
        var fixture = new AuthFixture();
        await fixture.Service.SignInAsync();
        return fixture;
    }

    /// <summary>A second service over the same store, like another process.</summary>
    public AuthenticationService CreateService(ICredentialStore? store = null, TimeSpan? signInTimeout = null) =>
        new(store ?? Store, Client, Browser, () => Callback, Clock, signInTimeout);

    public Task<CredentialVault> ReadVaultAsync() => Store.ExecuteAsync((vault, _) => Task.FromResult(vault), CancellationToken.None);

    public string PreferencesPath => Path.Combine(DirectoryPath, "preferences.json");

    public void Dispose()
    {
        Service.Dispose();
        if (Directory.Exists(DirectoryPath))
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}

internal sealed class FakeBrowser : ISystemBrowser
{
    public int Opens { get; private set; }
    public Uri? LastUri { get; private set; }

    public void Open(Uri uri)
    {
        Opens++;
        LastUri = uri;
    }
}

/// <summary>Completes the OAuth redirect immediately, or waits for cancellation when asked to.</summary>
internal sealed class FakeCallback : ICallbackListener
{
    public Uri RedirectUri { get; } = new("http://127.0.0.1:34567/auth/callback");
    public string ClientId { get; set; } = "issued-client";
    public bool WaitForCancellation { get; set; }
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<OAuthCallback> WaitAsync(OAuthAttempt attempt, CancellationToken cancellationToken)
    {
        if (WaitForCancellation)
        {
            Waiting.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return new OAuthCallback { Code = "code", ClientId = attempt.ClientId ?? ClientId };
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Issues "access"/"refresh" on sign-in and "renewed-access"/"rotated-refresh" on renewal.
/// </summary>
internal sealed class FakeAuthenticationClient : IOpenAiAuthenticationClient
{
    private int _refreshes;

    public int Refreshes => _refreshes;
    public string Subject { get; set; } = "subject";
    public string Scopes { get; set; } = OAuthAttempt.RequestedScopes;
    public System.Text.Json.JsonElement EarliestRefreshAt { get; set; }
    public int ExchangeFailures { get; set; }
    public Exception? RefreshFailure { get; set; }
    public TaskCompletionSource RefreshStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource? RefreshRelease { get; set; }
    public string? UsedRefreshToken { get; private set; }
    public bool RevocationConfirmed { get; set; } = true;
    public string? RevokedToken { get; private set; }

    public Task<TokenResponse> ExchangeAsync(OAuthAttempt attempt, OAuthCallback callback, CancellationToken cancellationToken)
    {
        if (ExchangeFailures > 0)
        {
            ExchangeFailures--;
            throw new TokenEndpointException(terminal: true);
        }

        return Task.FromResult(Tokens("access", "refresh"));
    }

    public Task<VerifiedIdentity> VerifyIdentityAsync(string token, string clientId, string nonce, CancellationToken cancellationToken) =>
        Task.FromResult(new VerifiedIdentity(OAuthAttempt.Issuer, Subject, "same@example.com"));

    public async Task<TokenResponse> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _refreshes);
        UsedRefreshToken = refreshToken;
        RefreshStarted.TrySetResult();
        if (RefreshRelease is not null)
        {
            await RefreshRelease.Task.WaitAsync(cancellationToken);
        }

        if (RefreshFailure is not null)
        {
            throw RefreshFailure;
        }

        return Tokens("renewed-access", "rotated-refresh");
    }

    public Task<bool> RevokeAsync(string clientId, string refreshToken, CancellationToken cancellationToken)
    {
        RevokedToken = refreshToken;
        return Task.FromResult(RevocationConfirmed);
    }

    private TokenResponse Tokens(string access, string refresh) => new()
    {
        AccessToken = access,
        RefreshToken = refresh,
        IdToken = "identity",
        TokenType = "Bearer",
        ExpiresIn = 3600,
        Scope = Scopes,
        EarliestRefreshAt = EarliestRefreshAt,
    };
}

/// <summary>Runs the operation, then fails the commit while <see cref="Fail"/> is set.</summary>
internal sealed class FailCommitStore(ICredentialStore inner) : ICredentialStore
{
    public bool Fail { get; set; } = true;

    public Task<T> ExecuteAsync<T>(Func<CredentialVault, CancellationToken, Task<T>> operation, CancellationToken cancellationToken) =>
        inner.ExecuteAsync(async (vault, token) =>
        {
            var result = await operation(vault, token);
            return Fail ? throw new IOException("Simulated write failure") : result;
        }, cancellationToken);
}
