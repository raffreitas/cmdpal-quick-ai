using System.Threading;

namespace QuickAI.Services.Authentication;

// Deliberately not a record: ToString must never contain the bearer credential.
internal sealed class AuthorizedSession(string accountId, string accessToken, CancellationToken invalidated)
{
    public string AccountId { get; } = accountId;
    public string AccessToken { get; } = accessToken;
    public CancellationToken Invalidated { get; } = invalidated;
}
