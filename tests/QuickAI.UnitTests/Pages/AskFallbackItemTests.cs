using System.Linq;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions.Toolkit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Commands;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Pages;

[TestClass]
public sealed class AskFallbackItemTests
{
    [TestMethod]
    public async Task FallbackIsHiddenUntilSomethingIsTyped()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var fallback = Create(fixture);

        Assert.AreEqual(string.Empty, fallback.Title);

        fallback.UpdateQuery("   ");

        Assert.AreEqual(string.Empty, fallback.Title);
        Assert.IsInstanceOfType<NoOpCommand>(fallback.Command);
    }

    [TestMethod]
    public async Task TypingPreparesAnAnswerWithoutGenerating()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var fallback = Create(fixture);

        fallback.UpdateQuery("what is DPAPI?");

        Assert.AreEqual("Ask Quick AI: what is DPAPI?", fallback.Title);
        Assert.AreEqual("Test model · Using ChatGPT plan", fallback.Subtitle);
        Assert.IsInstanceOfType<AnswerPage>(fallback.Command);
        Assert.AreEqual(0, fixture.Provider.GenerationCalls);
    }

    [TestMethod]
    public async Task ReplacedQueryCanNoLongerGenerate()
    {
        using var fixture = await PageFixture.CreateAsync();
        using var fallback = Create(fixture);
        fallback.UpdateQuery("what is DPAPI?");
        var replaced = (AnswerPage)fallback.Command!;

        fallback.UpdateQuery("what is PKCE?");
        replaced.GetContent();

        Assert.AreNotSame(replaced, fallback.Command);
        Assert.AreEqual(0, fixture.Provider.GenerationCalls);
    }

    [TestMethod]
    public async Task SignedOutQueryOpensSettingsWithoutSending()
    {
        using var fixture = await PageFixture.CreateAsync();
        await fixture.Auth.Service.SignOutAsync(fixture.Auth.AccountId);
        using var fallback = Create(fixture);

        fallback.UpdateQuery("my first question");
        Assert.AreEqual("Ask Quick AI: my first question", fallback.Title);
        Assert.AreSame(fixture.Settings, fallback.Command);
        Assert.AreEqual(0, fixture.Provider.GenerationCalls);

        fallback.UpdateQuery(string.Empty);
        Assert.AreEqual(string.Empty, fallback.Title);
        Assert.IsInstanceOfType<NoOpCommand>(fallback.Command);
    }

    [TestMethod]
    public async Task RootSearchQuestionStartsANewConversation()
    {
        using var fixture = await PageFixture.CreateAsync();
        fixture.Context.Record(null, "earlier", "answer");
        using var fallback = Create(fixture);
        fallback.UpdateQuery("what is PKCE?");

        await ((AnswerPage)fallback.Command!).OpenAndWaitAsync();

        Assert.IsNull(fixture.Provider.Requests.Single().History);
        Assert.AreEqual("what is PKCE?", fixture.Context.History.Single(message => message.Role == "user").Text);
    }

    private static AskFallbackItem Create(PageFixture fixture) =>
        new(fixture.Provider, fixture.Catalog, fixture.Context, fixture.Settings);
}
