using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// <c>POST /device/v1/check-in</c> (api-spec.md §8.2, sync-protocol.md §4, database-schema.md §2.3).
/// Threats DEV-1 (own state only, cross-tenant and cross-host), DEV-3 (bounded inventory) and
/// DEV-7 (body limit) of security.md.
/// </summary>
public sealed class CheckInTests(PostgresFixture postgres)
{
    private const string Hash = "sha256:41ab000000000000000000000000000000000000000000000000000000000000";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> Body(string status = "idle", object? inventory = null) => new()
    {
        ["playerVersion"] = "1.0.0",
        ["bootId"] = "5c1e4d2a",
        ["uptimeSeconds"] = 86400,
        ["clockSynced"] = true,
        ["deviceTime"] = "2026-11-15T10:00:00.120Z",
        ["status"] = status,
        ["active"] = new { deploymentId = Guid.CreateVersion7(), manifestHash = Hash },
        ["previous"] = null,
        ["currentItem"] = null,
        ["sync"] = new { state = "failed", deploymentId = (Guid?)null, manifestHash = (string?)null, errorCode = "insufficient_storage", errorMessage = "needs 4.1 GB, 2.3 GB available" },
        ["lastPlaybackError"] = null,
        ["health"] = new
        {
            cpuPercent = 15.2,
            memoryPercent = 42.0,
            cpuTempC = 61.5,
            throttledFlags = 0x50000,
            diskFreeBytes = 12_000_000_000,
            diskTotalBytes = 27_000_000_000,
            droppedPlaybackEvents = 0,
            display = new { connected = true, width = 1920, height = 1080, refreshHz = 60.0 },
        },
        ["update"] = new { pendingVersion = "1.1.0", failedVersion = (string?)null, failedAt = (string?)null },
        ["inventory"] = inventory,
        ["commandResults"] = Array.Empty<object>(),
    };

    private static object Inventory(string model = "Raspberry Pi 4 Model B Rev 1.5") => new
    {
        model,
        serial = "10000000abcdef",
        os = "Debian GNU/Linux 13 (trixie)",
        kernel = "6.12.25",
        rendererVersion = "1.0.0",
        mpvVersion = "0.40.0",
        network = new[] { new { name = "eth0", mac = "dc:a6:32:00:00:01", ipv4 = new[] { "10.0.0.12" }, wifiSsid = (string?)null, signalDbm = (int?)null, extra = "dropped" } },
        edid = new { manufacturer = "SAM", model = "LS43", serial = "H4ZR", preferredMode = "3840x2160@60" },
        modes = new[] { "3840x2160@60", "1920x1080@60" },
        hostname = "dropped too",
    };

