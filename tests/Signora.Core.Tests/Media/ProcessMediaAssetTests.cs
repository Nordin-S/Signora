using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Storage;
using Signora.Core.Tests.Storage;
using Signora.Testing;

namespace Signora.Core.Tests.Media;

/// <summary>
/// <see cref="ProcessMediaAsset"/> end to end (infrastructure.md §4.1): originals in Garage, rows in
/// PostgreSQL, and the real ffmpeg and libvips. Fixtures are generated per test (<see cref="MediaFixtures"/>).
/// </summary>
public sealed class ProcessMediaAssetTests(PostgresFixture postgres, GarageFixture garage) : IClassFixture<GarageFixture>, IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("signora-media-test-").FullName;
    private TestJobs? _jobs;

    /// <summary>Hangfire storage of this test's own, created on first use.</summary>
    private TestJobs Jobs => _jobs ??= TestJobs.Create(postgres);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Scratch => Path.Combine(_dir, "scratch");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Landscape_video_becomes_h264_1080p30_with_a_thumbnail()
    {
        var source = Path.Combine(_dir, "landscape.mp4");
        await MediaFixtures.VideoAsync(source, 2560, 1440, fps: 25);

        var (asset, rendition) = await ProcessReadyAsync(MediaKind.Video, "video/mp4", source);

        Assert.Equal((2560, 1440), (asset.Width, asset.Height));
        Assert.InRange(asset.DurationMs!.Value, 950, 1050);
        Assert.Equal(await Sha256Async(source), asset.ChecksumSha256);
        Assert.Contains("\"format_name\"", asset.Probe);
        Assert.Equal(RenditionProfile.H264_1080p30, rendition.Profile);
        Assert.Equal("video/mp4", rendition.MimeType);
        Assert.Equal($"renditions/{asset.OrganizationId}/{rendition.ChecksumSha256}.mp4", rendition.StorageKey);
        Assert.Equal((1920, 1080), (rendition.Width, rendition.Height));

        var file = await DownloadAsync(rendition.StorageKey);
        Assert.Equal(rendition.ChecksumSha256, await Sha256Async(file));
        Assert.Equal(rendition.SizeBytes, new FileInfo(file).Length);
        var (video, audio, _) = await MediaFixtures.ProbeAsync(file);
        Assert.Equal("h264", (string?)video["codec_name"]);
        Assert.Equal("High", (string?)video["profile"]);
        Assert.Equal("yuv420p", (string?)video["pix_fmt"]);
        Assert.Equal("25/1", (string?)video["r_frame_rate"]);
        Assert.Equal("aac", (string?)audio?["codec_name"]);
        Assert.Equal("48000", (string?)audio?["sample_rate"]);

        Assert.Equal($"thumbnails/{asset.OrganizationId}/{asset.Id}.webp", asset.ThumbnailKey);
        Assert.Equal(480, (await ImageHeaderAsync(await DownloadAsync(asset.ThumbnailKey!))).Width);
    }

    [Fact]
    public async Task Rotated_portrait_video_fits_the_portrait_box()
    {
        var source = Path.Combine(_dir, "portrait.mp4");
        await MediaFixtures.RotatedVideoAsync(source, 1280, 720);

        var (asset, rendition) = await ProcessReadyAsync(MediaKind.Video, "video/mp4", source);

        Assert.Equal((720, 1280), (asset.Width, asset.Height));
        Assert.Equal((720, 1280), (rendition.Width, rendition.Height));
        var (video, _, _) = await MediaFixtures.ProbeAsync(await DownloadAsync(rendition.StorageKey));
        // The rotation is applied to the pixels, not carried as metadata.
        Assert.Equal(720, (int?)video["width"]);
        Assert.Null(video["side_data_list"]);
    }

    [Fact]
    public async Task Cover_art_is_not_mistaken_for_the_video()
    {
        var source = Path.Combine(_dir, "cover.mp4");
        await MediaFixtures.VideoWithCoverArtAsync(source, 640, 360);

        var (asset, rendition) = await ProcessReadyAsync(MediaKind.Video, "video/mp4", source);

        Assert.Equal((640, 360), (asset.Width, asset.Height));
        Assert.Equal((640, 360), (rendition.Width, rendition.Height));
        Assert.InRange(rendition.DurationMs!.Value, 950, 1050);
    }

    [Fact]
    public async Task Hdr_pq_video_is_tonemapped_to_bt709()
    {
        var source = Path.Combine(_dir, "hdr.mp4");
        await MediaFixtures.HdrVideoAsync(source);

        var (_, rendition) = await ProcessReadyAsync(MediaKind.Video, "video/mp4", source);

        var (video, audio, _) = await MediaFixtures.ProbeAsync(await DownloadAsync(rendition.StorageKey));
        Assert.Equal("bt709", (string?)video["color_transfer"]);
        Assert.Equal("bt709", (string?)video["color_primaries"]);
        Assert.Equal("yuv420p", (string?)video["pix_fmt"]);
        Assert.Null(audio);
    }

    [Theory]
    [InlineData(60, "30/1")]
    [InlineData(50, "25/1")]
    public async Task High_frame_rates_are_halved(int fps, string expected)
    {
        var source = Path.Combine(_dir, $"fps{fps}.mp4");
        await MediaFixtures.VideoAsync(source, 640, 360, fps);

        var (_, rendition) = await ProcessReadyAsync(MediaKind.Video, "video/mp4", source);

        var (video, _, _) = await MediaFixtures.ProbeAsync(await DownloadAsync(rendition.StorageKey));
        Assert.Equal(expected, (string?)video["r_frame_rate"]);
    }

    [Fact]
    public async Task Image_with_alpha_becomes_a_png()
    {
        var source = Path.Combine(_dir, "alpha.png");
        await MediaFixtures.PngWithAlphaAsync(source, 320, 240);

        var (asset, rendition) = await ProcessReadyAsync(MediaKind.Image, "image/png", source);

        Assert.Null(asset.DurationMs);
        Assert.Equal(RenditionProfile.Image_1080p, rendition.Profile);
        Assert.Equal("image/png", rendition.MimeType);
        Assert.EndsWith(".png", rendition.StorageKey);
        Assert.Equal((320, 240), (rendition.Width, rendition.Height));
        var header = await ImageHeaderAsync(await DownloadAsync(rendition.StorageKey));
        Assert.True(header.Alpha);
    }

    [Fact]
    public async Task Large_jpeg_is_resized_into_the_box()
    {
        var source = Path.Combine(_dir, "large.jpg");
        await MediaFixtures.JpegAsync(source, 4000, 2000);

        var (asset, rendition) = await ProcessReadyAsync(MediaKind.Image, "image/jpeg", source);

        Assert.Equal((4000, 2000), (asset.Width, asset.Height));
        Assert.Equal("image/jpeg", rendition.MimeType);
        Assert.EndsWith(".jpg", rendition.StorageKey);
        Assert.Equal((1920, 960), (rendition.Width, rendition.Height));
    }

    [Fact]
    public async Task Exif_rotated_jpeg_is_turned_upright()
    {
        var source = Path.Combine(_dir, "exif.jpg");
        await MediaFixtures.ExifRotatedJpegAsync(source, 400, 200);

        var (asset, rendition) = await ProcessReadyAsync(MediaKind.Image, "image/jpeg", source);

        Assert.Equal((200, 400), (asset.Width, asset.Height));
        Assert.Equal((200, 400), (rendition.Width, rendition.Height));
        // The pixels are turned, and the orientation tag is gone with the other metadata.
        var header = await ImageHeaderAsync(await DownloadAsync(rendition.StorageKey));
        Assert.Equal((200, 400), (header.Width, header.Height));
        Assert.False(header.Trimmed.ContainsKey("orientation"));
    }

    [Fact]
    public async Task Hls_playlist_uploaded_as_video_fails_without_reading_the_files_it_names()
    {
        // security.md MEDIA-1: the playlist names a readable local video. Read, it would become the rendition.
        var secret = Path.Combine(_dir, "secret.ts");
        await MediaFixtures.TransportStreamAsync(secret);
        var playlist = Path.Combine(_dir, "playlist.m3u8");
        await File.WriteAllTextAsync(playlist, $"#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:1\n#EXTINF:1.0,\nfile://{secret}\n#EXT-X-ENDLIST\n", Ct);
        await AssertReadsVideoWithoutWhitelistAsync(playlist);

        var asset = await ProcessAsync(MediaKind.Video, "video/mp4", playlist);

        await AssertFailedAsync(asset, "unsupported_format");
    }

    [Fact]
    public async Task Concat_file_uploaded_as_video_fails_without_reading_the_files_it_names()
    {
        // security.md MEDIA-1: a concat list naming a valid MP4 (relative, which the concat demuxer's safe mode allows).
        await MediaFixtures.VideoAsync(Path.Combine(_dir, "secret.mp4"), 320, 240);
        var list = Path.Combine(_dir, "list.ffconcat");
        await File.WriteAllTextAsync(list, "ffconcat version 1.0\nfile 'secret.mp4'\n", Ct);
        await AssertReadsVideoWithoutWhitelistAsync(list);

        var asset = await ProcessAsync(MediaKind.Video, "video/mp4", list);

        await AssertFailedAsync(asset, "unsupported_format");
    }

    [Fact]
    public async Task Other_containers_fail_validation()
    {
        var source = Path.Combine(_dir, "video.ts");
        await MediaFixtures.TransportStreamAsync(source);

        var asset = await ProcessAsync(MediaKind.Video, "video/mp4", source);

        await AssertFailedAsync(asset, "unsupported_format");
    }

    [Fact]
    public async Task Video_longer_than_the_limit_fails_as_too_long()
    {
        var source = Path.Combine(_dir, "long.mp4");
        await MediaFixtures.VideoAsync(source, 320, 240, seconds: 2);

        var asset = await ProcessAsync(MediaKind.Video, "video/mp4", source, new MediaProcessingSettings { MaxVideoSeconds = 1, ScratchPath = Scratch });

        await AssertFailedAsync(asset, "too_long");
        // The probe of the original is kept for support (step 1), failure or not.
        var (after, _) = await LoadAsync(asset);
        Assert.Contains("\"format_name\"", after.Probe);
    }

    [Fact]
    public async Task Image_over_100_megapixels_fails_before_it_is_decoded()
    {
        // MEDIA-6: the header claims 10001×10000; the pixel data would not decode.
        var source = Path.Combine(_dir, "huge.png");
        await MediaFixtures.PngHeaderAsync(source, 10_001, 10_000);

        var asset = await ProcessAsync(MediaKind.Image, "image/png", source);

        await AssertFailedAsync(asset, "too_large");
    }

    [Fact]
    public async Task Image_that_is_no_jpeg_png_or_webp_fails_validation()
    {
        var source = Path.Combine(_dir, "image.svg");
        await File.WriteAllTextAsync(source, "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"/>", Ct);

        var asset = await ProcessAsync(MediaKind.Image, "image/jpeg", source);

        await AssertFailedAsync(asset, "unsupported_format");
    }

    [Fact]
    public async Task Original_replaced_after_complete_fails_as_size_mismatch()
    {
        // MEDIA-6: complete checked the declared size; the presigned PUT then replaced the object.
        var source = Path.Combine(_dir, "replaced.jpg");
        await MediaFixtures.JpegAsync(source, 640, 480);

        var asset = await ProcessAsync(MediaKind.Image, "image/jpeg", source, declaredSize: new FileInfo(source).Length - 1);

        await AssertFailedAsync(asset, "size_mismatch");
    }

    [Fact]
    public async Task Missing_original_fails_without_retrying()
    {
        var asset = await ProcessAsync(MediaKind.Image, "image/jpeg", source: null);

        await AssertFailedAsync(asset, "original_missing");
    }

    [Fact]
    public async Task Unreachable_storage_fails_with_storage_error_after_the_retries()
    {
        var tenant = await postgres.TenantAsync();
        var asset = await AssetAsync(tenant.Organization.Id, MediaKind.Image, "image/jpeg");
        using var unreachable = UnreachableStorage();

        await RunAsync(asset, Settings(), unreachable);

        await AssertFailedAsync(asset, "storage_error");
    }

    [Fact]
    public async Task Asset_that_is_not_processing_is_left_alone()
    {
        var tenant = await postgres.TenantAsync();
        var (asset, rendition) = await postgres.ImageAssetAsync(tenant.Organization.Id);

        await RunAsync(asset, Settings());

        var (after, renditions) = await LoadAsync(asset);
        Assert.Equal(MediaAssetStatus.Ready, after.Status);
        Assert.Equal(rendition.ChecksumSha256, Assert.Single(renditions).ChecksumSha256);
    }

    [Fact]
    public async Task Reprocessing_replaces_the_rendition_row()
    {
        var source = Path.Combine(_dir, "again.jpg");
        await MediaFixtures.JpegAsync(source, 640, 480);
        var (asset, first) = await ProcessReadyAsync(MediaKind.Image, "image/jpeg", source);
        await using (var db = postgres.CreateContext(asset.OrganizationId))
        {
            await db.MediaAssets.Where(a => a.Id == asset.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, MediaAssetStatus.Processing), Ct);
        }

        await RunAsync(asset, Settings());

        var (after, renditions) = await LoadAsync(asset);
        Assert.Equal(MediaAssetStatus.Ready, after.Status);
        Assert.Equal(first.Id, Assert.Single(renditions).Id);
    }

    [Fact]
    public async Task Failed_reprocess_keeps_the_previous_rendition_and_thumbnail()
    {
        var source = Path.Combine(_dir, "before.jpg");
        await MediaFixtures.JpegAsync(source, 640, 480);
        var (ready, rendition) = await ProcessReadyAsync(MediaKind.Image, "image/jpeg", source);
        // The original is replaced by something that is no image, and the asset reprocessed.
        var broken = Path.Combine(_dir, "broken.jpg");
        await File.WriteAllTextAsync(broken, "not an image", Ct);
        await garage.Storage.UploadAsync(ready.StorageKey, broken, "image/jpeg", Ct);
        await using (var db = postgres.CreateContext(ready.OrganizationId))
        {
            await db.MediaAssets.Where(a => a.Id == ready.Id).ExecuteUpdateAsync(
                s => s.SetProperty(a => a.Status, MediaAssetStatus.Processing).SetProperty(a => a.SizeBytes, new FileInfo(broken).Length),
                Ct);
        }

        await RunAsync(ready, Settings());

        await AssertFailedAsync(ready, "unsupported_format", keepsEarlierOutput: true);
        var (after, renditions) = await LoadAsync(ready);
        Assert.Equal(rendition.ChecksumSha256, Assert.Single(renditions).ChecksumSha256);
        Assert.Equal(ready.ThumbnailKey, after.ThumbnailKey);
        Assert.Equal(ready.ProcessedAt, after.ProcessedAt);
        Assert.NotNull(await garage.Storage.GetSizeAsync(rendition.StorageKey, Ct));
    }

    [Fact]
    public async Task Asset_deleted_while_processing_keeps_no_output()
    {
        var source = Path.Combine(_dir, "deleted.mp4");
        await MediaFixtures.VideoAsync(source, 1920, 1080, seconds: 3);
        var tenant = await postgres.TenantAsync();
        var asset = await AssetAsync(tenant.Organization.Id, MediaKind.Video, "video/mp4", new FileInfo(source).Length);
        await garage.Storage.UploadAsync(asset.StorageKey, source, "video/mp4", Ct);

        var run = RunAsync(asset, Settings());
        // Delete it once the run has started work (its scratch directory exists).
        var assetScratch = Path.Combine(Scratch, asset.Id.ToString());
        while (!Directory.Exists(assetScratch) && !run.IsCompleted)
        {
            await Task.Delay(10, Ct);
        }

        await using (var db = postgres.CreateContext(asset.OrganizationId))
        {
            await db.MediaAssets.Where(a => a.Id == asset.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.DeletedAt, DateTimeOffset.UtcNow), Ct);
        }

        await run;

        await using var check = postgres.CreateContext(asset.OrganizationId);
        Assert.Empty(await check.MediaRenditions.Where(r => r.MediaAssetId == asset.Id).ToListAsync(Ct));
        Assert.Null(await garage.Storage.GetSizeAsync($"thumbnails/{asset.OrganizationId}/{asset.Id}.webp", Ct));
        var row = await check.MediaAssets.IgnoreQueryFilters([SignoraDbContext.SoftDeleteFilter]).SingleAsync(a => a.Id == asset.Id, Ct);
        Assert.Equal(MediaAssetStatus.Processing, row.Status);
    }

    [Fact]
    public async Task Concurrent_runs_of_one_asset_both_finish_cleanly()
    {
        var source = Path.Combine(_dir, "twice.jpg");
        await MediaFixtures.JpegAsync(source, 3000, 2000);
        var tenant = await postgres.TenantAsync();
        var asset = await AssetAsync(tenant.Organization.Id, MediaKind.Image, "image/jpeg", new FileInfo(source).Length);
        await garage.Storage.UploadAsync(asset.StorageKey, source, "image/jpeg", Ct);

        // Each run has its own scratch directory, so neither deletes the other's files.
        await Task.WhenAll(RunAsync(asset, Settings(), checkScratch: false), RunAsync(asset, Settings(), checkScratch: false));

        var (after, renditions) = await LoadAsync(asset);
        Assert.Equal(MediaAssetStatus.Ready, after.Status);
        Assert.Single(renditions);
        Assert.False(Directory.Exists(Path.Combine(Scratch, asset.Id.ToString())));
    }

    [Fact]
    public async Task Ready_asset_queues_the_rotations_its_organizations_devices_use()
    {
        var source = Path.Combine(_dir, "rotations.jpg");
        await MediaFixtures.JpegAsync(source, 640, 480);
        var tenant = await postgres.TenantAsync();
        var other = await postgres.TenantAsync();
        await DevicesAsync(tenant.Organization.Id, (90, false), (90, false), (270, false), (0, false), (180, true));
        await DevicesAsync(other.Organization.Id, (180, false));
        var asset = await AssetAsync(tenant.Organization.Id, MediaKind.Image, "image/jpeg", new FileInfo(source).Length);
        await garage.Storage.UploadAsync(asset.StorageKey, source, "image/jpeg", Ct);

        await RunAsync(asset, Settings());

        var (after, renditions) = await LoadAsync(asset);
        Assert.Equal(MediaAssetStatus.Ready, after.Status);
        var rows = await RotationsAsync(asset.OrganizationId, Assert.Single(renditions).ChecksumSha256);
        // Not 0, not the revoked device's 180, not another organization's.
        Assert.Equal([(short)90, (short)270], rows.Select(r => r.Rotation));
        Assert.All(rows, r => Assert.Equal(RotationStatus.Queued, r.Status));
        Assert.Single(Jobs.Rotations());
    }

    [Fact]
    public async Task Without_rotated_devices_nothing_is_queued()
    {
        var source = Path.Combine(_dir, "upright.jpg");
        await MediaFixtures.JpegAsync(source, 640, 480);

        var (asset, rendition) = await ProcessReadyAsync(MediaKind.Image, "image/jpeg", source);

        Assert.Empty(await RotationsAsync(asset.OrganizationId, rendition.ChecksumSha256));
        Assert.Empty(Jobs.Rotations());
    }

    [Fact]
    public async Task Reprocessing_queues_a_failed_rotation_again_and_keeps_a_ready_one()
    {
        var source = Path.Combine(_dir, "requeue.jpg");
        await MediaFixtures.JpegAsync(source, 640, 480);
        var tenant = await postgres.TenantAsync();
        await DevicesAsync(tenant.Organization.Id, (90, false), (180, false));
        var asset = await AssetAsync(tenant.Organization.Id, MediaKind.Image, "image/jpeg", new FileInfo(source).Length);
        await garage.Storage.UploadAsync(asset.StorageKey, source, "image/jpeg", Ct);
        await RunAsync(asset, Settings());
        var checksum = Assert.Single((await LoadAsync(asset)).Renditions).ChecksumSha256;
        var rotated = Seed.Checksum();
        await using (var db = postgres.CreateContext(asset.OrganizationId))
        {
            await db.RotatedRenditions.Where(r => r.BaseChecksum == checksum && r.Rotation == 90).ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, RotationStatus.Failed).SetProperty(r => r.FailureCode, "corrupt").SetProperty(r => r.Attempts, 1),
                Ct);
            await db.RotatedRenditions.Where(r => r.BaseChecksum == checksum && r.Rotation == 180).ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, RotationStatus.Ready)
                    .SetProperty(r => r.StorageKey, $"renditions/{asset.OrganizationId}/{rotated}.jpg")
                    .SetProperty(r => r.ChecksumSha256, rotated)
                    .SetProperty(r => r.SizeBytes, 1234),
                Ct);
            await db.MediaAssets.Where(a => a.Id == asset.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, MediaAssetStatus.Processing), Ct);
        }

        await RunAsync(asset, Settings());

        // The same original gives the same rendition, so the same rows.
        var rows = await RotationsAsync(asset.OrganizationId, checksum);
        Assert.Equal(RotationStatus.Queued, rows[0].Status);
        Assert.Equal(0, rows[0].Attempts);
        Assert.Null(rows[0].FailureCode);
        Assert.Equal(RotationStatus.Ready, rows[1].Status);
        Assert.Equal(rotated, rows[1].ChecksumSha256);
        // The first run's ProcessRotations still waits, so the second enqueues none (infrastructure.md §4.2).
        Assert.Single(Jobs.Rotations());
    }

    /// <summary>Uploads <paramref name="source"/> as a new asset, runs the job and expects it ready with one rendition.</summary>
    private async Task<(MediaAsset Asset, MediaRendition Rendition)> ProcessReadyAsync(MediaKind kind, string mimeType, string source)
    {
        var asset = await ProcessAsync(kind, mimeType, source);
        var (after, renditions) = await LoadAsync(asset);
        Assert.True(after.Status == MediaAssetStatus.Ready, $"{after.FailureCode}: {after.FailureMessage}");
        Assert.Null(after.FailureCode);
        Assert.NotNull(after.ProcessedAt);
        return (after, Assert.Single(renditions));
    }

    private async Task<MediaAsset> ProcessAsync(MediaKind kind, string mimeType, string? source, MediaProcessingSettings? settings = null, long? declaredSize = null)
    {
        var tenant = await postgres.TenantAsync();
        var asset = await AssetAsync(tenant.Organization.Id, kind, mimeType, declaredSize ?? (source is null ? 1 : new FileInfo(source).Length));
        if (source is not null)
        {
            await garage.Storage.UploadAsync(asset.StorageKey, source, mimeType, Ct);
        }

        await RunAsync(asset, settings ?? Settings());
        return asset;
    }

    private async Task RunAsync(MediaAsset asset, MediaProcessingSettings settings, ObjectStorage? storage = null, bool checkScratch = true)
    {
        await Task.Yield();
        await using var db = postgres.CreateContext();
        var job = new ProcessMediaAsset(db, db.Tenant, storage ?? garage.Storage, settings, Jobs.Client, TimeProvider.System, NullLogger<ProcessMediaAsset>.Instance)
        {
            RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
        };
        await job.RunAsync(asset.OrganizationId, asset.Id, Ct);

        // Step 6: the scratch directory goes, whatever the outcome.
        Assert.False(checkScratch && Directory.Exists(Path.Combine(settings.ScratchPath, asset.Id.ToString())));
    }

    private async Task<MediaAsset> AssetAsync(Guid organizationId, MediaKind kind, string mimeType, long sizeBytes = 1)
    {
        var id = Guid.CreateVersion7();
        var asset = new MediaAsset
        {
            Id = id,
            Kind = kind,
            Name = "upload",
            OriginalFilename = "upload",
            MimeType = mimeType,
            SizeBytes = sizeBytes,
            StorageKey = $"originals/{organizationId}/{id}",
            Status = MediaAssetStatus.Processing,
        };
        await using var db = postgres.CreateContext(organizationId);
        db.MediaAssets.Add(asset);
        await db.SaveChangesAsync(Ct);
        return asset;
    }

    /// <summary>Devices of <paramref name="organizationId"/> with these rotations, revoked or not.</summary>
    private async Task DevicesAsync(Guid organizationId, params (short Rotation, bool Revoked)[] devices)
    {
        await using var db = postgres.CreateContext(organizationId);
        foreach (var (rotation, revoked) in devices)
        {
            db.Devices.Add(new Device
            {
                Name = "Screen " + Guid.CreateVersion7().ToString("N")[^8..],
                Rotation = rotation,
                RevokedAt = revoked ? DateTimeOffset.UtcNow : null,
            });
        }

        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<RotatedRendition>> RotationsAsync(Guid organizationId, string baseChecksum)
    {
        await using var db = postgres.CreateContext(organizationId);
        return await db.RotatedRenditions.AsNoTracking()
            .Where(r => r.BaseChecksum == baseChecksum).OrderBy(r => r.Rotation).ToListAsync(Ct);
    }

    private async Task<(MediaAsset Asset, List<MediaRendition> Renditions)> LoadAsync(MediaAsset asset)
    {
        await using var db = postgres.CreateContext(asset.OrganizationId);
        return (
            await db.MediaAssets.SingleAsync(a => a.Id == asset.Id, Ct),
            await db.MediaRenditions.Where(r => r.MediaAssetId == asset.Id).ToListAsync(Ct));
    }

    /// <summary>
    /// Failed with <paramref name="code"/>. A first run leaves no output; a failed reprocess keeps the
    /// earlier run's rendition and thumbnail (<paramref name="keepsEarlierOutput"/>).
    /// </summary>
    private async Task AssertFailedAsync(MediaAsset asset, string code, bool keepsEarlierOutput = false)
    {
        var (after, renditions) = await LoadAsync(asset);
        Assert.Equal(MediaAssetStatus.Failed, after.Status);
        Assert.Equal(code, after.FailureCode);
        Assert.False(string.IsNullOrEmpty(after.FailureMessage));
        if (keepsEarlierOutput)
        {
            return;
        }

        Assert.Empty(renditions);
        Assert.Null(after.ThumbnailKey);
        Assert.Null(await garage.Storage.GetSizeAsync($"thumbnails/{asset.OrganizationId}/{asset.Id}.webp", Ct));
    }

    /// <summary>The control: without the whitelist, ffprobe follows the playlist to the video it names.</summary>
    private static async Task AssertReadsVideoWithoutWhitelistAsync(string playlist)
    {
        var run = await ExternalTool.RunAsync("ffprobe", ["-v", "error", "-show_entries", "stream=width", "-of", "csv=p=0", playlist], TimeSpan.FromMinutes(1), Ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
        Assert.Contains("320", run.Stdout);
    }

    private MediaProcessingSettings Settings() => new() { ScratchPath = Scratch };

    private async Task<string> DownloadAsync(string key)
    {
        var path = Path.Combine(_dir, "download-" + Guid.CreateVersion7().ToString("N"));
        await garage.Storage.DownloadAsync(key, path, Ct);
        return path;
    }

    private static async Task<ImageProbe> ImageHeaderAsync(string path)
    {
        var run = await ExternalTool.RunAsync("vipsheader", ["-a", path], TimeSpan.FromMinutes(1), Ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
        return ImageProbe.Parse(run.Stdout);
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, Ct));
    }

    /// <summary>A client for a port nothing listens on.</summary>
    private ObjectStorage UnreachableStorage()
    {
        var secret = Path.Combine(_dir, "secret-key");
        File.WriteAllText(secret, "unused");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:ServiceUrl"] = "http://127.0.0.1:9/",
                ["Storage:Bucket"] = GarageFixture.Bucket,
                ["Storage:AccessKeyId"] = "GK000000000000000000000000",
                ["Storage:SecretAccessKeyFile"] = secret,
            })
            .Build();
        return new ObjectStorage(StorageSettings.From(configuration));
    }
}
