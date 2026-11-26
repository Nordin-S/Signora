using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// <c>POST /device/v1/media-urls</c> (api-spec.md §8.4, sync-protocol.md §7 step 3, D20), against PostgreSQL and
/// Garage. Threats DEV-1 (only checksums the device's own manifests reference), MEDIA-2 (15-minute URLs, never
/// logged), MEDIA-3 and DEV-7 (batch cap) of security.md.
/// </summary>
public sealed class MediaUrlsTests(PostgresFixture postgres, GarageFixture garage) : IClassFixture<GarageFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_checksum_of_the_open_deployment_gets_a_15_minute_url_that_downloads_the_file_and_is_not_logged()
    {
        var logs = new CapturedLogs();
        await using var world = await World.StartAsync(postgres, garage, logs);
        var (device, token) = await world.PairedDeviceAsync();
        var file = await world.RenditionAsync("poster bytes");
        await world.AssignAsync(device.Id, await world.SeedAsync(file));

        using var response = await world.PostAsync(token, new { checksums = new[] { "sha256:" + file.Checksum } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl is { NoStore: true, NoTransform: true });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Empty(body.GetProperty("denied").EnumerateArray());
        var entry = Assert.Single(body.GetProperty("urls").EnumerateArray());
        Assert.Equal("sha256:" + file.Checksum, entry.GetProperty("checksum").GetString());
        Assert.Equal(file.SizeBytes, entry.GetProperty("sizeBytes").GetInt64());
        var url = new Uri(entry.GetProperty("url").GetString()!);
        Assert.Matches("X-Amz-Expires=(899|900)(&|$)", url.Query);
        var expiresAt = entry.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.InRange(expiresAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
        using var http = new HttpClient();
        Assert.Equal("poster bytes", await http.GetStringAsync(url, Ct));
        Assert.DoesNotContain(logs.Messages, m => m.Contains("X-Amz-Signature", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(logs.Messages);
    }

    [Fact]
    public async Task Another_devices_unknown_and_other_tenants_checksums_are_all_denied_alike()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var (sibling, _) = await world.PairedDeviceAsync();
        var own = await world.RenditionAsync("own");
        var siblings = await world.RenditionAsync("sibling");
        await world.AssignAsync(device.Id, await world.SeedAsync(own));
        await world.AssignAsync(sibling.Id, await world.SeedAsync(siblings));

        var other = await postgres.TenantAsync(Role.Administrator);
        var (_, foreign) = await postgres.ImageAssetAsync(other.Organization.Id);
        var unknown = Seed.Checksum();

        using var response = await world.PostAsync(
            token,
            new { checksums = new[] { "sha256:" + siblings.Checksum, "sha256:" + foreign.ChecksumSha256, "sha256:" + unknown, "sha256:" + own.Checksum } });

        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(["sha256:" + own.Checksum], body.GetProperty("urls").EnumerateArray().Select(u => u.GetProperty("checksum").GetString()));
        Assert.Equal(
            ["sha256:" + siblings.Checksum, "sha256:" + foreign.ChecksumSha256, "sha256:" + unknown],
            body.GetProperty("denied").EnumerateArray().Select(d => d.GetString()));
    }

    [Fact]
    public async Task A_checksum_of_another_tenant_is_denied_even_when_the_manifest_names_it()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var other = await postgres.TenantAsync(Role.Administrator);
        var (_, foreign) = await postgres.ImageAssetAsync(other.Organization.Id);
        var seed = await world.SeedAsync(new Rendition(foreign.ChecksumSha256, foreign.StorageKey, 10));
        await world.AssignAsync(device.Id, seed);

        var body = await world.UrlsAsync(token, "sha256:" + foreign.ChecksumSha256);

        Assert.Empty(body.GetProperty("urls").EnumerateArray());
        Assert.Single(body.GetProperty("denied").EnumerateArray());
    }

    [Fact]
    public async Task The_fallback_is_allowed_for_the_devices_rotation_and_nothing_else_of_the_library_is()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var (asset, landscape) = await postgres.ImageAssetAsync(world.Tenant.Organization.Id);
        var (_, library) = await postgres.ImageAssetAsync(world.Tenant.Organization.Id);
        await world.UploadAsync(landscape.StorageKey, "fallback");
        await using (var db = world.Db())
        {
            (await db.CurrentOrganization.SingleAsync(Ct)).FallbackAssetId = asset.Id;
            await db.SaveChangesAsync(Ct);
        }

        var asked = new[] { "sha256:" + landscape.ChecksumSha256, "sha256:" + library.ChecksumSha256 };
        var body = await world.UrlsAsync(token, asked);
        Assert.Equal([asked[0]], body.GetProperty("urls").EnumerateArray().Select(u => u.GetProperty("checksum").GetString()));
        Assert.Equal([asked[1]], body.GetProperty("denied").EnumerateArray().Select(d => d.GetString()));

        // Rotated to 90 degrees, the landscape file is no longer the fallback; its ready rotation is.
        var rotated = Seed.Checksum();
        var rotatedKey = $"renditions/{world.Tenant.Organization.Id}/{rotated}.jpg";
        await world.UploadAsync(rotatedKey, "rotated");
        await using (var db = world.Db())
        {
            (await db.Devices.SingleAsync(d => d.Id == device.Id, Ct)).Rotation = 90;
            db.RotatedRenditions.Add(new RotatedRendition
            {
                BaseChecksum = landscape.ChecksumSha256,
                Rotation = 90,
                Status = RotationStatus.Ready,
                StorageKey = rotatedKey,
                ChecksumSha256 = rotated,
                SizeBytes = 7,
            });
            await db.SaveChangesAsync(Ct);
        }

        body = await world.UrlsAsync(token, asked[0], "sha256:" + rotated);
        Assert.Equal(["sha256:" + rotated], body.GetProperty("urls").EnumerateArray().Select(u => u.GetProperty("checksum").GetString()));
        Assert.Equal([asked[0]], body.GetProperty("denied").EnumerateArray().Select(d => d.GetString()));
    }

    [Fact]
    public async Task A_rotated_rendition_the_manifest_names_is_signed_once_it_is_ready()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var rotated = await world.RenditionAsync("rotated item");
        await world.AssignAsync(device.Id, await world.SeedAsync(rotated));
        await world.RemoveRenditionRowAsync(rotated.Checksum);
        await using (var db = world.Db())
        {
            db.RotatedRenditions.Add(new RotatedRendition { BaseChecksum = Seed.Checksum(), Rotation = 90, ChecksumSha256 = rotated.Checksum, StorageKey = rotated.Key, SizeBytes = rotated.SizeBytes });
            await db.SaveChangesAsync(Ct);
        }

        // Queued is not ready: denied.
        var queued = await world.UrlsAsync(token, "sha256:" + rotated.Checksum);
        Assert.Single(queued.GetProperty("denied").EnumerateArray());

        await using (var db = world.Db())
        {
            await db.RotatedRenditions.ExecuteUpdateAsync(u => u.SetProperty(r => r.Status, RotationStatus.Ready), Ct);
        }

        var ready = await world.UrlsAsync(token, "sha256:" + rotated.Checksum);
        var entry = Assert.Single(ready.GetProperty("urls").EnumerateArray());
        using var http = new HttpClient();
        Assert.Equal("rotated item", await http.GetStringAsync(entry.GetProperty("url").GetString(), Ct));
    }

    [Fact]
    public async Task The_manifests_the_device_reports_as_active_or_previous_stay_allowed_after_a_newer_deploy()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var oldFile = await world.RenditionAsync("old");
        var olderFile = await world.RenditionAsync("older");
        var newFile = await world.RenditionAsync("new");
        var old = await world.SeedAsync(oldFile);
        var older = await world.SeedAsync(olderFile);
        await world.SupersedeAsync(await world.AssignAsync(device.Id, older));
        await world.SupersedeAsync(await world.AssignAsync(device.Id, old));
        await world.AssignAsync(device.Id, await world.SeedAsync(newFile));

        // Nothing reported yet: only the open deployment's file.
        var before = await world.UrlsAsync(token, "sha256:" + oldFile.Checksum, "sha256:" + olderFile.Checksum, "sha256:" + newFile.Checksum);
        Assert.Equal(["sha256:" + newFile.Checksum], before.GetProperty("urls").EnumerateArray().Select(u => u.GetProperty("checksum").GetString()));

        using (var checkIn = await world.CheckInAsync(token, new
        {
            status = "idle",
            active = new { deploymentId = old.DeploymentId, manifestHash = old.ManifestHash },
            previous = new { deploymentId = older.DeploymentId, manifestHash = older.ManifestHash },
        }))
        {
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
        }

        var after = await world.UrlsAsync(token, "sha256:" + oldFile.Checksum, "sha256:" + olderFile.Checksum, "sha256:" + newFile.Checksum);
        Assert.Equal(3, after.GetProperty("urls").GetArrayLength());
        Assert.Empty(after.GetProperty("denied").EnumerateArray());
    }

    [Fact]
    public async Task A_superseded_deployment_the_device_no_longer_reports_is_denied_on_the_next_call()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var oldFile = await world.RenditionAsync("old");
        var newFile = await world.RenditionAsync("new");
        var old = await world.SeedAsync(oldFile);
        var oldRow = await world.AssignAsync(device.Id, old);
        Assert.Equal(1, (await world.UrlsAsync(token, "sha256:" + oldFile.Checksum)).GetProperty("urls").GetArrayLength());

        await world.SupersedeAsync(oldRow);
        var current = await world.SeedAsync(newFile);
        await world.AssignAsync(device.Id, current);
        using (var checkIn = await world.CheckInAsync(token, new { status = "idle", active = new { deploymentId = current.DeploymentId, manifestHash = current.ManifestHash } }))
        {
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
        }

        var body = await world.UrlsAsync(token, "sha256:" + oldFile.Checksum);
        Assert.Empty(body.GetProperty("urls").EnumerateArray());
        Assert.Single(body.GetProperty("denied").EnumerateArray());
    }

    [Fact]
    public async Task A_reported_hash_of_a_deployment_the_device_never_had_allows_nothing()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (_, token) = await world.PairedDeviceAsync();
        var (sibling, _) = await world.PairedDeviceAsync();
        var file = await world.RenditionAsync("sibling only");
        var seed = await world.SeedAsync(file);
        await world.AssignAsync(sibling.Id, seed);

        using (var checkIn = await world.CheckInAsync(token, new { status = "idle", active = new { deploymentId = seed.DeploymentId, manifestHash = seed.ManifestHash } }))
        {
            Assert.Equal(HttpStatusCode.OK, checkIn.StatusCode);
        }

        var body = await world.UrlsAsync(token, "sha256:" + file.Checksum);
        Assert.Empty(body.GetProperty("urls").EnumerateArray());
    }

    [Fact]
    public async Task A_repeated_checksum_is_answered_once()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (device, token) = await world.PairedDeviceAsync();
        var file = await world.RenditionAsync("once");
        await world.AssignAsync(device.Id, await world.SeedAsync(file));
        var checksum = "sha256:" + file.Checksum;

        var body = await world.UrlsAsync(token, checksum, checksum);

        Assert.Equal(1, body.GetProperty("urls").GetArrayLength());
    }

    [Fact]
    public async Task One_hundred_checksums_are_accepted_and_one_more_is_a_400()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (_, token) = await world.PairedDeviceAsync();
        string[] Checksums(int n) => [.. Enumerable.Range(0, n).Select(_ => "sha256:" + Seed.Checksum())];

        var accepted = await world.UrlsAsync(token, Checksums(100));
        Assert.Equal(100, accepted.GetProperty("denied").GetArrayLength());

        using var tooMany = await world.PostAsync(token, new { checksums = Checksums(101) });
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.True((await tooMany.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("checksums", out _));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"checksums\":null}")]
    [InlineData("{\"checksums\":[]}")]
    [InlineData("{\"checksums\":[null]}")]
    [InlineData("{\"checksums\":[\"abc\"]}")]
    [InlineData("{\"checksums\":[\"sha256:ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789\"]}")]
    [InlineData("{\"checksums\":[\"sha256:0000000000000000000000000000000000000000000000000000000000000000\\n\"]}")]
    public async Task A_malformed_request_is_a_400(string json)
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (_, token) = await world.PairedDeviceAsync();

        using var response = await world.SendAsync(token, new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Without_a_device_token_it_is_401_and_on_the_app_host_it_is_not_found()
    {
        await using var world = await World.StartAsync(postgres, garage);
        var (_, token) = await world.PairedDeviceAsync();
        var body = JsonContent.Create(new { checksums = new[] { "sha256:" + Seed.Checksum() } });

        using var anonymous = await world.Client.PostAsync(TestApi.DeviceHost + "/device/v1/media-urls", body, Ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, TestApi.AppHost + "/device/v1/media-urls") { Content = JsonContent.Create(new { checksums = new[] { "sha256:" + Seed.Checksum() } }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var wrongHost = await world.Client.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, wrongHost.StatusCode);
    }

    private sealed record Rendition(string Checksum, string Key, long SizeBytes);

    private sealed record Seed(Guid DeploymentId, Guid ManifestId, string ManifestHash)
    {
        public static string Checksum() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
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

    private sealed class World(WebApplication app, PostgresFixture postgres, GarageFixture garage, SeededTenant tenant) : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<World> StartAsync(PostgresFixture postgres, GarageFixture garage, CapturedLogs? logs = null)
        {
            var tenant = await postgres.TenantAsync(Role.Administrator);
            var app = await TestApi.StartAsync(
                connectionString: postgres.AppConnectionString,
                testAuth: true,
                configure: builder =>
                {
                    foreach (var (key, value) in garage.Settings())
                    {
                        builder.Configuration[key] = value;
                    }

                    if (logs is not null)
                    {
                        builder.Configuration["Logging:LogLevel:Default"] = "Trace";
                        builder.Configuration["Logging:LogLevel:Microsoft.AspNetCore"] = "Trace";
                        builder.Logging.ClearProviders().AddProvider(logs);
                    }
                });
            return new World(app, postgres, garage, tenant);
        }

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        public async Task<(Device Device, string Token)> PairedDeviceAsync()
        {
            var player = new TestDevice();
            var (device, _) = await player.ClaimAsync(postgres, tenant.Organization.Id);
            using var issued = await player.TokenAsync(Client);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
            return (device, token);
        }

        public async Task UploadAsync(string key, string text)
        {
            var path = Path.GetTempFileName();
            try
            {
                await File.WriteAllTextAsync(path, text, Ct);
                await garage.Storage.UploadAsync(key, path, "text/plain", Ct);
            }
            finally
            {
                File.Delete(path);
            }
        }

        /// <summary>An uploaded rendition object of this organization with its <c>media_rendition</c> row.</summary>
        public async Task<Rendition> RenditionAsync(string content)
        {
            var (_, rendition) = await postgres.ImageAssetAsync(tenant.Organization.Id);
            await UploadAsync(rendition.StorageKey, content);
            return new Rendition(rendition.ChecksumSha256, rendition.StorageKey, rendition.SizeBytes);
        }

        public async Task RemoveRenditionRowAsync(string checksum)
        {
            await using var db = Db();
            await db.MediaRenditions.Where(r => r.ChecksumSha256 == checksum).ExecuteDeleteAsync(Ct);
        }

        /// <summary>A playlist, campaign, deployment and one manifest of this organization naming <paramref name="files"/>.</summary>
        public async Task<Seed> SeedAsync(params Rendition[] files)
        {
            var items = files.Select(f => new
            {
                id = Guid.CreateVersion7(),
                type = "image",
                asset = new { checksum = "sha256:" + f.Checksum, mimeType = "image/jpeg", sizeBytes = f.SizeBytes },
            });
            var json = JsonSerializer.Serialize(new { schemaVersion = 1, nonce = Guid.NewGuid(), fallback = (object?)null, items });
            var playlist = new Playlist { Name = "Lobby" };
            await using var db = Db();
            db.Playlists.Add(playlist);
            var campaign = new Campaign { Name = "Campaign", PlaylistId = playlist.Id };
            db.Campaigns.Add(campaign);
            await db.SaveChangesAsync(Ct);
            var deployment = new Deployment { CampaignId = campaign.Id, Version = 1, PlaylistId = playlist.Id, Snapshot = "{}", TargetDeviceIds = [] };
            db.Deployments.Add(deployment);
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            var manifest = new DeploymentManifest { DeploymentId = deployment.Id, ContentHash = hash, ManifestJson = json };
            db.DeploymentManifests.Add(manifest);
            await db.SaveChangesAsync(Ct);
            return new Seed(deployment.Id, manifest.Id, "sha256:" + hash);
        }

        public async Task<Guid> AssignAsync(Guid deviceId, Seed seed)
        {
            await using var db = Db();
            var row = new DeviceDeployment { DeviceId = deviceId, DeploymentId = seed.DeploymentId, ManifestId = seed.ManifestId, Status = DeviceDeploymentStatus.Pending };
            db.DeviceDeployments.Add(row);
            await db.SaveChangesAsync(Ct);
            return row.Id;
        }

        public async Task SupersedeAsync(Guid rowId)
        {
            await using var db = Db();
            await db.DeviceDeployments.Where(d => d.Id == rowId).ExecuteUpdateAsync(u => u.SetProperty(d => d.SupersededAt, DateTimeOffset.UtcNow), Ct);
        }

        public Task<HttpResponseMessage> CheckInAsync(string token, object body) => SendAsync(token, JsonContent.Create(body), "/device/v1/check-in");

        public Task<HttpResponseMessage> PostAsync(string token, object body) => SendAsync(token, JsonContent.Create(body));

        public Task<HttpResponseMessage> SendAsync(string token, HttpContent content, string path = "/device/v1/media-urls")
        {
            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.DeviceHost + path) { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request, Ct);
        }

        /// <summary>A valid request: <c>200</c> and the body.</summary>
        public async Task<JsonElement> UrlsAsync(string token, params string[] checksums)
        {
            using var response = await PostAsync(token, new { checksums });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }
}
