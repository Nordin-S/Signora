using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Organizations;

/// <summary>api-spec.md §4.1: <c>PATCH /organization</c>, with its fallback image (infrastructure.md §4.2).</summary>
public sealed class OrganizationEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_owner_updates_the_settings_and_it_is_audited()
    {
        await using var api = await Api.StartAsync(postgres);

        using var before = await api.SendAsync(HttpMethod.Get, "/organization");
        var etag = before.Headers.ETag;
        using var response = await api.SendAsync(
            HttpMethod.Patch,
            "/organization",
            new { name = "  Example AB ", defaultFit = "cover", defaultBackgroundColor = "#1A2B3C" },
            request => request.Headers.IfMatch.Add(etag!));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Example AB", body.GetProperty("name").GetString());
        Assert.Equal("cover", body.GetProperty("defaultFit").GetString());
        Assert.Equal("#1a2b3c", body.GetProperty("defaultBackgroundColor").GetString());
        Assert.NotEqual(etag, response.Headers.ETag);

        await using var db = api.Db();
        var audit = await db.AuditLog.SingleAsync(a => a.Action == "organization.updated", Ct);
        Assert.Equal(api.Tenant.Organization.Id, audit.TargetId);
    }

    [Fact]
    public async Task Only_the_fields_sent_change()
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Patch, "/organization", new { defaultFit = "stretch" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("stretch", body.GetProperty("defaultFit").GetString());
        Assert.Equal("#000000", body.GetProperty("defaultBackgroundColor").GetString());
        Assert.Equal(api.Tenant.Organization.Name, body.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData(Role.Administrator)]
    [InlineData(Role.Editor)]
    [InlineData(Role.Viewer)]
    public async Task Only_the_owner_may_update(Role role)
    {
        await using var api = await Api.StartAsync(postgres, role);

        using var response = await api.SendAsync(HttpMethod.Patch, "/organization", new { name = "Taken" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await using var db = api.Db();
        Assert.NotEqual("Taken", (await db.CurrentOrganization.SingleAsync(Ct)).Name);
    }

    [Fact]
    public async Task A_viewer_reads_the_organization()
    {
        await using var api = await Api.StartAsync(postgres, Role.Viewer);

        using var response = await api.SendAsync(HttpMethod.Get, "/organization");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.ETag);
    }

    [Theory]
    [InlineData("""{"name": ""}""", "name")]
    [InlineData("""{"name": null}""", "name")]
    [InlineData("""{"name": "a\u0000b"}""", "name")]
    [InlineData("""{"name": "a\u0007b"}""", "name")]
    [InlineData("""{"defaultFit": null}""", "defaultFit")]
    [InlineData("""{"defaultBackgroundColor": "#12345"}""", "defaultBackgroundColor")]
    [InlineData("""{"defaultBackgroundColor": "#123456\n"}""", "defaultBackgroundColor")]
    [InlineData("""{"defaultBackgroundColor": null}""", "defaultBackgroundColor")]
    public async Task Invalid_settings_are_400(string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Patch, "/organization", new StringContent(body, new MediaTypeHeaderValue("application/json")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _));
    }

    [Fact]
    public async Task A_name_counts_code_points_not_utf16_units()
    {
        await using var api = await Api.StartAsync(postgres);

        // 200 emoji are 400 UTF-16 units but 200 characters; 201 are too many.
        using var fits = await api.SendAsync(HttpMethod.Patch, "/organization", new { name = string.Concat(Enumerable.Repeat("\U0001F600", 200)) });
        using var tooLong = await api.SendAsync(HttpMethod.Patch, "/organization", new { name = string.Concat(Enumerable.Repeat("\U0001F600", 201)) });

        Assert.Equal(HttpStatusCode.OK, fits.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    }

    [Fact]
    public async Task A_numeric_fit_is_rejected()
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Patch, "/organization", new StringContent("""{"defaultFit": 1}""", new MediaTypeHeaderValue("application/json")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task If_Match_is_412_on_a_mismatch_only()
    {
        await using var api = await Api.StartAsync(postgres);

        using var stale = await api.SendAsync(HttpMethod.Patch, "/organization", new { name = "Stale" }, request => request.Headers.TryAddWithoutValidation("If-Match", "\"1\""));
        using var without = await api.SendAsync(HttpMethod.Patch, "/organization", new { name = "Fresh" });

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, without.StatusCode);
    }

    // ---- Fallback

    [Fact]
    public async Task A_fallback_change_queues_the_rotations_in_use_and_clearing_it_queues_nothing()
    {
        await using var api = await Api.StartAsync(postgres);
        var (asset, rendition) = await postgres.ImageAssetAsync(api.Tenant.Organization.Id);
        await using (var db = api.Db())
        {
            db.Devices.AddRange(
                new Device { Name = "Portrait", Rotation = 90 },
                new Device { Name = "Upside down", Rotation = 180, RevokedAt = DateTimeOffset.UtcNow },
                new Device { Name = "Landscape", Rotation = 0 });
            await db.SaveChangesAsync(Ct);
        }

        using var set = await api.SendAsync(HttpMethod.Patch, "/organization", new { fallbackAssetId = asset.Id });

        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal(asset.Id, (await set.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("fallbackAssetId").GetGuid());
        await using (var db = api.Db())
        {
            var queued = await db.RotatedRenditions.SingleAsync(Ct);
            Assert.Equal(rendition.ChecksumSha256, queued.BaseChecksum);
            Assert.Equal((short)90, queued.Rotation);
            Assert.Equal(RotationStatus.Queued, queued.Status);
        }

        using var clear = await api.SendAsync(HttpMethod.Patch, "/organization", new { fallbackAssetId = (Guid?)null });

        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await clear.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("fallbackAssetId").ValueKind);
        await using var after = api.Db();
        Assert.Equal(1, await after.RotatedRenditions.CountAsync(Ct));
    }

    [Fact]
    public async Task The_fallback_must_be_a_ready_image_of_this_organization()
    {
        await using var api = await Api.StartAsync(postgres);
        var other = await postgres.TenantAsync();
        var (foreign, _) = await postgres.ImageAssetAsync(other.Organization.Id);
        var video = await api.AssetAsync(MediaKind.Video);
        var processing = await api.AssetAsync(MediaKind.Image, MediaAssetStatus.Processing);
        var deleted = await api.AssetAsync(MediaKind.Image, deleted: true);

        foreach (var id in new[] { foreign.Id, video, processing, deleted, Guid.CreateVersion7() })
        {
            using var response = await api.SendAsync(HttpMethod.Patch, "/organization", new { fallbackAssetId = id });

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("fallbackAssetId", out _));
        }

        await using var db = api.Db();
        Assert.Null((await db.CurrentOrganization.SingleAsync(Ct)).FallbackAssetId);
        Assert.False(await db.RotatedRenditions.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_rejected_update_changes_nothing()
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Patch, "/organization", new { name = "Renamed", fallbackAssetId = Guid.CreateVersion7() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await using var db = api.Db();
        Assert.NotEqual("Renamed", (await db.CurrentOrganization.SingleAsync(Ct)).Name);
    }

    private sealed class Api(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        private readonly HttpClient _client = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<Api> StartAsync(PostgresFixture postgres, Role role = Role.Owner)
        {
            var tenant = await postgres.TenantAsync(role);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new Api(app, postgres, tenant);
        }

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        public async Task<Guid> AssetAsync(MediaKind kind, MediaAssetStatus status = MediaAssetStatus.Ready, bool deleted = false)
        {
            var asset = new MediaAsset
            {
                Kind = kind,
                Name = kind == MediaKind.Video ? "clip.mp4" : "poster.jpg",
                OriginalFilename = kind == MediaKind.Video ? "clip.mp4" : "poster.jpg",
                MimeType = kind == MediaKind.Video ? "video/mp4" : "image/jpeg",
                SizeBytes = 123_456,
                StorageKey = $"originals/{tenant.Organization.Id}/{Guid.CreateVersion7()}",
                Status = status,
                DeletedAt = deleted ? DateTimeOffset.UtcNow : null,
            };
            await using var db = Db();
            db.MediaAssets.Add(asset);
            await db.SaveChangesAsync(Ct);
            return asset.Id;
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
