<p align="center">
  <img src="src/QuickAI/Assets/Square150x150Logo.scale-200.png" width="160" alt="Quick AI icon: a blue chat bubble with a sparkle">
</p>

<h1 align="center">Quick AI<br>for Command Palette</h1>

<p align="center">
  Ask ChatGPT quick questions without leaving <a href="https://learn.microsoft.com/windows/powertoys/command-palette/overview">PowerToys Command Palette</a>.
</p>

---

Inspired by Raycast's Quick AI: sign in with your ChatGPT account, type a question, and read the answer without leaving the keyboard.

Quick AI is an independent open-source project. It is not an official Microsoft or OpenAI product.

## Features

- **Ask from anywhere.** Type in the Command Palette root search and choose **Ask Quick AI: …**, or open Quick AI (optionally with an `ai` alias).
- **Streaming answers.** The answer streams as Markdown, full width, below your question.
- **Keyboard first.** Enter copies a finished answer and cancels one that is still streaming.
- **Follow-ups.** Press Back/Escape and type again: recent answers are sent as context, so "and in Rust?" just works. Context is kept in memory only and expires after five idle minutes.
- **Change model on the fly.** Use **Change model** in the actions menu (Ctrl+K), or pick a default in settings.
- **Your ChatGPT plan.** Sign in with ChatGPT (OAuth + PKCE). No API key, client secret or backend service is involved.
- **Private by design.** Responses are requested with `store: false`. No conversation is persisted, and nothing is logged except anonymous operation stages. See [PRIVACY.md](PRIVACY.md).

## Usage

| Action | How |
| --- | --- |
| Ask a question | Type in the root search and choose **Ask Quick AI: …**, or open **Quick AI**, type, and press Enter |
| Copy the answer | Enter on a finished answer |
| Cancel | Enter while the answer is streaming |
| Ask a follow-up | Back/Escape, type the next question, Enter |
| Start over | **New question** (answer page) or **New conversation** (question box) |
| Change model | Ctrl+K → **Change model** |

Typing never sends anything; only Enter does. Requests count toward your ChatGPT plan and its limits. When a limit is reached, **Manage usage** opens your ChatGPT usage settings.

### `ai` alias

1. Open **Command Palette settings → Extensions → Quick AI**.
2. Set the **Alias** of the Quick AI command to `ai` and choose **Direct** activation.
3. Type `ai` in the root search to jump straight to the question box.

### Settings

Open **Command Palette settings → Extensions → Quick AI**. The settings page has three sections:

- **Account:** sign in with ChatGPT, add another account or workspace, switch between them, or sign out. Only the actions that apply to the current state are shown.
- **Model:** the default model for new questions, taken from your account's model list.
- **Usage & troubleshooting:** manage usage in ChatGPT, refresh the session, and open diagnostic logs.

## Security

- **Sign-in.** OAuth authorization code with PKCE (S256) and a fresh state and nonce per attempt. The redirect uses a one-time HTTP listener bound to `127.0.0.1`. The ID token's signature, issuer, audience, lifetime and nonce are verified. Only `https://auth.openai.com` endpoints are trusted, including those from discovery.
- **Credentials.** Tokens are encrypted with Windows DPAPI (current user) in `Authentication/accounts.dpapi`. Writes are atomic, and a cross-process lock covers token renewal.
- **Answers.** Model output is rendered as Markdown, with two protections:
  - raw HTML is neutralized;
  - image syntax is disabled, so a prompt-injected image URL can never be fetched.
- **Errors.** Error bodies and exception messages are never shown or logged.

## Requirements

- Windows 11 with PowerToys and Command Palette enabled
- .NET 10 SDK
- Visual Studio with the .NET desktop and Windows application development workloads (see `.vsconfig`)
- Windows Developer Mode, for local deployment

## Build and test

```powershell
dotnet build QuickAI.slnx -p:Platform=x64 -warnaserror
dotnet test tests/QuickAI.UnitTests/QuickAI.UnitTests.csproj -p:Platform=x64

dotnet build QuickAI.slnx -p:Platform=ARM64 -warnaserror
```

The MSTest project compiles the production sources directly, without the packaged COM server. Tests use real Command Palette SDK pages, real DPAPI, a real loopback listener and signed test tokens, with simulated HTTP. No OpenAI account or network access is needed. One storage test starts a second test process to verify the cross-process file lock.

## Deploy

1. Open `QuickAI.slnx`, select the **QuickAI** project, **Debug**, and your platform (**x64** or **ARM64**).
2. Choose **Build → Deploy Solution**. Building alone does not register the extension.
3. In Command Palette, run **Reload** → **Reload Command Palette extensions**.
4. Search for **Quick AI**.

If Visual Studio asks for a signing certificate, use one with subject `CN=raffreitas` (the manifest publisher). Keep certificates out of Git.

### Manual checklist

After deploying, verify the parts unit tests cannot cover:

- [ ] Sign in from settings, consent in the browser, and see the account as connected.
- [ ] Ask from the root search; the answer streams and Enter copies it.
- [ ] Ask a follow-up that depends on the previous answer.
- [ ] Change the model from Ctrl+K; the next answer uses it.
- [ ] Cancel while streaming; the partial answer remains copyable.
- [ ] Restart Command Palette; the session is restored without signing in again.
- [ ] Sign out; questions are blocked and settings offers sign-in.

## Troubleshooting

Open **Settings → Open diagnostic logs**. The folder holds `QuickAI.log` and `QuickAI.previous.log`; each is rotated at about 256 KiB. For packaged installs, the folder is `%LOCALAPPDATA%\Packages\QuickAI_w24s46bd4m3kj\LocalState\Diagnostics`.

Each line records a fixed event, a random operation ID, HTTP status, timing, response format and a failure category. Prompts, answers, account details, tokens and error bodies are never written. `HttpHeadersReceived status=200` only means a response arrived; a question succeeded only if `GenerationCompleted` follows.

## Project structure

```text
src/QuickAI/
  Pages/          Question box, answer page and settings page
  Commands/       Root-search fallback, model menu, copy
  Helpers/        Settings card, Markdown display, shared icons
  Services/
    Authentication/  OAuth sign-in, token renewal, sign-out
    Inference/       OpenAI provider, SSE reader, model catalog, conversation context
    Storage/         DPAPI credential vault
    Diagnostics/     Privacy-safe local log
tests/QuickAI.UnitTests/   MSTest suite mirroring the folders above, plus TestDoubles/
build/Generate-Assets.ps1  Regenerates package icons from Assets/Source/QuickAI.png
```

## Limitations

- Context is kept only for follow-ups in the current session; there is no saved history.
- Text only: no attachments, images, clipboard input or custom prompts.
- Cancelling closes the connection locally; it cannot guarantee that OpenAI stops processing or refunds plan usage.
- Local time limits: 30 s for response headers, 2 min without data, 10 min per answer.

## License

[MIT](LICENSE). The original Microsoft template copyright notices are preserved.
