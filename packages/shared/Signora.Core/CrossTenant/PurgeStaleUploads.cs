using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Storage;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Recurring job, daily at 03:30 UTC (database-schema.md §4.1): assets still <c>uploading</c> 24 hours
/// after the upload started, in every organization and deleted or not, lose their original (if the
/// browser PUT one) and then their row. Nothing references them: an advertisement needs a ready asset.
/// </summary>
public sealed partial class PurgeStaleUploads(
    SignoraDbContext db, ObjectStorage storage, TimeProvider time, ILogger<PurgeStaleUploads> logger)
{
    public const string JobId = nameof(PurgeStaleUploads);
    public const string Cron = "30 3 * * *";

    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public async Task RunAsync(CancellationToken ct)
    {
        var cutoff = time.GetUtcNow() - Retention;
        var stale = await db.MediaAssets.IgnoreQueryFilters()
            .Where(a => a.Status == MediaAssetStatus.Uploading && a.CreatedAt < cutoff)
            .Select(a => new { a.Id, a.StorageKey })
            .ToListAsync(ct);

        var purged = 0;
        foreach (var asset in stale)
        {
            // The object first: a row without an object is harmless, an object without a row is lost.
            await storage.DeleteAsync(asset.StorageKey, ct);
            // Only if still uploading: an asset completed meanwhile keeps its row (its processing
            // then fails on the missing original, and the editor uploads it again).
            purged += await db.MediaAssets.IgnoreQueryFilters()
                .Where(a => a.Id == asset.Id && a.Status == MediaAssetStatus.Uploading)
                .ExecuteDeleteAsync(ct);
        }

        LogPurged(logger, purged);
    }

    [LoggerMessage(LogLevel.Information, "Purged {Assets} stale uploads")]
    private static partial void LogPurged(ILogger logger, int assets);
}
