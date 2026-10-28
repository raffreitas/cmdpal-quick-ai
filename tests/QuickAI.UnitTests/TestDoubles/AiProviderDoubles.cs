using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using QuickAI.Models;
using QuickAI.Services.Inference;

namespace QuickAI.UnitTests.TestDoubles;

/// <summary>Answers every question with the same Markdown and records the requests it received.</summary>
internal sealed class FakeAiProvider : IAiProvider
{
    public const string Answer = "# Simulated response\n\nNo request was sent\n\n```csharp\n// test\n```";
    private int _generationCalls;

    public AiModel[] Models { get; init; } = [new("fake", "Test model")];
    public int GenerationCalls => _generationCalls;
    public ConcurrentQueue<AiRequest> Requests { get; } = new();

    public Task<AiModel[]> GetModelsAsync(string accountId, CancellationToken cancellationToken) => Task.FromResult(Models);

    public async IAsyncEnumerable<AiUpdate> GenerateAsync(AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _generationCalls);
        Requests.Enqueue(request);
        await Task.Delay(1, cancellationToken);
        yield return new(Delta: Answer);
        yield return new(Completed: true);
    }
}

/// <summary>Generates one delta whose text the test supplies through <see cref="Result"/>.</summary>
internal sealed class ControlledProvider(bool ignoreCancellation = false) : IAiProvider
{
    private int _calls;

    public int Calls => _calls;
    public string? Prompt { get; private set; }
    public CancellationToken Token { get; private set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<string> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<AiModel[]> GetModelsAsync(string accountId, CancellationToken cancellationToken) => Task.FromResult(Array.Empty<AiModel>());

    public async IAsyncEnumerable<AiUpdate> GenerateAsync(AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        Prompt = request.Prompt;
        Token = cancellationToken;
        Started.SetResult();
        var text = await (ignoreCancellation ? Result.Task : Result.Task.WaitAsync(cancellationToken));
        yield return new(Delta: text);
        yield return new(Completed: true);
    }
}

/// <summary>Streams the updates the test sends, one at a time.</summary>
internal sealed class ScriptedProvider : IAiProvider
{
    private readonly Channel<AiUpdate> _updates = Channel.CreateUnbounded<AiUpdate>();
    private readonly Channel<bool> _waiting = Channel.CreateUnbounded<bool>();

    public Task<AiModel[]> GetModelsAsync(string accountId, CancellationToken cancellationToken) => Task.FromResult(Array.Empty<AiModel>());

    public async IAsyncEnumerable<AiUpdate> GenerateAsync(AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            _waiting.Writer.TryWrite(true);
            var update = await _updates.Reader.ReadAsync(cancellationToken);
            yield return update;
            if (update.IsTerminal)
            {
                yield break;
            }
        }
    }

    /// <summary>Completes once the consumer is waiting for the next update.</summary>
    public Task WaitUntilReadingAsync() => _waiting.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    /// <summary>Sends an update; for non-terminal updates, waits until the consumer has processed it.</summary>
    public async Task SendAsync(AiUpdate update)
    {
        await _updates.Writer.WriteAsync(update);
        if (!update.IsTerminal)
        {
            await WaitUntilReadingAsync();
        }
    }
}

/// <summary>A model catalog the test can delay, empty or fail.</summary>
internal sealed class CatalogProvider : IAiProvider
{
    public AiModel[] Models { get; set; } = [new("b", "B"), new("a", "A")];
    public Exception? Failure { get; set; }
    public TaskCompletionSource? Release { get; init; }
    public int CatalogCalls { get; private set; }
    public int Generations { get; private set; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Returned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<AiModel[]> GetModelsAsync(string accountId, CancellationToken cancellationToken)
    {
        CatalogCalls++;
        Started.TrySetResult();
        if (Release is not null)
        {
            await Release.Task;
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        Returned.TrySetResult();
        return Models;
    }

    public async IAsyncEnumerable<AiUpdate> GenerateAsync(AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Generations++;
        await Task.CompletedTask;
        yield return new(Completed: true);
    }
}
