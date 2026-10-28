using System.Linq;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using QuickAI.Models;
using QuickAI.Services.Inference;

namespace QuickAI.Commands;

/// <summary>Applies one model to the next question.</summary>
internal sealed partial class SelectModelCommand : InvokableCommand
{
    private readonly ModelCatalog _catalog;
    private readonly AiModel _model;
    private readonly string? _accountId;
    private readonly long _version;

    public SelectModelCommand(ModelCatalog catalog, AiModel model, CatalogSnapshot snapshot)
    {
        _catalog = catalog;
        _model = model;
        _accountId = snapshot.AccountId;
        _version = snapshot.Version;
        Name = model.DisplayName;
        if (snapshot.Selected == model)
        {
            Icon = new IconInfo(Glyphs.CheckMark);
        }
    }

    public override ICommandResult Invoke()
    {
        // The catalog ignores the selection if the account or session changed since the menu was built.
        if (_accountId is null)
        {
            return CommandResult.KeepOpen();
        }

        _catalog.Select(_model.Id, _accountId, _version);
        if (_catalog.Snapshot.Selected == _model)
        {
            new ToastStatusMessage(_model.DisplayName + " will answer the next question").Show();
        }

        return CommandResult.KeepOpen();
    }
}

internal static class ModelMenu
{
    /// <summary>The "Change model" submenu, or <c>null</c> while no models are available.</summary>
    public static CommandContextItem? Build(ModelCatalog catalog)
    {
        var snapshot = catalog.Snapshot;
        if (snapshot.Models.Length == 0)
        {
            return null;
        }

        return new CommandContextItem(new NoOpCommand { Name = "Change model", Icon = new IconInfo(Glyphs.Switch) })
        {
            Title = "Change model",
            Subtitle = snapshot.Selected?.DisplayName ?? "",
            MoreCommands = [.. snapshot.Models.Select(model => new CommandContextItem(new SelectModelCommand(catalog, model, snapshot)))],
        };
    }
}