    [Fact]
    public async Task The_fallback_is_the_rendition_for_the_devices_rotation_once_it_is_ready()
    {
        await using var world = await World.StartAsync(postgres);
        var (asset, rendition) = await postgres.ImageAssetAsync(world.Tenant.Organization.Id);
        await using (var db = world.Db())
        {
            var organization = await db.CurrentOrganization.SingleAsync(Ct);
            organization.FallbackAssetId = asset.Id;
            await db.SaveChangesAsync(Ct);
        }

        var (_, landscape) = await world.PairedDeviceAsync();
        var (_, portrait) = await world.PairedDeviceAsync(rotation: 90);

        Assert.Equal(("sha256:" + rendition.ChecksumSha256, "image/jpeg"), await FallbackAsync(world, landscape));
        // The rotated rendition is queued, not ready: black until it is.
        await using (var db = world.Db())
        {
            db.RotatedRenditions.Add(new RotatedRendition { BaseChecksum = rendition.ChecksumSha256, Rotation = 90 });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Null(await FallbackAsync(world, portrait));
        var rotated = Seed.Checksum();
        await using (var db = world.Db())
        {
            var row = await db.RotatedRenditions.SingleAsync(Ct);
            row.Status = RotationStatus.Ready;
            row.StorageKey = $"renditions/{world.Tenant.Organization.Id}/{rotated}.jpg";
            row.ChecksumSha256 = rotated;
            row.SizeBytes = 1000;
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal(("sha256:" + rotated, "image/jpeg"), await FallbackAsync(world, portrait));
    }

    private static async Task<(string Checksum, string MimeType)?> FallbackAsync(World world, string token)
    {
        using var response = await world.CheckInAsync(token, Body());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var fallback = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("config").GetProperty("fallback");
        return fallback.ValueKind == JsonValueKind.Null
            ? null
            : (fallback.GetProperty("checksum").GetString()!, fallback.GetProperty("mimeType").GetString()!);
    }

    [Fact]
    public async Task A_check_in_records_the_state_and_answers_with_config_and_the_device()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync(rotation: 90);

        using var response = await world.CheckInAsync(token, Body("idle", Inventory()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.True(Math.Abs((body.GetProperty("serverTime").GetDateTimeOffset() - DateTimeOffset.UtcNow).TotalMinutes) < 1);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("desired").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("release").ValueKind);
        Assert.Equal(0, body.GetProperty("commands").GetArrayLength());
        var config = body.GetProperty("config");
        Assert.Equal(30, config.GetProperty("checkInIntervalSeconds").GetInt32());
        Assert.Equal(900, config.GetProperty("inventoryIntervalSeconds").GetInt32());
        Assert.Equal(300, config.GetProperty("playbackUploadIntervalSeconds").GetInt32());
        Assert.Equal(JsonValueKind.Null, config.GetProperty("fallback").ValueKind);
        Assert.Equal(device.Name, body.GetProperty("device").GetProperty("name").GetString());
        Assert.Equal(90, body.GetProperty("device").GetProperty("rotation").GetInt32());

        await using var db = world.Db();
        var state = await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
        Assert.Equal("1.0.0", state.PlayerVersion);
        Assert.Equal(PlayerStatus.Idle, state.PlayerStatus);
        Assert.Equal(Hash["sha256:".Length..], state.ActiveManifestHash);
        Assert.Equal(SyncState.Failed, state.SyncState);
        Assert.Equal("insufficient_storage", state.SyncErrorCode);
        Assert.Equal(1920, state.DisplayWidth);
        Assert.Equal(0x50000, state.ThrottledFlags);
        Assert.NotNull(state.InventoryAt);
        Assert.Equal(state.LastSeenAt, state.LastHeartbeatAt);
        var inventory = JsonDocument.Parse(state.Inventory!).RootElement;
        Assert.False(inventory.TryGetProperty("hostname", out _));
        Assert.False(inventory.GetProperty("network")[0].TryGetProperty("extra", out _));
        Assert.Equal("eth0", inventory.GetProperty("network")[0].GetProperty("name").GetString());
        var heartbeat = await db.DeviceHeartbeats.SingleAsync(h => h.DeviceId == device.Id, Ct);
        Assert.Equal(PlayerStatus.Idle, heartbeat.PlayerStatus);
        Assert.Equal(state.LastHeartbeatAt, heartbeat.RecordedAt);
    }

    [Fact]
    public async Task Heartbeats_are_sampled_every_5_minutes_or_on_a_status_change()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();

        (await world.CheckInAsync(token, Body("idle"))).Dispose();
        (await world.CheckInAsync(token, Body("idle"))).Dispose();
        Assert.Equal(1, await world.HeartbeatsAsync(device.Id));

        (await world.CheckInAsync(token, Body("playing"))).Dispose();
        Assert.Equal(2, await world.HeartbeatsAsync(device.Id));

        await using (var db = world.Db())
        {
            var state = await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
            state.LastHeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync(Ct);
        }

        (await world.CheckInAsync(token, Body("playing"))).Dispose();
        Assert.Equal(3, await world.HeartbeatsAsync(device.Id));
    }

    [Fact]
    public async Task A_check_in_without_inventory_keeps_the_last_one()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();

        (await world.CheckInAsync(token, Body(inventory: Inventory("Pi 4")))).Dispose();
        using var second = await world.CheckInAsync(token, Body());

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        await using var db = world.Db();
        var state = await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
        Assert.Equal("Pi 4", JsonDocument.Parse(state.Inventory!).RootElement.GetProperty("model").GetString());
    }

