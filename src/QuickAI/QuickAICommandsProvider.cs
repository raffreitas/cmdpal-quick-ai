// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.CommandPalette.Extensions;
using Microsoft.CommandPalette.Extensions.Toolkit;
using System;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using QuickAI.Services.Authentication;
using QuickAI.Services.Storage;
using QuickAI.Services.Inference;
using QuickAI.Services.Diagnostics;
using QuickAI.Commands;

namespace QuickAI;

public partial class QuickAICommandsProvider : CommandProvider, IDisposable
{
    private readonly ICommandItem[] _commands;
    private readonly SettingsManager _settingsManager;
    private readonly QuickAIPage _page;
    private readonly AskFallbackItem _fallback;
    private readonly AuthenticationService _authentication;
    private readonly ModelCatalog _catalog;
    private readonly HttpClient _inferenceHttp = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(30),
    }) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    public QuickAICommandsProvider()
    {
        var settingsPath = Utilities.BaseSettingsPath("QuickAI");
        var diagnostics = new DiagnosticLog(Path.Combine(settingsPath, "Diagnostics"));
        diagnostics.Write(DiagnosticEvent.ExtensionStarted);
        var directory = Path.Combine(settingsPath, "Authentication");
        _authentication = new AuthenticationService(new DpapiCredentialStore(directory),
            new OpenAiAuthenticationClient(_http, TimeProvider.System), new SystemBrowser(),
            () => new LoopbackCallbackListener(), TimeProvider.System);
        var provider = new OpenAiProvider(_inferenceHttp, _authentication, TimeProvider.System, diagnostics: diagnostics);
        _catalog = new ModelCatalog(provider, _authentication,
            new ModelPreferences(Path.Combine(Utilities.BaseSettingsPath("QuickAI"), "model-preferences.json")));
        _settingsManager = new SettingsManager(_authentication, _catalog, diagnostics);
        var context = new ConversationContext();
        _page = new QuickAIPage(provider, _catalog, context, _settingsManager.SettingsPage, diagnostics);
        _fallback = new AskFallbackItem(provider, _catalog, context, _settingsManager.SettingsPage, diagnostics);
        Id = "QuickAI";
        DisplayName = "Quick AI";
        Icon = UiResources.Logo;
        _commands = [
            new CommandItem(_page)
            {
                Title = DisplayName,
                MoreCommands = [new CommandContextItem(_settingsManager.SettingsPage)],
            },
        ];

        Settings = _settingsManager;
        _ = Task.Run(() => _authentication.InitializeAsync());
    }

    public override ICommandItem[] TopLevelCommands()
    {
        return _commands;
    }

    public override IFallbackCommandItem[] FallbackCommands() => [_fallback];

    public override ICommand? GetCommand(string id) =>
        id == _page.Id ? _page : id == _settingsManager.SettingsPage.Id ? _settingsManager.SettingsPage : null;

    public override void Dispose()
    {
        _fallback.Dispose();
        _page.Dispose();
        _catalog.Dispose();
        _settingsManager.Dispose();
        _authentication.Dispose();
        _http.Dispose();
        _inferenceHttp.Dispose();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}
