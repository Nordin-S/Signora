using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Tests.CrossTenant;
using Signora.Testing;

namespace Signora.Core.Tests.Media;

/// <summary>
/// <see cref="ProcessRotations"/> end to end (D26, infrastructure.md §4.2): base renditions in Garage,
/// the queue in PostgreSQL, the real ffmpeg and libvips. The job claims across organizations, so each
/// test gets a database of its own.
/// </summary>
public sealed class ProcessRotationsTests(PostgresFixture postgres, GarageFixture garage) : IClassFixture<GarageFixture>, IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory("signora-rotation-test-").FullName;
    private string _database = null!;
    private TestJobs _jobs = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Scratch => Path.Combine(_dir, "scratch");

    public async ValueTask InitializeAsync()
    {
        _database = await postgres.CreateDatabaseAsync();
        _jobs = TestJobs.Create(postgres, _database);
    }

    public ValueTask DisposeAsync()
    {
        Directory.Delete(_dir, recursive: true);
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task Video_is_turned_clockwise_with_its_audio_copied(short rotation)
    {
        var organizationId = await OrganizationAsync();
        var (rendition, source) = await VideoRenditionAsync(organizationId, 320, 180);
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, rotation);

        await RunAsync();

        var ready = await ReadyAsync(row);
        Assert.Equal(rotation == 180 ? (320, 180) : (180, 320), (ready.Width, ready.Height));
        Assert.EndsWith(".mp4", ready.StorageKey);
        var file = await DownloadAndVerifyAsync(ready);
        var (video, audio, _) = await MediaFixtures.ProbeAsync(file);
        var (_, sourceAudio, _) = await MediaFixtures.ProbeAsync(source);
        Assert.Equal("h264", (string?)video["codec_name"]);
        Assert.Equal("High", (string?)video["profile"]);
        Assert.Equal("yuv420p", (string?)video["pix_fmt"]);
        Assert.Equal("25/1", (string?)video["r_frame_rate"]);
        Assert.Null(video["side_data_list"]);
        // -c:a copy: the same stream, not a re-encode.
        Assert.Equal((string?)sourceAudio!["codec_name"], (string?)audio?["codec_name"]);
        Assert.Equal((string?)sourceAudio["bit_rate"], (string?)audio?["bit_rate"]);

        var frame = Path.Combine(_dir, "frame.png");
        await MediaFixtures.FirstFrameAsync(file, frame);
        await AssertMarkAtAsync(frame, ready.Width!.Value, ready.Height!.Value, rotation);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public async Task Image_is_turned_clockwise(short rotation)
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, rotation);

        await RunAsync();

        var ready = await ReadyAsync(row);
        Assert.Equal(rotation == 180 ? (320, 180) : (180, 320), (ready.Width, ready.Height));
        Assert.EndsWith(".jpg", ready.StorageKey);
        var file = await DownloadAndVerifyAsync(ready);
        var header = await ImageHeaderAsync(file);
        Assert.Equal("jpegload", (string?)header.Trimmed["vips-loader"]);
        Assert.False(header.Alpha);
        await AssertMarkAtAsync(file, ready.Width!.Value, ready.Height!.Value, rotation);
    }

    [Fact]
    public async Task Image_with_alpha_stays_a_png()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180, alpha: true);
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, 90);

        await RunAsync();

        var ready = await ReadyAsync(row);
        Assert.EndsWith(".png", ready.StorageKey);
        var header = await ImageHeaderAsync(await DownloadAndVerifyAsync(ready));
        Assert.Equal("pngload", (string?)header.Trimmed["vips-loader"]);
        Assert.True(header.Alpha);
        Assert.Equal((180, 320), (header.Width, header.Height));
    }

    [Fact]
    public async Task One_row_per_run_oldest_first_and_the_run_enqueues_one_successor_while_rows_are_queued()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        var first = await QueueAsync(organizationId, rendition.ChecksumSha256, 90);
        var second = await QueueAsync(organizationId, rendition.ChecksumSha256, 270);
        await TickAsync();
        var run = Assert.Single(_jobs.Rotations());

        await RunAsync(run);

        Assert.Equal(RotationStatus.Ready, (await LoadAsync(first)).Status);
        Assert.Equal(RotationStatus.Queued, (await LoadAsync(second)).Status);
        // The run's own processing state does not hold its successor back.
        var successor = Assert.Single(_jobs.Rotations());
        Assert.NotEqual(run, successor);
        _jobs.Finish(run);

        await RunAsync(successor);

        Assert.Equal(RotationStatus.Ready, (await LoadAsync(second)).Status);
        // Nothing is left, so the chain ends; the minutely tick carries on.
        Assert.Empty(_jobs.Rotations());
    }

    [Fact]
    public async Task At_most_one_run_is_waiting_or_running()
    {
        var organizationId = await OrganizationAsync();
        await QueueAsync(organizationId, Seed.Checksum(), 90);
        var logger = NullLogger.Instance;

        // Ticks and uploads that queued rows all ask; only the first enqueues.
        Assert.True(RotationScheduling.EnqueueOnce(_jobs.Client, null, logger));
        await TickAsync();
        Assert.False(RotationScheduling.EnqueueOnce(_jobs.Client, null, logger));
        var run = Assert.Single(_jobs.Rotations());

        // Still none while it runs, except the run's own successor.
        _jobs.Start(run);
        await TickAsync();
        Assert.Empty(_jobs.Rotations());
        Assert.True(RotationScheduling.EnqueueOnce(_jobs.Client, run, logger));
        var successor = Assert.Single(_jobs.Rotations());
        Assert.False(RotationScheduling.EnqueueOnce(_jobs.Client, run, logger));

        // Once nothing waits or runs, the tick enqueues again.
        _jobs.Start(successor);
        _jobs.Finish(successor);
        _jobs.Finish(run);
        await TickAsync();
        Assert.Single(_jobs.Rotations());
    }

    [Fact]
    public async Task A_run_with_nothing_queued_does_nothing()
    {
        await TickAsync();
        Assert.Empty(_jobs.Rotations());

        await RunAsync();

        Assert.Empty(_jobs.Rotations());
    }

    [Fact]
    public async Task Worker_shutdown_during_a_render_gives_the_row_back_unspent()
    {
        var organizationId = await OrganizationAsync();
        // Long enough to be mid-render when the token is cancelled.
        var (rendition, _) = await VideoRenditionAsync(organizationId, 1920, 1080, seconds: 5);
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, 90);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var run = RunAsync(ct: stopping.Token);
        while (!Directory.Exists(Scratch) || !Directory.EnumerateFileSystemEntries(Scratch).Any())
        {
            Assert.False(run.IsCompleted);
            await Task.Delay(10, Ct);
        }

        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

        var after = await LoadAsync(row);
        Assert.Equal(RotationStatus.Queued, after.Status);
        Assert.Null(after.ClaimedAt);
        Assert.Equal(0, after.Attempts);
    }

    [Fact]
    public async Task Base_rendition_object_that_is_gone_fails_as_base_missing()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        await garage.Storage.DeleteAsync(rendition.StorageKey, Ct);
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, 90);

        await RunAsync();

        await AssertFailedAsync(row, "base_missing");
    }

    [Fact]
    public async Task Base_rendition_of_another_organization_is_not_used()
    {
        // The work runs under the row's tenant: another organization's identical rendition is not its base.
        var other = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(other, 320, 180);
        var organizationId = await OrganizationAsync();
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, 90);

        await RunAsync();

        await AssertFailedAsync(row, "base_missing");
    }

    [Fact]
    public async Task Base_image_that_is_not_what_its_row_says_fails_as_unsupported_format()
    {
        // A WebP passes the upload allowlist's signature check, but no image_1080p rendition is one.
        var organizationId = await OrganizationAsync();
        var jpeg = Path.Combine(_dir, "mark.jpg");
        await MediaFixtures.MarkedImageAsync(jpeg, 320, 180);
        var webp = Path.Combine(_dir, "mark.webp");
        var convert = await ExternalTool.RunAsync("vips", ["copy", jpeg, webp], TimeSpan.FromMinutes(1), Ct);
        Assert.True(convert.ExitCode == 0, convert.Stderr);
        var rendition = await RenditionAsync(organizationId, MediaKind.Image, RenditionProfile.Image_1080p, "image/jpeg", "jpg", webp, 320, 180, null);
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, 90);

        await RunAsync();

        await AssertFailedAsync(row, "unsupported_format");
    }

    [Fact]
    public async Task Expired_claim_is_queued_again_and_a_live_one_is_left_alone()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        // Image: a 2-minute timeout plus the margin (5 minutes and two rounds of storage retries).
        var threshold = TimeSpan.FromMinutes(2) + RotationClaims.ExpiryMargin;
        var expired = await QueueAsync(organizationId, rendition.ChecksumSha256, 90, RotationStatus.Processing, threshold + TimeSpan.FromSeconds(30), attempts: 1);
        var live = await QueueAsync(organizationId, rendition.ChecksumSha256, 180, RotationStatus.Processing, threshold - TimeSpan.FromSeconds(30), attempts: 1);

        await TickAsync();
        await RunAsync(Assert.Single(_jobs.Rotations()));

        var ready = await ReadyAsync(expired);
        Assert.Equal(2, ready.Attempts);
        var untouched = await LoadAsync(live);
        Assert.Equal(RotationStatus.Processing, untouched.Status);
        Assert.Equal(1, untouched.Attempts);
    }

    [Fact]
    public async Task Video_claim_expires_after_eight_times_its_duration_plus_ten_minutes_and_the_margin()
    {
        var organizationId = await OrganizationAsync();
        var (rendition, _) = await VideoRenditionAsync(organizationId, 320, 180);
        // 1 s of video: 8 s + 10 min + the margin.
        var threshold = TimeSpan.FromSeconds(8) + TimeSpan.FromMinutes(10) + RotationClaims.ExpiryMargin;
        var live = await QueueAsync(organizationId, rendition.ChecksumSha256, 90, RotationStatus.Processing, threshold - TimeSpan.FromSeconds(10), attempts: 1);
        var expired = await QueueAsync(organizationId, rendition.ChecksumSha256, 180, RotationStatus.Processing, threshold + TimeSpan.FromSeconds(10), attempts: 1);

        await using (var db = Context())
        {
            Assert.Equal(1, await RotationClaims.RequeueExpiredAsync(db, DateTimeOffset.UtcNow, Ct));
        }

        Assert.Equal(RotationStatus.Processing, (await LoadAsync(live)).Status);
        var requeued = await LoadAsync(expired);
        Assert.Equal(RotationStatus.Queued, requeued.Status);
        Assert.Null(requeued.ClaimedAt);
    }

    [Fact]
    public async Task Third_expired_claim_fails_as_worker_crashed()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, 90, RotationStatus.Processing, TimeSpan.FromMinutes(20), attempts: 3);

        await TickAsync();

        var failed = await AssertFailedAsync(row, "worker_crashed");
        Assert.Equal(3, failed.Attempts);
        Assert.Empty(_jobs.Rotations());
    }

    [Fact]
    public async Task A_claim_skips_rows_another_claim_has_locked()
    {
        var organizationId = await OrganizationAsync();
        var checksum = Seed.Checksum();
        var locked = await QueueAsync(organizationId, checksum, 90);
        var next = await QueueAsync(organizationId, checksum, 180);

        await using var holder = Context();
        await using var transaction = await holder.Database.BeginTransactionAsync(Ct);
        await holder.Database.ExecuteSqlAsync($"SELECT 1 FROM rotated_rendition WHERE id = {locked.Id} FOR UPDATE", Ct);

        await using var db = Context();
        var claimed = await RotationClaims.ClaimNextAsync(db, TimeProvider.System, Ct);

        Assert.Equal(next.Id, claimed?.Id);
        Assert.Equal(RotationStatus.Processing, claimed!.Status);
        Assert.Equal(1, claimed.Attempts);
        Assert.NotNull(claimed.ClaimedAt);
    }

    [Fact]
    public async Task The_tick_and_a_claiming_run_resolve_pending_assignments()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        var device = await PendingAssignmentResolverTests.DeviceAsync(_database, organizationId, 90);
        var (deployment, _) = await PendingAssignmentResolverTests.DeploymentAsync(_database, organizationId, checksums: [rendition.ChecksumSha256]);
        await PendingAssignmentResolverTests.PendingAsync(_database, organizationId, device, deployment);

        // Nothing is ready yet: the tick leaves the row, and queues the missing rendition.
        await TickAsync();
        await using (var db = Context(organizationId))
        {
            Assert.Single(await db.DevicePendingAssignments.ToListAsync(Ct));
            Assert.Equal(RotationStatus.Queued, (await db.RotatedRenditions.SingleAsync(Ct)).Status);
        }

        // The run renders it and resolves the row.
        await RunAsync();
        await using (var db = Context(organizationId))
        {
            Assert.Empty(await db.DevicePendingAssignments.ToListAsync(Ct));
            Assert.Equal(deployment.Id, (await db.DeviceDeployments.SingleAsync(Ct)).DeploymentId);
        }
    }

    /// <summary>One run, as Hangfire would run job <paramref name="jobId"/> (fetched: processing).</summary>
    private async Task RunAsync(string? jobId = null, CancellationToken? ct = null)
    {
        await Task.Yield();
        if (jobId is not null)
        {
            _jobs.Start(jobId);
        }

        await using var db = Context();
        var job = new ProcessRotations(db, db.Tenant, garage.Storage, new MediaProcessingSettings { ScratchPath = Scratch }, _jobs.Client, Resolver(), TimeProvider.System, NullLogger<ProcessRotations>.Instance)
        {
            RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
        };
        try
        {
            await job.ProcessNextAsync(jobId, ct ?? Ct);
        }
        finally
        {
            // The run's scratch directory goes, whatever the outcome.
            Assert.False(Directory.Exists(Scratch) && Directory.EnumerateFileSystemEntries(Scratch).Any());
        }
    }

    /// <summary>The minutely <see cref="ScheduleRotations"/> tick.</summary>
    private async Task TickAsync()
    {
        await using var db = Context();
        await new ScheduleRotations(db, _jobs.Client, Resolver(), TimeProvider.System, NullLogger<ScheduleRotations>.Instance).RunAsync(Ct);
    }

    private PendingAssignmentResolver Resolver()
    {
        var options = new DbContextOptionsBuilder<SignoraDbContext>();
        DatabaseSetup.Configure(options, _database, new TimestampInterceptor(TimeProvider.System));
        return new PendingAssignmentResolver(options.Options, TimeProvider.System, NullLogger<PendingAssignmentResolver>.Instance);
    }

    private SignoraDbContext Context(Guid? organizationId = null) => PostgresFixture.CreateContext(_database, organizationId);

    private async Task<Guid> OrganizationAsync()
    {
        var organization = new Organization { Name = "Tenant " + Guid.CreateVersion7().ToString()[..8] };
        await using var db = Context();
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        return organization.Id;
    }

    private async Task<(MediaRendition Rendition, string Source)> VideoRenditionAsync(Guid organizationId, int width, int height, int seconds = 1)
    {
        var source = Path.Combine(_dir, $"base-{Guid.CreateVersion7():N}.mp4");
        await MediaFixtures.MarkedVideoAsync(source, width, height, seconds);
        return (await RenditionAsync(organizationId, MediaKind.Video, RenditionProfile.H264_1080p30, "video/mp4", "mp4", source, width, height, seconds * 1000), source);
    }

    private async Task<MediaRendition> ImageRenditionAsync(Guid organizationId, int width, int height, bool alpha = false)
    {
        var extension = alpha ? "png" : "jpg";
        var source = Path.Combine(_dir, $"base-{Guid.CreateVersion7():N}.{extension}");
        await MediaFixtures.MarkedImageAsync(source, width, height, alpha);
        return await RenditionAsync(organizationId, MediaKind.Image, RenditionProfile.Image_1080p, alpha ? "image/png" : "image/jpeg", extension, source, width, height, null);
    }

    /// <summary>A ready asset whose rotation-0 rendition is <paramref name="source"/>, uploaded as ProcessMediaAsset would.</summary>
    private async Task<MediaRendition> RenditionAsync(
        Guid organizationId, MediaKind kind, RenditionProfile profile, string mimeType, string extension, string source, int width, int height, int? durationMs)
    {
        var checksum = await MediaJob.Sha256Async(source, Ct);
        var key = $"renditions/{organizationId}/{checksum}.{extension}";
        await garage.Storage.UploadAsync(key, source, mimeType, Ct);
        var asset = new MediaAsset
        {
            Kind = kind,
            Name = "base",
            OriginalFilename = "base",
            MimeType = mimeType,
            SizeBytes = new FileInfo(source).Length,
            StorageKey = $"originals/{organizationId}/{Guid.CreateVersion7()}",
            Status = MediaAssetStatus.Ready,
        };
        await using var db = Context(organizationId);
        db.MediaAssets.Add(asset);
        await db.SaveChangesAsync(Ct);
        var rendition = new MediaRendition
        {
            MediaAssetId = asset.Id,
            Profile = profile,
            StorageKey = key,
            ChecksumSha256 = checksum,
            SizeBytes = new FileInfo(source).Length,
            MimeType = mimeType,
            Width = width,
            Height = height,
            DurationMs = durationMs,
        };
        db.MediaRenditions.Add(rendition);
        await db.SaveChangesAsync(Ct);
        return rendition;
    }

    private async Task<RotatedRendition> QueueAsync(
        Guid organizationId, string baseChecksum, short rotation, RotationStatus status = RotationStatus.Queued, TimeSpan? claimedAgo = null, int attempts = 0)
    {
        var row = new RotatedRendition
        {
            BaseChecksum = baseChecksum,
            Rotation = rotation,
            Status = status,
            ClaimedAt = DateTimeOffset.UtcNow - claimedAgo,
            Attempts = attempts,
        };
        await using var db = Context(organizationId);
        db.RotatedRenditions.Add(row);
        await db.SaveChangesAsync(Ct);
        return row;
    }

    private async Task<RotatedRendition> LoadAsync(RotatedRendition row)
    {
        await using var db = Context(row.OrganizationId);
        return await db.RotatedRenditions.AsNoTracking().SingleAsync(r => r.Id == row.Id, Ct);
    }

    private async Task<RotatedRendition> ReadyAsync(RotatedRendition row)
    {
        var after = await LoadAsync(row);
        Assert.True(after.Status == RotationStatus.Ready, after.FailureCode);
        Assert.Null(after.FailureCode);
        Assert.NotNull(after.CompletedAt);
        Assert.Equal($"renditions/{row.OrganizationId}/{after.ChecksumSha256}.{Path.GetExtension(after.StorageKey)![1..]}", after.StorageKey);
        return after;
    }

    private async Task<RotatedRendition> AssertFailedAsync(RotatedRendition row, string code)
    {
        var after = await LoadAsync(row);
        Assert.Equal(RotationStatus.Failed, after.Status);
        Assert.Equal(code, after.FailureCode);
        Assert.NotNull(after.CompletedAt);
        Assert.Null(after.StorageKey);
        return after;
    }

    /// <summary>The object matches the row's checksum and size.</summary>
    private async Task<string> DownloadAndVerifyAsync(RotatedRendition ready)
    {
        var path = Path.Combine(_dir, "download-" + Guid.CreateVersion7().ToString("N") + Path.GetExtension(ready.StorageKey));
        await garage.Storage.DownloadAsync(ready.StorageKey!, path, Ct);
        Assert.Equal(ready.ChecksumSha256, await MediaJob.Sha256Async(path, Ct));
        Assert.Equal(ready.SizeBytes, new FileInfo(path).Length);
        return path;
    }

    /// <summary>
    /// The red mark of the top-left corner, turned clockwise (player-spec.md §7.4): 90° puts it top
    /// right, 180° bottom right, 270° bottom left. The opposite corner stays black.
    /// </summary>
    private static async Task AssertMarkAtAsync(string image, int width, int height, short rotation)
    {
        var inset = MediaFixtures.Mark / 2;
        var (x, y) = rotation switch
        {
            90 => (width - inset, inset),
            180 => (width - inset, height - inset),
            _ => (inset, height - inset),
        };
        var mark = await MediaFixtures.PixelAsync(image, x, y);
        Assert.True(mark[0] > 150 && mark[1] < 100 && mark[2] < 100, $"({x},{y}) is not red: {string.Join(' ', mark)}");
        var opposite = await MediaFixtures.PixelAsync(image, width - 1 - x, height - 1 - y);
        Assert.True(opposite[0] < 60, $"({width - 1 - x},{height - 1 - y}) is not black: {string.Join(' ', opposite)}");
    }

    private static async Task<ImageProbe> ImageHeaderAsync(string path)
    {
        var run = await ExternalTool.RunAsync("vipsheader", ["-a", path], TimeSpan.FromMinutes(1), Ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
        return ImageProbe.Parse(run.Stdout);
    }
}
