using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using QuickAI.Models;

namespace QuickAI.Services.Inference;

internal interface IAiProvider
{
    Task<AiModel[]> GetModelsAsync(string accountId, CancellationToken cancellationToken);
    IAsyncEnumerable<AiUpdate> GenerateAsync(AiRequest request, CancellationToken cancellationToken);
}
