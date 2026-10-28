using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using QuickAI.Commands;
using QuickAI.Models;
using QuickAI.Services.Diagnostics;
using QuickAI.Services.Inference;

namespace QuickAI;

/// <summary>
/// Full-width answer to one question. Follow-ups are typed back on the Quick AI page;
/// completed answers become hidden context there instead of a visible history.
/// </summary>
internal sealed partial class AnswerPage : ContentPage, IDisposable
{
    private const string BlockedMessage = "The active account or model changed. Go back to submit the question again.";

    private readonly GenerationSession _session;
    private readonly AiRequest _request;
    private readonly ModelCatalog _catalog;
    private readonly ConversationContext _context;
    private readonly IContentPage _settings;
    private readonly Action? _reset;
    private readonly Action<AnswerPage>? _opened;
    private readonly Func<bool> _canStart;
    private readonly DiagnosticLog? _diagnostics;
    private readonly MarkdownContent _content = new();
    private int _openedOnce;
    private int _recorded;
    private int _disposed;
    private volatile bool _blocked;

    /// <param name="reset">Clears the caller's draft on New question; without it, New question returns to the root search.</param>
    /// <param name="opened">Runs once, when the host first shows the page.</param>
    public AnswerPage(IAiProvider provider, ModelCatalog catalog, ConversationContext context, AiRequest request,
        IContentPage settings, Action? reset = null, Action<AnswerPage>? opened = null, DiagnosticLog? diagnostics = null)
    {
        _request = request;
        _catalog = catalog;
        _context = context;
        _settings = settings;
        _reset = reset;
        _opened = opened;
        _diagnostics = diagnostics;
        _session = new GenerationSession(provider, request);
        // The request may only start for the account, model and session it was prepared for.
        var version = catalog.Snapshot.Version;
        _canStart = () => catalog.Snapshot.Version == version && catalog.Prepare(request.Prompt) is { } current &&
            current.AccountId == request.AccountId && current.Model == request.Model;
        Id = "QuickAI.Response";
        Title = "Quick AI";
        Name = "Ask AI";
        Icon = UiResources.Logo;
        _session.Changed += Refresh;
        _catalog.Changed += Refresh;
        Refresh();
    }

    public static AnswerPage? TryCreate(IAiProvider provider, ModelCatalog catalog, ConversationContext context, string prompt,
        AiMessage[]? history, IContentPage settings, Action? reset = null, Action<AnswerPage>? opened = null,
        DiagnosticLog? diagnostics = null) =>
        catalog.Prepare(prompt, history) is { } request
            ? new(provider, catalog, context, request, settings, reset, opened, diagnostics)
            : null;

    public override IContent[] GetContent()
    {
        // The host reads content only after Enter/click. Later reads reuse the
        // session and never resubmit the request.
        if (Volatile.Read(ref _disposed) == 0 && Interlocked.CompareExchange(ref _openedOnce, 1, 0) == 0)
        {
            Start();
            _opened?.Invoke(this);
        }

        return [_content];
    }

    private void Start()
    {
        _diagnostics?.Write(DiagnosticEvent.ResponsePageOpened);
        if (_canStart())
        {
            _ = _session.StartAsync();
            return;
        }

        _diagnostics?.Write(DiagnosticEvent.GenerationBlocked, failure: AiFailureKind.Authentication);
        _blocked = true;
        _session.Cancel();
    }

    private void Refresh()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var (state, response, failure) = _session.Snapshot();
        if (state == GenerationState.Completed && Interlocked.Exchange(ref _recorded, 1) == 0)
        {
            _context.Record(_request.History, _request.Prompt, response);
        }

        var active = state is GenerationState.Ready or GenerationState.Loading;
        IsLoading = active && Volatile.Read(ref _openedOnce) != 0;
        _content.Body = Body(state, response, failure);
        Commands = BuildCommands(active, state, response, failure);
        RaiseItemsChanged();
    }

    private string Body(GenerationState state, string response, AiFailure? failure)
    {
        var status = _blocked ? BlockedMessage : state switch
        {
            GenerationState.Failed => failure?.Message ?? "Unable to complete the response.",
            GenerationState.Cancelled => "Generation cancelled locally. Remote processing or plan usage may still occur.",
            _ => "",
        };
        var answer = response.Length > 0 ? MarkdownDisplay.Prepare(response)
            : state is GenerationState.Ready or GenerationState.Loading ? "_Generating…_"
            : "";
        // The host renders block quotes as a bare indent, so the question is a heading.
        var question = "### " + MarkdownDisplay.Prepare(MarkdownDisplay.SingleLine(_request.Prompt)) + "\n\n";
        return question + answer + (status.Length == 0 ? "" : "\n\n---\n\n" + status);
    }

    // The first command is the Enter action: cancel while streaming, Manage usage when a plan
    // limit was hit (OpenAI's guidelines make it the primary action), otherwise copy.
    private ICommandContextItem[] BuildCommands(bool active, GenerationState state, string response, AiFailure? failure)
    {
        var commands = new List<ICommandContextItem>();
        if (failure?.CanManageUsage == true)
        {
            commands.Add(UiResources.ManageUsage());
        }

        if (active)
        {
            commands.Add(new CommandContextItem(new AnonymousCommand(_session.Cancel)
            {
                Name = "Cancel generation",
                Icon = new IconInfo(Glyphs.Cancel),
                Result = CommandResult.KeepOpen(),
            }));
        }

        if (response.Length > 0)
        {
            commands.Add(new CommandContextItem(new CopyResponseCommand(response, partial: state != GenerationState.Completed)));
        }

        if (failure?.Kind is AiFailureKind.Authentication or AiFailureKind.Authorization or AiFailureKind.AccountRestriction)
        {
            commands.Add(new CommandContextItem(_settings));
        }

        if (ModelMenu.Build(_catalog) is { } model)
        {
            commands.Add(model);
        }

        commands.Add(new CommandContextItem(new AnonymousCommand(NewQuestion)
        {
            Name = "New question",
            Icon = new IconInfo(Glyphs.Add),
            Result = _reset is null ? CommandResult.GoHome() : CommandResult.GoBack(),
        }));
        return [.. commands];
    }

    private void NewQuestion()
    {
        _context.Clear();
        _reset?.Invoke();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _session.Changed -= Refresh;
        _catalog.Changed -= Refresh;
        _session.Dispose();
    }
}
