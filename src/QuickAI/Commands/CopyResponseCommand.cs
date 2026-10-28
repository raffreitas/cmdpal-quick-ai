using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;

namespace QuickAI.Commands;

internal sealed partial class CopyResponseCommand : InvokableCommand
{
    private readonly CopyTextCommand _copy;

    public CopyResponseCommand(string response, bool partial = false)
    {
        Name = partial ? "Copy partial response" : "Copy response";
        _copy = new CopyTextCommand(response) { Result = CommandResult.KeepOpen() };
        Icon = _copy.Icon;
    }

    public override ICommandResult Invoke()
    {
        _copy.Invoke();
        new ToastStatusMessage("Response copied to clipboard").Show();
        return CommandResult.KeepOpen();
    }
}
