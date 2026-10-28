using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Services.Authentication;
using QuickAI.Services.Inference;
using QuickAI.UnitTests.Authentication;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Pages;

[TestClass]
public sealed class AccountSettingsTests
{
    private static readonly string[] AuthorizedActions = ["Add account", "Sign out", "Manage usage in ChatGPT", "Refresh session status"];

    [TestMethod]
    public void SingleAuthorizedAccountShowsItsLabelAndOnlyApplicableActions()
    {
        const string label = "Account \"A\" \\ workspace\nline";
        var snapshot = Snapshot("Connected", new AccountSummary("account", label, true, AuthenticationState.Authorized));

        using var card = Build(snapshot);

        Assert.IsTrue(Elements(card).Any(element => Type(element) == "TextBlock" && element.GetProperty("text").GetString() == label),
            "Labels are JSON-escaped, not injected.");
        Assert.IsFalse(Elements(card).Any(element => Type(element) == "Input.ChoiceSet"), "No switcher for a single account.");
        Assert.IsFalse(card.RootElement.ToString().Contains("\"Connected\"", StringComparison.Ordinal), "Routine messages are not repeated.");
        CollectionAssert.AreEqual(AuthorizedActions, Titles(card));
        Assert.AreEqual("account", Action(card, "Sign out").GetProperty("data").GetProperty("accountId").GetString());
    }

    [TestMethod]
    public void AccountNeedingAttentionOffersTheFixAndAMessage()
    {
        var snapshot = Snapshot("Plan use is not authorized.",
            new AccountSummary("first", "first@example.com", true, AuthenticationState.PlanNotAuthorized),
            new AccountSummary("second", "second@example.com", false, AuthenticationState.Expired));

        using var card = Build(snapshot);

        CollectionAssert.Contains(Titles(card), "Enable ChatGPT plan use");
        CollectionAssert.DoesNotContain(Titles(card), "Sign in again");
        StringAssert.Contains(card.RootElement.ToString(), "Plan use is not authorized.");
    }

    [TestMethod]
    public void SeveralAccountsCanBeSwitched()
    {
        var snapshot = Snapshot("",
            new AccountSummary("first", "first@example.com", true, AuthenticationState.Authorized),
            new AccountSummary("second", "second@example.com", false, AuthenticationState.Expired));

        using var card = Build(snapshot);

        var switcher = Elements(card).Single(element => Type(element) == "Input.ChoiceSet");
        Assert.AreEqual("first", switcher.GetProperty("value").GetString());
        Assert.AreEqual("second@example.com (session expired)", switcher.GetProperty("choices")[1].GetProperty("title").GetString());
        CollectionAssert.Contains(Titles(card), "Use selected account");
    }

    [TestMethod]
    public void SignedOutOffersOnlySignIn()
    {
        using var card = Build(Snapshot("Not signed in."));

        CollectionAssert.Contains(Titles(card), "Continue with ChatGPT");
        CollectionAssert.DoesNotContain(Titles(card), "Sign out");
    }

    [TestMethod]
    public async Task ModelIsChosenInSettingsOnlyForTheCurrentAccountAndSession()
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var catalog = new ModelCatalog(new FakeAiProvider { Models = [new("fake", "Test model"), new("second", "Second model")] },
            auth.Service, new ModelPreferences(auth.PreferencesPath));
        await catalog.WaitUntilReadyAsync();
        var snapshot = catalog.Snapshot;
        using var card = JsonDocument.Parse(AccountSettingsContent.Build(auth.Service.Snapshot, snapshot));

        var selector = Elements(card).Single(element => Type(element) == "Input.ChoiceSet" && element.GetProperty("id").GetString() == "selectedModel");
        Assert.AreEqual("fake", selector.GetProperty("value").GetString());
        Assert.AreEqual("Test model", selector.GetProperty("choices")[0].GetProperty("title").GetString());

        var apply = JsonSerializer.Serialize(new { action = "model", accountId = auth.AccountId, sessionVersion = snapshot.Version });
        await AccountSettingsContent.SubmitAsync(auth.Service, """{"selectedModel":"second"}""", """{"action":"unknown"}""", catalog);
        Assert.AreEqual("fake", catalog.Snapshot.Selected!.Id, "Choosing in the dropdown alone does nothing.");

