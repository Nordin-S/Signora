using Hangfire;
using Microsoft.Extensions.Logging;
using Signora.Core.CrossTenant;
using Signora.Core.Data;

namespace Signora.Core.Media;

/// <summary>
/// Recurring job on the <c>maintenance</c> queue, every minute (infrastructure.md §4.2): requeues
/// expired claims, then enqueues one <see cref="ProcessRotations"/> if rows are queued and none is
/// already waiting or running. It renders nothing, so it is cheap to run every minute.
/// </summary>
[AutomaticRetry(Attempts = 0)]
public sealed partial class ScheduleRotations(
    SignoraDbContext db, IBackgroundJobClient jobs, TimeProvider time, ILogger<ScheduleRotations> logger)
{
    public const string JobId = nameof(ScheduleRotations);
    public const string Cron = "* * * * *";

    public async Task RunAsync(CancellationToken ct)
    {
        var requeued = await RotationClaims.RequeueExpiredAsync(db, time.GetUtcNow(), ct);
        if (requeued > 0)
        {
            LogRequeued(logger, requeued);
        }

        if (await RotationClaims.AnyQueuedAsync(db, ct))
        {
            RotationScheduling.EnqueueOnce(jobs, self: null, logger);
        }
    }

    [LoggerMessage(LogLevel.Information, "Requeued {Rows} rotated renditions whose claim expired")]
    private static partial void LogRequeued(ILogger logger, int rows);
}
