using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using QuickAI.Commands;
using QuickAI.Services.Inference;

namespace QuickAI.UnitTests.TestDoubles;

/// <summary>A signed-in account with a loaded model catalog, ready to build real pages.</summary>
internal sealed class PageFixture : IDisposable
{
    private PageFixture(AuthFixture auth, FakeAiProvider provider, ModelCatalog catalog)
    {
        Auth = auth;
        Provider = provider;
        Catalog = catalog;
        Settings = new ExtensionSettingsPage(auth.Service, catalog);
    }

    public AuthFixture Auth { get; }
    public FakeAiProvider Provider { get; }
    public ModelCatalog Catalog { get; }
    public ExtensionSettingsPage Settings { get; }
    public ConversationContext Context { get; } = new();

    public static async Task<PageFixture> CreateAsync(FakeAiProvider? provider = null)
    {
        var auth = await AuthFixture.SignedInAsync();
        provider ??= new FakeAiProvider();
        var catalog = new ModelCatalog(provider, auth.Service, new ModelPreferences(auth.PreferencesPath));
        await catalog.WaitUntilReadyAsync();
        return new PageFixture(auth, provider, catalog);
    }

    public QuickAIPage CreateQuickAIPage() => new(Provider, Catalog, Context, Settings);

    public void Dispose()
    {
        Settings.Dispose();
        Catalog.Dispose();
        Auth.Dispose();
    }
}

internal static class PageExtensions
{
    /// <summary>The command bound to Enter on an answer page.</summary>
    public static ICommand PrimaryCommand(this AnswerPage page) => ((ICommandContextItem)page.Commands[0]).Command;

    /// <summary>Opens the answer like the host does and waits for the response to complete.</summary>
    public static async Task<IMarkdownContent> OpenAndWaitAsync(this AnswerPage page)
    {
        var content = (IMarkdownContent)page.GetContent().Single();
        await Eventually.TrueAsync(() => !page.IsLoading && page.PrimaryCommand() is CopyResponseCommand, "The answer did not complete.");
        return content;
    }

    /// <summary>The answer page behind the question row, as the host would open it.</summary>
    public static AnswerPage PreparedAnswer(this QuickAIPage page) => (AnswerPage)page.GetItems().Single().Command;
}
