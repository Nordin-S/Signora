using Hangfire;

namespace Signora.Core.Media;

[Queue("media")]
public sealed class ProcessMediaAsset
{
    // #68 implements the media pipeline (infrastructure.md §4.1); this is the seam the API enqueues.
    public Task RunAsync(Guid organizationId, Guid assetId, CancellationToken cancellationToken) =>
        throw new NotImplementedException("#68");
}
