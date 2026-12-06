using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Signora.Core.Advertisements;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Media;

/// <summary>api-spec.md §4.3: the media library, against PostgreSQL and Garage. Threats MEDIA-2, MEDIA-6.</summary>
public sealed class MediaEndpointsTests(PostgresFixture postgres, GarageFixture garage) : IClassFixture<GarageFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Upload

    [Fact]
    public async Task An_upload_goes_to_storage_and_complete_enqueues_the_pipeline()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var bytes = "fake jpeg bytes"u8.ToArray();

        using var start = await api.SendAsync(HttpMethod.Post, "/media/uploads", new { filename = " summer.jpg ", mimeType = "image/jpeg", sizeBytes = bytes.Length });

        Assert.Equal(HttpStatusCode.Created, start.StatusCode);
        var body = await ReadAsync(start);
        var asset = body.GetProperty("asset");
        var id = asset.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/media/{id}", start.Headers.Location?.ToString());
        Assert.Equal("summer.jpg", asset.GetProperty("name").GetString());
        Assert.Equal("image", asset.GetProperty("kind").GetString());
        Assert.Equal("uploading", asset.GetProperty("status").GetString());
        var upload = body.GetProperty("upload");
        Assert.Equal("PUT", upload.GetProperty("method").GetString());
        Assert.Equal("image/jpeg", upload.GetProperty("headers").GetProperty("Content-Type").GetString());
        var expiresAt = upload.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.InRange(expiresAt, DateTimeOffset.UtcNow.AddMinutes(55), DateTimeOffset.UtcNow.AddMinutes(61));
        var url = new Uri(upload.GetProperty("url").GetString()!);
        Assert.EndsWith($"/originals/{api.Tenant.Organization.Id}/{id}", url.AbsolutePath, StringComparison.Ordinal);

        await PutAsync(url, bytes, "image/jpeg");
        using var complete = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");

        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal("processing", (await ReadAsync(complete)).GetProperty("status").GetString());
        var job = Assert.Single(api.Jobs.Created);
        Assert.Equal(typeof(ProcessMediaAsset), job.Type);
        Assert.Equal(nameof(ProcessMediaAsset.RunAsync), job.Method.Name);
        Assert.Equal(api.Tenant.Organization.Id, job.Args[0]);
        Assert.Equal(id, job.Args[1]);

        await using var db = api.Db();
        var row = await db.MediaAssets.SingleAsync(a => a.Id == id, Ct);
        Assert.Equal(api.Tenant.User.Id, row.UploadedBy);
        Assert.Equal("summer.jpg", row.OriginalFilename);
        Assert.Equal(["media.uploaded"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    /// <summary>
    /// With the real Hangfire client: signora_app installs Hangfire's tables in the hangfire schema
    /// when the API enqueues before any worker ran (infrastructure.md §3), and the job lands on media.
    /// </summary>
    [Fact]
    public async Task The_api_installs_hangfire_and_enqueues_on_the_media_queue()
    {
        await using var api = await Api.StartAsync(postgres, garage, realJobs: true);
        var (id, url) = await api.StartUploadAsync(10);
        await PutAsync(url, new byte[10], "image/jpeg");

        using var response = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = api.Db();
        var queues = await db.Database
            .SqlQuery<string>($"SELECT q.queue AS \"Value\" FROM hangfire.jobqueue q JOIN hangfire.job j ON j.id = q.jobid WHERE j.arguments::text LIKE {"%" + id + "%"}")
            .ToListAsync(Ct);
        Assert.Equal(["media"], queues);
    }

    /// <summary>
    /// #113: Hangfire keeps its log provider in a static, so a host that starts later and is disposed
    /// must not break the enqueue of one still running (the test hosts of parallel classes do this).
    /// </summary>
    [Fact]
    public async Task An_enqueue_survives_another_host_that_started_later_and_is_gone()
    {
        await using var api = await Api.StartAsync(postgres, garage, realJobs: true);
        var (id, url) = await api.StartUploadAsync(10);
        await PutAsync(url, new byte[10], "image/jpeg");
        var other = await Api.StartAsync(postgres, garage, realJobs: true);
        other.ResolveJobClient();
        await other.DisposeAsync();

        using var response = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Record.Exception(() => Hangfire.Logging.LogProvider.GetLogger("probe").Log(Hangfire.Logging.LogLevel.Error, () => "x")));
    }

    [Fact]
    public void The_pipeline_runs_on_the_media_queue()
    {
        var queue = Assert.Single(typeof(ProcessMediaAsset).GetCustomAttributes(typeof(QueueAttribute), inherit: false));
        Assert.Equal("media", ((QueueAttribute)queue).Queue);
    }

    [Theory]
    [InlineData("""{"filename": "", "mimeType": "image/png", "sizeBytes": 10}""", "validation_failed", "filename")]
    [InlineData("""{"filename": "a\u0007.png", "mimeType": "image/png", "sizeBytes": 10}""", "validation_failed", "filename")]
    [InlineData("""{"filename": "a.png", "mimeType": "image/png", "sizeBytes": 0}""", "validation_failed", "sizeBytes")]
    [InlineData("""{"filename": "a.gif", "mimeType": "image/gif", "sizeBytes": 10}""", "unsupported_media_type", null)]
    [InlineData("""{"filename": "a.mkv", "mimeType": "VIDEO/MP4", "sizeBytes": 10}""", "unsupported_media_type", null)]
    [InlineData("""{"filename": "a.mp4", "mimeType": "video/mp4", "sizeBytes": 1001}""", "file_too_large", null)]
    public async Task Invalid_uploads_are_400(string body, string code, string? field)
    {
        await using var api = await Api.StartAsync(postgres, garage, maxUploadBytes: 1000);

        using var response = await api.SendAsync(HttpMethod.Post, "/media/uploads", Json(body));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal(code, problem.GetProperty("code").GetString());
        if (field is not null)
        {
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _));
        }

        await using var db = api.Db();
        Assert.False(await db.MediaAssets.AnyAsync(Ct));
    }

    [Fact]
    public async Task The_upload_limit_is_accepted_exactly()
    {
        await using var api = await Api.StartAsync(postgres, garage, maxUploadBytes: 1000);

        using var response = await api.SendAsync(HttpMethod.Post, "/media/uploads", new { filename = "a.mov", mimeType = "video/quicktime", sizeBytes = 1000 });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("video", (await ReadAsync(response)).GetProperty("asset").GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Complete_before_the_upload_is_409_upload_incomplete()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var (id, _) = await api.StartUploadAsync(10);

        using var response = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("upload_incomplete", (await ReadAsync(response)).GetProperty("code").GetString());
        Assert.Empty(api.Jobs.Created);
        await using var db = api.Db();
        Assert.Equal(MediaAssetStatus.Uploading, (await db.MediaAssets.SingleAsync(a => a.Id == id, Ct)).Status);
    }

    /// <summary>MEDIA-6: the presigned PUT does not fix the size, so complete checks it.</summary>
    [Theory]
    [InlineData(11)]
    [InlineData(9)]
    public async Task A_file_of_another_size_than_declared_is_refused_and_deleted(int actual)
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var (id, url) = await api.StartUploadAsync(10);
        await PutAsync(url, new byte[actual], "image/jpeg");

        using var response = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("upload_incomplete", (await ReadAsync(response)).GetProperty("code").GetString());
        Assert.Empty(api.Jobs.Created);
        Assert.Null(await garage.Storage.GetSizeAsync($"originals/{api.Tenant.Organization.Id}/{id}", Ct));
    }

    [Fact]
    public async Task Completing_again_changes_nothing()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var (id, url) = await api.StartUploadAsync(10);
        await PutAsync(url, new byte[10], "image/jpeg");
        using (var first = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete"))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        using var second = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("processing", (await ReadAsync(second)).GetProperty("status").GetString());
        Assert.Single(api.Jobs.Created);
    }

    // ---- Library

    [Fact]
    public async Task The_list_is_newest_first_filters_and_pages()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var poster = await api.AssetAsync(MediaKind.Image, name: "Summer poster");
        var clip = await api.AssetAsync(MediaKind.Video, name: "summer_clip");
        var failed = await api.AssetAsync(MediaKind.Video, name: "Winter", status: MediaAssetStatus.Failed);
        await api.AssetAsync(MediaKind.Image, name: "Summer gone", deleted: true);

        Assert.Equal([failed, clip, poster], await api.ListIdsAsync(""));
        Assert.Equal([clip, poster], await api.ListIdsAsync("?q=SUMMER"));
        Assert.Equal([clip], await api.ListIdsAsync("?q=r_c"));
        Assert.Equal([failed, clip], await api.ListIdsAsync("?kind=video"));
        Assert.Equal([failed], await api.ListIdsAsync("?status=failed"));

        using var first = await api.SendAsync(HttpMethod.Get, "/media?limit=2");
        var page = await ReadAsync(first);
        Assert.Equal([failed, clip], page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        var cursor = page.GetProperty("nextCursor").GetString();
        using var second = await api.SendAsync(HttpMethod.Get, $"/media?limit=2&cursor={cursor}");
        var rest = await ReadAsync(second);
        Assert.Equal([poster], rest.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("nextCursor").ValueKind);
    }

    [Theory]
    [InlineData("?kind=audio", "kind")]
    [InlineData("?status=0", "status")]
    [InlineData("?limit=201", "limit")]
    [InlineData("?cursor=nope", "cursor")]
    [InlineData("?q=a%00b", "q")]
    public async Task Invalid_list_queries_are_400(string query, string field)
    {
        await using var api = await Api.StartAsync(postgres, garage);

        using var response = await api.SendAsync(HttpMethod.Get, "/media" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task The_detail_has_renditions_rotations_usage_and_an_etag()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var (asset, rendition) = await postgres.ImageAssetAsync(api.Tenant.Organization.Id);
        await using (var db = api.Db())
        {
            db.Advertisements.AddRange(
                new Advertisement { Name = "One", MediaAssetId = asset.Id, DurationSeconds = 10 },
                new Advertisement { Name = "Two", MediaAssetId = asset.Id, DurationSeconds = 10 });
            db.RotatedRenditions.Add(new RotatedRendition { BaseChecksum = rendition.ChecksumSha256, Rotation = 90 });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, $"/media/{asset.Id}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag?.Tag);
        var body = await ReadAsync(response);
        Assert.Equal("ready", body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("failure").ValueKind);
        var only = Assert.Single(body.GetProperty("renditions").EnumerateArray().ToList());
        Assert.Equal("image_1080p", only.GetProperty("profile").GetString());
        Assert.Equal("sha256:" + rendition.ChecksumSha256, only.GetProperty("checksum").GetString());
        var rotation = Assert.Single(body.GetProperty("rotations").EnumerateArray().ToList());
        Assert.Equal(90, rotation.GetProperty("rotation").GetInt32());
        Assert.Equal("queued", rotation.GetProperty("status").GetString());
        Assert.Equal(2, body.GetProperty("usedBy").GetProperty("advertisements").GetInt32());
    }

    [Fact]
    public async Task A_failed_asset_shows_why()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Video, status: MediaAssetStatus.Failed, failureCode: "unsupported_codec");

        using var response = await api.SendAsync(HttpMethod.Get, $"/media/{id}");

        var failure = (await ReadAsync(response)).GetProperty("failure");
        Assert.Equal("unsupported_codec", failure.GetProperty("code").GetString());
        Assert.Equal("Not playable.", failure.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_deleted_asset_is_not_found()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image, deleted: true);

        using var get = await api.SendAsync(HttpMethod.Get, $"/media/{id}");
        using var thumbnail = await api.SendAsync(HttpMethod.Get, $"/media/{id}/thumbnail");
        using var delete = await api.SendAsync(HttpMethod.Delete, $"/media/{id}");

        Assert.All([get, thumbnail, delete], r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
    }

    [Fact]
    public async Task Renaming_is_audited_and_honors_if_match()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image);
        using var get = await api.SendAsync(HttpMethod.Get, $"/media/{id}");
        var etag = get.Headers.ETag!.Tag;

        using var renamed = await api.SendAsync(HttpMethod.Patch, $"/media/{id}", new { name = "  Spring  " }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var stale = await api.SendAsync(HttpMethod.Patch, $"/media/{id}", new { name = "Autumn" }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var empty = await api.SendAsync(HttpMethod.Patch, $"/media/{id}", new { name = " " });
        using var control = await api.SendAsync(HttpMethod.Patch, $"/media/{id}", new { name = "a\nb" });
        // 255 code points of two UTF-16 units each fit: the limit counts code points.
        using var emoji = await api.SendAsync(HttpMethod.Patch, $"/media/{id}", new { name = string.Concat(Enumerable.Repeat("\U0001F600", 255)) });

        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal("Spring", (await ReadAsync(renamed)).GetProperty("name").GetString());
        Assert.NotEqual(etag, renamed.Headers.ETag?.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, control.StatusCode);
        Assert.Equal(HttpStatusCode.OK, emoji.StatusCode);
        await using var db = api.Db();
        Assert.Equal(["media.updated", "media.updated"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    // ---- Delete

    [Fact]
    public async Task Deleting_hides_the_asset_and_keeps_the_row()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image);

        using var response = await api.SendAsync(HttpMethod.Delete, $"/media/{id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await api.ListIdsAsync(""));
        await using var db = api.Db();
        var row = await db.MediaAssets.IgnoreQueryFilters([Signora.Core.Data.SignoraDbContext.SoftDeleteFilter]).SingleAsync(a => a.Id == id, Ct);
        Assert.NotNull(row.DeletedAt);
        Assert.Equal(["media.deleted"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    [Fact]
    public async Task An_asset_in_use_by_an_advertisement_is_409()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image);
        var ad = new Advertisement { Name = "Poster", MediaAssetId = id, DurationSeconds = 10 };
        await using (var db = api.Db())
        {
            db.Advertisements.Add(ad);
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Delete, $"/media/{id}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("in_use", problem.GetProperty("code").GetString());
        var reference = Assert.Single(problem.GetProperty("references").EnumerateArray().ToList());
        Assert.Equal("advertisement", reference.GetProperty("type").GetString());
        Assert.Equal(ad.Id, reference.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task The_fallback_asset_is_409()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image);
        await using (var db = api.Db())
        {
            var organization = await db.CurrentOrganization.SingleAsync(Ct);
            organization.FallbackAssetId = id;
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Delete, $"/media/{id}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("in_use", (await ReadAsync(response)).GetProperty("code").GetString());
    }

    // ---- Reprocess

    [Fact]
    public async Task Reprocessing_a_failed_asset_clears_the_failure_and_enqueues()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Video, status: MediaAssetStatus.Failed, failureCode: "processing_timeout");

        using var response = await api.SendAsync(HttpMethod.Post, $"/media/{id}/reprocess");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("processing", body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("failure").ValueKind);
        Assert.Equal(id, Assert.Single(api.Jobs.Created).Args[1]);
        await using var db = api.Db();
        Assert.Equal(["media.reprocessed"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    [Fact]
    public async Task Reprocessing_an_unfinished_upload_is_409()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image, status: MediaAssetStatus.Uploading);

        using var response = await api.SendAsync(HttpMethod.Post, $"/media/{id}/reprocess");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("upload_incomplete", (await ReadAsync(response)).GetProperty("code").GetString());
        Assert.Empty(api.Jobs.Created);
    }

    // ---- Concurrency

    /// <summary>
    /// An advertisement create holds the asset share-locked until it commits (as
    /// AdvertisementEndpoints does): the delete waits for it, then sees the reference.
    /// </summary>
    [Fact]
    public async Task A_delete_waits_for_an_advertisement_taking_the_asset_and_then_refuses()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image);
        await using var other = api.Db();
        await using var transaction = await other.Database.BeginTransactionAsync(Ct);
        await other.Database.ExecuteSqlAsync($"SELECT 1 FROM media_asset WHERE id = {id} FOR SHARE", Ct);
        other.Advertisements.Add(new Advertisement { Name = "Racing", MediaAssetId = id, DurationSeconds = 10 });
        await other.SaveChangesAsync(Ct);

        var delete = api.SendAsync(HttpMethod.Delete, $"/media/{id}");
        await Task.Delay(500, Ct);
        Assert.False(delete.IsCompleted);
        await transaction.CommitAsync(Ct);

        using var response = await delete;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("in_use", (await ReadAsync(response)).GetProperty("code").GetString());
    }

    /// <summary>The other way round: an advertisement created while the delete holds the lock finds no asset.</summary>
    [Fact]
    public async Task An_advertisement_waits_for_a_delete_and_then_finds_no_asset()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image);
        await using var other = api.Db();
        await using var transaction = await other.Database.BeginTransactionAsync(Ct);
        var now = DateTimeOffset.UtcNow;
        await other.Database.ExecuteSqlAsync($"SELECT 1 FROM media_asset WHERE id = {id} FOR UPDATE", Ct);
        await other.Database.ExecuteSqlAsync($"UPDATE media_asset SET deleted_at = {now} WHERE id = {id}", Ct);

        var create = api.SendAsync(HttpMethod.Post, "/advertisements", new { name = "Late", mediaAssetId = id, durationSeconds = 10 });
        await Task.Delay(500, Ct);
        Assert.False(create.IsCompleted);
        await transaction.CommitAsync(Ct);

        using var response = await create;
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("errors").TryGetProperty("mediaAssetId", out _));
    }

    /// <summary>A rename that commits while complete waits for the row still lets complete move the status.</summary>
    [Fact]
    public async Task Complete_moves_the_status_past_a_concurrent_rename()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var (id, url) = await api.StartUploadAsync(10);
        await PutAsync(url, new byte[10], "image/jpeg");
        await using var other = api.Db();
        await using var transaction = await other.Database.BeginTransactionAsync(Ct);
        await other.Database.ExecuteSqlAsync($"UPDATE media_asset SET name = 'Renamed' WHERE id = {id}", Ct);

        var complete = api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");
        await Task.Delay(500, Ct);
        Assert.False(complete.IsCompleted);
        await transaction.CommitAsync(Ct);

        using var response = await complete;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("processing", body.GetProperty("status").GetString());
        Assert.Equal("Renamed", body.GetProperty("name").GetString());
        Assert.Single(api.Jobs.Created);
    }

    [Fact]
    public async Task Concurrent_completes_enqueue_once()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var (id, url) = await api.StartUploadAsync(10);
        await PutAsync(url, new byte[10], "image/jpeg");

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => api.SendAsync(HttpMethod.Post, $"/media/{id}/complete")));

        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("processing", (await ReadAsync(response)).GetProperty("status").GetString());
            response.Dispose();
        }

        Assert.Single(api.Jobs.Created);
    }

    [Fact]
    public async Task A_failed_enqueue_leaves_the_asset_processing_for_reprocess()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var (id, url) = await api.StartUploadAsync(10);
        await PutAsync(url, new byte[10], "image/jpeg");
        api.Jobs.Fail = true;

        using var complete = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");

        Assert.Equal(HttpStatusCode.OK, complete.StatusCode);
        Assert.Equal("processing", (await ReadAsync(complete)).GetProperty("status").GetString());
        Assert.Empty(api.Jobs.Created);

        api.Jobs.Fail = false;
        using var reprocess = await api.SendAsync(HttpMethod.Post, $"/media/{id}/reprocess");
        Assert.Equal(HttpStatusCode.OK, reprocess.StatusCode);
        Assert.Single(api.Jobs.Created);
    }

    [Theory]
    [InlineData("DELETE", "")]
    [InlineData("POST", "/reprocess")]
    public async Task Delete_and_reprocess_honor_if_match(string method, string suffix)
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Image);

        using var stale = await api.SendAsync(new HttpMethod(method), $"/media/{id}{suffix}", configure: r => r.Headers.IfMatch.ParseAdd("\"1\""));
        using var get = await api.SendAsync(HttpMethod.Get, $"/media/{id}");
        var etag = get.Headers.ETag!.Tag;
        using var current = await api.SendAsync(new HttpMethod(method), $"/media/{id}{suffix}", configure: r => r.Headers.IfMatch.ParseAdd(etag));

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.True(current.IsSuccessStatusCode);
    }

    // ---- Thumbnail and preview

    /// <summary>MEDIA-2: a fresh 15-minute URL per request, cached briefly by the browser, never logged.</summary>
    [Theory]
    [InlineData("thumbnail")]
    [InlineData("preview")]
    public async Task Thumbnail_and_preview_redirect_to_a_presigned_get_that_is_not_logged(string what)
    {
        var logs = new CapturedLogs();
        await using var api = await Api.StartAsync(postgres, garage, logs: logs);
        var (asset, rendition) = await postgres.ImageAssetAsync(api.Tenant.Organization.Id);
        var thumbnailKey = $"thumbnails/{api.Tenant.Organization.Id}/{asset.Id}.webp";
        await using (var db = api.Db())
        {
            var row = await db.MediaAssets.SingleAsync(a => a.Id == asset.Id, Ct);
            row.ThumbnailKey = thumbnailKey;
            await db.SaveChangesAsync(Ct);
        }

        var key = what == "thumbnail" ? thumbnailKey : rendition.StorageKey;
        await UploadAsync(key, what);

        using var response = await api.SendAsync(HttpMethod.Get, $"/media/{asset.Id}/{what}");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.Equal(TimeSpan.FromMinutes(10), response.Headers.CacheControl?.MaxAge);
        var location = response.Headers.Location!;
        Assert.Contains("X-Amz-Signature=", location.Query, StringComparison.Ordinal);
        // 15 minutes, give or take the SDK rounding its own clock to the second.
        Assert.Matches("X-Amz-Expires=(899|900)(&|$)", location.Query);
        using var http = new HttpClient();
        Assert.Equal(what, await http.GetStringAsync(location, Ct));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("X-Amz-Signature", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(logs.Messages);
    }

    [Fact]
    public async Task Without_a_thumbnail_or_rendition_it_is_404()
    {
        await using var api = await Api.StartAsync(postgres, garage);
        var id = await api.AssetAsync(MediaKind.Video, status: MediaAssetStatus.Processing);

        using var thumbnail = await api.SendAsync(HttpMethod.Get, $"/media/{id}/thumbnail");
        using var preview = await api.SendAsync(HttpMethod.Get, $"/media/{id}/preview");

        Assert.Equal(HttpStatusCode.NotFound, thumbnail.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, preview.StatusCode);
    }

    // ---- Roles

    [Fact]
    public async Task Viewers_only_read_the_library()
    {
        await using var api = await Api.StartAsync(postgres, garage, Role.Viewer);
        var id = await api.AssetAsync(MediaKind.Image);

        using (var list = await api.SendAsync(HttpMethod.Get, "/media"))
        using (var get = await api.SendAsync(HttpMethod.Get, $"/media/{id}"))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        }

        using var start = await api.SendAsync(HttpMethod.Post, "/media/uploads", new { filename = "a.png", mimeType = "image/png", sizeBytes = 10 });
        using var complete = await api.SendAsync(HttpMethod.Post, $"/media/{id}/complete");
        using var update = await api.SendAsync(HttpMethod.Patch, $"/media/{id}", new { name = "x" });
        using var delete = await api.SendAsync(HttpMethod.Delete, $"/media/{id}");
        using var reprocess = await api.SendAsync(HttpMethod.Post, $"/media/{id}/reprocess");
        Assert.All([start, complete, update, delete, reprocess], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    // ---- Helpers

    private static async Task PutAsync(Uri url, byte[] bytes, string contentType)
    {
        using var http = new HttpClient();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await http.PutAsync(url, content, Ct);
        response.EnsureSuccessStatusCode();
    }

    private async Task UploadAsync(string key, string text)
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, text, Ct);
            await garage.Storage.UploadAsync(key, file, "text/plain", Ct);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    /// <summary>Records the jobs the API enqueues; nothing runs them.</summary>
    private sealed class RecordingJobClient : IBackgroundJobClient
    {
        public ConcurrentQueue<Job> Created { get; } = new();

        /// <summary>Throws on enqueue, like Hangfire with its database unreachable.</summary>
        public bool Fail { get; set; }

        public string Create(Job job, IState state)
        {
            if (Fail)
            {
                throw new InvalidOperationException("Hangfire storage is unavailable.");
            }

            Created.Enqueue(job);
            return Guid.CreateVersion7().ToString();
        }

        public bool ChangeState(string jobId, IState state, string expectedState) => true;
    }

    /// <summary>Every log message at every level.</summary>
    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages;

        public ILogger CreateLogger(string categoryName) => new Logger(_messages);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                messages.Enqueue(state.ToString() ?? "");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                messages.Enqueue(formatter(state, exception) + exception);
        }
    }

    private sealed class Api(WebApplication app, PostgresFixture postgres, SeededTenant tenant, RecordingJobClient jobs) : IAsyncDisposable
    {
        private readonly HttpClient _client = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public RecordingJobClient Jobs => jobs;

        public static async Task<Api> StartAsync(
            PostgresFixture postgres,
            GarageFixture garage,
            Role role = Role.Editor,
            long? maxUploadBytes = null,
            CapturedLogs? logs = null,
            bool realJobs = false)
        {
            var tenant = await postgres.TenantAsync(role);
            var jobs = new RecordingJobClient();
            var app = await TestApi.StartAsync(
                connectionString: postgres.AppConnectionString,
                testAuth: true,
                configure: builder =>
                {
                    foreach (var (key, value) in garage.Settings())
                    {
                        builder.Configuration[key] = value;
                    }

                    if (maxUploadBytes is { } max)
                    {
                        builder.Configuration["Media:MaxUploadBytes"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    }

                    if (logs is not null)
                    {
                        builder.Configuration["Logging:LogLevel:Default"] = "Trace";
                        builder.Configuration["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace";
                        builder.Logging.ClearProviders().AddProvider(logs);
                    }

                    // Before AddSignoraApi: Hangfire registers its client only if none is there.
                    if (!realJobs)
                    {
                        builder.Services.AddSingleton<IBackgroundJobClient>(jobs);
                    }
                });
            return new Api(app, postgres, tenant, jobs);
        }

        /// <summary>Builds the host's Hangfire client now, which is what makes Hangfire's statics point at this host.</summary>
        public void ResolveJobClient() => app.Services.GetRequiredService<IBackgroundJobClient>();

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        public async Task<Guid> AssetAsync(
            MediaKind kind,
            string? name = null,
            MediaAssetStatus status = MediaAssetStatus.Ready,
            bool deleted = false,
            string? failureCode = null)
        {
            var asset = new MediaAsset
            {
                Kind = kind,
                Name = name ?? (kind == MediaKind.Video ? "clip.mp4" : "poster.jpg"),
                OriginalFilename = kind == MediaKind.Video ? "clip.mp4" : "poster.jpg",
                MimeType = kind == MediaKind.Video ? "video/mp4" : "image/jpeg",
                SizeBytes = 123_456,
                StorageKey = $"originals/{tenant.Organization.Id}/{Guid.CreateVersion7()}",
                Status = status,
                FailureCode = failureCode,
                FailureMessage = failureCode is null ? null : "Not playable.",
                DeletedAt = deleted ? DateTimeOffset.UtcNow : null,
            };
            await using var db = Db();
            db.MediaAssets.Add(asset);
            await db.SaveChangesAsync(Ct);
            return asset.Id;
        }

        public async Task<(Guid Id, Uri Url)> StartUploadAsync(long sizeBytes)
        {
            using var response = await SendAsync(HttpMethod.Post, "/media/uploads", new { filename = "a.jpg", mimeType = "image/jpeg", sizeBytes });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = await ReadAsync(response);
            return (body.GetProperty("asset").GetProperty("id").GetGuid(), new Uri(body.GetProperty("upload").GetProperty("url").GetString()!));
        }

        public async Task<List<Guid>> ListIdsAsync(string query)
        {
            using var response = await SendAsync(HttpMethod.Get, "/media" + query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return [.. (await ReadAsync(response)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];
        }

        public Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            object? body = null,
            Action<HttpRequestMessage>? configure = null)
        {
            var request = new HttpRequestMessage(method, TestApi.AppHost + "/api/v1" + path)
            {
                Content = body switch
                {
                    null => null,
                    HttpContent content => content,
                    _ => JsonContent.Create(body),
                },
            };
            TestAuth.SignIn(request.Headers, tenant.User.Id, tenant.Organization.Id);
            request.Headers.Add(TestAuth.RoleHeader, tenant.Membership.Role.ToString().ToLowerInvariant());
            if (method != HttpMethod.Get)
            {
                TestAuth.AddAntiforgery(request, app, tenant.User.Id);
            }

            configure?.Invoke(request);
            return _client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
        }
    }
}
