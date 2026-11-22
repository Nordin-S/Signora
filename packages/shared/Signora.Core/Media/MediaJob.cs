using System.Data.Common;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;

namespace Signora.Core.Media;

/// <summary>
/// What the media jobs (<see cref="ProcessMediaAsset"/>, <see cref="ProcessRotations"/>) share:
/// retries of transient storage and database errors (infrastructure.md §4.1), checksums, and the
/// per-run scratch directories.
/// </summary>
internal static partial class MediaJob
{
    /// <summary>Waits before each retry of a storage or database operation.</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    /// <summary>
    /// Runs a storage or database operation, retrying transient errors after each of
    /// <paramref name="delays"/>; the last error is thrown.
    /// </summary>
    public static async Task<T> RetryAsync<T>(
        Func<Task<T>> operation, IReadOnlyList<TimeSpan> delays, TimeProvider time, ILogger logger, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await operation();
            }
            catch (Exception e) when (attempt < delays.Count && (IsTransientStorage(e, ct) || IsTransientDatabase(e)))
            {
                LogRetrying(logger, e, attempt + 1, delays[attempt]);
                await Task.Delay(delays[attempt], time, ct);
            }
        }
    }

    /// <summary>
    /// Network-side storage errors: a 5xx or 429 from storage, a connection or HTTP failure, or an
    /// SDK timeout. A 4xx is not one, and neither is a local disk error (a full scratch volume),
    /// which fails the job as internal_error.
    /// </summary>
    public static bool IsTransientStorage(Exception e, CancellationToken ct)
    {
        for (var current = e; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case AmazonServiceException s:
                    return s.StatusCode is 0 or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError;
                case HttpRequestException or SocketException:
                    return true;
                case OperationCanceledException when current == e:
                    // An SDK or socket timeout, not our cancellation.
                    return !ct.IsCancellationRequested;
            }
        }

        return false;
    }

    /// <summary>A database error the provider marks transient (connection lost, server restarting).</summary>
    public static bool IsTransientDatabase(Exception e)
    {
        for (var current = e; current is not null; current = current.InnerException)
        {
            if (current is DbException { IsTransient: true })
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }

    /// <summary>
    /// <c>{ScratchPath}/{id}/{runId}</c>: a directory per run, so a duplicate run on the same item
    /// never wipes another's files. Returns it and its parent, for <see cref="DeleteScratch"/>.
    /// </summary>
    public static (string Run, string Parent) Scratch(MediaProcessingSettings settings, Guid id)
    {
        var parent = Path.Combine(settings.ScratchPath, id.ToString());
        return (Path.Combine(parent, Guid.CreateVersion7().ToString()), parent);
    }

    /// <summary>Deletes the run's directory, and its parent once empty (infrastructure.md §4.1 step 6).</summary>
    public static void DeleteScratch(string scratch, string parent, ILogger logger)
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogScratchLeft(logger, e, scratch);
        }

        try
        {
            // Only when empty: a concurrent run on the same item may still be using its own directory.
            Directory.Delete(parent);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [LoggerMessage(LogLevel.Warning, "Storage or I/O error, retry {Attempt} in {Delay}")]
    private static partial void LogRetrying(ILogger logger, Exception exception, int attempt, TimeSpan delay);

    [LoggerMessage(LogLevel.Warning, "Scratch directory {Path} could not be deleted")]
    private static partial void LogScratchLeft(ILogger logger, Exception exception, string path);

    [LoggerMessage(LogLevel.Information, "{Tool} failed: {Stderr}")]
    public static partial void LogToolOutput(ILogger logger, string tool, string stderr);
}
