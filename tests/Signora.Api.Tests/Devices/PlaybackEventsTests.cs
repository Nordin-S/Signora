using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// <c>POST /device/v1/playback-events</c> (api-spec.md §8.6, sync-protocol.md §11, database-schema.md §2.7), against PostgreSQL.
/// Threats DEV-5 (an event must be one item of a deployment assigned to this device; the rest is rejected and counted),
/// DEV-6 (a device's own plays are stored as reported, even with an unsynced clock) and DEV-7 (batch cap, bounded text).
/// </summary>
public sealed class PlaybackEventsTests(PostgresFixture postgres)
{
    private static readonly DateTimeOffset Start = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_batch_for_the_open_deployment_is_stored_and_a_retry_is_all_duplicates()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);
        var batch = new[] { plan.Event(Start), plan.Event(Start.AddSeconds(15)), plan.Event(Start.AddSeconds(30)) };

        var first = await world.IngestAsync(token, batch);
        var retry = await world.IngestAsync(token, batch);

        Assert.Equal((3, 0, 0), first);
        Assert.Equal((0, 3, 0), retry);
        Assert.Equal(3L, await world.CountAsync(device.Id));
    }

    [Fact]
    public async Task A_partly_new_batch_counts_the_new_and_the_duplicate_events_apart()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);
        var seen = plan.Event(Start);
        await world.IngestAsync(token, [seen]);

        var result = await world.IngestAsync(token, [seen, plan.Event(Start.AddSeconds(15)), seen]);

        Assert.Equal((1, 2, 0), result);
    }

    [Fact]
    public async Task The_event_is_stored_as_reported_and_with_the_device_and_the_tenant_of_the_token()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);
        var id = Guid.CreateVersion7();
        // A device whose clock was not synced reports a start in 1970: stored as it says, in the default partition.
        var unsynced = new DateTimeOffset(1970, 1, 1, 0, 0, 5, TimeSpan.Zero);

        var result = await world.IngestAsync(token, [plan.Event(unsynced, id: id, status: "interrupted", errorCode: "decode_failed", clockSynced: false, durationMs: 1234)]);

        Assert.Equal((1, 0, 0), result);
        await using var connection = new NpgsqlConnection(postgres.AppConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT organization_id, device_id, deployment_id, manifest_hash, item_id, advertisement_id, asset_checksum,
                   started_at, ended_at, duration_ms, status, error_code, clock_synced, tableoid::regclass::text
            FROM playback_event WHERE id = $1
            """,
            connection)
        { Parameters = { new() { Value = id } } };
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(world.Tenant.Organization.Id, reader.GetGuid(0));
        Assert.Equal(device.Id, reader.GetGuid(1));
        Assert.Equal(plan.DeploymentId, reader.GetGuid(2));
        Assert.Equal(plan.ManifestHash, reader.GetString(3));
        Assert.Equal(plan.ItemId, reader.GetGuid(4));
        Assert.Equal(plan.AdvertisementId, reader.GetGuid(5));
        Assert.Equal(plan.Checksum, reader.GetString(6));
        Assert.Equal(unsynced, reader.GetFieldValue<DateTimeOffset>(7));
        Assert.Equal(unsynced.AddSeconds(15), reader.GetFieldValue<DateTimeOffset>(8));
        Assert.Equal(1234, reader.GetInt32(9));
        Assert.Equal("interrupted", reader.GetString(10));
        Assert.Equal("decode_failed", reader.GetString(11));
        Assert.False(reader.GetBoolean(12));
        Assert.Equal("playback_event_default", reader.GetString(13));
    }

    [Fact]
    public async Task A_deployment_the_device_was_assigned_before_still_takes_events()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var old = await world.PlanAsync();
        var current = await world.PlanAsync();
        await world.SupersedeAsync(await world.AssignAsync(device.Id, old));
        await world.AssignAsync(device.Id, current);

        var result = await world.IngestAsync(token, [old.Event(Start), current.Event(Start)]);

        Assert.Equal((2, 0, 0), result);
    }

    [Fact]
    public async Task Events_for_another_devices_deployment_or_another_tenants_are_rejected_and_not_stored()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var (sibling, _) = await world.PairedDeviceAsync();
        var own = await world.PlanAsync();
        var siblings = await world.PlanAsync();
        var other = await postgres.TenantAsync(Role.Administrator);
        var foreign = await World.PlanAsync(postgres, other.Organization.Id);
        await world.AssignAsync(device.Id, own);
        await world.AssignAsync(sibling.Id, siblings);

        var result = await world.IngestAsync(token, [siblings.Event(Start), foreign.Event(Start), own.Event(Start), own.Event(Start, deploymentId: Guid.NewGuid())]);

        Assert.Equal((1, 0, 3), result);
        Assert.Equal(1L, await world.CountAsync(device.Id));
        Assert.Equal(0L, await world.CountAsync(sibling.Id));
    }

    [Fact]
    public async Task An_item_advertisement_or_checksum_that_is_not_one_item_of_the_deployment_is_rejected()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync(items: 2);
        var other = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);
        var second = plan.Items[1];

        var result = await world.IngestAsync(
            token,
            [
                plan.Event(Start, itemId: Guid.NewGuid()),
                plan.Event(Start, advertisementId: Guid.NewGuid()),
                plan.Event(Start, checksum: "sha256:" + Seed.Checksum()),
                plan.Event(Start, itemId: second.ItemId),                                 // item 2 with item 1's ad and file
                plan.Event(Start, itemId: other.ItemId, advertisementId: other.AdvertisementId, checksum: other.Checksum),
                plan.Event(Start, itemId: second.ItemId, advertisementId: second.AdvertisementId, checksum: second.Checksum),
            ]);

        Assert.Equal((1, 0, 5), result);
    }

    [Fact]
    public async Task The_rotated_file_of_the_devices_own_manifest_belongs_to_the_item()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var rotated = "sha256:" + Seed.Checksum();
        var plan = await world.PlanAsync(manifestChecksum: rotated);
        await world.AssignAsync(device.Id, plan);

        var result = await world.IngestAsync(token, [plan.Event(Start, checksum: rotated), plan.Event(Start.AddSeconds(15)), plan.Event(Start, checksum: "sha256:" + Seed.Checksum())]);

        Assert.Equal((2, 0, 1), result);
    }

    [Fact]
    public async Task A_play_of_an_earlier_rotated_manifest_of_the_deployment_is_accepted_and_an_unknown_manifest_hash_is_not()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);
        // A display change generated another manifest of the deployment, with the rotated file; the device row names only the first.
        var rotated = "sha256:" + Seed.Checksum();
        var second = await world.AddManifestAsync(plan, rotated);

        var result = await world.IngestAsync(
            token,
            [
                plan.Event(Start, manifestHash: second, checksum: rotated),
                plan.Event(Start.AddSeconds(15), manifestHash: "sha256:" + Seed.Checksum()),
                plan.Event(Start.AddSeconds(30), manifestHash: second),                       // the rotated manifest's hash with the rotation-0 file: the snapshot has it
            ]);

        Assert.Equal((2, 0, 1), result);
    }

    [Fact]
    public async Task A_malformed_value_rejects_that_event_only_and_the_rest_of_the_batch_is_stored()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);
        var good = plan.Event(Start);

        var result = await world.IngestAsync(
            token,
            [
                good,
                plan.Event(Start, status: "paused"),
                plan.Event(Start, status: "Completed"),
                plan.Event(Start, durationMs: -1),
                plan.Event(Start, endedAt: Start.AddSeconds(-1)),
                plan.Event(Start, manifestHash: "sha256:ABC"),
                plan.Event(Start, checksum: "abc"),
                plan.Event(Start, errorCode: new string('x', 201)),
                plan.Event(Start, errorCode: "bad\0code"),
                new Dictionary<string, object?>(plan.Event(Start)) { ["id"] = "not-a-guid" },
                new Dictionary<string, object?>(plan.Event(Start)) { ["itemId"] = "nope" },
            ]);

        Assert.Equal((1, 0, 10), result);
        Assert.Equal(1L, await world.CountAsync(device.Id));
    }

    [Fact]
    public async Task A_batch_that_is_not_one_to_1000_events_or_misses_a_member_or_has_the_wrong_types_is_a_400()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);
        var good = plan.Event(Start);

        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { events = Array.Empty<object>() }));
        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { }));
        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { events = Enumerable.Range(0, 1001).Select(i => plan.Event(Start.AddSeconds(i))) }));
        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { events = new object?[] { good, null } }));
        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { events = new[] { new Dictionary<string, object?>(good) { ["clockSynced"] = null } } }));
        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { events = new[] { new Dictionary<string, object?>(good) { ["id"] = null } } }));
        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { events = new[] { new Dictionary<string, object?>(good) { ["status"] = 0 } } }));
        Assert.Equal(HttpStatusCode.BadRequest, await world.StatusAsync(token, new { events = new[] { new Dictionary<string, object?>(good) { ["startedAt"] = "yesterday" } } }));
        Assert.Equal(0L, await world.CountAsync(device.Id));
    }

    [Fact]
    public async Task The_largest_batch_is_accepted_in_one_request()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var plan = await world.PlanAsync();
        await world.AssignAsync(device.Id, plan);

        var result = await world.IngestAsync(token, [.. Enumerable.Range(0, 1000).Select(i => plan.Event(Start.AddSeconds(i)))]);

        Assert.Equal((1000, 0, 0), result);
    }

    [Fact]
    public async Task Without_a_token_the_endpoint_answers_401()
    {
        await using var world = await World.StartAsync(postgres);
        using var response = await world.Client.PostAsJsonAsync(TestApi.DeviceHost + "/device/v1/playback-events", new { events = Array.Empty<object>() }, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private sealed record PlanItem(Guid ItemId, Guid AdvertisementId, string Checksum);

    /// <summary>A deployment with its snapshot and one manifest, and the ids an event names.</summary>
    private sealed record Plan(Guid DeploymentId, Guid ManifestId, string ManifestHash, IReadOnlyList<PlanItem> Items)
    {
        public Guid ItemId => Items[0].ItemId;
        public Guid AdvertisementId => Items[0].AdvertisementId;
        public string Checksum => Items[0].Checksum;

        public Dictionary<string, object?> Event(
            DateTimeOffset startedAt,
            Guid? id = null,
            Guid? deploymentId = null,
            Guid? itemId = null,
            Guid? advertisementId = null,
            string? checksum = null,
            string? manifestHash = null,
            DateTimeOffset? endedAt = null,
            int durationMs = 15000,
            string status = "completed",
            string? errorCode = null,
            bool clockSynced = true) => new()
            {
                ["id"] = id ?? Guid.CreateVersion7(),
                ["deploymentId"] = deploymentId ?? DeploymentId,
                ["manifestHash"] = manifestHash ?? ManifestHash,
                ["itemId"] = itemId ?? ItemId,
                ["advertisementId"] = advertisementId ?? AdvertisementId,
                ["assetChecksum"] = checksum ?? Checksum,
                ["startedAt"] = startedAt,
                ["endedAt"] = endedAt ?? startedAt.AddSeconds(15),
                ["durationMs"] = durationMs,
                ["status"] = status,
                ["errorCode"] = errorCode,
                ["clockSynced"] = clockSynced,
            };
    }

    private sealed class World(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public static async Task<World> StartAsync(PostgresFixture postgres)
        {
            var tenant = await postgres.TenantAsync(Role.Administrator);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new World(app, postgres, tenant);
        }

        public async Task<(Device Device, string Token)> PairedDeviceAsync()
        {
            var player = new TestDevice();
            var (device, _) = await player.ClaimAsync(postgres, tenant.Organization.Id);
            using var issued = await player.TokenAsync(Client);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("accessToken").GetString()!;
            return (device, token);
        }

        public Task<Plan> PlanAsync(int items = 1, string? manifestChecksum = null) => PlanAsync(postgres, tenant.Organization.Id, items, manifestChecksum);

        /// <param name="manifestChecksum">The file the manifest names for the first item (a rotated rendition); the snapshot keeps the rotation-0 one.</param>
        public static async Task<Plan> PlanAsync(PostgresFixture postgres, Guid organizationId, int items = 1, string? manifestChecksum = null)
        {
            var planned = Enumerable.Range(0, items).Select(_ => new PlanItem(Guid.CreateVersion7(), Guid.CreateVersion7(), "sha256:" + Seed.Checksum())).ToList();
            object Items(Func<int, PlanItem, string> checksum) => planned.Select((p, i) => new
            {
                id = p.ItemId,
                advertisementId = p.AdvertisementId,
                type = "image",
                asset = new { checksum = checksum(i, p), mimeType = "image/jpeg", sizeBytes = 10 },
            });
            var snapshot = JsonSerializer.Serialize(new { items = Items((_, p) => p.Checksum["sha256:".Length..]) });
            var manifest = JsonSerializer.Serialize(new { schemaVersion = 1, nonce = Guid.NewGuid(), items = Items((i, p) => i == 0 && manifestChecksum is not null ? manifestChecksum : p.Checksum) });
            var playlist = new Playlist { Name = "Lobby" };
            await using var db = postgres.CreateContext(organizationId);
            db.Playlists.Add(playlist);
            var campaign = new Campaign { Name = "Campaign", PlaylistId = playlist.Id };
            db.Campaigns.Add(campaign);
            await db.SaveChangesAsync(Ct);
            var deployment = new Deployment { CampaignId = campaign.Id, Version = 1, PlaylistId = playlist.Id, Snapshot = snapshot, TargetDeviceIds = [] };
            db.Deployments.Add(deployment);
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest)));
            var row = new DeploymentManifest { DeploymentId = deployment.Id, ContentHash = hash, ManifestJson = manifest };
            db.DeploymentManifests.Add(row);
            await db.SaveChangesAsync(Ct);
            return new Plan(deployment.Id, row.Id, "sha256:" + hash, planned);
        }

        /// <summary>Another manifest of the plan's deployment, naming <paramref name="checksum"/> for its first item; returns its hash (with the prefix).</summary>
        public async Task<string> AddManifestAsync(Plan plan, string checksum)
        {
            var json = JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                nonce = Guid.NewGuid(),
                items = plan.Items.Select((p, i) => new
                {
                    id = p.ItemId,
                    advertisementId = p.AdvertisementId,
                    type = "image",
                    asset = new { checksum = i == 0 ? checksum : p.Checksum, mimeType = "image/jpeg", sizeBytes = 10 },
                }),
            });
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
            await using var db = postgres.CreateContext(tenant.Organization.Id);
            db.DeploymentManifests.Add(new DeploymentManifest { DeploymentId = plan.DeploymentId, ContentHash = hash, ManifestJson = json });
            await db.SaveChangesAsync(Ct);
            return "sha256:" + hash;
        }

        public async Task<Guid> AssignAsync(Guid deviceId, Plan plan)
        {
            await using var db = postgres.CreateContext(tenant.Organization.Id);
            var row = new DeviceDeployment { DeviceId = deviceId, DeploymentId = plan.DeploymentId, ManifestId = plan.ManifestId };
            db.DeviceDeployments.Add(row);
            await db.SaveChangesAsync(Ct);
            return row.Id;
        }

        public async Task SupersedeAsync(Guid rowId)
        {
            await using var db = postgres.CreateContext(tenant.Organization.Id);
            await db.DeviceDeployments.Where(d => d.Id == rowId).ExecuteUpdateAsync(u => u.SetProperty(d => d.SupersededAt, DateTimeOffset.UtcNow), Ct);
        }

        public async Task<long> CountAsync(Guid deviceId)
        {
            await using var connection = new NpgsqlConnection(postgres.AppConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = new NpgsqlCommand("SELECT count(*) FROM playback_event WHERE device_id = $1", connection)
            {
                Parameters = { new() { Value = deviceId } },
            };
            return (long)(await command.ExecuteScalarAsync(Ct))!;
        }

        public async Task<(int Accepted, int Duplicates, int Rejected)> IngestAsync(string token, IEnumerable<object> events)
        {
            using var response = await SendAsync(token, new { events });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            return (body.GetProperty("accepted").GetInt32(), body.GetProperty("duplicates").GetInt32(), body.GetProperty("rejected").GetInt32());
        }

        public async Task<HttpStatusCode> StatusAsync(string token, object body)
        {
            using var response = await SendAsync(token, body);
            return response.StatusCode;
        }

        private Task<HttpResponseMessage> SendAsync(string token, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, TestApi.DeviceHost + "/device/v1/playback-events") { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return Client.SendAsync(request, Ct);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
        }
    }
}
