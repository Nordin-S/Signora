using Hangfire;
using Hangfire.States;
using Microsoft.Extensions.Logging;

namespace Signora.Core.Media;

/// <summary>
/// Keeps at most one <see cref="ProcessRotations"/> job waiting or running (infrastructure.md §4.2),
/// so a backlog never piles runs onto the <c>media</c> queue ahead of uploads. The id of the last
/// job enqueued is kept in a Hangfire hash; a new one is enqueued only when that job is neither
/// enqueued nor processing, under a Hangfire distributed lock, so two callers cannot both enqueue.
/// </summary>
public static partial class RotationScheduling
{
    private const string Hash = "signora:process-rotations";
    private const string Field = "job";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Enqueues <see cref="ProcessRotations"/> unless one is already enqueued or processing. A run
    /// enqueuing its successor passes its own job id as <paramref name="self"/>: its own processing
    /// state does not count. Failures are logged, not thrown: <see cref="ScheduleRotations"/> catches
    /// up within a minute. Returns whether it enqueued one.
    /// </summary>
    public static bool EnqueueOnce(IBackgroundJobClient jobs, string? self, ILogger logger)
    {
        try
        {
            var storage = (jobs as IBackgroundJobClientV2)?.Storage ?? JobStorage.Current;
            using var connection = storage.GetConnection();
            using (connection.AcquireDistributedLock(Hash, LockTimeout))
            {
                var current = connection.GetAllEntriesFromHash(Hash)?.GetValueOrDefault(Field);
                var state = current is not null && current != self ? connection.GetJobData(current)?.State : null;
                if (state == EnqueuedState.StateName || state == ProcessingState.StateName)
                {
                    return false;
                }

                var id = jobs.Enqueue<ProcessRotations>(job => job.RunAsync(null, CancellationToken.None));
                connection.SetRangeInHash(Hash, [new KeyValuePair<string, string>(Field, id)]);
                return true;
            }
        }
        catch (Exception e)
        {
            LogEnqueueFailed(logger, e);
            return false;
        }
    }

    [LoggerMessage(LogLevel.Error, "Enqueueing ProcessRotations failed; ScheduleRotations catches up")]
    private static partial void LogEnqueueFailed(ILogger logger, Exception exception);
}
