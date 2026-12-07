using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Pages;

[TestClass]
public sealed class QuickAIPageTests
{
    private static readonly string[] HistoryRoles = ["user", "assistant"];

    [TestMethod]
    public async Task EmptyBoxInvitesAQuestionAndShowsOnlyTheModel()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = fixture.CreateQuickAIPage();

        var item = page.GetItems().Single();

        Assert.AreEqual("What would you like to ask?", item.Title);
        Assert.AreEqual("Test model · Using ChatGPT plan", item.Subtitle, "The model and plan notice only; account details belong in settings.");
        Assert.AreEqual(Glyphs.Chat, Glyph(item));
        Assert.IsInstanceOfType<NoOpCommand>(item.Command);
        Assert.IsNull(page.Filters);
    }

    [TestMethod]
    public async Task TypingPreparesAnAnswerPageWithoutGenerating()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = fixture.CreateQuickAIPage();

        page.SearchText = "  Can you hear me? 🚀  ";

        var item = page.GetItems().Single();
        Assert.AreEqual("Ask AI", item.Title);
        Assert.AreEqual(Glyphs.Send, Glyph(item));
        // The host only navigates when the command itself is a page; it ignores GoToPage results.
        Assert.IsInstanceOfType<AnswerPage>(item.Command);
        Assert.IsNotInstanceOfType<IInvokableCommand>(item.Command);
        Assert.AreEqual(0, fixture.Provider.GenerationCalls);
    }

    [TestMethod]
    public async Task HostMayReadItemsFromAnotherThreadDuringANotification()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = fixture.CreateQuickAIPage();
        Exception? handlerFailure = null;
        var notified = false;
        page.ItemsChanged += (_, _) =>
        {
            notified = true;
            try
            {
                var items = Task.Run(page.GetItems).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
                Assert.AreEqual("Ask AI", items.Single().Title);
            }
            catch (Exception ex)
            {
                handlerFailure = ex;
            }
        };

        page.SearchText = "question";

        Assert.IsTrue(notified);
        Assert.IsNull(handlerFailure, handlerFailure?.Message);
    }

    [TestMethod]
    public async Task OpeningTheAnswerSendsTheQuestionOnceAndEmptiesTheBox()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = fixture.CreateQuickAIPage();
        page.SearchText = "  Can you hear me? 🚀  ";
        var answer = page.PreparedAnswer();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(answer.GetContent)));
        await answer.OpenAndWaitAsync();

        Assert.AreEqual(1, fixture.Provider.GenerationCalls);
        Assert.AreEqual("  Can you hear me? 🚀  ", fixture.Provider.Requests.Single().Prompt);
        Assert.AreEqual(string.Empty, page.SearchText);
        Assert.IsInstanceOfType<NoOpCommand>(page.GetItems().Single().Command);
    }

    [TestMethod]
    public async Task ReplacedDraftOrSignedOutAccountCannotGenerate()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = fixture.CreateQuickAIPage();
        page.SearchText = "old draft";
        var replaced = page.PreparedAnswer();
        page.SearchText = "new draft";
        var current = page.PreparedAnswer();

        replaced.GetContent();
        await fixture.Auth.Service.SignOutAsync(fixture.Auth.AccountId);
        current.GetContent();

        Assert.AreEqual(0, fixture.Provider.GenerationCalls);
        Assert.AreSame(fixture.Settings, page.GetItems().Single().Command);
    }

    [TestMethod]
    public async Task SignInPreservesTheDraftAndStillRequiresOpeningTheAnswer()
    {
        using var fixture = await PageFixture.CreateAsync();
        await fixture.Auth.Service.SignOutAsync(fixture.Auth.AccountId);
        using var page = fixture.CreateQuickAIPage();
        const string draft = "  Keep my question.  ";
        page.SearchText = draft;

        var item = page.GetItems().Single();
        Assert.AreSame(fixture.Settings, item.Command);
        Assert.AreEqual("Open ChatGPT account settings", item.Title);

        await fixture.Auth.Service.SignInAsync();
        await Eventually.TrueAsync(() => page.GetItems().Single().Command is AnswerPage,
            "The question was not ready after sign-in.");
        Assert.AreEqual(draft, page.SearchText);
        Assert.AreEqual(0, fixture.Provider.GenerationCalls);

        await page.PreparedAnswer().OpenAndWaitAsync();
        Assert.AreEqual(draft, fixture.Provider.Requests.Single().Prompt);
    }

    [TestMethod]
    public async Task QuestionAfterAnAnswerIsAFollowUpWithHiddenContext()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = fixture.CreateQuickAIPage();
        page.SearchText = "first question";
        await page.PreparedAnswer().OpenAndWaitAsync();

        var waiting = page.GetItems().Single();
        Assert.AreEqual("Type a follow-up question", waiting.Title);
        Assert.AreEqual(Glyphs.Chat, Glyph(waiting));

        page.SearchText = "and then?";
        var item = page.GetItems().Single();
        Assert.AreEqual("Ask follow-up", item.Title);
        StringAssert.StartsWith(item.Subtitle, "Continuing conversation · ");

        await page.PreparedAnswer().OpenAndWaitAsync();

        var followUp = fixture.Provider.Requests.Last();
        Assert.IsNull(fixture.Provider.Requests.First().History);
        var history = followUp.History!;
        CollectionAssert.AreEqual(HistoryRoles, history.Select(message => message.Role).ToArray());
        Assert.AreEqual("first question", history[0].Text);
        Assert.AreEqual(FakeAiProvider.Answer, history[1].Text);
    }

    [TestMethod]
    public async Task NewConversationDropsTheHiddenContext()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var page = fixture.CreateQuickAIPage();
        page.SearchText = "first question";
        await page.PreparedAnswer().OpenAndWaitAsync();

        var newConversation = page.GetItems().Single().MoreCommands
            .OfType<ICommandContextItem>()
            .Single(item => item.Command.Name == "New conversation");
        ((IInvokableCommand)newConversation.Command).Invoke(null);
        page.SearchText = "unrelated";

        Assert.AreEqual("Ask AI", page.GetItems().Single().Title);
        await page.PreparedAnswer().OpenAndWaitAsync();
        Assert.IsNull(fixture.Provider.Requests.Last().History);
    }

    private static string? Glyph(IListItem item) => item.Icon?.Dark?.Icon;
}
