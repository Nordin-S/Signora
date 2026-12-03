using Hangfire;
using Signora.Core.CrossTenant;
using Signora.Core.Media;

namespace Signora.Worker;

/// <summary>
/// Registers the recurring jobs (database-schema.md §4.1) once the database answers. It runs in
/// the background with a capped backoff, so a database that is down or slow at startup is logged
/// and retried instead of crashing the worker. Recurring schedules are UTC.
/// </summary>
internal sealed partial class RecurringJobRegistration(IServiceProvider services, ILogger<RecurringJobRegistration> logger) : BackgroundService
{
    /// <summary>The maintenance jobs' queue (infrastructure.md §4.2).</summary>
    private const string Queue = "maintenance";

    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Leave host startup before the first, possibly slow, database call.
        await Task.Yield();
        var retry = FirstRetry;
        while (true)
        {
            try
            {
                // Hangfire runs each job in its own DI scope, so a job gets its own DbContext.
                var recurring = services.GetRequiredService<IRecurringJobManager>();
                recurring.AddOrUpdate<PruneAuthArtifacts>(PruneAuthArtifacts.JobId, Queue, job => job.RunAsync(CancellationToken.None), PruneAuthArtifacts.Cron);
                recurring.AddOrUpdate<ExpireCommands>(ExpireCommands.JobId, Queue, job => job.RunAsync(CancellationToken.None), ExpireCommands.Cron);
                recurring.AddOrUpdate<PruneHeartbeats>(PruneHeartbeats.JobId, Queue, job => job.RunAsync(CancellationToken.None), PruneHeartbeats.Cron);
                recurring.AddOrUpdate<PartitionMaintenance>(PartitionMaintenance.JobId, Queue, job => job.RunAsync(CancellationToken.None), PartitionMaintenance.Cron);
                recurring.AddOrUpdate<PurgeStaleUploads>(PurgeStaleUploads.JobId, Queue, job => job.RunAsync(CancellationToken.None), PurgeStaleUploads.Cron);
                // Enqueues ProcessRotations on the media queue when rows wait (infrastructure.md §4.2).
                recurring.AddOrUpdate<ScheduleRotations>(ScheduleRotations.JobId, Queue, job => job.RunAsync(CancellationToken.None), ScheduleRotations.Cron);
                LogRegistered(logger);
                return;
            }
            catch (Exception exception)
            {
                if (stoppingToken.IsCancellationRequested)
                {
                    return;
                }

                LogFailed(logger, exception, retry);
                await Task.Delay(retry, stoppingToken);
                retry = TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, MaxRetry.Ticks));
            }
        }
    }

    [LoggerMessage(LogLevel.Information, "Recurring jobs registered")]
    private static partial void LogRegistered(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "Registering recurring jobs failed; retrying in {Retry}")]
    private static partial void LogFailed(ILogger logger, Exception exception, TimeSpan retry);
}