    public static TheoryData<string, string> Oversized => new()
    {
        { """{"model": "MODEL"}""".Replace("MODEL", new string('x', 201), StringComparison.Ordinal), "inventory.model" },
        { """{"model": "<b>‮evil</b>"}""", "inventory.model" },
        { """{"modes": [MODES]}""".Replace("MODES", string.Join(',', Enumerable.Repeat("\"1920x1080@60\"", 65)), StringComparison.Ordinal), "inventory.modes" },
        { """{"modes": [null]}""", "inventory.modes[0]" },
        { """{"network": [NICS]}""".Replace("NICS", string.Join(',', Enumerable.Repeat("{\"name\": \"eth0\"}", 9)), StringComparison.Ordinal), "inventory.network" },
        { """{"network": [{"ipv4": [IPS]}]}""".Replace("IPS", string.Join(',', Enumerable.Repeat("\"10.0.0.1\"", 9)), StringComparison.Ordinal), "inventory.network[0].ipv4" },
        // Every field within its limit, 18 KB in all.
        {
            """{"modes": [MODES], "network": [NICS]}"""
                .Replace("MODES", string.Join(',', Enumerable.Repeat($"\"{new string('m', 200)}\"", 64)), StringComparison.Ordinal)
                .Replace("NICS", string.Join(',', Enumerable.Repeat($"{{\"ipv4\": [\"{new string('1', 200)}\"]}}", 8)), StringComparison.Ordinal)
                .Replace("\"ipv4\"", "\"name\": \"" + new string('n', 200) + "\", \"ipv4\"", StringComparison.Ordinal),
            "inventory"
        },
    };

    [Theory]
    [MemberData(nameof(Oversized))]
    public async Task Inventory_beyond_its_limits_is_400(string inventory, string field)
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var body = JsonSerializer.Serialize(Body()).Replace("\"inventory\":null", "\"inventory\":" + inventory, StringComparison.Ordinal);

