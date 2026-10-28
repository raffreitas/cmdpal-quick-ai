using System;
using System.Diagnostics;

namespace QuickAI.Services.Authentication;

internal interface ISystemBrowser
{
    void Open(Uri uri);
}

internal sealed class SystemBrowser : ISystemBrowser
{
    public void Open(Uri uri)
    {
        if (uri.Scheme != "https" || uri.Host != "auth.openai.com" || uri.AbsolutePath != "/api/accounts/authorize")
        {
            throw new AuthenticationException("An untrusted sign-in URL was rejected.");
        }

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
