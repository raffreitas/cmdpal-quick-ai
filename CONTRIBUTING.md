# Contributing to Quick AI

## Development requirements

- Windows 11 with PowerToys and Command Palette enabled
- The .NET 10 SDK specified in [global.json](global.json)
- Visual Studio with the workloads and Windows SDK listed in [.vsconfig](.vsconfig)
- Windows Developer Mode for local deployment
- PowerShell 7 for the packaging scripts

The [CI workflow](https://github.com/raffreitas/cmdpal-quick-ai/actions/workflows/ci.yml) runs the builds on a Windows runner with the SDK already installed.

## Build and test

```powershell
dotnet build QuickAI.slnx -c Release -p:Platform=x64 -warnaserror -warnnotaserror:IL2104
dotnet test tests/QuickAI.UnitTests/QuickAI.UnitTests.csproj -c Release -p:Platform=x64 --no-build
dotnet build QuickAI.slnx -c Release -p:Platform=ARM64 -warnaserror -warnnotaserror:IL2104
```

The MSTest project compiles the production sources directly. It uses real Command Palette SDK pages, DPAPI, a loopback listener, and signed test tokens. OpenAI HTTP calls are simulated. One storage test starts a second test process to verify the cross-process file lock.

## Deploy locally

1. Open `QuickAI.slnx` in Visual Studio and select **QuickAI**, **Debug**, and your architecture (**x64** or **ARM64**).
2. Choose **Build → Deploy Solution** to register the extension.
3. In Command Palette, run **Reload → Reload Command Palette extensions**.
4. Search for **Quick AI**.

If Visual Studio asks for a signing certificate, use the publisher subject from [Package.appxmanifest](src/QuickAI/Package.appxmanifest). Keep private keys out of Git.

To test on a second x64 PC, run `pwsh -File build/Build-LocalPackage.ps1` and follow the printed instructions to copy and install the package with its test certificate.

### Manual checklist

- [ ] With a fresh account session, type a question, open account settings, sign in, and return to the question before sending it.
- [ ] Ask from the root search, watch the answer stream, and copy it with Enter.
- [ ] Ask a follow-up that depends on the previous answer.
- [ ] Change the model from Ctrl+K and verify the next answer uses it.
- [ ] Cancel while streaming and copy the partial answer.
- [ ] Restart Command Palette and confirm the account session is restored.
- [ ] Sign out and confirm a new question leads back to account settings.

## Release through the Microsoft Store

1. Reserve the app in Partner Center. Copy the package name, publisher subject, and publisher display name from **Product identity** into [Package.appxmanifest](src/QuickAI/Package.appxmanifest) before tagging the first Store release.
2. Run [Package MSIX](https://github.com/raffreitas/cmdpal-quick-ai/actions/workflows/package.yml) manually with the intended tag to verify the bundle. The same workflow runs on pull requests that change the packaging configuration, using `v0.1.0` as the test version. It runs CI and uploads the unsigned x64 and ARM64 bundle as the `quickai-store-bundle` artifact. The Windows package version is `(X+1).Y.Z.0` for tag `vX.Y.Z`. For example, `v0.1.0` becomes `1.1.0.0`, keeping the first component positive and reserving the fourth for the Store. [Microsoft Store package requirements](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements#package-version-numbering)
3. Push the final version tag after the identity and package are validated. Download the bundle from the tag's run and upload it to Partner Center. The workflow also generates a GitHub release draft with notes. Add [the privacy policy](https://github.com/raffreitas/cmdpal-quick-ai/blob/main/PRIVACY.md) to the listing and tell reviewers to install PowerToys, enable Command Palette, open Quick AI, and complete ChatGPT sign-in.
4. On clean Windows installs, verify extension discovery, sign-in with a fresh account, the first streamed answer, copying, and uninstall. Verify ARM64 on an ARM64 device. For updates, install the previous build under the same package identity first and check that the update opens successfully. For the demo, record the first question, streaming, and copying in about 15–20 seconds with account details off-screen, then add the clip to the README.
5. After approval and an install from the live Store listing, publish the GitHub release notes, add the Store install link to the README, and request inclusion in the [Command Palette Extension Gallery](https://learn.microsoft.com/windows/powertoys/command-palette/extension-gallery).

## Project structure

| Path | Responsibility |
| --- | --- |
| `src/QuickAI/Pages` | Question box, answer page, and settings |
| `src/QuickAI/Commands` | Root search, model menu, and copy |
| `src/QuickAI/Services` | Authentication, inference, DPAPI storage, and local diagnostics |
| `tests/QuickAI.UnitTests` | MSTest suite and test doubles |
| `build/Generate-Assets.ps1` | Regenerates package icons from the source image |
