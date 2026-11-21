using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Media;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Sees past the <see cref="SignoraDbContext.SoftDeleteFilter"/> filter only; the tenant filter
/// stays (database-schema.md §3, §4.2).
/// </summary>
public static class DeletedMedia
{
    /// <summary>
    /// True when the tenant's asset is soft-deleted or gone. <c>ProcessMediaAsset</c> uses it to
    /// tell a deleted asset from one a concurrent run already finished.
    /// </summary>
    public static async Task<bool> WasDeletedAsync(this DbSet<MediaAsset> assets, Guid assetId, CancellationToken ct)
    {
        var row = await assets.IgnoreQueryFilters([SignoraDbContext.SoftDeleteFilter])
            .Where(a => a.Id == assetId)
            .Select(a => new { a.DeletedAt })
            .SingleOrDefaultAsync(ct);
        return row is null || row.DeletedAt is not null;
    }
}
