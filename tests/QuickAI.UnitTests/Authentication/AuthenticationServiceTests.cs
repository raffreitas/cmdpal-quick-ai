using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Services.Authentication;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Authentication;

[TestClass]
public sealed class AuthenticationServiceTests
{
    private static readonly TimeSpan PastExpiry = TimeSpan.FromHours(1);

    [TestMethod]
    public async Task SignInIsRestoredAfterRestartAndWelcomeShowsUntilAcknowledged()
    {
        using var fixture = await AuthFixture.SignedInAsync();

        Assert.AreEqual(AuthenticationState.Authorized, fixture.Service.Snapshot.State);
        Assert.IsTrue(fixture.Service.Snapshot.ShowWelcome);
        Assert.AreEqual(1, fixture.Browser.Opens);

        await fixture.Service.AcknowledgeWelcomeAsync();
        using var restarted = fixture.CreateService();
        await restarted.InitializeAsync();

        Assert.IsFalse(restarted.Snapshot.ShowWelcome);
        Assert.IsTrue(restarted.Snapshot.Accounts.Single().IsActive);
        Assert.AreEqual("access", await restarted.GetAccessTokenAsync());
        Assert.AreEqual(0, fixture.Client.Refreshes);
    }

    [TestMethod]
    public async Task RegistrationsWithTheSameEmailStayDistinct()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        var firstId = fixture.AccountId;

        fixture.Callback.ClientId = "second-client";
        await fixture.Service.SignInAsync();

        var accounts = fixture.Service.Snapshot.Accounts;
        Assert.HasCount(2, accounts);
        Assert.AreNotEqual(accounts[0].Label, accounts[1].Label);

        await fixture.Service.SelectAsync(firstId);

