using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using QuickAI.Models;
using QuickAI.Services.Inference;

namespace QuickAI.UnitTests.TestDoubles;

internal static class TestRequests
{
    /// <summary>A prompt with leading/trailing spaces, accents, an emoji, a newline and a tab, which must reach the API unchanged.</summary>
    public const string UnusualPrompt = "  ação 🚀  \n x\t ";

    public static readonly AiModel Model = new("chosen-slug", "Display name");

    public static AiRequest For(string accountId, string prompt = UnusualPrompt) => new(accountId, Model, prompt);
}

internal static class Eventually
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Polls until <paramref name="condition"/> holds, failing the test after a timeout.</summary>
    public static async Task TrueAsync(Func<bool> condition, string? because = null)
    {
        var deadline = DateTime.UtcNow + DefaultTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail(because ?? "The condition was not reached in time.");
            }

            await Task.Delay(10);
        }
    }
}

internal static class TestExtensions
{
    /// <summary>Collects every update of one generation.</summary>
    public static async Task<AiUpdate[]> CollectAsync(this IAiProvider provider, AiRequest request, CancellationToken cancellationToken = default)
    {
        var updates = new List<AiUpdate>();
        await foreach (var update in provider.GenerateAsync(request, cancellationToken))
        {
            updates.Add(update);
        }

        return [.. updates];
    }

    /// <summary>Waits until the catalog finished loading for the current account.</summary>
    public static Task WaitUntilLoadedAsync(this ModelCatalog catalog) => Eventually.TrueAsync(() => !catalog.Snapshot.Loading);

    /// <summary>Waits until the catalog loaded and selected a model.</summary>
    public static Task WaitUntilReadyAsync(this ModelCatalog catalog) =>
        Eventually.TrueAsync(() => !catalog.Snapshot.Loading && catalog.Snapshot.Selected is not null);
}
