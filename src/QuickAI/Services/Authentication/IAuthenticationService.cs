using System;
using System.Threading;
using System.Threading.Tasks;

namespace QuickAI.Services.Authentication;

internal interface IAuthenticationService : IDisposable
{
    AuthenticationSnapshot Snapshot { get; }
    event Action? Changed;
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task SignInAsync(string? accountId = null, bool requestConsent = false);
    Task SelectAsync(string accountId);
    Task SignOutAsync(string accountId);
    Task<string?> GetAccessTokenAsync(CancellationToken cancellationToken = default);
    Task<AuthorizedSession?> GetAuthorizedSessionAsync(string expectedAccountId, CancellationToken cancellationToken = default);
    Task AcknowledgeWelcomeAsync();
    void CancelSignIn();
}