        await AccountSettingsContent.SubmitAsync(auth.Service, """{"selectedModel":"second"}""", apply, catalog);
        Assert.AreEqual("second", catalog.Snapshot.Selected!.Id);

        await AccountSettingsContent.SubmitAsync(auth.Service, """{"selectedModel":"missing"}""", apply, catalog);
        Assert.AreEqual("second", catalog.Snapshot.Selected!.Id, "Unknown models are ignored.");
        Assert.AreEqual(1, auth.Browser.Opens, "Model actions never start a sign-in.");
    }

    [TestMethod]
    [DataRow("not json", "{}")]
    [DataRow("{}", "not json")]
    [DataRow("{}", """{"action":"unknown"}""")]
    [DataRow("""{"selectedAccount":"unknown"}""", """{"action":"signin"}""")]
    [DataRow("[]", """{"action":"add"}""")]
    public async Task MalformedSubmissionNeverStartsASignIn(string inputs, string data)
    {
        using var fixture = new AuthFixture();

        await AccountSettingsContent.SubmitAsync(fixture.Service, inputs, data);

        Assert.AreEqual(0, fixture.Browser.Opens);
        Assert.IsEmpty(fixture.Service.Snapshot.Accounts);
    }

    [TestMethod]
    public async Task AccountActionsReuseTheSavedRegistration()
    {
        using var fixture = new AuthFixture();

        await AccountSettingsContent.SubmitAsync(fixture.Service, "{}", """{"action":"add"}""");
        Assert.AreEqual(1, fixture.Browser.Opens);

        var target = JsonSerializer.Serialize(new { action = "consent", accountId = fixture.AccountId });
        await AccountSettingsContent.SubmitAsync(fixture.Service, "{}", target);
        Assert.AreEqual("consent", OAuthProtocolTests.Query(fixture.Browser.LastUri!)["prompt"]);

        await AccountSettingsContent.SubmitAsync(fixture.Service, "{}", """{"action":"acknowledge"}""");
        Assert.IsFalse(fixture.Service.Snapshot.ShowWelcome);

        await AccountSettingsContent.SubmitAsync(fixture.Service, "{}", JsonSerializer.Serialize(new { action = "signout", accountId = fixture.AccountId }));
        Assert.AreEqual(AuthenticationState.SignedOut, fixture.Service.Snapshot.Accounts.Single().State);
        Assert.IsNull(await fixture.Service.GetAccessTokenAsync());

        // "Use selected account" reads the target from the switcher input.
        await AccountSettingsContent.SubmitAsync(fixture.Service, JsonSerializer.Serialize(new { selectedAccount = fixture.AccountId }), """{"action":"select"}""");
        Assert.AreEqual("issued-client", OAuthProtocolTests.Query(fixture.Browser.LastUri!)["client_id"]);
    }

    private static AuthenticationSnapshot Snapshot(string message, params AccountSummary[] accounts) => new(accounts, false, message, false);

    private static JsonDocument Build(AuthenticationSnapshot snapshot) => JsonDocument.Parse(AccountSettingsContent.Build(snapshot));

    private static string? Type(JsonElement element) => element.GetProperty("type").GetString();

    /// <summary>Every card element, including those nested in section containers.</summary>
    private static JsonElement[] Elements(JsonDocument card)
    {
        static IEnumerable<JsonElement> Walk(JsonElement items)
        {
            foreach (var item in items.EnumerateArray())
            {
                yield return item;
                if (item.TryGetProperty("items", out var nested))
                {
                    foreach (var child in Walk(nested))
                    {
                        yield return child;
                    }
                }
            }
        }

        return [.. Walk(card.RootElement.GetProperty("body"))];
    }

    private static JsonElement[] Actions(JsonDocument card) =>
        [.. Elements(card).Where(element => Type(element) == "ActionSet").SelectMany(set => set.GetProperty("actions").EnumerateArray())];

    private static string?[] Titles(JsonDocument card) => [.. Actions(card).Select(action => action.GetProperty("title").GetString())];

    private static JsonElement Action(JsonDocument card, string title) => Actions(card).Single(action => action.GetProperty("title").GetString() == title);
}
