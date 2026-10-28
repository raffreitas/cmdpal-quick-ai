using Microsoft.CommandPalette.Extensions.Toolkit;

namespace QuickAI;

/// <summary>Icons, links and shared commands used across pages.</summary>
internal static class UiResources
{
    public const string ManageUsageUrl = "https://chatgpt.com/#settings/Usage";

    public static IconInfo Logo => IconHelpers.FromRelativePath("Assets\\Square44x44Logo.scale-200.png");

    public static CommandContextItem ManageUsage() => new(new OpenUrlCommand(ManageUsageUrl) { Name = "Manage usage" });
}

/// <summary>Segoe Fluent Icons glyphs.</summary>
internal static class Glyphs
{
    public const string Chat = "";
    public const string Send = "";
    public const string Sync = "";
    public const string Warning = "";
    public const string Cancel = "";
    public const string Add = "";
    public const string CheckMark = "";
    public const string Switch = "";
    public const string Settings = "";
}
