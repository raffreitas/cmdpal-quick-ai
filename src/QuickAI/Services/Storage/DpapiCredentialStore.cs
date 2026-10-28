using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Services.Authentication;

namespace QuickAI.Services.Storage;

internal sealed class DpapiCredentialStore(string directory) : ICredentialStore
{
    public async Task<T> ExecuteAsync<T>(Func<CredentialVault, CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "accounts.dpapi");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        await using var fileLock = await AcquireLockAsync(Path.Combine(directory, "accounts.lock"), deadline.Token).ConfigureAwait(false);
        var vault = new CredentialVault();
        if (File.Exists(path))
        {
            var encrypted = await File.ReadAllBytesAsync(path, deadline.Token).ConfigureAwait(false);
            var plaintext = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try
            {
                using var document = JsonDocument.Parse(plaintext);
                if (!document.RootElement.TryGetProperty("host_id", out _) || !document.RootElement.TryGetProperty("accounts", out _))
                {
                    throw new AuthenticationException("The protected account file is incomplete. It has not been replaced.");
                }

                vault = JsonSerializer.Deserialize(plaintext, AuthenticationJsonContext.Default.CredentialVault)
                    ?? throw new AuthenticationException("The protected account file is invalid. It has not been replaced.");
                Validate(vault);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        var result = await operation(vault, deadline.Token).ConfigureAwait(false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(vault, AuthenticationJsonContext.Default.CredentialVault);
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                await file.WriteAsync(protectedBytes, deadline.Token).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }

            deadline.Token.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                File.Replace(temporary, path, null);
            }
            else
            {
                File.Move(temporary, path);
            }
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        return result;
    }

    private static void Validate(CredentialVault vault)
    {
        if (!vault.HostId.StartsWith("urn:uuid:", StringComparison.Ordinal) ||
            !Guid.TryParse(vault.HostId[9..], out _) || vault.Accounts is null)
        {
            throw new AuthenticationException("The protected account file is invalid. It has not been replaced.");
        }
    }

    private static async Task<FileStream> AcquireLockAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
