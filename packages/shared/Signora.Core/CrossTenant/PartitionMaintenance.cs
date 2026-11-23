using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Recurring job, daily at 03:20 UTC (database-schema.md §4.1): keeps the <c>playback_event</c> partitions of
/// this month and the next 2 months, drops the partitions that end 13 months ago or earlier, and deletes the
/// default partition's rows received that long ago. The work is the database function
/// <c>playback_event_maintain</c> (migration <c>PlaybackEvents</c>), because the worker's role may not create or drop tables.
/// The function is idempotent, and overlapping runs take turns (an advisory lock), so a second run changes nothing.
/// </summary>
public sealed partial class PartitionMaintenance(SignoraDbContext db, TimeProvider time, ILogger<PartitionMaintenance> logger)
{
    public const string JobId = nameof(PartitionMaintenance);
    public const string Cron = "20 3 * * *";

    public const int MonthsAhead = 2;
    public const int RetentionMonths = 13;

    public async Task RunAsync(CancellationToken ct) => await MaintainAsync(ct);

    /// <summary>The same run, with its counts (for tests).</summary>
    public async Task<MaintenanceResult> MaintainAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var result = (await db.Database
            .SqlQuery<MaintenanceResult>($"""SELECT created AS "Created", dropped AS "Dropped", deleted AS "Deleted" FROM playback_event_maintain({now}, {MonthsAhead}, {RetentionMonths})""")
            .ToListAsync(ct)).Single();
        LogMaintained(logger, result.Created, result.Dropped, result.Deleted);
        return result;
    }

    [LoggerMessage(LogLevel.Information, "Playback event partitions: {Created} created, {Dropped} dropped, {Deleted} default-partition rows deleted")]
    private static partial void LogMaintained(ILogger logger, int created, int dropped, long deleted);
}

public sealed record MaintenanceResult(int Created, int Dropped, long Deleted);
