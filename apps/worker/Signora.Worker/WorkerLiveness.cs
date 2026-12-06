using Hangfire;

namespace Signora.Worker;

/// <summary>
/// The worker's liveness signal (infrastructure.md §3, #225). It has no port, so the production
/// compose health check reads the age of a file instead: about every 30 s this service touches the file,
/// but only when Hangfire's own heartbeat is fresh for both servers of this process. A stuck or
/// disconnected Hangfire server, or a failing lookup, leaves the file alone, and it ages out.
/// </summary>
internal sealed partial class WorkerLiveness(JobStorage storage, TimeProvider time, string path, ILogger<WorkerLiveness> logger) : BackgroundService
{
    /// <summary>Server names (Hangfire adds its own suffix) are unique per process, so a stale row of an earlier run never counts.</summary>
    private static readonly string Prefix = $"signora-worker-{Guid.NewGuid():N}-";

    public static string MediaServerName { get; } = Prefix + "media";
    public static string MaintenanceServerName { get; } = Prefix + "maintenance";

    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    /// <summary>Hangfire servers beat every 30 s; one missed beat is tolerated.</summary>
    internal static readonly TimeSpan MaxHeartbeatAge = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first tick waits one interval, so the Hangfire servers have registered and a normal start logs no
        // warning. PeriodicTimer never overlaps ticks.
        using var timer = new PeriodicTimer(Interval, time);
        while (await WaitAsync(timer, stoppingToken))
        {
            Tick();
        }
    }

    internal void Tick()
    {
        try
        {
            if (IsFresh())
            {
                File.WriteAllBytes(path, []);   // creates the file, or moves its modification time
            }
            else
            {
                LogStale(logger);
            }
        }
        catch (Exception exception)
        {
            LogFailed(logger, exception);
        }
    }

    private bool IsFresh()
    {
        var now = time.GetUtcNow().UtcDateTime;
        var ownServers = storage.GetMonitoringApi().Servers().Where(server => server.Name.StartsWith(Prefix, StringComparison.Ordinal)).ToList();
        return ownServers.Count == 2 && ownServers.All(server => server.Heartbeat is { } beat && now - beat <= MaxHeartbeatAge);
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [LoggerMessage(LogLevel.Warning, "Hangfire server heartbeat is missing or stale; the liveness file is not touched")]
    private static partial void LogStale(ILogger logger);

    [LoggerMessage(LogLevel.Warning, "Checking the Hangfire server heartbeat failed; the liveness file is not touched")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
