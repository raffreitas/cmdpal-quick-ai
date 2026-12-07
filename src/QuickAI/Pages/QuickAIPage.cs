using System;
using System.Threading;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using QuickAI.Commands;
using QuickAI.Models;
using QuickAI.Services.Diagnostics;
using QuickAI.Services.Inference;

namespace QuickAI;

/// <summary>
/// The question box. Typing only prepares an <see cref="AnswerPage"/>; Enter opens it.
/// Recent completed answers are sent as hidden context, so a question typed after
/// going back from an answer continues the conversation.
/// </summary>
internal sealed partial class QuickAIPage : DynamicListPage, IDisposable
{
    private readonly object _gate = new();
    private readonly IAiProvider _provider;
    private readonly ModelCatalog _catalog;
    private readonly ConversationContext _context;
    private readonly IContentPage _settings;
    private readonly DiagnosticLog? _diagnostics;
    private AnswerPage? _prepared;
    private AnswerPage? _shown;
    private AiRequest? _preparedRequest;
    private long _preparedVersion = -1;
    private IListItem[] _items = [];
    private string _draft = string.Empty;
    private bool _disposed;

    public QuickAIPage(IAiProvider provider, ModelCatalog catalog, ConversationContext context, IContentPage settings,
        DiagnosticLog? diagnostics = null)
    {
        _provider = provider;
        _catalog = catalog;
        _context = context;
        _settings = settings;
        _diagnostics = diagnostics;
        Id = "QuickAI.Ask";
        Icon = UiResources.Logo;
        Title = "Quick AI";
        Name = "Open";
        PlaceholderText = "Ask AI anything…";
        _catalog.Changed += Refresh;
        _context.Changed += Refresh;
        Refresh();
    }

    public override IListItem[] GetItems() => Volatile.Read(ref _items);

    public override void UpdateSearchText(string oldSearch, string newSearch)
    {
        AnswerPage? previous;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _draft = newSearch;
            previous = _prepared;
            _prepared = null;
        }

        previous?.Dispose();
        Refresh();
    }

    private void Refresh()
    {
        bool loading;
        AnswerPage? replaced = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var catalog = _catalog.Snapshot;
            var history = _context.History;
            var continuing = history.Length > 0;
            var request = _catalog.Prepare(_draft, continuing ? history : null);
            if (request != _preparedRequest || catalog.Version != _preparedVersion || (_prepared is null && request is not null))
            {
                replaced = _prepared;
                _preparedRequest = request;
                _preparedVersion = catalog.Version;
                _prepared = request is null ? null
                    : new AnswerPage(_provider, _catalog, _context, request, _settings, Reset, OnAnswerOpened, _diagnostics);
            }

            loading = catalog.Loading;
            _items = [BuildItem(catalog, continuing)];
        }

        replaced?.Dispose();
        // SDK notifications can synchronously re-enter this page through COM.
        // Never hold the page lock while calling the host.
        IsLoading = loading;
        RaiseItemsChanged(1);
    }

    // Caller holds _gate.
    private ListItem BuildItem(CatalogSnapshot catalog, bool continuing)
    {
        var empty = string.IsNullOrWhiteSpace(_draft);
        var ready = catalog.Selected is not null;
        var openSettings = !empty && _prepared is null && catalog.RequiresSignIn;
        var title = openSettings ? "Open ChatGPT account settings"
            : !ready ? "ChatGPT connection"
            // After an answer the host keeps the previous question selected in the box; typing replaces it.
            : empty ? (continuing ? "Type a follow-up question" : "What would you like to ask?")
            : continuing ? "Ask follow-up" : "Ask AI";
        var icon = !ready ? (catalog.Loading ? Glyphs.Sync : Glyphs.Warning) : empty ? Glyphs.Chat : Glyphs.Send;

        IContextItem[] more = catalog.Failure?.CanManageUsage == true
            ? [new CommandContextItem(_settings), UiResources.ManageUsage()]
            : [new CommandContextItem(_settings)];
        if (continuing)
        {
            more = [new CommandContextItem(new AnonymousCommand(_context.Clear)
            {
                Name = "New conversation",
                Icon = new IconInfo(Glyphs.Add),
                Result = CommandResult.KeepOpen(),
            }), .. more];
        }

        if (ModelMenu.Build(_catalog) is { } model)
        {
            more = [model, .. more];
        }

        ICommand command = openSettings ? _settings : (ICommand?)_prepared ?? new NoOpCommand();
        return new ListItem(command)
        {
            Icon = new IconInfo(icon),
            Title = title,
            Subtitle = continuing && ready ? "Continuing conversation · " + catalog.Status : catalog.Status,
            MoreCommands = more,
        };
    }

    /// <summary>Once an answer is shown, detaches it from the draft and empties the box for a follow-up.</summary>
    private void OnAnswerOpened(AnswerPage page)
    {
        AnswerPage? previous;
        lock (_gate)
        {
            if (_disposed || !ReferenceEquals(_prepared, page))
            {
                return;
            }

            previous = _shown;
            _shown = page;
            _prepared = null;
            _preparedRequest = null;
        }

        previous?.Dispose();
        Reset();
    }

    private void Reset()
    {
        SearchText = string.Empty;
        OnPropertyChanged(nameof(SearchText));
    }

    public void Dispose()
    {
        _catalog.Changed -= Refresh;
        _context.Changed -= Refresh;
        AnswerPage? prepared;
        AnswerPage? shown;
        lock (_gate)
        {
            _disposed = true;
            prepared = _prepared;
            shown = _shown;
            _prepared = null;
            _shown = null;
        }

        prepared?.Dispose();
        shown?.Dispose();
    }
}
