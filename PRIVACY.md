# Privacy

Quick AI is an independent open-source project, not an official Microsoft or OpenAI product.

## Questions and responses

- Questions and responses are held in process memory with no persisted conversation history. Pressing Enter on Ask AI, **Ask follow-up** or the **Ask Quick AI** root-search fallback sends the question and selected model to OpenAI through `POST https://api.openai.com/v1/responses`, using the active account's OAuth credential, `store: false` and `stream: true`. Typing sends nothing.
- A question asked in Quick AI after a completed answer is a follow-up. It also resends up to the last ten completed question/answer pairs, so the model has context. Cancelled or failed answers are not included. This hidden context is held only in memory and expires after five minutes without a new answer. A root-search fallback question always starts a new conversation. OpenAI processing remains subject to its policies.
- No conversation content or tokens are logged. The extension adds no telemetry.
- The clipboard is written only when you choose **Copy response** or **Copy partial response**. Quick AI does not read the clipboard or capture other applications.
- **New question** and **New conversation** clear the follow-up context. Replacing a draft, opening a newer answer or unloading the extension invalidates pending generations; unloading also discards the context. Clearing memory is not a secure-erasure guarantee.
- Command Palette manages its own aliases, settings, navigation and recent command metadata. Quick AI does not control the host's storage or telemetry settings.
- Account actions in the native extension settings do not write to `settings.json`. Previously created ordinary settings files are left untouched. Credentials remain in the protected account vault; questions and responses are not stored there.

## ChatGPT authentication

- **Continue with ChatGPT** and **Add account** open your browser on `auth.openai.com`. You authenticate and consent directly with OpenAI; Quick AI never receives your password.
- Quick AI requests `openid profile email offline_access resource.invoke chatgpt.tokens.use.direct`. Granted permission authorizes eligible explicit requests using your ChatGPT plan, subject to OpenAI's account and workspace limits.
- OAuth uses PKCE, a random state and nonce for each attempt, and a temporary HTTP callback bound only to `127.0.0.1`. Authorization codes and callback data are used only to finish the pending attempt.
- Network requests go to OpenAI for code exchange, discovery, signature keys, session renewal, revocation, account-specific model retrieval and explicit inference. OpenAI receives normal network metadata and the OAuth fields required by its documented flow. The browser's own storage and OpenAI's processing are governed by their respective policies.
- A stable random host ID identifies this installation. It does not contain your email or Windows identity and is reused after sign-out and restart.
- Verified issuer/subject, display identity, registration client ID, access/refresh/ID tokens, scopes and expiry are stored in `Authentication/accounts.dpapi` under the extension's local settings directory. The active registration and initial plan-use acknowledgement are stored there too.
- The complete credential file is encrypted with Windows DPAPI `CurrentUser`. A lock file coordinates local processes; temporary credential files are also encrypted and replaced atomically. Tokens are not stored in the ordinary settings file. DPAPI does not protect against other software already running with equivalent access as your Windows user.
- The active session may renew when the extension starts, when selected, or when its status is refreshed. This does not submit a prompt. There is no continuous refresh timer for inactive accounts.
- **Sign out** immediately blocks new local use, attempts remote revocation and clears access, refresh and retained ID tokens. It keeps the registration mapping, identity label and host ID for later sign-in. If revocation cannot be confirmed, Quick AI displays a warning; disconnect the app in ChatGPT settings if necessary. Revocation does not delete the registered client.
- Logs and telemetry do not contain tokens, authorization URLs, callback contents or conversation content. Do not include the protected account file in bug reports, source control or support messages.
- Moving or deleting the local account directory removes saved registrations from Quick AI; it does not revoke sessions remotely. Sign out or disconnect in ChatGPT settings before manually removing local data.

## Local preferences and cancellation

The model picker (in Extension settings or **Change model** in the actions menu) saves only each registration ID and selected model slug in `model-preferences.json` under the extension settings directory, separately from the encrypted account vault. It contains no prompts, responses or tokens. Model catalogs are fetched on authorized account changes and explicit Refresh models; typing or changing the model never starts inference.

Cancellation closes the local connection and retains any partial response in memory. It does not promise remote cancellation or returned plan usage. Temporary network failures preserve credentials. Raw error bodies are never logged or shown.

## Displayed answers

Answers are rendered as Markdown inside Command Palette. Before display, raw HTML is neutralized and image syntax is disabled, so nothing in an answer, including text planted by a prompt injection, can make Command Palette fetch a remote URL on its own. Links are opened only if you click them. **Copy response** always copies the original, unmodified answer.

## Local diagnostics

Quick AI automatically writes bounded local diagnostic files in `Diagnostics/QuickAI.log` under the extension settings directory, keeping one previous file when the current file reaches about 256 KiB. They contain UTC timestamps, random per-request correlation IDs, fixed operation stages, HTTP status, elapsed time, response-format categories and safe failure categories. They exclude prompts, responses, account/model identifiers, tokens, raw headers, error bodies and exception messages. Diagnostics are not uploaded automatically. **Open diagnostic logs** in Extension settings opens the local folder. Deleting these log files does not sign you out or remove model preferences.
