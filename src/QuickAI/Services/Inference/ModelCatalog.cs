using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Models;
using QuickAI.Services.Authentication;

namespace QuickAI.Services.Inference;

internal sealed record CatalogSnapshot(string? AccountId, string AccountLabel, long Version, AiModel[] Models,
    AiModel? Selected, bool Loading, AiFailure? Failure)
{
    public bool RequiresSignIn => AccountId is null || Failure?.Kind == AiFailureKind.Authentication;

    /// <summary>
    /// Why a question cannot be asked yet, or the model that will answer it. OpenAI's
    /// guidelines ask to show "Using ChatGPT plan" next to the composer or model selector.
    /// </summary>
    public string Status => Loading ? "Loading models…" : Failure?.Message ??
        (AccountId is null ? "Open Settings to sign in and enable ChatGPT plan use." :
        Selected is null ? "No visible models. Open Settings to refresh models." :
        Selected.DisplayName + " · Using ChatGPT plan");
}

/// <summary>
/// The model list of the active authorized account and the selected model. Reloads
/// whenever the account or its session changes; selection is saved per account.
/// </summary>
internal sealed partial class ModelCatalog : IDisposable
{
    private readonly object _gate = new();
    private readonly IAiProvider _provider;
    private readonly IAuthenticationService _authentication;
    private readonly ModelPreferences _preferences;
    private CancellationTokenSource? _load;
    private bool _disposed;
    private CatalogSnapshot _snapshot = new(null, "", -1, [], null, false, null);

    public ModelCatalog(IAiProvider provider, IAuthenticationService authentication, ModelPreferences preferences)
    {
        _provider = provider;
        _authentication = authentication;
        _preferences = preferences;
        authentication.Changed += OnAuthenticationChanged;
        OnAuthenticationChanged();
    }

    public event Action? Changed;

    public CatalogSnapshot Snapshot
    {
        get { lock (_gate) return _snapshot; }
    }

    public void Reload()
    {
        var auth = _authentication.Snapshot;
        lock (_gate)
        {
            if (!_disposed)
            {
                BeginLoad(ActiveAuthorizedAccount(auth), auth.SessionVersion);
            }
        }

        Changed?.Invoke();
    }

    /// <summary>
    /// Selects a model. Ignored when <paramref name="expectedAccountId"/> or
    /// <paramref name="expectedVersion"/> no longer match, so a stale form cannot change another account.
    /// </summary>
    public void Select(string id, string? expectedAccountId = null, long? expectedVersion = null)
    {
        string? accountId;
        lock (_gate)
        {
            var selected = _snapshot.Models.FirstOrDefault(x => x.Id == id);
            if (_disposed || selected is null || _snapshot.AccountId is null || selected == _snapshot.Selected ||
                (expectedAccountId is not null && expectedAccountId != _snapshot.AccountId) ||
                (expectedVersion is not null && expectedVersion != _snapshot.Version))
            {
                return;
            }

            _snapshot = _snapshot with { Selected = selected };
            accountId = _snapshot.AccountId;
        }

        Changed?.Invoke();
        _preferences.Save(accountId, id);
    }

    /// <summary>Builds a request for the selected model, or <c>null</c> when a question cannot be asked now.</summary>
    public AiRequest? Prepare(string prompt, AiMessage[]? history = null)
    {
        lock (_gate)
        {
            var auth = _authentication.Snapshot;
            var ready = !_disposed && !string.IsNullOrWhiteSpace(prompt) && !_snapshot.Loading && _snapshot.Selected is not null &&
                !auth.IsAuthenticating && auth.SessionVersion == _snapshot.Version &&
                auth.Accounts.Any(x => x.Id == _snapshot.AccountId && x.IsActive && x.State == AuthenticationState.Authorized);
            return ready ? new(_snapshot.AccountId!, _snapshot.Selected!, prompt, history) : null;
        }
    }

    private void OnAuthenticationChanged()
    {
        var auth = _authentication.Snapshot;
        var account = ActiveAuthorizedAccount(auth);
        lock (_gate)
        {
            if (_disposed || (_snapshot.AccountId == account?.Id && _snapshot.Version == auth.SessionVersion))
            {
                return;
            }

            BeginLoad(account, auth.SessionVersion);
        }

        Changed?.Invoke();
    }

    private static AccountSummary? ActiveAuthorizedAccount(AuthenticationSnapshot auth) => auth.IsAuthenticating
        ? null
        : auth.Accounts.FirstOrDefault(x => x.IsActive && x.State == AuthenticationState.Authorized);

    // Caller holds _gate.
    private void BeginLoad(AccountSummary? account, long version)
    {
        _load?.Cancel();
        _load = null;
        _snapshot = new(account?.Id, account?.Label ?? "", version, [], null, account is not null, null);
        if (account is null)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _load = cancellation;
        _ = Task.Run(() => LoadAsync(account.Id, cancellation));
    }

    private async Task LoadAsync(string accountId, CancellationTokenSource cancellation)
    {
        AiModel[] models = [];
        AiFailure? failure = null;
        try
        {
            models = await _provider.GetModelsAsync(accountId, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (AiException ex)
        {
            failure = ex.Failure;
        }
        catch (Exception)
        {
            failure = new(AiFailureKind.Unavailable);
        }

        lock (_gate)
        {
            // A newer load or disposal supersedes this result.
            if (!_disposed && ReferenceEquals(_load, cancellation) && !cancellation.IsCancellationRequested)
            {
                _snapshot = _snapshot with { Models = models, Selected = _preferences.Select(accountId, models), Loading = false, Failure = failure };
                _load = null;
            }
        }

        cancellation.Dispose();
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _authentication.Changed -= OnAuthenticationChanged;
        lock (_gate)
        {
            _disposed = true;
            _load?.Cancel();
            Changed = null;
        }
    }
}
