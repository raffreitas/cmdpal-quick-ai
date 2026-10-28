using System.Linq;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Commands;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Pages;

[TestClass]
public sealed class AnswerPageTests
{
    [TestMethod]
    public async Task CreatingThePageDoesNotGenerate()
    {
        using var fixture = await PageFixture.CreateAsync();

        using var page = Create(fixture, "question");

        Assert.AreEqual(0, fixture.Provider.GenerationCalls);
        Assert.IsFalse(page.IsLoading);
    }

    [TestMethod]
    public async Task AnswerIsShownBelowTheQuestionHeading()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = Create(fixture, "  multi\nline question  ");

        var content = await page.OpenAndWaitAsync();

        StringAssert.StartsWith(content.Body, "### multi line question\n\n");
        StringAssert.Contains(content.Body, "Simulated response");
    }

    [TestMethod]
    public async Task EnterCopiesTheFinishedAnswer()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = Create(fixture, "question");

        await page.OpenAndWaitAsync();

        Assert.IsInstanceOfType<CopyResponseCommand>(page.PrimaryCommand());
        Assert.AreEqual("Copy response", page.PrimaryCommand().Name);
    }

    [TestMethod]
    public async Task UsageLimitMakesManageUsageThePrimaryActionEvenWithPartialText()
    {
        using var fixture = await PageFixture.CreateAsync();
        var provider = new ScriptedProvider();
        var request = fixture.Catalog.Prepare("question")!;
        using var page = new AnswerPage(provider, fixture.Catalog, fixture.Context, request, fixture.Settings);
        page.GetContent();
        await provider.WaitUntilReadingAsync();

        await provider.SendAsync(new(Delta: "partial"));
        await provider.SendAsync(new(Failure: new(Models.AiFailureKind.UsageLimit)));
        // IsLoading and Commands are published one after the other; wait for the final commands.
        await Eventually.TrueAsync(() => page.PrimaryCommand().Name == "Manage usage", "Manage usage did not become the primary action.");

        Assert.IsFalse(page.IsLoading);
        Assert.IsTrue(page.Commands.OfType<ICommandContextItem>().Any(item => item.Command is CopyResponseCommand),
            "The partial answer stays copyable from the actions menu.");
    }

    [TestMethod]
    public async Task CompletedAnswerBecomesTheConversationContext()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = Create(fixture, "question");

        await page.OpenAndWaitAsync();

        Assert.HasCount(2, fixture.Context.History);
        Assert.AreEqual("question", fixture.Context.History[0].Text);
    }

    [TestMethod]
    public async Task NewQuestionClearsTheContextAndReturnsHome()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = Create(fixture, "question");
        await page.OpenAndWaitAsync();

        var newQuestion = page.Commands.OfType<ICommandContextItem>().Single(item => item.Command.Name == "New question");
        var result = ((IInvokableCommand)newQuestion.Command).Invoke(null);

        Assert.IsEmpty(fixture.Context.History);
        Assert.AreEqual(CommandResultKind.GoHome, result.Kind, "Without a question box to reset, New question returns to the root search.");
    }

    [TestMethod]
    public async Task ModelChangeBeforeOpeningBlocksTheRequest()
    {
        var provider = new FakeAiProvider { Models = [new("fast", "Fast model"), new("deep", "Deep model")] };
        using var fixture = await PageFixture.CreateAsync(provider);
        using var page = Create(fixture, "question");

        fixture.Catalog.Select("deep");
        var content = (IMarkdownContent)page.GetContent().Single();

        await Eventually.TrueAsync(() => content.Body.Contains("account or model changed", System.StringComparison.Ordinal));
        Assert.AreEqual(0, provider.GenerationCalls);
    }

    private static AnswerPage Create(PageFixture fixture, string prompt) =>
        AnswerPage.TryCreate(fixture.Provider, fixture.Catalog, fixture.Context, prompt, history: null, fixture.Settings)!;
}
