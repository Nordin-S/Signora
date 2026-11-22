using Hangfire.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;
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
    private readonly RecordingJobClient _jobs = new();
    private string _database = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Scratch => Path.Combine(_dir, "scratch");

    public async ValueTask InitializeAsync() => _database = await postgres.CreateDatabaseAsync();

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
    public async Task One_row_per_run_oldest_first_and_the_next_run_is_enqueued_while_rows_are_queued()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        var first = await QueueAsync(organizationId, rendition.ChecksumSha256, 90);
        var second = await QueueAsync(organizationId, rendition.ChecksumSha256, 270);

        await RunAsync();

        Assert.Equal(RotationStatus.Ready, (await LoadAsync(first)).Status);
        Assert.Equal(RotationStatus.Queued, (await LoadAsync(second)).Status);
        Assert.Equal(nameof(ProcessRotations), Assert.Single(_jobs.Jobs).Type.Name);

        await RunAsync();

        Assert.Equal(RotationStatus.Ready, (await LoadAsync(second)).Status);
        // Nothing is left, so the chain ends; the minutely run carries on.
        Assert.Single(_jobs.Jobs);
    }

    [Fact]
    public async Task A_run_with_nothing_queued_does_nothing()
    {
        await RunAsync();

        Assert.Empty(_jobs.Jobs);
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
    public async Task Expired_claim_is_queued_again_and_a_live_one_is_left_alone()
    {
        var organizationId = await OrganizationAsync();
        var rendition = await ImageRenditionAsync(organizationId, 320, 180);
        // Image: a 2-minute timeout plus 5 minutes.
        var expired = await QueueAsync(organizationId, rendition.ChecksumSha256, 90, RotationStatus.Processing, TimeSpan.FromMinutes(8), attempts: 1);
        var live = await QueueAsync(organizationId, rendition.ChecksumSha256, 180, RotationStatus.Processing, TimeSpan.FromMinutes(6), attempts: 1);

        await RunAsync();

        var ready = await ReadyAsync(expired);
        Assert.Equal(2, ready.Attempts);
        var untouched = await LoadAsync(live);
        Assert.Equal(RotationStatus.Processing, untouched.Status);
        Assert.Equal(1, untouched.Attempts);
    }

    [Fact]
    public async Task Video_claim_expires_after_four_times_its_duration_plus_fifteen_minutes()
    {
        var organizationId = await OrganizationAsync();
        var (rendition, _) = await VideoRenditionAsync(organizationId, 320, 180);
        // 1 s of video: 4 s + 10 min + 5 min.
        var live = await QueueAsync(organizationId, rendition.ChecksumSha256, 90, RotationStatus.Processing, TimeSpan.FromMinutes(15), attempts: 1);
        var expired = await QueueAsync(organizationId, rendition.ChecksumSha256, 180, RotationStatus.Processing, TimeSpan.FromMinutes(15.2), attempts: 1);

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
        var row = await QueueAsync(organizationId, rendition.ChecksumSha256, 90, RotationStatus.Processing, TimeSpan.FromMinutes(8), attempts: 3);

        await RunAsync();

        var failed = await AssertFailedAsync(row, "worker_crashed");
        Assert.Equal(3, failed.Attempts);
        Assert.Empty(_jobs.Jobs);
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
        var claimed = await RotationClaims.ClaimNextAsync(db, DateTimeOffset.UtcNow, Ct);

        Assert.Equal(next.Id, claimed?.Id);
        Assert.Equal(RotationStatus.Processing, claimed!.Status);
        Assert.Equal(1, claimed.Attempts);
        Assert.NotNull(claimed.ClaimedAt);
    }

    private async Task RunAsync()
    {
        await using var db = Context();
        var job = new ProcessRotations(db, db.Tenant, garage.Storage, new MediaProcessingSettings { ScratchPath = Scratch }, _jobs, TimeProvider.System, NullLogger<ProcessRotations>.Instance)
        {
            RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero],
        };
        await job.RunAsync(Ct);

        // The run's scratch directory goes, whatever the outcome.
        Assert.False(Directory.Exists(Scratch) && Directory.EnumerateFileSystemEntries(Scratch).Any());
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

    private async Task<(MediaRendition Rendition, string Source)> VideoRenditionAsync(Guid organizationId, int width, int height)
    {
        var source = Path.Combine(_dir, $"base-{Guid.CreateVersion7():N}.mp4");
        await MediaFixtures.MarkedVideoAsync(source, width, height);
        return (await RenditionAsync(organizationId, MediaKind.Video, RenditionProfile.H264_1080p30, "video/mp4", "mp4", source, width, height, 1000), source);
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

/// <summary>Records the jobs a job enqueues, instead of writing them to Hangfire's storage.</summary>
internal sealed class RecordingJobClient : Hangfire.IBackgroundJobClient
{
    private readonly List<Job> _jobs = [];

    public IReadOnlyList<Job> Jobs
    {
        get
        {
            lock (_jobs)
            {
                return [.. _jobs];
            }
        }
    }

    public string Create(Job job, Hangfire.States.IState state)
    {
        lock (_jobs)
        {
            _jobs.Add(job);
        }

        return Guid.CreateVersion7().ToString();
    }

    public bool ChangeState(string jobId, Hangfire.States.IState state, string expectedState) => true;
}