        using var response = await world.CheckInAsync(token, new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.ToString());
        await using var db = world.Db();
        Assert.False(await db.DeviceStates.AnyAsync(s => s.DeviceId == device.Id, Ct));
    }

    [Theory]
    [InlineData("playerVersion", "\"1.0.0\\u0000\"")]
    [InlineData("active", "{\"deploymentId\": \"0193a000-0000-7000-8000-000000000000\", \"manifestHash\": \"41ab\"}")]
    [InlineData("sync.errorMessage", "LONG")]
    public async Task Other_reported_fields_are_bounded_too(string field, string json)
    {
        await using var world = await World.StartAsync(postgres);
        var (_, token) = await world.PairedDeviceAsync();
        var body = Body();
        var path = field.Split('.');
        var value = json == "LONG" ? JsonSerializer.SerializeToElement(new string('x', 201)) : JsonDocument.Parse(json).RootElement;
        if (path.Length == 1)
        {
            body[field] = value;
        }
        else
        {
            body[path[0]] = new Dictionary<string, object?> { ["state"] = "failed", [path[1]] = value };
        }

        using var response = await world.CheckInAsync(token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Without_a_token_a_check_in_is_401_and_on_the_app_host_404()
    {
        await using var world = await World.StartAsync(postgres);
        var (_, token) = await world.PairedDeviceAsync();

        using var anonymous = await world.Client.PostAsJsonAsync(TestApi.DeviceHost + "/device/v1/check-in", Body(), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // DEV-2: the device route does not exist on the app host.
        using var request = new HttpRequestMessage(HttpMethod.Post, TestApi.AppHost + "/device/v1/check-in") { Content = JsonContent.Create(Body()) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var wrongHost = await world.Client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.NotFound, wrongHost.StatusCode);
    }

    [Fact]
    public async Task A_device_writes_and_reads_only_its_own_state()
    {
        // DEV-1: devices of the same and of another organization are untouched, and the answer
        // names the caller.
        await using var world = await World.StartAsync(postgres);
        var (mine, token) = await world.PairedDeviceAsync();
        var (sibling, _) = await world.PairedDeviceAsync();
        var other = await postgres.TenantAsync();
        var (foreign, _) = await new TestDevice().ClaimAsync(postgres, other.Organization.Id);

        using var response = await world.CheckInAsync(token, Body());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(mine.Name, body.GetProperty("device").GetProperty("name").GetString());
        await using var db = postgres.CreateContext(isPlatformAdmin: true);
        var states = await db.DeviceStates.IgnoreQueryFilters()
            .Where(s => s.DeviceId == mine.Id || s.DeviceId == sibling.Id || s.DeviceId == foreign.Id)
            .Select(s => new { s.DeviceId, s.OrganizationId })
            .ToListAsync(Ct);
        Assert.Equal([(mine.Id, world.Tenant.Organization.Id)], states.Select(s => (s.DeviceId, s.OrganizationId)));
    }

    [Fact]
    public async Task The_management_API_shows_what_the_device_reported_and_the_device_sees_a_rename()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();

        (await world.CheckInAsync(token, Body("playing", Inventory()))).Dispose();

        using (var detail = await world.AdminAsync(HttpMethod.Get, $"/api/v1/devices/{device.Id}"))
        {
            Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
            var body = await detail.Content.ReadFromJsonAsync<JsonElement>(Ct);
            // A failed sync makes the device degraded: it is seen, so not offline.
            Assert.Equal("degraded", body.GetProperty("status").GetString());
            Assert.Equal("playing", body.GetProperty("reported").GetProperty("playerStatus").GetString());
            Assert.Equal(Hash, body.GetProperty("reported").GetProperty("manifestHash").GetString());
            Assert.Equal("1.0.0", body.GetProperty("player").GetProperty("version").GetString());
            Assert.Equal("1.1.0", body.GetProperty("player").GetProperty("updateState").GetProperty("pendingVersion").GetString());
            Assert.True(body.GetProperty("health").GetProperty("throttled").ValueKind == JsonValueKind.False);
            var inventory = body.GetProperty("inventory");
            Assert.Equal("Raspberry Pi 4 Model B Rev 1.5", inventory.GetProperty("model").GetString());
            Assert.Equal("10.0.0.12", inventory.GetProperty("network")[0].GetProperty("ipv4")[0].GetString());
            Assert.Equal("SAM", inventory.GetProperty("edid").GetProperty("manufacturer").GetString());
            Assert.Equal(2, inventory.GetProperty("modes").GetArrayLength());
            Assert.Equal(1920, body.GetProperty("display").GetProperty("detected").GetProperty("width").GetInt32());
        }

        using (var renamed = await world.AdminAsync(HttpMethod.Patch, $"/api/v1/devices/{device.Id}", new { name = "Lobby TV", rotation = 270 }))
        {
            Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        }

        var healthy = Body("playing");
        healthy["sync"] = new { state = "idle" };
        using var next = await world.CheckInAsync(token, healthy);
        var answer = await next.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("Lobby TV", answer.GetProperty("device").GetProperty("name").GetString());
        Assert.Equal(270, answer.GetProperty("device").GetProperty("rotation").GetInt32());

        using var online = await world.AdminAsync(HttpMethod.Get, $"/api/v1/devices/{device.Id}");
        Assert.Equal("online", (await online.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("status", "42")]
    [InlineData("sync", """{"state": 3}""")]
    [InlineData("active", """{"manifestHash": "sha256:41ab000000000000000000000000000000000000000000000000000000000000"}""")]
    [InlineData("previous", """{"deploymentId": "0193a000-0000-7000-8000-000000000000"}""")]
    [InlineData("currentItem", """{"itemId": "0193a000-0000-7000-8000-000000000000", "advertisementId": "0193a000-0000-7000-8000-000000000001"}""")]
    [InlineData("currentItem", """{"startedAt": "2026-11-15T10:00:00Z"}""")]
    [InlineData("sync", """{"errorCode": null}""")]
    [InlineData("lastPlaybackError", """{"code": "decode_failed"}""")]
    [InlineData("health", """{"display": {"width": 1920}}""")]
    public async Task Numeric_enums_and_missing_required_members_are_400(string field, string json)
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var body = Body();
        body[field] = JsonDocument.Parse(json).RootElement;

        using var response = await world.CheckInAsync(token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        await using var db = world.Db();
        Assert.False(await db.DeviceStates.AnyAsync(s => s.DeviceId == device.Id, Ct));
    }

    [Fact]
    public async Task Unknown_status_and_sync_state_values_are_stored_as_null()
    {
        // A newer agent must not look offline on an older server.
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var body = Body("rebooting");
        body["sync"] = new { state = "verifying" };

        using var response = await world.CheckInAsync(token, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = world.Db();
        var state = await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
        Assert.Null(state.PlayerStatus);
        Assert.Null(state.SyncState);
        Assert.Equal("1.0.0", state.PlayerVersion);
    }

    [Theory]
    [InlineData("""{"cpuPercent": null, "memoryPercent": null, "cpuTempC": null, "throttledFlags": null, "diskFreeBytes": null, "diskTotalBytes": null, "droppedPlaybackEvents": null, "display": null}""")]
    [InlineData("""{"cpuPercent": 3.5, "cpuTempC": null, "throttledFlags": null, "display": {"connected": false, "width": null, "height": null, "refreshHz": null}}""")]
    [InlineData("null")]
    public async Task Health_fields_the_device_cannot_read_may_be_null(string health)
    {
        // Off a Pi there is no vcgencmd: no temperature, no throttled flags.
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var body = Body();
        body["health"] = JsonDocument.Parse(health).RootElement;

        using var response = await world.CheckInAsync(token, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = world.Db();
        var state = await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
        Assert.Null(state.CpuTempC);
        Assert.Null(state.ThrottledFlags);
    }

    [Fact]
    public async Task The_inventory_limit_counts_UTF8_bytes_not_escaped_JSON()
    {
        // 40 × 100 "é" is 8 KB of UTF-8, but 24 KB once escaped as é.
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();

        using var response = await world.CheckInAsync(token, Body(inventory: new { modes = Enumerable.Repeat(new string('é', 100), 40) }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = world.Db();
        var state = await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
        Assert.Equal(new string('é', 100), JsonDocument.Parse(state.Inventory!).RootElement.GetProperty("modes")[0].GetString());
    }

    [Fact]
    public async Task Concurrent_check_ins_write_one_heartbeat_sample()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        (await world.CheckInAsync(token, Body())).Dispose();
        await using (var db = world.Db())
        {
            var state = await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct);
            state.LastHeartbeatAt = DateTimeOffset.UtcNow.AddMinutes(-6);
            await db.SaveChangesAsync(Ct);
        }

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => world.CheckInAsync(token, Body())));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        foreach (var r in responses)
        {
            r.Dispose();
        }

        Assert.Equal(2, await world.HeartbeatsAsync(device.Id));
    }

    [Fact]
    public async Task The_tenant_comes_from_the_token_with_the_production_schemes()
    {
        // Without the test scheme: the default policy scheme picks the device scheme on /device/v1.
        await using var world = await World.StartAsync(postgres, testAuth: false);
        var (device, token) = await world.PairedDeviceAsync();

        using var response = await world.CheckInAsync(token, Body());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = world.Db();
        Assert.True(await db.DeviceStates.AnyAsync(s => s.DeviceId == device.Id, Ct));
    }

    [Fact]
    public async Task Request_bodies_are_limited_to_1_MB()
    {
        // DEV-7. The test server does not enforce Kestrel's limits, so this checks the setting.
        await using var app = await TestApi.StartAsync();

        var kestrel = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;

        Assert.Equal(1024 * 1024, kestrel.Limits.MaxRequestBodySize);
    }

    private sealed class World(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<World> StartAsync(PostgresFixture postgres, bool testAuth = true)
        {
            var tenant = await postgres.TenantAsync(Role.Administrator);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: testAuth);
            return new World(app, postgres, tenant);
        }

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        /// <summary>A claimed device of this tenant and an access token from the real token exchange.</summary>
        public async Task<(Device Device, string Token)> PairedDeviceAsync(short rotation = 0)
        {
            var player = new TestDevice();
            var (device, _) = await player.ClaimAsync(postgres, tenant.Organization.Id);
            if (rotation != 0)
            {
                await using var db = Db();
                db.Attach(device);
                device.Rotation = rotation;
                await db.SaveChangesAsync(Ct);
            }

            using var issued = await player.TokenAsync(Client);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
            return (device, token);
        }

        public Task<HttpResponseMessage> CheckInAsync(string token, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.DeviceHost + "/device/v1/check-in")
            {
                Content = body as HttpContent ?? JsonContent.Create(body),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request, Ct);
        }

        public async Task<int> HeartbeatsAsync(Guid deviceId)
        {
            await using var db = Db();
            return await db.DeviceHeartbeats.CountAsync(h => h.DeviceId == deviceId, Ct);
        }

        public Task<HttpResponseMessage> AdminAsync(HttpMethod method, string path, object? body = null)
        {
            var request = new HttpRequestMessage(method, TestApi.AppHost + path)
            {
                Content = body is null ? null : JsonContent.Create(body),
            };
            TestAuth.SignIn(request.Headers, tenant.User.Id, tenant.Organization.Id);
            request.Headers.Add(TestAuth.RoleHeader, "administrator");
            if (method != HttpMethod.Get)
            {
                TestAuth.AddAntiforgery(request, app, tenant.User.Id);
            }

            return Client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }
}
