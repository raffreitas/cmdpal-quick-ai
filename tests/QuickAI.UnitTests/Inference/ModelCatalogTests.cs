using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Models;
using QuickAI.Services.Inference;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Inference;

[TestClass]
public sealed class ModelCatalogTests
{
    private static readonly AiModel[] Models = [new("b", "B"), new("a", "A")];

    [TestMethod]
    public void PreferenceIsSavedPerAccountAndFallsBackToTheFirstModel()
    {
        var directory = Path.Combine(Path.GetTempPath(), "QuickAI-model-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(directory, "model-preferences.json");
            var preferences = new ModelPreferences(path);

            Assert.AreEqual("b", preferences.Select("account1", Models)!.Id, "Without a preference, the first model.");

            preferences.Save("account1", "a");

            Assert.AreEqual("a", new ModelPreferences(path).Select("account1", Models)!.Id, "Saved to disk.");
            Assert.AreEqual("b", preferences.Select("account2", Models)!.Id, "Other accounts are unaffected.");
            Assert.AreEqual("b", preferences.Select("account1", [Models[0]])!.Id, "A removed model falls back.");
            Assert.IsNull(preferences.Select("account1", []));

            File.WriteAllText(path, "invalid JSON");

            Assert.AreEqual("b", new ModelPreferences(path).Select("account1", Models)!.Id, "A corrupt file is ignored.");
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task PrepareKeepsTheQuestionAndUsesTheSelectedModelWithoutGenerating()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var provider = new CatalogProvider();
        using var catalog = await LoadedCatalogAsync(auth, provider);

        foreach (var draft in new[] { "a", "ab", " abc  🚀 " })
        {
            Assert.AreEqual(draft, catalog.Prepare(draft)!.Prompt);
        }

        catalog.Select("a");

        Assert.AreEqual("a", catalog.Prepare("question")!.Model.Id);
        Assert.IsNull(catalog.Prepare("  "));
        Assert.AreEqual(0, provider.Generations);
        Assert.AreEqual(1, provider.CatalogCalls);
    }

    [TestMethod]
    public async Task SelectionFromAStaleAccountOrSessionIsIgnored()
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var catalog = await LoadedCatalogAsync(auth, new CatalogProvider());
        var version = catalog.Snapshot.Version;

        catalog.Select("a", "different-account", version);
        catalog.Select("a", auth.AccountId, version - 1);

        Assert.AreEqual("b", catalog.Snapshot.Selected!.Id);
    }

    [TestMethod]
    public async Task SwitchingAccountsReloadsTheCatalogAndRestoresEachPreference()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var first = auth.AccountId;
        using var catalog = await LoadedCatalogAsync(auth, new CatalogProvider());
        catalog.Select("a");

        auth.Callback.ClientId = "second";
        await auth.Service.SignInAsync();
        await catalog.WaitUntilLoadedAsync();

        Assert.AreNotEqual(first, catalog.Snapshot.AccountId);
        Assert.AreEqual("b", catalog.Snapshot.Selected!.Id);

        await auth.Service.SelectAsync(first);
        await catalog.WaitUntilLoadedAsync();

        Assert.AreEqual("a", catalog.Snapshot.Selected!.Id);
    }

    [TestMethod]
    public async Task EmptyOrFailedCatalogBlocksQuestions()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var provider = new CatalogProvider();
        using var catalog = await LoadedCatalogAsync(auth, provider);

        provider.Models = [];
        catalog.Reload();

        Assert.IsNull(catalog.Prepare("question"), "Blocked while reloading.");
        await catalog.WaitUntilLoadedAsync();
        Assert.IsNull(catalog.Prepare("question"), "Blocked without models.");

        provider.Failure = new AiException(new(AiFailureKind.Unavailable));
        catalog.Reload();
        await catalog.WaitUntilLoadedAsync();

        Assert.AreEqual(AiFailureKind.Unavailable, catalog.Snapshot.Failure!.Kind);
        Assert.IsNull(catalog.Prepare("question"));
    }

    [TestMethod]
    public async Task SignOutClearsTheCatalog()
    {
        using var auth = await AuthFixture.SignedInAsync();
        using var catalog = await LoadedCatalogAsync(auth, new CatalogProvider());

        await auth.Service.SignOutAsync(auth.AccountId);

        Assert.IsNull(catalog.Snapshot.AccountId);
        Assert.IsNull(catalog.Prepare("question"));
    }

    [TestMethod]
    public async Task LateCatalogCannotRestoreASignedOutAccount()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var provider = new CatalogProvider { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var catalog = new ModelCatalog(provider, auth.Service, new ModelPreferences(auth.PreferencesPath));
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await auth.Service.SignOutAsync(auth.AccountId);
        provider.Release.SetResult();
        await provider.Returned.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsNull(catalog.Snapshot.Selected);
        Assert.IsNull(catalog.Prepare("question"));
    }

    [TestMethod]
    [DataRow(true, false, null, "Loading models…")]
    [DataRow(false, false, null, "Open Settings to sign in and enable ChatGPT plan use.")]
    [DataRow(false, true, null, "No visible models. Open Settings to refresh models.")]
    [DataRow(false, true, "B", "B · Using ChatGPT plan")]
    public void StatusExplainsWhyAQuestionCannotBeAskedOrNamesTheModel(bool loading, bool signedIn, string? selected, string expected)
    {
        var snapshot = new CatalogSnapshot(signedIn ? "account" : null, "label", 1, Models,
            selected is null ? null : Models[0], loading, null);

        Assert.AreEqual(expected, snapshot.Status);
    }

    private static async Task<ModelCatalog> LoadedCatalogAsync(AuthFixture auth, CatalogProvider provider)
    {
        var catalog = new ModelCatalog(provider, auth.Service, new ModelPreferences(auth.PreferencesPath));
        await catalog.WaitUntilReadyAsync();
        return catalog;
    }
}
