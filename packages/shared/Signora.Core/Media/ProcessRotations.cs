using System.Net;
using Amazon.S3;
using Hangfire;
using Hangfire.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Storage;
using Signora.Core.Tenancy;

namespace Signora.Core.Media;

/// <summary>
/// Worker job on the <c>media</c> queue (D26, infrastructure.md §4.2). At most one is waiting or
/// running (<see cref="RotationScheduling"/>): enqueued by <see cref="ScheduleRotations"/> every
/// minute and after a commit that queued <c>rotated_rendition</c> rows. A run claims the oldest
/// queued row of any organization, renders it from the rotation-0 rendition outside any
/// transaction, and marks it <c>ready</c>, or <c>failed</c> with a <c>failure_code</c>. One row per
/// run: it enqueues its successor last, behind the uploads enqueued meanwhile, so they interleave
/// with a backlog. Concurrent runs would still be safe (<c>SKIP LOCKED</c>, and every write is
/// guarded by the run's claim).
/// <para>
/// The base rendition is the worker's own output, but it is opened with the same hardening as an
/// original (security.md MEDIA-1): the format whitelists, the image signature and loader checks,
/// timeouts, no shell.
/// </para>
/// </summary>
[Queue("media")]
[AutomaticRetry(Attempts = 0)]
public sealed partial class ProcessRotations(
    SignoraDbContext db,
    TenantContext tenant,
    ObjectStorage storage,
    MediaProcessingSettings settings,
    IBackgroundJobClient jobs,
    PendingAssignmentResolver resolver,
    TimeProvider time,
    ILogger<ProcessRotations> logger)
{
    /// <summary>Waits before each retry of a storage or database operation.</summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; init; } = MediaJob.DefaultRetryDelays;

    /// <summary>Hangfire passes <paramref name="context"/>: the run's job id tells its successor guard who it is.</summary>
    public Task RunAsync(PerformContext? context, CancellationToken ct) => ProcessNextAsync(context?.BackgroundJob.Id, ct);

    /// <summary>One run, as the job with id <paramref name="jobId"/> (null: not run by Hangfire).</summary>
    internal async Task ProcessNextAsync(string? jobId, CancellationToken ct)
    {
        var row = await RetryAsync(() => RotationClaims.ClaimNextAsync(db, time, ct), ct);
        if (row is null)
        {
            return;
        }

        try
        {
            await ProcessAsync(row, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // An unexpected failure has marked the row failed: pending assignments waiting on it learn
            // that now. A cancelled run (shutdown) exits at once instead.
            await resolver.ResolveAllAsync(ct);
            throw;
        }

        // Pending assignments (database-schema.md §2.6.1) are resolved after every claimed row, and on
        // every ScheduleRotations tick. Before the successor check: a failed row may queue others.
        await resolver.ResolveAllAsync(ct);
        if (await RetryAsync(() => RotationClaims.AnyQueuedAsync(db, ct), ct))
        {
            RotationScheduling.EnqueueOnce(jobs, jobId, logger);
        }
    }

    private async Task ProcessAsync(RotatedRendition row, CancellationToken ct)
    {
        tenant.Set(row.OrganizationId);
        var (scratch, parent) = MediaJob.Scratch(settings, row.Id);
        try
        {
            Directory.CreateDirectory(scratch);
            await RenderAsync(row, scratch, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The worker is shutting down: give the row back without spending its claim.
            LogReleased(logger, row.Id);
            await RetryAsync(
                () => Claimed(row).ExecuteUpdateAsync(
                    s => s
                        .SetProperty(r => r.Status, RotationStatus.Queued)
                        .SetProperty(r => r.ClaimedAt, (DateTimeOffset?)null)
                        .SetProperty(r => r.Attempts, r => r.Attempts - 1),
                    CancellationToken.None),
                CancellationToken.None);
            throw;
        }
        catch (MediaRejectedException e)
        {
            LogFailed(logger, row.Id, e.Code, e.Message);
            await FailAsync(row, e.Code, ct);
        }
        catch (ToolTimeoutException e)
        {
            LogFailed(logger, row.Id, MediaFailures.ProcessingTimeout, e.Message);
            await FailAsync(row, MediaFailures.ProcessingTimeout, ct);
        }
        catch (Exception e) when (MediaJob.IsTransientStorage(e, ct))
        {
            LogStorageFailed(logger, e, row.Id);
            await FailAsync(row, MediaFailures.StorageError, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A bug, local disk, or a database that stayed down through the retries. If the failure
            // cannot be recorded, the claim expires and the row is queued again.
            LogUnexpected(logger, e, row.Id);
            try
            {
                await FailAsync(row, MediaFailures.InternalError, CancellationToken.None);
            }
            catch (Exception secondary)
            {
                LogUnexpected(logger, secondary, row.Id);
            }

            throw;
        }
        finally
        {
            MediaJob.DeleteScratch(scratch, parent, logger);
        }
    }

    private async Task RenderAsync(RotatedRendition row, string scratch, CancellationToken ct)
    {
        // Identical uploads share a checksum; any of their renditions is the same file.
        var baseRendition = await RetryAsync(
            () => db.MediaRenditions.AsNoTracking()
                .Where(r => r.ChecksumSha256 == row.BaseChecksum)
                .OrderBy(r => r.CreatedAt)
                .FirstOrDefaultAsync(ct),
            ct) ?? throw BaseMissing();

        var input = Path.Combine(scratch, "base");
        await RetryAsync(async () =>
        {
            try
            {
                await storage.DownloadAsync(baseRendition.StorageKey, input, ct);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                throw BaseMissing();
            }

            return true;
        }, ct);

        var rendered = baseRendition.Profile == RenditionProfile.H264_1080p30
            ? await RotateVideoAsync(input, scratch, row.Rotation, ct)
            : await RotateImageAsync(input, scratch, baseRendition.MimeType, row.Rotation, ct);

        var checksum = await MediaJob.Sha256Async(rendered.Path, ct);
        var size = new FileInfo(rendered.Path).Length;
        var key = $"renditions/{row.OrganizationId}/{checksum}.{rendered.Extension}";
        await RetryAsync(async () =>
        {
            await storage.UploadAsync(key, rendered.Path, baseRendition.MimeType, ct);
            return true;
        }, ct);

        var completed = time.GetUtcNow();
        var updated = await RetryAsync(
            () => Claimed(row).ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, RotationStatus.Ready)
                    .SetProperty(r => r.StorageKey, key)
                    .SetProperty(r => r.ChecksumSha256, checksum)
                    .SetProperty(r => r.SizeBytes, size)
                    .SetProperty(r => r.Width, rendered.Width)
                    .SetProperty(r => r.Height, rendered.Height)
                    .SetProperty(r => r.FailureCode, (string?)null)
                    .SetProperty(r => r.CompletedAt, completed),
                ct),
            ct);
        if (updated > 0)
        {
            LogReady(logger, row.Id, row.Rotation);
            return;
        }

        // The claim expired and the row was queued again (another run makes the same file), or it
        // was purged meanwhile: then the object goes unless something else names that checksum
        // (database-schema.md §4.3).
        LogClaimLost(logger, row.Id);
        if (!await RetryAsync(() => db.RotatedRenditions.AnyAsync(r => r.Id == row.Id, ct), ct)
            && !await RetryAsync(() => db.RotatedRenditions.AnyAsync(r => r.ChecksumSha256 == checksum, ct), ct)
            && !await RetryAsync(() => db.MediaRenditions.AnyAsync(r => r.ChecksumSha256 == checksum, ct), ct))
        {
            await RetryAsync(async () =>
            {
                await storage.DeleteAsync(key, ct);
                return true;
            }, ct);
        }
    }

    private async Task<Rotated> RotateVideoAsync(string input, string scratch, short rotation, CancellationToken ct)
    {
        var source = await ProbeVideoAsync(input, ct);
        var output = Path.Combine(scratch, "rotated.mp4");
        var run = await ExternalTool.RunAsync(
            MediaCommands.FfmpegTool,
            // The base rendition's rate is at most 30, so VideoPlan keeps it: its keyframe interval.
            MediaCommands.RotateVideo(input, output, rotation, VideoPlan.For(source).Gop),
            MediaCommands.TranscodeTimeout(source.Duration),
            ct);
        if (run.ExitCode != 0)
        {
            MediaJob.LogToolOutput(logger, MediaCommands.FfmpegTool, run.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "The rendition could not be rotated.");
        }

        var result = await ProbeVideoAsync(output, ct);
        return new Rotated(output, "mp4", result.Width, result.Height);
    }

    private async Task<Rotated> RotateImageAsync(string input, string scratch, string mimeType, short rotation, CancellationToken ct)
    {
        // An image_1080p rendition is a JPEG, or a PNG for alpha, never anything else the upload
        // allowlist admits (WebP): the file must be what its row says, checked before anything
        // decodes it.
        var alpha = mimeType == "image/png";
        if (!await ImageSignature.IsAllowedAsync(input, ct)
            || (string?)(await ImageHeaderAsync(input, ct)).Trimmed["vips-loader"] != (alpha ? "pngload" : "jpegload"))
        {
            throw new MediaRejectedException(MediaFailures.UnsupportedFormat, "The rendition is not a JPEG or PNG image.");
        }

        var extension = alpha ? "png" : "jpg";
        var output = Path.Combine(scratch, "rotated." + extension);
        var run = await ExternalTool.RunAsync(
            MediaCommands.VipsTool, MediaCommands.RotateImage(input, output, alpha, rotation), MediaCommands.ImageTimeout, ct);
        if (run.ExitCode != 0)
        {
            MediaJob.LogToolOutput(logger, MediaCommands.VipsTool, run.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "The rendition could not be rotated.");
        }

        var result = await ImageHeaderAsync(output, ct);
        return new Rotated(output, extension, result.Width, result.Height);
    }

    private async Task<VideoProbe> ProbeVideoAsync(string path, CancellationToken ct)
    {
        var run = await ExternalTool.RunAsync(MediaCommands.FfprobeTool, MediaCommands.Ffprobe(path), MediaCommands.ProbeTimeout, ct);
        if (run.ExitCode != 0)
        {
            MediaJob.LogToolOutput(logger, MediaCommands.FfprobeTool, run.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "The rendition could not be read.");
        }

        return VideoProbe.Parse(run.Stdout);
    }

    private async Task<ImageProbe> ImageHeaderAsync(string path, CancellationToken ct)
    {
        var run = await ExternalTool.RunAsync(MediaCommands.VipsHeaderTool, MediaCommands.VipsHeader(path), MediaCommands.ProbeTimeout, ct);
        if (run.ExitCode != 0)
        {
            MediaJob.LogToolOutput(logger, MediaCommands.VipsHeaderTool, run.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "The rendition could not be read.");
        }

        return ImageProbe.Parse(run.Stdout);
    }

    /// <summary>Fails the row, as long as this run's claim still holds it.</summary>
    private async Task FailAsync(RotatedRendition row, string code, CancellationToken ct)
    {
        var completed = time.GetUtcNow();
        await RetryAsync(
            () => Claimed(row).ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, RotationStatus.Failed)
                    .SetProperty(r => r.FailureCode, code)
                    .SetProperty(r => r.CompletedAt, completed),
                ct),
            ct);
    }

    /// <summary>
    /// The row while this run's claim holds it: still <c>processing</c> with the claim time read back
    /// from the database. A requeue (expired claim) or a purge makes it match nothing.
    /// </summary>
    private IQueryable<RotatedRendition> Claimed(RotatedRendition row) =>
        db.RotatedRenditions.Where(r => r.Id == row.Id && r.Status == RotationStatus.Processing && r.ClaimedAt == row.ClaimedAt);

    private static MediaRejectedException BaseMissing() =>
        new(MediaFailures.BaseMissing, "The rendition to rotate is gone.");

    private Task<T> RetryAsync<T>(Func<Task<T>> operation, CancellationToken ct) =>
        MediaJob.RetryAsync(operation, RetryDelays, time, logger, ct);

    private sealed record Rotated(string Path, string Extension, int Width, int Height);

    [LoggerMessage(LogLevel.Information, "Rotated rendition {RowId} ready ({Rotation}°)")]
    private static partial void LogReady(ILogger logger, Guid rowId, short rotation);

    [LoggerMessage(LogLevel.Information, "Rotated rendition {RowId} failed: {FailureCode} ({Reason})")]
    private static partial void LogFailed(ILogger logger, Guid rowId, string failureCode, string reason);

    [LoggerMessage(LogLevel.Warning, "Rotated rendition {RowId} failed: storage unreachable after retries")]
    private static partial void LogStorageFailed(ILogger logger, Exception exception, Guid rowId);

    [LoggerMessage(LogLevel.Error, "Rotated rendition {RowId} failed unexpectedly")]
    private static partial void LogUnexpected(ILogger logger, Exception exception, Guid rowId);

    [LoggerMessage(LogLevel.Information, "Rotated rendition {RowId} was requeued or purged while it was rendered")]
    private static partial void LogClaimLost(ILogger logger, Guid rowId);

    [LoggerMessage(LogLevel.Information, "Rotated rendition {RowId} queued again: the worker is stopping")]
    private static partial void LogReleased(ILogger logger, Guid rowId);
}
