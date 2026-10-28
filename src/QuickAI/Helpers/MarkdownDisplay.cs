using System;
using System.Text;

namespace QuickAI;

/// <summary>
/// Prepares model output for the host's Markdown renderer. Display only: Copy always
/// uses the original response.
/// </summary>
internal static class MarkdownDisplay
{
    // Zero-width space: invisible, but breaks the syntax it is inserted into.
    private const char Breaker = '​';

    /// <summary>
    /// Outside fenced code blocks:
    /// <list type="bullet">
    /// <item>'&lt;' is followed by a zero-width space so generics such as <c>Span&lt;T&gt;</c>
    /// are not parsed (and dropped) as HTML tags;</item>
    /// <item>image syntax <c>![alt](url)</c> is broken so the renderer never fetches a remote
    /// URL chosen by the model, a known data-exfiltration vector for prompt injection.</item>
    /// </list>
    /// Line endings are normalized to LF; CRLF otherwise renders as two breaks.
    /// </summary>
    public static string Prepare(string markdown)
    {
        var builder = new StringBuilder(markdown.Length);
        var fenced = false;
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                builder.Append('\n');
            }

            var line = lines[i];
            if (IsFence(line))
            {
                fenced = !fenced;
                builder.Append(line);
            }
            else if (fenced)
            {
                builder.Append(line);
            }
            else
            {
                builder.Append(line
                    .Replace("<", "<" + Breaker, StringComparison.Ordinal)
                    .Replace("![", "!" + Breaker + "[", StringComparison.Ordinal));
            }
        }

        return builder.ToString();
    }

    /// <summary>Collapses text into one line, for use as a Markdown heading.</summary>
    public static string SingleLine(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    // A code fence opens with ``` or ~~~, indented by at most three spaces.
    private static bool IsFence(string line)
    {
        var trimmed = line.TrimStart(' ');
        return line.Length - trimmed.Length <= 3 &&
            (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal));
    }
}
