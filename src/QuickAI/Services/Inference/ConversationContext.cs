using System;
using QuickAI.Models;

namespace QuickAI.Services.Inference;

// Hidden follow-up context: the completed question/answer pairs of the current
// conversation, kept in memory for a short idle window. Never persisted or shown.
internal sealed class ConversationContext(TimeProvider? clock = null)
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(5);
    private const int MaximumMessages = 20;
    private readonly object _gate = new();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private AiMessage[] _history = [];
    private DateTimeOffset _lastAnswer;

    public event Action? Changed;

    // The same array instance is returned until the context changes, so requests
    // prepared from it compare equal.
    public AiMessage[] History
    {
        get
        {
            lock (_gate)
            {
                if (_history.Length > 0 && _clock.GetUtcNow() - _lastAnswer > IdleLimit) _history = [];
                return _history;
            }
        }
    }

    // basis is the history the answer was generated with; a question asked
    // without history therefore starts a new conversation.
    public void Record(AiMessage[]? basis, string prompt, string response)
    {
        lock (_gate)
        {
            AiMessage[] history = [.. basis ?? [], new("user", prompt), new("assistant", response)];
            _history = history.Length > MaximumMessages ? history[^MaximumMessages..] : history;
            _lastAnswer = _clock.GetUtcNow();
        }
        Changed?.Invoke();
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_history.Length == 0) return;
            _history = [];
        }
        Changed?.Invoke();
    }
}
