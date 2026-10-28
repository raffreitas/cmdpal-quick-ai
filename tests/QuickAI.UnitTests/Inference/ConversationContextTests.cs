using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Services.Inference;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Inference;

[TestClass]
public sealed class ConversationContextTests
{
    private static readonly string[] TwoTurnTexts = ["q1", "a1", "q2", "a2"];
    private static readonly string[] TwoTurnRoles = ["user", "assistant", "user", "assistant"];

    [TestMethod]
    public void RecordedAnswerExtendsTheHistoryItWasBasedOn()
    {
        var context = new ConversationContext(new ManualClock());

        context.Record(null, "q1", "a1");
        context.Record(context.History, "q2", "a2");

        CollectionAssert.AreEqual(TwoTurnTexts, Array.ConvertAll(context.History, message => message.Text));
        CollectionAssert.AreEqual(TwoTurnRoles, Array.ConvertAll(context.History, message => message.Role));
    }

    [TestMethod]
    public void AnswerWithoutHistoryStartsANewConversation()
    {
        var context = new ConversationContext(new ManualClock());
        context.Record(null, "earlier", "answer");

        context.Record(null, "fresh", "answer");

        Assert.HasCount(2, context.History);
        Assert.AreEqual("fresh", context.History[0].Text);
    }

    [TestMethod]
    public void HistoryIsTheSameInstanceUntilItChanges()
    {
        // Requests prepared from an unchanged context must compare equal.
        var context = new ConversationContext(new ManualClock());
        context.Record(null, "q", "a");

        var first = context.History;
        var second = context.History;

        Assert.AreSame(first, second);
    }

    [TestMethod]
    public void OnlyTheMostRecentMessagesAreKept()
    {
        var context = new ConversationContext(new ManualClock());

        for (var i = 1; i <= 15; i++)
        {
            context.Record(context.History, "q" + i, "a" + i);
        }

        Assert.HasCount(20, context.History);
        Assert.AreEqual("q6", context.History[0].Text);
    }

    [TestMethod]
    public void HistoryExpiresAfterTheIdleWindow()
    {
        var clock = new ManualClock();
        var context = new ConversationContext(clock);
        context.Record(null, "q", "a");

        clock.Advance(ConversationContext.IdleLimit);
        Assert.HasCount(2, context.History, "Still within the window.");

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsEmpty(context.History);
    }

    [TestMethod]
    public void ClearEmptiesTheHistoryAndNotifiesOnlyOnChange()
    {
        var context = new ConversationContext(new ManualClock());
        var notifications = 0;
        context.Changed += () => notifications++;
        context.Record(null, "q", "a");

        context.Clear();
        context.Clear();

        Assert.IsEmpty(context.History);
        Assert.AreEqual(2, notifications);
    }
}
