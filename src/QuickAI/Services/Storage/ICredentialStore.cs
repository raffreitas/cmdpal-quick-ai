using System;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Services.Authentication;

namespace QuickAI.Services.Storage;

internal interface ICredentialStore
{
    // The lock spans read, optional HTTP refresh/revocation, and atomic write.
    Task<T> ExecuteAsync<T>(Func<CredentialVault, CancellationToken, Task<T>> operation, CancellationToken cancellationToken);
}
