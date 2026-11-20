using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;

namespace Signora.Core.CrossTenant;

/// <summary>
/// Recurring job, daily at 03:10 UTC (database-schema.md §4.1): deletes heartbeat samples older
/// than 30 days, across every organization.
/// </summary>
public sealed partial class PruneHeartbeats(SignoraDbContext db, TimeProvider time, ILogger<PruneHeartbeats> logger)
{
    public const string JobId = nameof(PruneHeartbeats);
    public const string Cron = "10 3 * * *";

    private static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    public async Task RunAsync(CancellationToken ct)
    {
        var cutoff = time.GetUtcNow() - Retention;

        var heartbeats = await db.DeviceHeartbeats.IgnoreQueryFilters([SignoraDbContext.TenantFilter])
            .Where(h => h.RecordedAt < cutoff)
            .ExecuteDeleteAsync(ct);

        LogPruned(logger, heartbeats);
    }

    [LoggerMessage(LogLevel.Information, "Pruned {Heartbeats} heartbeat samples")]
    private static partial void LogPruned(ILogger logger, int heartbeats);
}
