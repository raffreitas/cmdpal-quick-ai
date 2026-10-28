using System;
using System.Threading.Tasks;
using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using QuickAI.Services.Authentication;
using QuickAI.Services.Inference;
using QuickAI.Services.Diagnostics;

namespace QuickAI;

internal sealed partial class ExtensionSettingsPage : ContentPage, IDisposable
{
    private readonly IAuthenticationService _authentication;
    private readonly AccountSettingsForm _form;
    private readonly ModelCatalog _catalog;
    private readonly DiagnosticLog? _diagnostics;

    public ExtensionSettingsPage(IAuthenticationService authentication, ModelCatalog catalog, DiagnosticLog? diagnostics = null)
    {
        _authentication = authentication;
        _catalog = catalog;
        _diagnostics = diagnostics;
        _form = new AccountSettingsForm(authentication, catalog, diagnostics);
        Id = "QuickAI.Settings";
        Name = "Settings";
        Title = "Quick AI settings";
        Icon = new IconInfo(Glyphs.Settings);
        _authentication.Changed += Refresh;
        _catalog.Changed += Refresh;
        Refresh();
    }

    public override IContent[] GetContent() => [_form];

    private void Refresh()
    {
        _form.TemplateJson = AccountSettingsContent.Build(_authentication.Snapshot, _catalog.Snapshot, _diagnostics?.DirectoryPath);
        RaiseItemsChanged();
    }

    public void Dispose()
    {
        _authentication.Changed -= Refresh;
        _catalog.Changed -= Refresh;
    }
}

internal sealed partial class AccountSettingsForm(IAuthenticationService authentication, ModelCatalog catalog, DiagnosticLog? diagnostics) : FormContent
{
    public override ICommandResult SubmitForm(string inputs, string data)
    {
        _ = Task.Run(() => AccountSettingsContent.SubmitAsync(authentication, inputs, data, catalog, () =>
        {
            if (diagnostics is null) return;
            diagnostics.Write(DiagnosticEvent.LogsOpened);
            new OpenFileCommand(diagnostics.DirectoryPath).Invoke();
        }));
        return CommandResult.KeepOpen();
    }

    public override ICommandResult SubmitForm(string payload) => SubmitForm(payload, payload);
}
