// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.CommandPalette.Extensions;
using QuickAI.Services.Authentication;
using QuickAI.Services.Inference;
using QuickAI.Services.Diagnostics;

namespace QuickAI;

// ICommandSettings lets the host embed our native account form directly in
// Extensions > Quick AI. Credentials stay in the existing protected store.
internal sealed partial class SettingsManager : ICommandSettings, IDisposable
{
    private readonly ExtensionSettingsPage _page;

    public SettingsManager(IAuthenticationService authentication, ModelCatalog catalog, DiagnosticLog? diagnostics = null)
    {
        _page = new ExtensionSettingsPage(authentication, catalog, diagnostics);
    }

    public IContentPage SettingsPage => _page;

    public void Dispose() => _page.Dispose();
}
