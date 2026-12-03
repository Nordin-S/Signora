using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Advertisements;

/// <summary>api-spec.md §4.4: advertisements in the management API.</summary>
public sealed class AdvertisementEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Create, read, update, delete

    [Fact]
    public async Task An_editor_creates_an_image_advertisement()
    {
        await using var api = await Api.StartAsync(postgres);
        var asset = await api.AssetAsync(MediaKind.Image);

        using var response = await api.SendAsync(HttpMethod.Post, "/advertisements", new
        {
            name = "  Summer Promotion ",
            mediaAssetId = asset,
            durationSeconds = 15,
            fit = "cover",
            backgroundColor = "#FFAA00",
            enabled = false,
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag?.Tag);
        var ad = await ReadAsync(response);
        var id = ad.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/advertisements/{id}", response.Headers.Location?.ToString());
        Assert.Equal("Summer Promotion", ad.GetProperty("name").GetString());
        Assert.Equal(asset, ad.GetProperty("media").GetProperty("id").GetGuid());
        Assert.Equal("image", ad.GetProperty("media").GetProperty("kind").GetString());
        Assert.Equal(15, ad.GetProperty("durationSeconds").GetInt32());
        Assert.Equal("cover", ad.GetProperty("fit").GetString());
        Assert.Equal("#ffaa00", ad.GetProperty("backgroundColor").GetString());
        Assert.False(ad.GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Array, ad.GetProperty("aspectWarnings").ValueKind);

        await using var db = api.Db();
        var row = await db.Advertisements.SingleAsync(a => a.Id == id, Ct);
        Assert.Equal(api.Tenant.User.Id, row.CreatedBy);
        Assert.False(row.Enabled);
        Assert.Equal(["advertisement.created"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_video_advertisement_has_no_duration_and_inherits_by_default()
    {
        await using var api = await Api.StartAsync(postgres);
        var asset = await api.AssetAsync(MediaKind.Video);

        using var response = await api.SendAsync(HttpMethod.Post, "/advertisements", Body("Clip", asset, null));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var ad = await ReadAsync(response);
        Assert.Equal(JsonValueKind.Null, ad.GetProperty("durationSeconds").ValueKind);
        Assert.Equal(JsonValueKind.Null, ad.GetProperty("fit").ValueKind);
        Assert.Equal(JsonValueKind.Null, ad.GetProperty("backgroundColor").ValueKind);
        Assert.True(ad.GetProperty("enabled").GetBoolean());
    }

    [Theory]
    [InlineData("image", """{"name": "", "durationSeconds": 10}""", "name")]
    [InlineData("image", """{"name": "Ad", "durationSeconds": null}""", "durationSeconds")]
    [InlineData("image", """{"name": "Ad", "durationSeconds": 0}""", "durationSeconds")]
    [InlineData("image", """{"name": "Ad", "durationSeconds": 3601}""", "durationSeconds")]
    [InlineData("video", """{"name": "Ad", "durationSeconds": 10}""", "durationSeconds")]
    [InlineData("image", """{"name": "Ad", "durationSeconds": 10, "backgroundColor": "black"}""", "backgroundColor")]
    [InlineData("image", """{"name": "Ad", "durationSeconds": 10, "backgroundColor": "#00000"}""", "backgroundColor")]
    [InlineData("image", """{"name": "Ad", "durationSeconds": 10, "backgroundColor": "#000000\n"}""", "backgroundColor")]
    [InlineData("image", """{"name": "NAME", "durationSeconds": 10}""", "name")]
    [InlineData("image", """{"name": "Ad\u0000", "durationSeconds": 10}""", "name")]
    [InlineData("image", """{"name": "A\nd", "durationSeconds": 10}""", "name")]
    public async Task Invalid_advertisements_are_400(string kind, string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);
        var asset = await api.AssetAsync(kind == "video" ? MediaKind.Video : MediaKind.Image);
        var json = body
            .Replace("NAME", new string('x', 201), StringComparison.Ordinal)
            .Replace("{", $$"""{"mediaAssetId": "{{asset}}", """, StringComparison.Ordinal);

        using var response = await api.SendAsync(HttpMethod.Post, "/advertisements", Json(json));

        await AssertInvalidAsync(response, field);
    }

    /// <summary>The limit counts characters as PostgreSQL does: an emoji is one, not two UTF-16 units.</summary>
    [Fact]
    public async Task A_name_of_200_characters_beyond_the_bmp_is_valid()
    {
        await using var api = await Api.StartAsync(postgres);
        var asset = await api.AssetAsync(MediaKind.Image);
        var name = string.Concat(Enumerable.Repeat("\U0001F600", 150));

        using var response = await api.SendAsync(HttpMethod.Post, "/advertisements", Body(name, asset, 10));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(name, (await ReadAsync(response)).GetProperty("name").GetString());
    }

    /// <summary>Enums are names only: an integer is no fit (api-spec.md §2).</summary>
    [Theory]
    [InlineData("\"zoom\"")]
    [InlineData("7")]
    [InlineData("0")]
    public async Task An_unknown_fit_is_400(string fit)
    {
        await using var api = await Api.StartAsync(postgres);
        var asset = await api.AssetAsync(MediaKind.Image);

        using var response = await api.SendAsync(HttpMethod.Post, "/advertisements", Json(
            $$"""{"name": "Ad", "mediaAssetId": "{{asset}}", "durationSeconds": 10, "fit": {{fit}}}"""));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", (await ReadAsync(response)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(MediaAssetStatus.Uploading)]
    [InlineData(MediaAssetStatus.Processing)]
    [InlineData(MediaAssetStatus.Failed)]
    public async Task The_media_must_be_ready(MediaAssetStatus status)
    {
        await using var api = await Api.StartAsync(postgres);
        var asset = await api.AssetAsync(MediaKind.Image, status: status);

        using var response = await api.SendAsync(HttpMethod.Post, "/advertisements", Body("Ad", asset, 10));

        await AssertInvalidAsync(response, "mediaAssetId");
    }

    /// <summary>database-schema.md §3, step 6: another tenant's asset answers like a missing or deleted one.</summary>
    [Fact]
    public async Task Unknown_deleted_and_foreign_media_get_the_same_answer()
    {
        await using var api = await Api.StartAsync(postgres);
        var other = await postgres.TenantAsync();
        var (foreign, _) = await postgres.ImageAssetAsync(other.Organization.Id);
        var deleted = await api.AssetAsync(MediaKind.Image, deleted: true);

        var details = new List<string>();
        foreach (var asset in new[] { Guid.CreateVersion7(), deleted, foreign.Id })
        {
            using var response = await api.SendAsync(HttpMethod.Post, "/advertisements", Body("Ad", asset, 10));
            var problem = await AssertInvalidAsync(response, "mediaAssetId");
            details.Add(problem.GetProperty("errors").GetProperty("mediaAssetId").GetRawText());
        }

        Assert.Single(details.Distinct());
        await using var db = api.Db();
        Assert.False(await db.Advertisements.AnyAsync(a => a.Name == "Ad", Ct));
    }

    [Fact]
    public async Task Patch_cannot_point_at_another_tenants_media()
    {
        await using var api = await Api.StartAsync(postgres);
        var other = await postgres.TenantAsync();
        var (foreign, _) = await postgres.ImageAssetAsync(other.Organization.Id);
        var ad = await api.CreateAsync(Body("Ad", await api.AssetAsync(MediaKind.Image), 10));

        using var response = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { mediaAssetId = foreign.Id });

        await AssertInvalidAsync(response, "mediaAssetId");
    }

    [Fact]
    public async Task A_viewer_can_only_read()
    {
        await using var api = await Api.StartAsync(postgres, Role.Viewer);
        var asset = await api.AssetAsync(MediaKind.Image);
        var ad = await api.SeedAdvertisementAsync(asset);

        using (var list = await api.SendAsync(HttpMethod.Get, "/advertisements"))
        using (var get = await api.SendAsync(HttpMethod.Get, $"/advertisements/{ad}"))
        {
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        }

        using var create = await api.SendAsync(HttpMethod.Post, "/advertisements", Body("Ad", asset, 10));
        using var update = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { name = "Other" });
        using var delete = await api.SendAsync(HttpMethod.Delete, $"/advertisements/{ad}");
        Assert.All([create, update, delete], r => Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode));
    }

    [Fact]
    public async Task An_unknown_advertisement_is_404()
    {
        await using var api = await Api.StartAsync(postgres);

        using var get = await api.SendAsync(HttpMethod.Get, $"/advertisements/{Guid.CreateVersion7()}");
        using var delete = await api.SendAsync(HttpMethod.Delete, $"/advertisements/{Guid.CreateVersion7()}");

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
    }

    [Fact]
    public async Task Patch_changes_only_the_fields_sent_and_audits_them()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.CreateAsync(new
        {
            name = "Ad",
            mediaAssetId = await api.AssetAsync(MediaKind.Image),
            durationSeconds = 10,
            fit = "cover",
            backgroundColor = "#000000",
            enabled = true,
        });

        using var response = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { name = "Renamed", backgroundColor = (string?)null });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag?.Tag);
        var body = await ReadAsync(response);
        Assert.Equal("Renamed", body.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("backgroundColor").ValueKind);
        Assert.Equal("cover", body.GetProperty("fit").GetString());
        Assert.Equal(10, body.GetProperty("durationSeconds").GetInt32());

        await using var db = api.Db();
        var audit = await db.AuditLog.SingleAsync(a => a.TargetId == ad && a.Action == "advertisement.updated", Ct);
        var changes = JsonDocument.Parse(audit.Details).RootElement.GetProperty("changes");
        Assert.Equal(["backgroundColor", "name"], changes.EnumerateObject().Select(p => p.Name).Order());
    }

    /// <summary>The duration rule holds for the result: swapping an image for a video clears the duration in the same request.</summary>
    [Fact]
    public async Task Patch_checks_the_duration_against_the_new_media()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.CreateAsync(Body("Ad", await api.AssetAsync(MediaKind.Image), 10));
        var video = await api.AssetAsync(MediaKind.Video);

        using var kept = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { mediaAssetId = video });
        await AssertInvalidAsync(kept, "durationSeconds");

        using var cleared = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { mediaAssetId = video, durationSeconds = (int?)null });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        var body = await ReadAsync(cleared);
        Assert.Equal("video", body.GetProperty("media").GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("durationSeconds").ValueKind);

        using var removed = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { mediaAssetId = (Guid?)null });
        await AssertInvalidAsync(removed, "mediaAssetId");
    }

    [Theory]
    [InlineData("""{"backgroundColor": "#000000\n"}""", "backgroundColor")]
    [InlineData("""{"name": "Ad\u0000"}""", "name")]
    [InlineData("""{"fit": 1}""", null)]
    public async Task Invalid_patches_are_400_and_change_nothing(string body, string? field)
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.CreateAsync(Body("Ad", await api.AssetAsync(MediaKind.Image), 10));

        using var response = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", Json(body));

        if (field is null)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("validation_failed", (await ReadAsync(response)).GetProperty("code").GetString());
        }
        else
        {
            await AssertInvalidAsync(response, field);
        }

        await using var db = api.Db();
        var row = await db.Advertisements.SingleAsync(a => a.Id == ad, Ct);
        Assert.Equal("Ad", row.Name);
        Assert.Null(row.BackgroundColor);
        Assert.Null(row.Fit);
    }

    [Fact]
    public async Task Patch_honors_if_match()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.CreateAsync(Body("Ad", await api.AssetAsync(MediaKind.Image), 10));
        using var get = await api.SendAsync(HttpMethod.Get, $"/advertisements/{ad}");
        var etag = get.Headers.ETag!.Tag;

        using var first = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { name = "One" }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var stale = await api.SendAsync(HttpMethod.Patch, $"/advertisements/{ad}", new { name = "Two" }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var staleDelete = await api.SendAsync(HttpMethod.Delete, $"/advertisements/{ad}", configure: r => r.Headers.IfMatch.ParseAdd(etag));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotEqual(etag, first.Headers.ETag?.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleDelete.StatusCode);
        await using var db = api.Db();
        Assert.Equal("One", await db.Advertisements.Where(a => a.Id == ad).Select(a => a.Name).SingleAsync(Ct));
    }

    [Fact]
    public async Task Delete_removes_the_advertisement_and_audits_it()
    {
        await using var api = await Api.StartAsync(postgres);
        var ad = await api.CreateAsync(Body("Doomed", await api.AssetAsync(MediaKind.Image), 10));

        using var response = await api.SendAsync(HttpMethod.Delete, $"/advertisements/{ad}");
        using var get = await api.SendAsync(HttpMethod.Get, $"/advertisements/{ad}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        await using var db = api.Db();
        var audit = await db.AuditLog.SingleAsync(a => a.TargetId == ad && a.Action == "advertisement.deleted", Ct);
        Assert.Equal("Doomed", JsonDocument.Parse(audit.Details).RootElement.GetProperty("name").GetString());
    }

    // ---- List

    [Fact]
    public async Task The_list_filters_by_name_kind_and_enabled()
    {
        await using var api = await Api.StartAsync(postgres);
        var image = await api.AssetAsync(MediaKind.Image);
        var video = await api.AssetAsync(MediaKind.Video);
        var summer = await api.CreateAsync(Body("Summer 50%", image, 10));
        var winter = await api.CreateAsync(Body("Winter", image, 10, enabled: false));
        var clip = await api.CreateAsync(Body("Summer clip", video, null));

        Assert.Equal([summer, clip, winter], await api.ListIdsAsync(""));
        Assert.Equal([summer, clip], await api.ListIdsAsync("?q=SUMMER"));
        Assert.Equal([summer], await api.ListIdsAsync("?q=50%25"));
        Assert.Equal([summer, winter], await api.ListIdsAsync("?kind=image"));
        Assert.Equal([clip], await api.ListIdsAsync("?kind=video"));
        Assert.Equal([winter], await api.ListIdsAsync("?enabled=false"));
        Assert.Equal([summer, clip], await api.ListIdsAsync("?enabled=true"));

        using var bad = await api.SendAsync(HttpMethod.Get, "/advertisements?kind=audio");
        await AssertInvalidAsync(bad, "kind");
        using var nul = await api.SendAsync(HttpMethod.Get, "/advertisements?q=a%00b");
        await AssertInvalidAsync(nul, "q");
    }

    [Fact]
    public async Task The_list_pages_by_name()
    {
        await using var api = await Api.StartAsync(postgres);
        var image = await api.AssetAsync(MediaKind.Image);
        var ids = new List<Guid>();
        foreach (var name in new[] { "A", "B", "B", "C", "D" })
        {
            ids.Add(await api.CreateAsync(Body(name, image, 10)));
        }

        var seen = new List<Guid>();
        string? cursor = null;
        do
        {
            using var response = await api.SendAsync(HttpMethod.Get, "/advertisements?limit=2" + (cursor is null ? "" : "&cursor=" + cursor));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var page = await ReadAsync(response);
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
            Assert.False(page.GetProperty("items")[0].TryGetProperty("aspectWarnings", out _));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(ids, seen);

        using var bad = await api.SendAsync(HttpMethod.Get, "/advertisements?cursor=nonsense");
        await AssertInvalidAsync(bad, "cursor");
    }

    // ---- Aspect warnings

    /// <summary>
    /// Every device not revoked counts while there are no deployments (api-spec.md §4.4), in its
    /// effective orientation: the resolution turned by its rotation.
    /// </summary>
    [Fact]
    public async Task Aspect_warnings_count_devices_whose_orientation_differs()
    {
        await using var api = await Api.StartAsync(postgres);
        await using (var db = api.Db())
        {
            db.Devices.AddRange(
                new Device { Name = "Landscape" },
                new Device { Name = "Landscape too", Rotation = 180 },
                new Device { Name = "Portrait", Rotation = 90 },
                new Device { Name = "Portrait 720p", Rotation = 270, ResolutionOverrideWidth = 1280, ResolutionOverrideHeight = 720 },
                new Device { Name = "Revoked portrait", Rotation = 90, RevokedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var landscape = await api.CreateAsync(Body("Landscape", await api.AssetAsync(MediaKind.Image, 3840, 2160), 10));
        var portrait = await api.CreateAsync(Body("Portrait", await api.AssetAsync(MediaKind.Image, 1080, 1920), 10));
        var square = await api.CreateAsync(Body("Square", await api.AssetAsync(MediaKind.Image, 1000, 1000), 10));

        Assert.Equal(
            ["1:720x1280 (portrait):3840x2160 (landscape)", "1:1080x1920 (portrait):3840x2160 (landscape)"],
            await api.WarningsAsync(landscape));
        Assert.Equal(["2:1920x1080 (landscape):1080x1920 (portrait)"], await api.WarningsAsync(portrait));
        Assert.Empty(await api.WarningsAsync(square));
    }

    private static object Body(string name, Guid asset, int? durationSeconds, bool enabled = true) => new
    {
        name,
        mediaAssetId = asset,
        durationSeconds,
        fit = (string?)null,
        backgroundColor = (string?)null,
        enabled,
    };

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static async Task<JsonElement> AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.GetRawText());
        return problem;
    }

    private sealed class Api(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        private readonly HttpClient _client = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<Api> StartAsync(PostgresFixture postgres, Role role = Role.Editor)
        {
            var tenant = await postgres.TenantAsync(role);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new Api(app, postgres, tenant);
        }

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        /// <summary>An asset of this tenant; ready unless <paramref name="status"/> says otherwise.</summary>
        public async Task<Guid> AssetAsync(
            MediaKind kind,
            int width = 1920,
            int height = 1080,
            MediaAssetStatus status = MediaAssetStatus.Ready,
            bool deleted = false)
        {
            var asset = new MediaAsset
            {
                Kind = kind,
                Name = kind == MediaKind.Video ? "clip.mp4" : "poster.jpg",
                OriginalFilename = kind == MediaKind.Video ? "clip.mp4" : "poster.jpg",
                MimeType = kind == MediaKind.Video ? "video/mp4" : "image/jpeg",
                SizeBytes = 123_456,
                StorageKey = $"originals/{tenant.Organization.Id}/{Guid.CreateVersion7()}",
                Width = width,
                Height = height,
                DurationMs = kind == MediaKind.Video ? 20_000 : null,
                Status = status,
                DeletedAt = deleted ? DateTimeOffset.UtcNow : null,
            };
            await using var db = Db();
            db.MediaAssets.Add(asset);
            await db.SaveChangesAsync(Ct);
            return asset.Id;
        }

        /// <summary>An advertisement written directly, for tests whose member may not create one.</summary>
        public async Task<Guid> SeedAdvertisementAsync(Guid asset)
        {
            var ad = new Signora.Core.Advertisements.Advertisement { Name = "Seeded", MediaAssetId = asset, DurationSeconds = 10 };
            await using var db = Db();
            db.Advertisements.Add(ad);
            await db.SaveChangesAsync(Ct);
            return ad.Id;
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

        public async Task<Guid> CreateAsync(object body)
        {
            using var response = await SendAsync(HttpMethod.Post, "/advertisements", body);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadAsync(response)).GetProperty("id").GetGuid();
        }

        public async Task<List<Guid>> ListIdsAsync(string query)
        {
            using var response = await SendAsync(HttpMethod.Get, "/advertisements" + query);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return [.. (await ReadAsync(response)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid())];
        }

        /// <summary>The detail's warnings as <c>count:screen:media</c>.</summary>
        public async Task<List<string>> WarningsAsync(Guid ad)
        {
            using var response = await SendAsync(HttpMethod.Get, $"/advertisements/{ad}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return [.. (await ReadAsync(response)).GetProperty("aspectWarnings").EnumerateArray().Select(w =>
                $"{w.GetProperty("deviceCount").GetInt32()}:{w.GetProperty("screen").GetString()}:{w.GetProperty("media").GetString()}")];
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await app.DisposeAsync();
        }
    }
}
