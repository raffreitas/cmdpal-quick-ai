using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Services.Authentication;
using QuickAI.Services.Storage;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Storage;

[TestClass]
public sealed class CredentialStoreTests
{
    private const string WorkerPathVariable = "QUICKAI_TEST_WORKER_PATH";

    [TestMethod]
    public async Task VaultIsEncryptedOnDiskAndReopensWithTheSameHostId()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        var vault = await fixture.ReadVaultAsync();

        var ciphertext = await File.ReadAllBytesAsync(Path.Combine(fixture.DirectoryPath, "accounts.dpapi"));

        var raw = Encoding.UTF8.GetString(ciphertext);
        Assert.IsFalse(raw.Contains("same@example.com", StringComparison.Ordinal));
        Assert.IsFalse(raw.Contains("refresh", StringComparison.Ordinal));
        var plaintext = ProtectedData.Unprotect(ciphertext, null, DataProtectionScope.CurrentUser);
        StringAssert.Contains(Encoding.UTF8.GetString(plaintext), "same@example.com");
        CryptographicOperations.ZeroMemory(plaintext);

        var reopened = await new DpapiCredentialStore(fixture.DirectoryPath).ExecuteAsync((data, _) => Task.FromResult(data), CancellationToken.None);

        Assert.AreEqual(vault.HostId, reopened.HostId);
        Assert.AreEqual(vault.ActiveId, reopened.ActiveId);
        Assert.IsEmpty(Directory.GetFiles(fixture.DirectoryPath, "*.tmp"));
    }

    [TestMethod]
    public async Task FailedOperationLeavesTheSavedVaultUntouched()
    {
        using var fixture = await AuthFixture.SignedInAsync();

        await Assert.ThrowsExactlyAsync<IOException>(() => fixture.Store.ExecuteAsync<bool>((vault, _) =>
        {
            vault.Accounts.Single().ClearTokens();
            throw new IOException("Simulated failure before commit");
        }, CancellationToken.None));

        Assert.AreEqual("refresh", (await fixture.ReadVaultAsync()).Accounts.Single().RefreshToken);
        Assert.IsEmpty(Directory.GetFiles(fixture.DirectoryPath, "*.tmp"));
    }

    [TestMethod]
    public async Task CorruptVaultIsReportedAndNeverOverwritten()
    {
        using var fixture = new AuthFixture();
        Directory.CreateDirectory(fixture.DirectoryPath);
        var path = Path.Combine(fixture.DirectoryPath, "accounts.dpapi");
        var corrupt = Encoding.UTF8.GetBytes("not a protected account file");
        await File.WriteAllBytesAsync(path, corrupt);

        await fixture.Service.InitializeAsync();

        Assert.AreEqual(AuthenticationState.Failed, fixture.Service.Snapshot.State);
        CollectionAssert.AreEqual(corrupt, await File.ReadAllBytesAsync(path));
    }

    [TestMethod]
    public async Task WaitingForTheFileLockCanBeCancelled()
    {
        using var fixture = new AuthFixture();
        var (owner, release) = await HoldLockAsync(fixture.Store);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                new DpapiCredentialStore(fixture.DirectoryPath).ExecuteAsync((_, _) => Task.FromResult(true), cancellation.Token));
        }
        finally
        {
            release.SetResult();
            await owner;
        }
    }

    [TestMethod]
    public async Task AnotherProcessWaitsForTheLockAndSeesTheCommittedVault()
    {
        using var fixture = new AuthFixture();
        var (owner, release) = await HoldLockAsync(fixture.Store, vault => vault.WelcomeAcknowledged = true);
        using var process = StartWorkerProcess(fixture.DirectoryPath);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(Path.Combine(fixture.DirectoryPath, "worker-started")))
            {
                await Task.Delay(25, deadline.Token);
            }

            await Task.Delay(150, deadline.Token);
            Assert.IsFalse(process.HasExited, "The worker must wait for the cross-process lock.");

            release.SetResult();
            await owner;
            await process.WaitForExitAsync(deadline.Token);

            Assert.AreEqual(0, process.ExitCode, await output + await error);
            var vault = await fixture.ReadVaultAsync();
            Assert.IsTrue(vault.WelcomeAcknowledged, "The worker must read the state committed by the lock owner.");
            Assert.AreEqual("worker", vault.Accounts.Single().Label);
        }
        finally
        {
            release.TrySetResult();
            await owner;
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    /// <summary>Runs in a separate VSTest process started by <see cref="AnotherProcessWaitsForTheLockAndSeesTheCommittedVault"/>.</summary>
    [TestMethod]
    public async Task CrossProcessWorker()
    {
        var path = Environment.GetEnvironmentVariable(WorkerPathVariable);
        if (path is null)
        {
            return;
        }

        await File.WriteAllTextAsync(Path.Combine(path, "worker-started"), "ready");
        await new DpapiCredentialStore(path).ExecuteAsync((vault, _) =>
        {
            Assert.IsTrue(vault.WelcomeAcknowledged);
            vault.Accounts.Add(new AccountCredential { Label = "worker" });
            return Task.FromResult(true);
        }, CancellationToken.None);
    }

    /// <summary>Enters the store and holds its lock until <c>release</c> completes.</summary>
    private static async Task<(Task<bool> Owner, TaskCompletionSource Release)> HoldLockAsync(DpapiCredentialStore store,
        Action<CredentialVault>? change = null)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = store.ExecuteAsync(async (vault, token) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(token);
            change?.Invoke(vault);
            return true;
        }, CancellationToken.None);
        await entered.Task;
        return (owner, release);
    }

    private static Process StartWorkerProcess(string directory)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add("/TestCaseFilter:FullyQualifiedName~CredentialStoreTests.CrossProcessWorker");
        start.ArgumentList.Add("/Platform:x64");
        start.Environment[WorkerPathVariable] = directory;
        return Process.Start(start)!;
    }
}