        Assert.AreEqual(firstId, fixture.Service.Snapshot.Accounts.Single(x => x.IsActive).Id);
    }

    [TestMethod]
    public async Task ReauthorizingAsAnotherUserKeepsTheActiveAccountAndItsTokens()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        var accountId = fixture.AccountId;

        fixture.Client.Subject = "another-user";
        await fixture.Service.SignInAsync(accountId);

        Assert.AreEqual(AuthenticationState.Failed, fixture.Service.Snapshot.State);
        Assert.AreEqual(accountId, fixture.Service.Snapshot.Accounts.Single(x => x.IsActive).Id);
        Assert.AreEqual("access", await fixture.Service.GetAccessTokenAsync());
    }

    [TestMethod]
    public async Task WithoutPlanScopeTheAccountIsKeptButCannotBeUsedForQuestions()
    {
        using var fixture = new AuthFixture();
        fixture.Client.Scopes = "openid profile email offline_access resource.invoke";

        await fixture.Service.SignInAsync();

        Assert.AreEqual(AuthenticationState.PlanNotAuthorized, fixture.Service.Snapshot.State);
        Assert.HasCount(1, fixture.Service.Snapshot.Accounts);
        Assert.IsFalse(fixture.Service.Snapshot.ShowWelcome);
        Assert.IsNull(await fixture.Service.GetAccessTokenAsync());
    }

    [TestMethod]
    public async Task WithoutIdentityScopesNoAccountIsSaved()
    {
        using var fixture = new AuthFixture();
        fixture.Client.Scopes = "resource.invoke chatgpt.tokens.use.direct";

        await fixture.Service.SignInAsync();

        Assert.AreEqual(AuthenticationState.Failed, fixture.Service.Snapshot.State);
        Assert.IsEmpty(fixture.Service.Snapshot.Accounts);
    }

    [TestMethod]
    public async Task ExpiredCodeRetriesOnceWithTheIssuedClient()
    {
        using var fixture = new AuthFixture();
        fixture.Client.ExchangeFailures = 1;

        await fixture.Service.SignInAsync();

        Assert.AreEqual(2, fixture.Browser.Opens);
        Assert.AreEqual("issued-client", OAuthProtocolTests.Query(fixture.Browser.LastUri!)["client_id"]);
        Assert.AreEqual(AuthenticationState.Authorized, fixture.Service.Snapshot.State);
    }

    [TestMethod]
    public async Task ConcurrentRenewalsAcrossProcessesRefreshOnceAndSaveTheRotatedToken()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        fixture.Clock.Advance(PastExpiry);
        using var otherProcess = fixture.CreateService();

        var tokens = await Task.WhenAll(Enumerable.Range(0, 12).Select(i =>
            (i % 2 == 0 ? fixture.Service : otherProcess).GetAccessTokenAsync()));

        Assert.IsTrue(tokens.All(token => token == "renewed-access"));
        Assert.AreEqual(1, fixture.Client.Refreshes);
        Assert.AreEqual("refresh", fixture.Client.UsedRefreshToken);
        Assert.AreEqual("rotated-refresh", (await fixture.ReadVaultAsync()).Accounts.Single().RefreshToken);
    }

    [TestMethod]
    public async Task RenewalWaitsForTheEarliestRefreshTime()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        await fixture.Store.ExecuteAsync((vault, _) =>
        {
            vault.Accounts[0].ExpiresAt = fixture.Clock.GetUtcNow().AddSeconds(30);
            vault.Accounts[0].EarliestRefreshAt = fixture.Clock.GetUtcNow().AddSeconds(10);
            return Task.FromResult(true);
        }, CancellationToken.None);

        Assert.AreEqual("access", await fixture.Service.GetAccessTokenAsync());
        Assert.AreEqual(0, fixture.Client.Refreshes);

        fixture.Clock.Advance(TimeSpan.FromSeconds(11));

        Assert.AreEqual("renewed-access", await fixture.Service.GetAccessTokenAsync());
        Assert.AreEqual(1, fixture.Client.Refreshes);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Unix seconds")]
    [DataRow(true, DisplayName = "ISO 8601")]
    public async Task EarliestRefreshTimeIsParsedFromEitherFormat(bool iso)
    {
        using var fixture = new AuthFixture();
        var earliest = fixture.Clock.GetUtcNow().AddMinutes(30);
        fixture.Client.EarliestRefreshAt = iso
            ? JsonSerializer.SerializeToElement(earliest)
            : JsonSerializer.SerializeToElement(earliest.ToUnixTimeSeconds());

        await fixture.Service.SignInAsync();

        var saved = (await fixture.ReadVaultAsync()).Accounts.Single().EarliestRefreshAt!.Value;
        Assert.AreEqual(earliest.ToUnixTimeSeconds(), saved.ToUnixTimeSeconds());
    }

    [TestMethod]
    public async Task RevokedSessionClearsTokensButKeepsTheRegistration()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        fixture.Clock.Advance(PastExpiry);
        fixture.Client.RefreshFailure = new TokenEndpointException(terminal: true);

        Assert.IsNull(await fixture.Service.GetAccessTokenAsync());

        var account = (await fixture.ReadVaultAsync()).Accounts.Single();
        Assert.IsNull(account.RefreshToken);
        Assert.AreEqual("issued-client", account.ClientId);
        Assert.AreEqual(AuthenticationState.Expired, fixture.Service.Snapshot.State);
    }

    [TestMethod]
    public async Task TemporaryRenewalFailureKeepsTheSavedCredentials()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        fixture.Clock.Advance(PastExpiry);
        fixture.Client.RefreshFailure = new TokenEndpointException(terminal: false);

        await fixture.Service.InitializeAsync();

        Assert.AreEqual(AuthenticationState.Failed, fixture.Service.Snapshot.State);
        Assert.AreEqual("refresh", (await fixture.ReadVaultAsync()).Accounts.Single().RefreshToken);
    }

    [TestMethod]
    public async Task UnsavedRotatedTokenBlocksTheAccountInsteadOfReusingTheOldToken()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        fixture.Clock.Advance(PastExpiry);
        var failingStore = new FailCommitStore(fixture.Store);
        using var service = fixture.CreateService(failingStore);

        await Assert.ThrowsExactlyAsync<AuthenticationException>(() => service.GetAccessTokenAsync());
        Assert.AreEqual("refresh", (await fixture.ReadVaultAsync()).Accounts.Single().RefreshToken);

        failingStore.Fail = false;

        Assert.IsNull(await service.GetAccessTokenAsync());
        Assert.AreEqual(1, fixture.Client.Refreshes, "A rotating token whose replacement was not saved must not be reused.");
    }

    [TestMethod]
    public async Task OrdinaryRenewalKeepsTheAuthorizedSessionButReauthorizationEndsIt()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        var session = await fixture.Service.GetAuthorizedSessionAsync(fixture.AccountId);
        Assert.IsNotNull(session);

        fixture.Clock.Advance(PastExpiry);
        Assert.AreEqual("renewed-access", await fixture.Service.GetAccessTokenAsync());

        Assert.IsFalse(session.Invalidated.IsCancellationRequested);

        await fixture.Service.SignInAsync(fixture.AccountId);

        Assert.IsTrue(session.Invalidated.IsCancellationRequested);
    }

    [TestMethod]
    public async Task SignOutDuringRenewalDiscardsTheResultAndRevokesTheNewestToken()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        fixture.Clock.Advance(PastExpiry);
        fixture.Client.RefreshRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewal = fixture.Service.GetAccessTokenAsync();
        await fixture.Client.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var signOut = fixture.Service.SignOutAsync(fixture.AccountId);
        fixture.Client.RefreshRelease.SetResult();

        Assert.IsNull(await renewal);
        await signOut;
        Assert.IsNull(await fixture.Service.GetAccessTokenAsync());
        Assert.AreEqual("rotated-refresh", fixture.Client.RevokedToken);
        var vault = await fixture.ReadVaultAsync();
        Assert.IsNull(vault.ActiveId);
        Assert.IsNull(vault.Accounts.Single().AccessToken);
        Assert.IsNull(vault.Accounts.Single().IdToken);
        Assert.IsNull(vault.Accounts.Single().RefreshToken);
    }

    [TestMethod]
    public async Task UnconfirmedRevocationStillSignsOutLocallyAndKeepsTheRegistration()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        var hostId = (await fixture.ReadVaultAsync()).HostId;
        fixture.Client.RevocationConfirmed = false;

        await fixture.Service.SignOutAsync(fixture.AccountId);

        StringAssert.Contains(fixture.Service.Snapshot.Message, "not confirmed");
        var vault = await fixture.ReadVaultAsync();
        Assert.IsNull(vault.Accounts.Single().RefreshToken);
        Assert.AreEqual(hostId, vault.HostId);

        await fixture.Service.SignInAsync(fixture.AccountId);

        var query = OAuthProtocolTests.Query(fixture.Browser.LastUri!);
        Assert.AreEqual("issued-client", query["client_id"]);
        Assert.IsFalse(query.ContainsKey("id_token_hint"), "Sign-out also clears the identity token.");
    }

    [TestMethod]
    public async Task CancelledSignInKeepsTheActiveAccountAndSavesNothing()
    {
        using var fixture = await AuthFixture.SignedInAsync();
        var activeId = fixture.AccountId;
        fixture.Callback.WaitForCancellation = true;
        var signIn = fixture.Service.SignInAsync();
        await fixture.Callback.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));

        fixture.Service.CancelSignIn();
        await signIn.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(fixture.Service.Snapshot.IsAuthenticating);
        Assert.AreEqual(activeId, fixture.Service.Snapshot.Accounts.Single(x => x.IsActive).Id);
        Assert.HasCount(1, (await fixture.ReadVaultAsync()).Accounts);
    }

    [TestMethod]
    public async Task PendingSignInTimesOutWithoutSavingAnAccount()
    {
        using var fixture = new AuthFixture();
        fixture.Callback.WaitForCancellation = true;
        using var service = fixture.CreateService(signInTimeout: TimeSpan.FromMilliseconds(100));

        await service.SignInAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(service.Snapshot.IsAuthenticating);
        StringAssert.Contains(service.Snapshot.Message, "timed out");
        Assert.IsEmpty((await fixture.ReadVaultAsync()).Accounts);
    }
}
