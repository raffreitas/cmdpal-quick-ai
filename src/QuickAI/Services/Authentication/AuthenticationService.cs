using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Services.Storage;

namespace QuickAI.Services.Authentication;

/// <summary>
/// ChatGPT sign-in (OAuth authorization code + PKCE on a loopback redirect), session
/// renewal, account switching and sign-out. Credentials never leave this class except
/// as a short-lived <see cref="AuthorizedSession"/>; the UI only sees <see cref="AuthenticationSnapshot"/>.
/// </summary>
internal sealed partial class AuthenticationService(
    ICredentialStore store,
    IOpenAiAuthenticationClient client,
    ISystemBrowser browser,
    Func<ICallbackListener> listenerFactory,
    TimeProvider clock,
    TimeSpan? signInTimeout = null) : IAuthenticationService
{
    private const string ReadyMessage = "Explicit questions use your ChatGPT plan, subject to limits.";
    private const string PlanScope = "chatgpt.tokens.use.direct";
    private const string InvokeScope = "resource.invoke";
    private static readonly string[] IdentityScopes = ["openid", "profile", "email"];
    private static readonly TimeSpan RenewalMargin = TimeSpan.FromMinutes(1);

    // Serializes vault operations that may call the token endpoint.
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _attemptGate = new();
    // Accounts whose local use is blocked immediately (sign-out in progress, unsaved token rotation).
    private readonly ConcurrentDictionary<string, byte> _blocked = new(StringComparer.Ordinal);
    private CancellationTokenSource? _attempt;
    private bool _disposed;
    // Cancelled whenever the authorized account or its permission changes, interrupting in-flight requests.
    private CancellationTokenSource _authorization = new();
    private long _sessionVersion;
    private AuthenticationSnapshot _snapshot = new([], false, "Not signed in. Open Settings to connect ChatGPT.", false);

    public AuthenticationSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public event Action? Changed;

    public Task InitializeAsync(CancellationToken cancellationToken = default) => RunAsync(async token =>
    {
        var summary = await store.ExecuteAsync((vault, _) => Task.FromResult(Summarize(vault, ReadyMessage)), token).ConfigureAwait(false);
        SetSnapshot(summary);
        await GetAccessTokenAsync(token).ConfigureAwait(false);
    }, cancellationToken);

    /// <summary>
    /// Signs in a new account (<paramref name="accountId"/> null) or re-authorizes a saved one.
    /// Cancels any pending attempt; times out after five minutes by default.
    /// </summary>
    public async Task SignInAsync(string? accountId = null, bool requestConsent = false)
    {
        var attempt = BeginAttempt();
        if (attempt is null)
        {
            return;
        }

        await RunAsync(token => ExclusiveAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            SetSnapshot(Snapshot with
            {
                IsAuthenticating = true,
                State = AuthenticationState.Authenticating,
                Message = "Complete sign-in in your browser. Explicit questions use your ChatGPT plan.",
            });
            var pending = await store.ExecuteAsync((vault, _) => Task.FromResult(new PendingSignIn(vault.HostId,
                accountId is null ? null : vault.Accounts.Single(x => x.Id == accountId))), token).ConfigureAwait(false);
            var (callback, nonce, tokens) = await AuthorizeInBrowserAsync(pending, requestConsent, token).ConfigureAwait(false);
            var identity = await VerifyAsync(pending, callback, nonce, tokens, token).ConfigureAwait(false);
            SetSnapshot(await SaveSignInAsync(pending, callback, identity, tokens, token).ConfigureAwait(false));
        }, token), attempt.Token).ConfigureAwait(false);

        EndAttempt(attempt);
    }

    private sealed record PendingSignIn(string HostId, AccountCredential? Account);

    private CancellationTokenSource? BeginAttempt()
    {
        lock (_attemptGate)
        {
            if (_disposed)
            {
                return null;
            }

            _attempt?.Cancel();
            InvalidateAuthorization();
            var attempt = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            attempt.CancelAfter(signInTimeout ?? TimeSpan.FromMinutes(5));
            _attempt = attempt;
            return attempt;
        }
    }

    private void EndAttempt(CancellationTokenSource attempt)
    {
        lock (_attemptGate)
        {
            // A newer attempt owns the snapshot state.
            if (ReferenceEquals(_attempt, attempt))
            {
                _attempt = null;
                var state = Snapshot.State == AuthenticationState.Authenticating
                    ? Snapshot.Accounts.FirstOrDefault(x => x.IsActive)?.State ?? AuthenticationState.SignedOut
                    : Snapshot.State;
                SetSnapshot(Snapshot with { IsAuthenticating = false, State = state });
            }
        }

        attempt.Dispose();
    }

    private async Task<(OAuthCallback Callback, string Nonce, TokenResponse Tokens)> AuthorizeInBrowserAsync(
        PendingSignIn pending, bool requestConsent, CancellationToken token)
    {
        using var listener = listenerFactory();
        var oauth = new OAuthAttempt(listener.RedirectUri, pending.Account?.ClientId);
        browser.Open(oauth.AuthorizeUri(pending.HostId, pending.Account?.IdToken, requestConsent));
        var callback = await listener.WaitAsync(oauth, token).ConfigureAwait(false);
        try
        {
            return (callback, oauth.Nonce, await client.ExchangeAsync(oauth, callback, token).ConfigureAwait(false));
        }
        catch (TokenEndpointException ex) when (ex.Terminal)
        {
            // Codes are single-use. Retry authorization once with the newly issued
            // client ID, never with dynamic registration or the same code.
            oauth = new OAuthAttempt(listener.RedirectUri, callback.ClientId);
            browser.Open(oauth.AuthorizeUri(pending.HostId, pending.Account?.IdToken));
            callback = await listener.WaitAsync(oauth, token).ConfigureAwait(false);
            return (callback, oauth.Nonce, await client.ExchangeAsync(oauth, callback, token).ConfigureAwait(false));
        }
    }

    private async Task<VerifiedIdentity> VerifyAsync(PendingSignIn pending, OAuthCallback callback, string nonce,
        TokenResponse tokens, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(tokens.IdToken))
        {
            throw new AuthenticationException("OpenAI did not return an identity token. Please sign in again.");
        }

        var identity = await client.VerifyIdentityAsync(tokens.IdToken, callback.ClientId, nonce, token).ConfigureAwait(false);
        if (pending.Account is not null && (identity.Subject != pending.Account.Subject || identity.Issuer != pending.Account.Issuer))
        {
            throw new AuthenticationException("This sign-in belongs to a different account. Use Add account instead.");
        }

        var scopes = ParseScopes(tokens.Scope);
        if (!IdentityScopes.All(required => scopes.Contains(required, StringComparer.Ordinal)))
        {
            throw new AuthenticationException("Required identity permissions were not granted. Your existing account is unchanged.");
        }

        return identity;
    }

    private Task<AuthenticationSnapshot> SaveSignInAsync(PendingSignIn pending, OAuthCallback callback, VerifiedIdentity identity,
        TokenResponse tokens, CancellationToken token) => store.ExecuteAsync((vault, commitToken) =>
    {
        commitToken.ThrowIfCancellationRequested();
        var account = vault.Accounts.SingleOrDefault(x =>
            x.ClientId == callback.ClientId && x.Subject == identity.Subject && x.Issuer == identity.Issuer);
        if (pending.Account is not null && account?.Id != pending.Account.Id)
        {
            throw new AuthenticationException("The saved account changed during sign-in. Please try again.");
        }

        if (account is null)
        {
            account = new AccountCredential { ClientId = callback.ClientId, Subject = identity.Subject, Issuer = identity.Issuer };
            // The suffix keeps registrations with the same email distinguishable.
            account.Label = identity.DisplayName + " · " + account.Id[..6];
            vault.Accounts.Add(account);
        }

        ApplyTokens(account, tokens, ParseScopes(tokens.Scope));
        vault.ActiveId = account.Id;
        _blocked.TryRemove(account.Id, out _);
        return Task.FromResult(Summarize(vault, "Signed in. " + ReadyMessage));
    }, token);

    public void CancelSignIn()
    {
        lock (_attemptGate)
        {
            _attempt?.Cancel();
        }
    }

    public Task SelectAsync(string accountId)
    {
        CancelSignIn();
        InvalidateAuthorization();
        return RunAsync(async token =>
        {
            await ExclusiveAsync(async () =>
            {
                var snapshot = await store.ExecuteAsync((vault, _) =>
                {
                    var account = vault.Accounts.Single(x => x.Id == accountId);
                    if (account.AccessToken is null || _blocked.ContainsKey(accountId))
                    {
                        throw new AuthenticationException("Sign in to this saved account before selecting it.");
                    }

                    vault.ActiveId = accountId;
                    return Task.FromResult(Summarize(vault, "Account selected. " + ReadyMessage));
                }, token).ConfigureAwait(false);
                SetSnapshot(snapshot);
            }, token).ConfigureAwait(false);

            await GetAccessTokenAsync(token).ConfigureAwait(false);
        });
    }

    public Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default) => GetAccessTokenAsync(null, cancellationToken);

    /// <summary>
    /// A bearer token for <paramref name="expectedAccountId"/>, bound to a token that is cancelled
    /// as soon as that account stops being the authorized active account.
    /// </summary>
    public async Task<AuthorizedSession?> GetAuthorizedSessionAsync(string expectedAccountId, CancellationToken cancellationToken = default)
    {
        CancellationToken invalidated;
        lock (_attemptGate)
        {
            if (_disposed || _attempt is not null)
            {
                return null;
            }

            invalidated = _authorization.Token;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, invalidated);
        string? access;
        try
        {
            access = await GetAccessTokenAsync(expectedAccountId, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (invalidated.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new AuthenticationException("The authorized account session changed. Open Settings to check the active account.");
        }

        lock (_attemptGate)
        {
            return access is null || invalidated.IsCancellationRequested || _attempt is not null
                ? null
                : new AuthorizedSession(expectedAccountId, access, invalidated);
        }
    }

    /// <summary>Returns the active account's access token, renewing it first when it is about to expire.</summary>
    private async Task<string?> GetAccessTokenAsync(string? expectedAccountId, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _operations.WaitAsync(linked.Token).ConfigureAwait(false);
        string? rotatedAccountId = null;
        try
        {
            var result = await store.ExecuteAsync(async (vault, token) =>
            {
                if (expectedAccountId is not null && vault.ActiveId != expectedAccountId)
                {
                    throw new AuthenticationException("The active account changed. Open Settings to check the selected account.");
                }

                var account = vault.Accounts.SingleOrDefault(x => x.Id == vault.ActiveId);
                if (account is null || _blocked.ContainsKey(account.Id) || account.AccessToken is null)
                {
                    return (Access: (string?)null, AccountId: account?.Id, Snapshot: Summarize(vault, ReadyMessage));
                }

                var message = ReadyMessage;
                if (IsRenewalDue(account))
                {
                    if (!await RenewAsync(account, () => rotatedAccountId = account.Id, token).ConfigureAwait(false))
                    {
                        message = "Your session expired or was revoked. Please sign in again.";
                    }
                }

                var usable = account.ExpiresAt > clock.GetUtcNow() && HasPlanPermission(account.Scopes);
                return (Access: usable ? account.AccessToken : null, AccountId: (string?)account.Id, Snapshot: Summarize(vault, message));
            }, linked.Token).ConfigureAwait(false);
            SetSnapshot(result.Snapshot);
            return result.AccountId is not null && _blocked.ContainsKey(result.AccountId) ? null : result.Access;
        }
        catch when (rotatedAccountId is not null)
        {
            // The refresh token may already have rotated remotely, but the new one was not saved.
            _blocked[rotatedAccountId] = 0;
            throw new AuthenticationException("A renewed session could not be saved safely. Sign in again before using this account.");
        }
        finally
        {
            _operations.Release();
        }
    }

    private bool IsRenewalDue(AccountCredential account)
    {
        var now = clock.GetUtcNow();
        return account.ExpiresAt <= now + RenewalMargin && (account.EarliestRefreshAt is null || account.EarliestRefreshAt <= now);
    }

    /// <param name="rotated">Called as soon as the server has issued new tokens, before they are applied.</param>
    /// <returns><c>false</c> when the session ended and the account needs a new sign-in.</returns>
    private async Task<bool> RenewAsync(AccountCredential account, Action rotated, CancellationToken token)
    {
        if (account.RefreshToken is null)
        {
            if (account.ExpiresAt <= clock.GetUtcNow())
            {
                account.ClearTokens(expired: true);
            }

            return true;
        }

        try
        {
            var refreshed = await client.RefreshAsync(account.ClientId, account.RefreshToken, token).ConfigureAwait(false);
            rotated();
            if (string.IsNullOrWhiteSpace(refreshed.RefreshToken))
            {
                throw new AuthenticationException("The renewed session could not be saved. Please sign in again.");
            }

            ApplyTokens(account, refreshed, refreshed.Scope is null ? account.Scopes : ParseScopes(refreshed.Scope));
            return true;
        }
        catch (TokenEndpointException ex) when (ex.Terminal)
        {
            account.ClearTokens(expired: true);
            return false;
        }
    }

    /// <summary>Blocks local use at once, then revokes the refresh token remotely (best effort) and clears local tokens.</summary>
    public Task SignOutAsync(string accountId)
    {
        _blocked[accountId] = 0;
        InvalidateAuthorization();
        CancelSignIn();
        SetSnapshot(Snapshot with
        {
            Accounts = Snapshot.Accounts.Select(x => x.Id == accountId ? x with { State = AuthenticationState.SignedOut } : x).ToArray(),
            Message = "Signing out. Local use of this account is blocked while remote revocation is attempted.",
        });
        return RunAsync(token => ExclusiveAsync(async () =>
        {
            var snapshot = await store.ExecuteAsync(async (vault, storeToken) =>
            {
                var account = vault.Accounts.Single(x => x.Id == accountId);
                var confirmed = account.RefreshToken is null ||
                    await client.RevokeAsync(account.ClientId, account.RefreshToken, storeToken).ConfigureAwait(false);
                account.ClearTokens();
                if (vault.ActiveId == accountId)
                {
                    vault.ActiveId = null;
                }

                return Summarize(vault, confirmed
                    ? "Signed out. Local credentials were removed."
                    : "Signed out locally. Remote revocation was not confirmed; disconnect Quick AI in ChatGPT settings if needed.");
            }, token).ConfigureAwait(false);
            SetSnapshot(snapshot);
        }, token));
    }

    public Task AcknowledgeWelcomeAsync() => RunAsync(async token =>
    {
        var summary = await store.ExecuteAsync((vault, _) =>
        {
            vault.WelcomeAcknowledged = true;
            return Task.FromResult(Summarize(vault, "Plan permission acknowledged. " + ReadyMessage));
        }, token).ConfigureAwait(false);
        SetSnapshot(summary);
    });

    private async Task ExclusiveAsync(Func<Task> action, CancellationToken token)
    {
        await _operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    /// <summary>Runs an account operation, turning every failure into a safe status message.</summary>
    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken token = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        try
        {
            await action(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            SetSnapshot(Snapshot with { Message = "Sign-in or session operation was cancelled or timed out. Your saved accounts are unchanged." });
        }
        catch (AuthenticationException ex)
        {
            SetSnapshot(Snapshot with { State = AuthenticationState.Failed, Message = ex.Message });
        }
        catch (Exception)
        {
            SetSnapshot(Snapshot with
            {
                State = AuthenticationState.Failed,
                Message = "The account operation could not be completed. Check your connection and protected storage, then try again. Saved credentials were not intentionally removed.",
            });
        }
    }

    private void ApplyTokens(AccountCredential account, TokenResponse tokens, string[] scopes)
    {
        account.AccessToken = tokens.AccessToken;
        account.RefreshToken = tokens.RefreshToken;
        account.IdToken = tokens.IdToken ?? account.IdToken;
        account.ExpiresAt = clock.GetUtcNow().AddSeconds(tokens.ExpiresIn);
        account.EarliestRefreshAt = ParseEarliestRefresh(tokens.EarliestRefreshAt);
        account.Scopes = scopes;
        account.Expired = false;
    }

    private AuthenticationSnapshot Summarize(CredentialVault vault, string message)
    {
        var accounts = vault.Accounts
            .Select(account => new AccountSummary(account.Id, account.Label, account.Id == vault.ActiveId, StateOf(account)))
            .ToArray();
        var showWelcome = !vault.WelcomeAcknowledged && accounts.Any(x => x.IsActive && x.State == AuthenticationState.Authorized);
        return new AuthenticationSnapshot(accounts, false, message, showWelcome)
        {
            State = accounts.FirstOrDefault(x => x.IsActive)?.State ?? AuthenticationState.SignedOut,
        };
    }

    private AuthenticationState StateOf(AccountCredential account) =>
        _blocked.ContainsKey(account.Id) ? AuthenticationState.SignedOut :
        account.Expired ? AuthenticationState.Expired :
        account.AccessToken is null ? AuthenticationState.SignedOut :
        account.ExpiresAt <= clock.GetUtcNow() ? AuthenticationState.Expired :
        HasPlanPermission(account.Scopes) ? AuthenticationState.Authorized : AuthenticationState.PlanNotAuthorized;

    private static bool HasPlanPermission(string[] scopes) =>
        scopes.Contains(InvokeScope, StringComparer.Ordinal) && scopes.Contains(PlanScope, StringComparer.Ordinal);

    /// <summary>Accepts a Unix timestamp or an ISO 8601 string.</summary>
    private static DateTimeOffset? ParseEarliestRefresh(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var seconds))
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        if (value.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp))
        {
            return timestamp;
        }

        throw new AuthenticationException("OpenAI returned an invalid session renewal time. Please sign in again.");
    }

    private static string[] ParseScopes(string? scope) =>
        (scope ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private void SetSnapshot(AuthenticationSnapshot snapshot)
    {
        if (_lifetime.IsCancellationRequested)
        {
            return;
        }

        lock (_attemptGate)
        {
            var previous = Snapshot.Accounts.FirstOrDefault(x => x.IsActive);
            var current = snapshot.Accounts.FirstOrDefault(x => x.IsActive);
            var lostAuthorization = previous is not null && (previous.Id != current?.Id ||
                (previous.State == AuthenticationState.Authorized && current.State != AuthenticationState.Authorized));
            if (lostAuthorization)
            {
                InvalidateAuthorization();
            }

            Volatile.Write(ref _snapshot, snapshot with { IsAuthenticating = _attempt is not null, SessionVersion = _sessionVersion });
        }

        Changed?.Invoke();
    }

    private void InvalidateAuthorization()
    {
        lock (_attemptGate)
        {
            var previous = _authorization;
            _authorization = new CancellationTokenSource();
            _sessionVersion++;
            previous.Cancel();
            previous.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_attemptGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Changed = null;
            _attempt?.Cancel();
            InvalidateAuthorization();
            _lifetime.Cancel();
        }

        // In-flight operations still observe these sources and the semaphore.
        // They have process lifetime and are not disposed beneath their continuations.
    }
}
