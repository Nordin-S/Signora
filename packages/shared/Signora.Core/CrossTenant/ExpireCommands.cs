using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;
using Signora.Core.Devices;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Recurring job, hourly (database-schema.md §4.1): <c>pending</c> and <c>delivered</c> commands
/// become <c>expired</c> once their <c>expires_at</c> has passed, across every organization. The
/// update re-checks the status while it locks each row, so a result that arrives meanwhile wins. It also deletes
/// <c>device_log_upload</c> rows older than <see cref="DeviceLogUpload.Retention"/>.
/// </summary>
public sealed partial class ExpireCommands(SignoraDbContext db, TimeProvider time, ILogger<ExpireCommands> logger)
{
    public const string JobId = nameof(ExpireCommands);
    public const string Cron = "15 * * * *";

    public async Task RunAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();

        // SKIP LOCKED, in id order: the job never waits for a row a check-in or a revoke holds (the next hour gets it),
        // so it cannot be part of a lock cycle (database-schema.md §4.2, lock order).
        var expired = await db.Database.ExecuteSqlAsync($"""
            UPDATE device_command SET status = 'expired', completed_at = {now}
            WHERE id IN (
              SELECT id FROM device_command
              WHERE status IN ('pending', 'delivered') AND expires_at <= {now}
              ORDER BY id FOR UPDATE SKIP LOCKED)
            """, ct);

        // The bundles' objects expire with the bucket's lifecycle rule; their rows go with them.
        var cutoff = now - DeviceLogUpload.Retention;
        var pruned = await db.DeviceLogUploads.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .Where(u => u.CreatedAt < cutoff)
            .ExecuteDeleteAsync(ct);

        LogExpired(logger, expired, pruned);
    }

    [LoggerMessage(LogLevel.Information, "Expired {Commands} unanswered commands and pruned {Logs} old log bundle rows")]
    private static partial void LogExpired(ILogger logger, int commands, int logs);
}
