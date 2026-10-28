using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using QuickAI.Services.Authentication;
using QuickAI.Services.Inference;

namespace QuickAI;

/// <summary>
/// The Adaptive Card shown in Extension settings, and the handler for its actions.
/// The card has three sections: Account, Model, and Usage &amp; troubleshooting.
/// </summary>
internal static class AccountSettingsContent
{
    public static string Build(AuthenticationSnapshot snapshot, CatalogSnapshot? catalog = null, string? diagnosticsDirectory = null)
    {
        var active = snapshot.Accounts.FirstOrDefault(x => x.IsActive);
        var ready = active?.State == AuthenticationState.Authorized && !snapshot.IsAuthenticating;
        var body = new List<JsonNode> { Section(AccountSection(snapshot, active, ready), first: true) };
        if (catalog is not null)
        {
            body.Add(Section(ModelSection(catalog, active, ready)));
        }

        body.Add(Section(SupportSection(diagnosticsDirectory)));
        return new JsonObject
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.5",
            ["body"] = new JsonArray([.. body]),
        }.ToJsonString();
    }

    // Who is connected, and only the actions that apply to that state.
    private static List<JsonNode> AccountSection(AuthenticationSnapshot snapshot, AccountSummary? active, bool ready)
    {
        var items = new List<JsonNode> { Heading("Account") };
        if (active is null)
        {
            items.Add(Text("Not signed in.", subtle: true));
        }
        else
        {
            items.Add(Text(active.Label));
            items.Add(ready
                ? Text("Connected · questions use your ChatGPT plan; limits apply.", subtle: true)
                : Text(Capitalize(StateLabel(active.State)), attention: active.State != AuthenticationState.Authorized));
        }

        // Routine confirmations repeat the status line; the message is shown only when something needs attention.
        if (!ready)
        {
            items.Add(Text(snapshot.Message, subtle: true));
        }

        if (snapshot.ShowWelcome)
        {
            items.Add(Text("You're using your ChatGPT plan. Explicit questions use the active account's plan, subject to account and workspace limits."));
            items.Add(Actions(Submit("Got it", "acknowledge")));
        }

        if (snapshot.IsAuthenticating)
        {
            items.Add(Actions(Submit("Cancel sign-in", "cancel")));
        }
        else if (active is null)
        {
            items.Add(Actions(Submit("Continue with ChatGPT", "add")));
        }
        else
        {
            items.Add(Actions([.. AccountActions(active)]));
        }

        if (snapshot.Accounts.Length > 1 && !snapshot.IsAuthenticating)
        {
            items.Add(Choices("selectedAccount", "Switch account or workspace", active?.Id ?? snapshot.Accounts[0].Id,
                snapshot.Accounts.Select(saved => (saved.Label + StateSuffix(saved.State), saved.Id))));
            items.Add(Actions(Submit("Use selected account", "select")));
        }

        return items;
    }

    private static IEnumerable<JsonNode> AccountActions(AccountSummary active)
    {
        if (active.State is AuthenticationState.SignedOut or AuthenticationState.Expired or AuthenticationState.Failed)
        {
            yield return Submit("Sign in again", "signin", active.Id);
        }

        if (active.State == AuthenticationState.PlanNotAuthorized)
        {
            yield return Submit("Enable ChatGPT plan use", "consent", active.Id);
        }

        yield return Submit("Add account", "add");
        if (active.State != AuthenticationState.SignedOut)
        {
            yield return Submit("Sign out", "signout", active.Id);
        }
    }

    private static List<JsonNode> ModelSection(CatalogSnapshot catalog, AccountSummary? active, bool ready)
    {
        var items = new List<JsonNode> { Heading("Model") };
        if (catalog.Models.Length > 0 && catalog.AccountId == active?.Id && ready)
        {
            items.Add(Choices("selectedModel", "Model for new questions", catalog.Selected?.Id,
                catalog.Models.Select(model => (model.DisplayName, model.Id))));
            // The account and version guard a stale form against changing another account's choice.
            var apply = new JsonObject
            {
                ["type"] = "Action.Submit",
                ["title"] = "Use selected model",
                ["data"] = new JsonObject { ["action"] = "model", ["accountId"] = catalog.AccountId, ["sessionVersion"] = catalog.Version },
            };
            items.Add(Actions(apply, Submit("Refresh models", "models")));
            items.Add(Text("You can also switch models from the actions menu (Ctrl+K) while asking.", subtle: true));
            return items;
        }

        items.Add(Text(catalog.Loading ? "Loading models…" : catalog.Failure?.Message ??
            (catalog.AccountId is null ? "Sign in and enable ChatGPT plan use to choose a model." : "No visible models are available."),
            subtle: true));
        if (catalog.AccountId is not null && !catalog.Loading)
        {
            items.Add(Actions(Submit("Refresh models", "models")));
        }

        return items;
    }

    private static List<JsonNode> SupportSection(string? diagnosticsDirectory)
    {
        var manageUsage = new JsonObject { ["type"] = "Action.OpenUrl", ["title"] = "Manage usage in ChatGPT", ["url"] = UiResources.ManageUsageUrl };
        var items = new List<JsonNode>
        {
            Heading("Usage & troubleshooting"),
            Actions(manageUsage, Submit("Refresh session status", "refresh")),
        };
        if (diagnosticsDirectory is not null)
        {
            items.Add(Actions(Submit("Open diagnostic logs", "logs")));
            items.Add(Text("Logs contain only operation stages, HTTP status and failure categories, never questions, answers or credentials.", subtle: true));
        }

        return items;
    }

    public static async Task SubmitAsync(IAuthenticationService authentication, string inputs, string data, ModelCatalog? catalog = null, Action? openLogs = null)
    {
        try
        {
            using var inputDocument = JsonDocument.Parse(inputs);
            using var dataDocument = JsonDocument.Parse(data);
            var input = inputDocument.RootElement;
            var payload = dataDocument.RootElement;
            if (input.ValueKind != JsonValueKind.Object || payload.ValueKind != JsonValueKind.Object ||
                !payload.TryGetProperty("action", out var action) || action.ValueKind != JsonValueKind.String)
            {
                return;
            }

            switch (action.GetString())
            {
                case "logs": openLogs?.Invoke(); return;
                case "models": catalog?.Reload(); return;
                case "model":
                    if (catalog is not null && input.TryGetProperty("selectedModel", out var model) && model.ValueKind == JsonValueKind.String &&
                        payload.TryGetProperty("accountId", out var accountId) && accountId.ValueKind == JsonValueKind.String &&
                        payload.TryGetProperty("sessionVersion", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt64(out var expectedVersion))
                        catalog.Select(model.GetString()!, accountId.GetString(), expectedVersion);
                    return;
                case "add": await authentication.SignInAsync().ConfigureAwait(false); return;
                case "refresh": await authentication.InitializeAsync().ConfigureAwait(false); return;
                case "cancel": authentication.CancelSignIn(); return;
                case "acknowledge": await authentication.AcknowledgeWelcomeAsync().ConfigureAwait(false); return;
            }

            // Account actions carry their target; the switch dropdown supplies it for "select".
            if (!(payload.TryGetProperty("accountId", out var selection) && selection.ValueKind == JsonValueKind.String) &&
                !(input.TryGetProperty("selectedAccount", out selection) && selection.ValueKind == JsonValueKind.String))
            {
                return;
            }

            var account = authentication.Snapshot.Accounts.FirstOrDefault(x => x.Id == selection.GetString());
            if (account is null)
            {
                return;
            }

            switch (action.GetString())
            {
                case "select":
                    if (account.State is AuthenticationState.SignedOut or AuthenticationState.Expired)
                    {
                        await authentication.SignInAsync(account.Id).ConfigureAwait(false);
                    }
                    else
                    {
                        await authentication.SelectAsync(account.Id).ConfigureAwait(false);
                    }

                    break;
                case "signin": await authentication.SignInAsync(account.Id).ConfigureAwait(false); break;
                case "consent": await authentication.SignInAsync(account.Id, requestConsent: true).ConfigureAwait(false); break;
                case "signout": await authentication.SignOutAsync(account.Id).ConfigureAwait(false); break;
            }
        }
        catch (JsonException)
        {
            // Malformed form data must not trigger an account operation.
        }
    }

    private static JsonObject Heading(string text) =>
        new() { ["type"] = "TextBlock", ["text"] = text, ["weight"] = "bolder", ["size"] = "medium", ["wrap"] = true };

    private static JsonObject Text(string text, bool subtle = false, bool attention = false)
    {
        var block = new JsonObject { ["type"] = "TextBlock", ["text"] = text, ["wrap"] = true };
        if (subtle)
        {
            block["isSubtle"] = true;
        }

        if (attention)
        {
            block["color"] = "attention";
        }

        return block;
    }

    private static JsonObject Choices(string id, string label, string? value, IEnumerable<(string Title, string Value)> choices) => new()
    {
        ["type"] = "Input.ChoiceSet",
        ["id"] = id,
        ["label"] = label,
        ["style"] = "compact",
        ["value"] = value,
        ["choices"] = new JsonArray([.. choices.Select(choice => (JsonNode)new JsonObject { ["title"] = choice.Title, ["value"] = choice.Value })]),
    };

    private static JsonObject Section(List<JsonNode> items, bool first = false)
    {
        var container = new JsonObject { ["type"] = "Container", ["items"] = new JsonArray([.. items]) };
        if (!first)
        {
            container["separator"] = true;
            container["spacing"] = "large";
        }

        return container;
    }

    private static JsonObject Submit(string title, string action, string? accountId = null)
    {
        var data = new JsonObject { ["action"] = action };
        if (accountId is not null)
        {
            data["accountId"] = accountId;
        }

        return new JsonObject { ["type"] = "Action.Submit", ["title"] = title, ["data"] = data };
    }

    private static JsonObject Actions(params JsonNode[] actions) => new() { ["type"] = "ActionSet", ["actions"] = new JsonArray(actions) };

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static string StateSuffix(AuthenticationState state) => state == AuthenticationState.Authorized ? "" : " (" + StateLabel(state) + ")";

    private static string StateLabel(AuthenticationState state) => state switch
    {
        AuthenticationState.Authorized => "plan use authorized",
        AuthenticationState.PlanNotAuthorized => "plan use not authorized",
        AuthenticationState.Expired => "session expired",
        AuthenticationState.Failed => "connection failed",
        _ => "signed out",
    };
}
