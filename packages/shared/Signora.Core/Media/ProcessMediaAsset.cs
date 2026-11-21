using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Data;
using Signora.Core.Storage;
using Signora.Core.Tenancy;

namespace Signora.Core.Media;

/// <summary>
/// Worker job on the <c>media</c> queue (infrastructure.md §4.1): turns an uploaded original into
/// its rendition (<c>h264_1080p30</c> or <c>image_1080p</c>) and a thumbnail, then sets the asset
/// <c>ready</c>, or <c>failed</c> with a <c>failure_code</c>. The original is untrusted input
/// (security.md MEDIA-1): see <see cref="MediaCommands"/> and <see cref="ExternalTool"/>.
/// <para>
/// Validation failures and timeouts fail the asset and are not retried. Storage and I/O errors are
/// retried here, three times with backoff, then fail the asset with <c>storage_error</c>; Hangfire
/// itself does not retry, so an asset never stays <c>processing</c> after its job ends.
/// </para>
/// </summary>
public sealed partial class ProcessMediaAsset(
    SignoraDbContext db,
    TenantContext tenant,
    ObjectStorage storage,
    MediaProcessingSettings settings,
    TimeProvider time,
    ILogger<ProcessMediaAsset> logger)
{
    private const long MaxImagePixels = 100_000_000;

    /// <summary>Waits before each retry of a storage or I/O operation.</summary>
    internal IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    [Queue("media")]
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(Guid organizationId, Guid assetId, CancellationToken ct)
    {
        tenant.Set(organizationId);
        var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(a => a.Id == assetId, ct);
        if (asset is not { Status: MediaAssetStatus.Processing })
        {
            // Deleted meanwhile, or a duplicate run of an asset that is already done.
            LogSkipped(logger, assetId, asset?.Status);
            return;
        }

        var scratch = Path.Combine(settings.ScratchPath, assetId.ToString());
        try
        {
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }

            Directory.CreateDirectory(scratch);
            await ProcessAsync(asset, scratch, ct);
        }
        catch (MediaRejectedException e)
        {
            LogRejected(logger, assetId, e.Code, e.Message);
            await FailAsync(assetId, e.Code, e.Message, ct);
        }
        catch (ToolTimeoutException e)
        {
            LogRejected(logger, assetId, MediaFailures.ProcessingTimeout, e.Message);
            await FailAsync(assetId, MediaFailures.ProcessingTimeout, "Processing took too long.", ct);
        }
        catch (Exception e) when (IsTransient(e, ct))
        {
            LogStorageFailed(logger, e, assetId);
            await FailAsync(assetId, MediaFailures.StorageError, "Storage was unreachable. Reprocess to try again.", ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A bug or the database: record it if the database still answers, and let Hangfire show the job failed.
            LogFailed(logger, e, assetId);
            try
            {
                await FailAsync(assetId, MediaFailures.InternalError, "Processing failed unexpectedly.", CancellationToken.None);
            }
            catch (Exception secondary)
            {
                LogFailed(logger, secondary, assetId);
            }

            throw;
        }
        finally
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
        }
    }

    private async Task ProcessAsync(MediaAsset asset, string scratch, CancellationToken ct)
    {
        // 1. Download.
        var original = Path.Combine(scratch, "original");
        await RetryAsync(async () =>
        {
            try
            {
                await storage.DownloadAsync(asset.StorageKey, original, ct);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                throw new MediaRejectedException(MediaFailures.OriginalMissing, "The uploaded file is missing.");
            }
        }, ct);

        // MEDIA-6: the presigned PUT stays valid after complete checked the size, so the object may
        // have been replaced since. Only the declared, checked size is processed.
        if (new FileInfo(original).Length != asset.SizeBytes)
        {
            throw new MediaRejectedException(MediaFailures.SizeMismatch, "The uploaded file changed after the upload was completed.");
        }

        // 1–2. Probe and validate; 3. checksum the original; 4. render.
        Rendered rendered;
        if (asset.Kind == MediaKind.Video)
        {
            rendered = await RenderVideoAsync(original, scratch, ct);
        }
        else
        {
            rendered = await RenderImageAsync(original, scratch, ct);
        }

        var originalChecksum = await Sha256Async(original, ct);

        // 5. Hash the outputs, upload, record.
        var checksum = await Sha256Async(rendered.Path, ct);
        var size = new FileInfo(rendered.Path).Length;
        var renditionKey = $"renditions/{asset.OrganizationId}/{checksum}.{rendered.Extension}";
        var thumbnailKey = $"thumbnails/{asset.OrganizationId}/{asset.Id}.webp";
        await RetryAsync(() => storage.UploadAsync(renditionKey, rendered.Path, rendered.MimeType, ct), ct);
        await RetryAsync(() => storage.UploadAsync(thumbnailKey, rendered.ThumbnailPath, "image/webp", ct), ct);

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var rendition = await db.MediaRenditions.SingleOrDefaultAsync(
                r => r.MediaAssetId == asset.Id && r.Profile == rendered.Profile, ct);
            if (rendition is null)
            {
                rendition = new MediaRendition
                {
                    MediaAssetId = asset.Id,
                    Profile = rendered.Profile,
                    StorageKey = renditionKey,
                    ChecksumSha256 = checksum,
                    MimeType = rendered.MimeType,
                };
                db.MediaRenditions.Add(rendition);
            }

            // The previous object (a reprocess with other output) stays: deployments may still
            // reference its checksum, and purging follows database-schema.md §4.3.
            rendition.StorageKey = renditionKey;
            rendition.ChecksumSha256 = checksum;
            rendition.MimeType = rendered.MimeType;
            rendition.SizeBytes = size;
            rendition.Width = rendered.Width;
            rendition.Height = rendered.Height;
            rendition.DurationMs = rendered.DurationMs;
            await db.SaveChangesAsync(ct);

            var probe = rendered.Probe.ToJsonString();
            var now = time.GetUtcNow();
            var updated = await db.MediaAssets
                .Where(a => a.Id == asset.Id && a.Status == MediaAssetStatus.Processing)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(a => a.ChecksumSha256, originalChecksum)
                        .SetProperty(a => a.Width, rendered.OriginalWidth)
                        .SetProperty(a => a.Height, rendered.OriginalHeight)
                        .SetProperty(a => a.DurationMs, rendered.OriginalDurationMs)
                        .SetProperty(a => a.Probe, probe)
                        .SetProperty(a => a.ThumbnailKey, thumbnailKey)
                        .SetProperty(a => a.Status, MediaAssetStatus.Ready)
                        .SetProperty(a => a.FailureCode, (string?)null)
                        .SetProperty(a => a.FailureMessage, (string?)null)
                        .SetProperty(a => a.ProcessedAt, now),
                    ct);
            if (updated == 0)
            {
                // Deleted while processing. The rendition object is content-addressed and may be
                // shared, so it stays for the purge rules; the thumbnail is this asset's alone.
                await transaction.RollbackAsync(ct);
                LogSkipped(logger, asset.Id, null);
                await RetryAsync(() => storage.DeleteAsync(thumbnailKey, ct), ct);
                return;
            }

            await transaction.CommitAsync(ct);
        }

        // Rotated renditions are queued here (infrastructure.md §4.1, after step 5; #74).
        LogReady(logger, asset.Id, rendered.Profile);
    }

    private async Task<Rendered> RenderVideoAsync(string original, string scratch, CancellationToken ct)
    {
        var probeRun = await ExternalTool.RunAsync(MediaCommands.FfprobeTool, MediaCommands.Ffprobe(original), MediaCommands.ProbeTimeout, ct);
        if (probeRun.ExitCode != 0)
        {
            // Not MP4/MOV: the format whitelist refuses every other demuxer, playlists included.
            LogToolOutput(logger, MediaCommands.FfprobeTool, probeRun.Stderr);
            throw new MediaRejectedException(MediaFailures.UnsupportedFormat, "The file is not a readable MP4 or MOV video.");
        }

        var probe = VideoProbe.Parse(probeRun.Stdout);
        if (probe.Duration > TimeSpan.FromSeconds(settings.MaxVideoSeconds))
        {
            throw new MediaRejectedException(MediaFailures.TooLong, $"Videos may be at most {settings.MaxVideoSeconds} seconds long.");
        }

        var output = Path.Combine(scratch, "rendition.mp4");
        var plan = VideoPlan.For(probe);
        var transcode = await ExternalTool.RunAsync(
            MediaCommands.FfmpegTool,
            MediaCommands.Transcode(original, output, plan),
            MediaCommands.TranscodeTimeout(probe.Duration),
            ct);
        if (transcode.ExitCode != 0)
        {
            LogToolOutput(logger, MediaCommands.FfmpegTool, transcode.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "The video could not be decoded.");
        }

        var result = await ExternalTool.RunAsync(MediaCommands.FfprobeTool, MediaCommands.Ffprobe(output), MediaCommands.ProbeTimeout, ct);
        if (result.ExitCode != 0)
        {
            LogToolOutput(logger, MediaCommands.FfprobeTool, result.Stderr);
            throw new InvalidOperationException("ffprobe could not read the rendition.");
        }

        var rendition = VideoProbe.Parse(result.Stdout);

        // The thumbnail frame comes from the rendition: already tonemapped, rotated and scaled.
        var frame = Path.Combine(scratch, "frame.png");
        var at = TimeSpan.FromTicks(Math.Min(TimeSpan.TicksPerSecond, rendition.Duration.Ticks / 2));
        var grab = await ExternalTool.RunAsync(MediaCommands.FfmpegTool, MediaCommands.Frame(output, frame, at), MediaCommands.ImageTimeout, ct);
        if (grab.ExitCode != 0)
        {
            LogToolOutput(logger, MediaCommands.FfmpegTool, grab.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "No frame could be taken from the video.");
        }

        var thumbnail = await ThumbnailAsync(frame, scratch, ct);
        return new Rendered(
            RenditionProfile.H264_1080p30,
            output,
            "mp4",
            "video/mp4",
            rendition.Width,
            rendition.Height,
            Milliseconds(rendition.Duration),
            thumbnail,
            probe.Width,
            probe.Height,
            Milliseconds(probe.Duration),
            probe.Trimmed);
    }

    private async Task<Rendered> RenderImageAsync(string original, string scratch, CancellationToken ct)
    {
        if (!await ImageSignature.IsAllowedAsync(original, ct))
        {
            throw new MediaRejectedException(MediaFailures.UnsupportedFormat, "The file is not a JPEG, PNG or WebP image.");
        }

        var probe = await ImageHeaderAsync(original, ct);
        if ((long)probe.Width * probe.Height > MaxImagePixels)
        {
            throw new MediaRejectedException(MediaFailures.TooLarge, "Images may have at most 100 megapixels.");
        }

        var (extension, mimeType) = probe.Alpha ? ("png", "image/png") : ("jpg", "image/jpeg");
        var output = Path.Combine(scratch, "rendition." + extension);
        var (boxWidth, boxHeight) = probe.Width >= probe.Height ? (1920, 1080) : (1080, 1920);
        var convert = await ExternalTool.RunAsync(
            MediaCommands.VipsTool,
            MediaCommands.ImageRendition(original, output, probe.Alpha, boxWidth, boxHeight),
            MediaCommands.ImageTimeout,
            ct);
        if (convert.ExitCode != 0)
        {
            LogToolOutput(logger, MediaCommands.VipsTool, convert.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "The image could not be decoded.");
        }

        var rendition = await ImageHeaderAsync(output, ct);
        var thumbnail = await ThumbnailAsync(output, scratch, ct);
        return new Rendered(
            RenditionProfile.Image_1080p,
            output,
            extension,
            mimeType,
            rendition.Width,
            rendition.Height,
            null,
            thumbnail,
            probe.Width,
            probe.Height,
            null,
            probe.Trimmed);
    }

    private async Task<ImageProbe> ImageHeaderAsync(string path, CancellationToken ct)
    {
        var header = await ExternalTool.RunAsync(MediaCommands.VipsHeaderTool, MediaCommands.VipsHeader(path), MediaCommands.ProbeTimeout, ct);
        if (header.ExitCode != 0)
        {
            LogToolOutput(logger, MediaCommands.VipsHeaderTool, header.Stderr);
            throw new MediaRejectedException(MediaFailures.Corrupt, "The image could not be read.");
        }

        return ImageProbe.Parse(header.Stdout);
    }

    private async Task<string> ThumbnailAsync(string source, string scratch, CancellationToken ct)
    {
        var thumbnail = Path.Combine(scratch, "thumbnail.webp");
        var run = await ExternalTool.RunAsync(MediaCommands.VipsTool, MediaCommands.Thumbnail(source, thumbnail), MediaCommands.ImageTimeout, ct);
        if (run.ExitCode != 0)
        {
            LogToolOutput(logger, MediaCommands.VipsTool, run.Stderr);
            throw new InvalidOperationException("vips could not write the thumbnail.");
        }

        return thumbnail;
    }

    private async Task FailAsync(Guid assetId, string code, string message, CancellationToken ct) =>
        await db.MediaAssets
            .Where(a => a.Id == assetId && a.Status == MediaAssetStatus.Processing)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(a => a.Status, MediaAssetStatus.Failed)
                    .SetProperty(a => a.FailureCode, code)
                    .SetProperty(a => a.FailureMessage, message),
                ct);

    /// <summary>Runs a storage or I/O operation, retrying transient errors after each of <see cref="RetryDelays"/>.</summary>
    private async Task RetryAsync(Func<Task> operation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await operation();
                return;
            }
            catch (Exception e) when (attempt < RetryDelays.Count && IsTransient(e, ct))
            {
                LogRetrying(logger, e, attempt + 1, RetryDelays[attempt]);
                await Task.Delay(RetryDelays[attempt], time, ct);
            }
        }
    }

    /// <summary>Storage and I/O errors worth another try; a 4xx from storage is not one.</summary>
    private static bool IsTransient(Exception e, CancellationToken ct) => e switch
    {
        AmazonServiceException s => s.StatusCode is 0 or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError,
        AmazonClientException or HttpRequestException or SocketException or IOException => true,
        // An SDK or socket timeout, not our cancellation.
        OperationCanceledException => !ct.IsCancellationRequested,
        _ => false,
    };

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }

    private static int Milliseconds(TimeSpan duration) => (int)Math.Round(duration.TotalMilliseconds);

    private sealed record Rendered(
        RenditionProfile Profile,
        string Path,
        string Extension,
        string MimeType,
        int Width,
        int Height,
        int? DurationMs,
        string ThumbnailPath,
        int OriginalWidth,
        int OriginalHeight,
        int? OriginalDurationMs,
        JsonObject Probe);

    [LoggerMessage(LogLevel.Information, "Media asset {AssetId} skipped (status {Status})")]
    private static partial void LogSkipped(ILogger logger, Guid assetId, MediaAssetStatus? status);

    [LoggerMessage(LogLevel.Information, "Media asset {AssetId} ready ({Profile})")]
    private static partial void LogReady(ILogger logger, Guid assetId, RenditionProfile profile);

    [LoggerMessage(LogLevel.Information, "Media asset {AssetId} failed: {FailureCode} ({Reason})")]
    private static partial void LogRejected(ILogger logger, Guid assetId, string failureCode, string reason);

    [LoggerMessage(LogLevel.Warning, "Media asset {AssetId} failed: storage unreachable after retries")]
    private static partial void LogStorageFailed(ILogger logger, Exception exception, Guid assetId);

    [LoggerMessage(LogLevel.Error, "Media asset {AssetId} failed unexpectedly")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid assetId);

    [LoggerMessage(LogLevel.Warning, "Storage or I/O error, retry {Attempt} in {Delay}")]
    private static partial void LogRetrying(ILogger logger, Exception exception, int attempt, TimeSpan delay);

    [LoggerMessage(LogLevel.Information, "{Tool} failed: {Stderr}")]
    private static partial void LogToolOutput(ILogger logger, string tool, string stderr);

    [LoggerMessage(LogLevel.Warning, "Scratch directory {Path} could not be deleted")]
    private static partial void LogScratchLeft(ILogger logger, Exception exception, string path);
}
