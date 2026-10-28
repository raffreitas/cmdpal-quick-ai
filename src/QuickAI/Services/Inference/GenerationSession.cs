using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Models;

namespace QuickAI.Services.Inference;

// One explicit submission (one conversation turn), never persisted.
internal sealed partial class GenerationSession : IDisposable
{
    private readonly object _gate = new();
    private readonly IAiProvider _provider;
    private readonly AiRequest _request;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ITimer _timer;
    private readonly StringBuilder _response = new();
    private GenerationState _state;
    private AiFailure? _failure;
    private bool _dirty;
    private bool _disposed;
    private Task? _generation;

    public GenerationSession(IAiProvider provider, AiRequest request, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Prompt);
        _provider = provider;
        _request = request;
        _timer = (clock ?? TimeProvider.System).CreateTimer(_ => Publish(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public string Prompt => _request.Prompt;
    public AiModel Model => _request.Model;
    public event Action? Changed;
    public (GenerationState State, string Response, AiFailure? Failure) Snapshot()
    {
        lock (_gate) return (_state, _response.ToString(), _failure);
    }

    public Task StartAsync()
    {
        lock (_gate)
        {
            if (_disposed || _state == GenerationState.Cancelled) return Task.CompletedTask;
            return _generation ??= Task.Run(GenerateAsync);
        }
    }

    private async Task GenerateAsync()
    {
        try
        {
            lock (_gate)
            {
                if (_disposed || _state == GenerationState.Cancelled) return;
                _state = GenerationState.Loading;
                _timer.Change(TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150));
            }
            Changed?.Invoke();
            await foreach (var update in _provider.GenerateAsync(_request, _cancellation.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_disposed || _state != GenerationState.Loading) return;
                    if (update.Delta is not null) { _response.Append(update.Delta); _dirty = true; }
                }
                if (update.IsTerminal)
                {
                    Finish(update.Completed ? GenerationState.Completed : GenerationState.Failed, update.Failure);
                    return;
                }
            }
            Finish(GenerationState.Failed, new(AiFailureKind.Disconnected));
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { Finish(GenerationState.Cancelled); }
        catch (AiException ex) { Finish(GenerationState.Failed, ex.Failure); }
        catch (Exception) { Finish(GenerationState.Failed, new(AiFailureKind.Unavailable)); }
        finally { lock (_gate) { if (_disposed) _cancellation.Dispose(); } }
    }

    private void Publish()
    {
        lock (_gate)
        {
            if (_disposed || _state != GenerationState.Loading || !_dirty) return;
            _dirty = false;
        }
        Changed?.Invoke();
    }

    private void Finish(GenerationState state, AiFailure? failure = null)
    {
        lock (_gate)
        {
            if (_disposed || _state != GenerationState.Loading) return;
            _state = state;
            _failure = failure;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        Changed?.Invoke();
    }

    public void Cancel()
    {
        lock (_gate)
        {
            if (_disposed || _state is not (GenerationState.Ready or GenerationState.Loading)) return;
            _state = GenerationState.Cancelled;
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _cancellation.Cancel();
        }
        Changed?.Invoke();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (_state is GenerationState.Ready or GenerationState.Loading) _state = GenerationState.Cancelled;
            Changed = null;
            _timer.Dispose();
            _cancellation.Cancel();
            if (_generation is null || _generation.IsCompleted) _cancellation.Dispose();
        }
    }
}
