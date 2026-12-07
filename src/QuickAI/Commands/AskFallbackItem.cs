using System;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using QuickAI.Services.Diagnostics;
using QuickAI.Services.Inference;

namespace QuickAI.Commands;

// Offers "Ask Quick AI: <query>" from the root search. Typing only prepares a
// page; generation starts when the user opens it with Enter. A root-search
// question always starts a new conversation; follow-ups continue in Quick AI.
internal sealed partial class AskFallbackItem : FallbackCommandItem, IDisposable
{
    private readonly object _gate = new();
    private readonly IAiProvider _provider;
    private readonly ModelCatalog _catalog;
    private readonly ConversationContext _context;
    private readonly IContentPage _settings;
    private readonly DiagnosticLog? _diagnostics;
    private AnswerPage? _page;
    private bool _disposed;

    public AskFallbackItem(IAiProvider provider, ModelCatalog catalog, ConversationContext context, IContentPage settings, DiagnosticLog? diagnostics = null)
        : base(new NoOpCommand(), "Ask Quick AI", "QuickAI.AskFallback")
    {
        _provider = provider;
        _catalog = catalog;
        _context = context;
        _settings = settings;
        _diagnostics = diagnostics;
        Icon = UiResources.Logo;
        Title = string.Empty;
    }

    public override void UpdateQuery(string query)
    {
        AnswerPage? previous;
        AnswerPage? page = null;
        lock (_gate)
        {
            if (_disposed) return;
            previous = _page;
            if (!string.IsNullOrWhiteSpace(query))
                page = AnswerPage.TryCreate(_provider, _catalog, _context, query, null, _settings, diagnostics: _diagnostics);
            _page = page;
        }
        previous?.Dispose();
        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var catalog = _catalog.Snapshot;
        var openSettings = hasQuery && page is null && catalog.RequiresSignIn;
        // An empty title hides the fallback item.
        Title = hasQuery ? "Ask Quick AI: " + query.Trim() : string.Empty;
        Subtitle = !hasQuery ? string.Empty : openSettings ? "Open ChatGPT account settings" : catalog.Status;
        Command = openSettings ? _settings : (ICommand?)page ?? new NoOpCommand();
    }

    public void Dispose()
    {
        AnswerPage? page;
        lock (_gate) { _disposed = true; page = _page; _page = null; }
        page?.Dispose();
    }
}
