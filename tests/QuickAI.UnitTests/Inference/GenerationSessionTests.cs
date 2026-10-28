using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Models;
using QuickAI.Services.Inference;
using QuickAI.UnitTests.TestDoubles;

namespace QuickAI.UnitTests.Inference;

[TestClass]
public sealed class GenerationSessionTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("\t\r\n")]
    public void BlankQuestionIsRejected(string prompt)
    {
        Assert.ThrowsExactly<ArgumentException>(() => new GenerationSession(new ControlledProvider(), Request(prompt)));
    }

    [TestMethod]
    public void NullQuestionIsRejected()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new GenerationSession(new ControlledProvider(), Request(null!)));
    }

    [TestMethod]
    public void CreatingASessionDoesNotGenerate()
    {
        var provider = new ControlledProvider();

        foreach (var draft in new[] { "E", "Ex", "Explain  Outbox", "Explain  Outbox  please " })
        {
            using var session = new GenerationSession(provider, Request(draft));

            Assert.AreEqual(draft, session.Prompt);
            Assert.AreEqual(GenerationState.Ready, session.Snapshot().State);
            Assert.AreEqual(string.Empty, session.Snapshot().Response);
        }

        Assert.AreEqual(0, provider.Calls);
    }

    [TestMethod]
    [DataRow("  Explain   the Outbox pattern  ")]
    [DataRow("Explique ação e consistência 🚀\ncom  espaços\t aqui")]
    public async Task QuestionReachesTheProviderUnchangedAndTheAnswerIsKept(string prompt)
    {
        var provider = new ControlledProvider();
        using var session = new GenerationSession(provider, Request(prompt));

        var run = session.StartAsync();
        await provider.Started.Task.WaitAsync(WaitLimit);

        Assert.AreEqual(prompt, provider.Prompt);
        Assert.AreEqual(GenerationState.Loading, session.Snapshot().State);

        provider.Result.SetResult("# Answer\n\n**Formatted** response");
        await run;

        Assert.AreEqual(GenerationState.Completed, session.Snapshot().State);
        Assert.AreEqual("# Answer\n\n**Formatted** response", session.Snapshot().Response);
    }

    [TestMethod]
    public async Task LongQuestionIsNotTruncated()
    {
        var prompt = new string('a', 100_000) + "  end";
        var provider = new ControlledProvider();
        using var session = new GenerationSession(provider, Request(prompt));
        provider.Result.SetResult("answer");

        await session.StartAsync();

        Assert.AreEqual(prompt, provider.Prompt);
    }

    [TestMethod]
    public async Task RepeatedStartsGenerateOnce()
    {
        var provider = new ControlledProvider();
        using var session = new GenerationSession(provider, Request("question"));

        var starts = Enumerable.Range(0, 20).Select(_ => session.StartAsync()).ToArray();
        await provider.Started.Task.WaitAsync(WaitLimit);
        provider.Result.SetResult("answer");
        await Task.WhenAll(starts);
        await session.StartAsync();

        Assert.AreEqual(1, provider.Calls);
        Assert.AreEqual("answer", session.Snapshot().Response);
    }

    [TestMethod]
    public async Task ProviderExceptionBecomesAFailedStateWithoutDetails()
    {
        var provider = new ControlledProvider();
        using var session = new GenerationSession(provider, Request("question"));
        provider.Result.SetException(new InvalidOperationException("sensitive provider details"));

        await session.StartAsync();

        Assert.AreEqual(GenerationState.Failed, session.Snapshot().State);
        Assert.AreEqual(AiFailureKind.Unavailable, session.Snapshot().Failure!.Kind);
        Assert.AreEqual(string.Empty, session.Snapshot().Response);
    }

    [TestMethod]
    public async Task ChangedHandlerMayReadTheSessionFromAnotherThread()
    {
        // The host reacts to notifications on a different COM thread; that read must not deadlock.
        var provider = new ControlledProvider();
        using var session = new GenerationSession(provider, Request("question"));
        Exception? handlerFailure = null;
        var notifications = 0;
        session.Changed += () =>
        {
            notifications++;
            try
            {
                Task.Run(session.Snapshot).WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                handlerFailure = ex;
            }
        };
        provider.Result.SetResult("answer");

        await session.StartAsync();

        Assert.IsNull(handlerFailure, handlerFailure?.Message);
        Assert.IsGreaterThanOrEqualTo(2, notifications);
        Assert.AreEqual(GenerationState.Completed, session.Snapshot().State);
    }

    [TestMethod]
    public async Task DeltasArePublishedEvery150MillisecondsAndTheEndImmediately()
    {
        var clock = new ManualClock();
        var provider = new ScriptedProvider();
        using var session = new GenerationSession(provider, Request("question"), clock);
        var notifications = 0;
        session.Changed += () => notifications++;
        var run = session.StartAsync();
        await provider.WaitUntilReadingAsync();
        Assert.AreEqual(1, notifications, "Loading is published at once.");

        await provider.SendAsync(new(Delta: "a"));
        await provider.SendAsync(new(Delta: "b"));
        clock.Advance(TimeSpan.FromMilliseconds(149));
        Assert.AreEqual(1, notifications);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.AreEqual(2, notifications);
        Assert.AreEqual("ab", session.Snapshot().Response);

        await provider.SendAsync(new(Delta: "c"));
        await provider.SendAsync(new(Failure: new(AiFailureKind.Incomplete)));
        await run;

        Assert.AreEqual(3, notifications, "The terminal state is published without waiting for the timer.");
        Assert.AreEqual("abc", session.Snapshot().Response);
        Assert.AreEqual(GenerationState.Failed, session.Snapshot().State);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(3, notifications, "The timer stops after the end.");
    }

    [TestMethod]
    public async Task CancellingClosesTheStreamKeepsPartialTextAndPublishesNothingLater()
    {
        using var auth = await AuthFixture.SignedInAsync();
        var stream = new BlockingStream(Responses.Delta);
        using var http = new HttpClient(new DelegateHandler(_ => Responses.EventStream(stream)));
        using var session = new GenerationSession(new OpenAiProvider(http, auth.Service, TimeProvider.System), TestRequests.For(auth.AccountId));
        var run = session.StartAsync();
        await stream.Blocked.Task.WaitAsync(WaitLimit);

        session.Cancel();
        var lateNotifications = 0;
        session.Changed += () => lateNotifications++;
        await run.WaitAsync(WaitLimit);

        Assert.AreEqual(GenerationState.Cancelled, session.Snapshot().State);
        Assert.AreEqual("partial", session.Snapshot().Response);
        Assert.AreEqual(0, lateNotifications);
        Assert.IsTrue(stream.WasDisposed);
    }

    [TestMethod]
    public async Task DisposedSessionNeverGenerates()
    {
        var provider = new ControlledProvider();
        var session = new GenerationSession(provider, Request("draft"));

        session.Dispose();
        session.Dispose();
        await session.StartAsync();

        Assert.AreEqual(0, provider.Calls);
        Assert.AreEqual(GenerationState.Cancelled, session.Snapshot().State);
    }

    [TestMethod]
    public async Task DisposingCancelsTheProvider()
    {
        var provider = new ControlledProvider();
        var session = new GenerationSession(provider, Request("question"));
        var run = session.StartAsync();
        await provider.Started.Task.WaitAsync(WaitLimit);

        session.Dispose();
        await run.WaitAsync(WaitLimit);

        Assert.IsTrue(provider.Token.IsCancellationRequested);
        Assert.AreEqual(GenerationState.Cancelled, session.Snapshot().State);
        Assert.AreEqual(string.Empty, session.Snapshot().Response);
    }

    [TestMethod]
    public async Task LateAnswerCannotOverwriteADisposedSession()
    {
        var oldProvider = new ControlledProvider(ignoreCancellation: true);
        var oldSession = new GenerationSession(oldProvider, Request("old question"));
        var oldRun = oldSession.StartAsync();
        await oldProvider.Started.Task.WaitAsync(WaitLimit);
        oldSession.Dispose();

        var newProvider = new ControlledProvider();
        using var newSession = new GenerationSession(newProvider, Request("new question"));
        newProvider.Result.SetResult("new answer");
        await newSession.StartAsync();
        oldProvider.Result.SetResult("stale answer");
        await oldRun;

        Assert.AreEqual(GenerationState.Cancelled, oldSession.Snapshot().State);
        Assert.AreEqual(string.Empty, oldSession.Snapshot().Response);
        Assert.AreEqual("new answer", newSession.Snapshot().Response);
    }

    [TestMethod]
    public async Task FakeProviderIsDeterministicAndHonorsCancellation()
    {
        var provider = new FakeAiProvider();

        var first = string.Concat((await provider.CollectAsync(Request("first"))).Select(update => update.Delta));
        var second = string.Concat((await provider.CollectAsync(Request("second"))).Select(update => update.Delta));

        Assert.AreEqual(FakeAiProvider.Answer, first);
        Assert.AreEqual(first, second);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => provider.CollectAsync(Request("third"), cancelled.Token));
    }

    private static AiRequest Request(string prompt) => new("account", new("model", "Model"), prompt);
}
