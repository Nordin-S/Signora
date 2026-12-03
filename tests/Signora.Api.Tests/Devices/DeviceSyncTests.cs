using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
using Signora.Testing;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// The device side of a deployment: <c>desired</c> in the check-in, <c>GET /device/v1/deployments/{id}</c> and
/// <c>POST /device/v1/sync-status</c> (api-spec.md §8.2, §8.3, §8.5, sync-protocol.md §4, §6.2, §9).
/// Threats DEV-1 (a device reads and writes only its own rows), DEV-3 (bounded strings) and DEV-7 of security.md.
/// </summary>
public sealed class DeviceSyncTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- check-in: desired ----

    [Fact]
    public async Task A_device_without_a_deployment_gets_no_desired_state()
    {
        await using var world = await World.StartAsync(postgres);
        var (_, token) = await world.PairedDeviceAsync();

        Assert.Null(await world.DesiredAsync(token));
    }

    [Fact]
    public async Task Desired_is_the_open_row_and_a_matching_active_hash_marks_it_active()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var row = await world.AssignAsync(device.Id, seed);

        var desired = await world.DesiredAsync(token);
        Assert.Equal((seed.DeploymentId, seed.ManifestHash), desired);
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(row)).Status);

        // Another hash (a stale one): the row stays as it is.
        Assert.Equal(desired, await world.DesiredAsync(token, active: (seed.DeploymentId, "sha256:" + new string('1', 64))));
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(row)).Status);

        Assert.Equal(desired, await world.DesiredAsync(token, active: desired));
        var marked = await world.RowAsync(row);
        Assert.Equal(DeviceDeploymentStatus.Active, marked.Status);
        Assert.NotNull(marked.ActivatedAt);
        await using var db = world.Db();
        Assert.NotNull((await db.DeviceStates.SingleAsync(s => s.DeviceId == device.Id, Ct)).LastSyncAt);
    }

    [Fact]
    public async Task A_device_waiting_for_renditions_keeps_getting_its_open_row()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var open = await world.SeedAsync();
        var waiting = await world.SeedAsync();
        await world.AssignAsync(device.Id, open);
        await using (var db = world.Db())
        {
            db.DevicePendingAssignments.Add(new DevicePendingAssignment { DeviceId = device.Id, DeploymentId = waiting.DeploymentId });
            await db.SaveChangesAsync(Ct);
        }

        Assert.Equal((open.DeploymentId, open.ManifestHash), await world.DesiredAsync(token));
    }

    [Fact]
    public async Task A_superseded_row_is_not_desired_and_is_not_marked_active()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var old = await world.SeedAsync();
        var current = await world.SeedAsync();
        var oldRow = await world.AssignAsync(device.Id, old);
        await world.SupersedeAsync(oldRow);
        await world.AssignAsync(device.Id, current);

        Assert.Equal((current.DeploymentId, current.ManifestHash), await world.DesiredAsync(token, active: (old.DeploymentId, old.ManifestHash)));
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(oldRow)).Status);
    }

    [Fact]
    public async Task Another_devices_deployment_is_never_desired()
    {
        await using var world = await World.StartAsync(postgres);
        var (_, token) = await world.PairedDeviceAsync();
        var (sibling, _) = await world.PairedDeviceAsync();
        await world.AssignAsync(sibling.Id, await world.SeedAsync());

        Assert.Null(await world.DesiredAsync(token));
    }

    // ---- manifest fetch ----

    [Fact]
    public async Task The_manifest_is_served_as_its_exact_stored_bytes_with_its_hash_as_the_etag()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        // Not what a JSON serializer would write: the bytes are served as stored.
        var seed = await world.SeedAsync("{ \"schemaVersion\" :1,\n \"items\":[ ] ,\"é\":null}");
        await world.AssignAsync(device.Id, seed);

        using var response = await world.GetManifestAsync(token, seed.DeploymentId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var bytes = await response.Content.ReadAsByteArrayAsync(Ct);
        Assert.Equal(Encoding.UTF8.GetBytes(seed.Json), bytes);
        Assert.Equal($"\"{seed.ManifestHash["sha256:".Length..]}\"", response.Headers.ETag?.Tag);
        Assert.Equal(seed.ManifestHash, "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)));
        // A proxy that compresses the manifest weakens its ETag, which devices once refused (#165).
        Assert.True(response.Headers.CacheControl is { Private: true, NoCache: true, NoTransform: true });
    }

    [Fact]
    public async Task An_unchanged_manifest_answers_304_and_a_mismatching_if_match_412()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        await world.AssignAsync(device.Id, seed);
        var etag = $"\"{seed.ManifestHash["sha256:".Length..]}\"";

        using var unchanged = await world.GetManifestAsync(token, seed.DeploymentId, ("If-None-Match", etag));
        using var weak = await world.GetManifestAsync(token, seed.DeploymentId, ("If-None-Match", "W/" + etag));
        using var stale = await world.GetManifestAsync(token, seed.DeploymentId, ("If-None-Match", "\"" + new string('0', 64) + "\""));
        using var matching = await world.GetManifestAsync(token, seed.DeploymentId, ("If-Match", etag));
        using var mismatch = await world.GetManifestAsync(token, seed.DeploymentId, ("If-Match", "\"" + new string('0', 64) + "\""));

        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        Assert.Equal(HttpStatusCode.NotModified, weak.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, matching.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, mismatch.StatusCode);
    }

    [Fact]
    public async Task A_device_cannot_fetch_the_manifest_of_another_device_or_tenant_or_an_unknown_one()
    {
        // DEV-1.
        await using var world = await World.StartAsync(postgres);
        var (_, token) = await world.PairedDeviceAsync();
        var (sibling, _) = await world.PairedDeviceAsync();
        var siblings = await world.SeedAsync();
        await world.AssignAsync(sibling.Id, siblings);

        var other = await postgres.TenantAsync();
        var (foreign, _) = await new TestDevice().ClaimAsync(postgres, other.Organization.Id);
        var foreigners = await World.SeedAsync(postgres, other.Organization.Id);
        await World.AssignAsync(postgres, other.Organization.Id, foreign.Id, foreigners);

        foreach (var id in new[] { siblings.DeploymentId, foreigners.DeploymentId, Guid.CreateVersion7() })
        {
            using var response = await world.GetManifestAsync(token, id);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal("deployment_not_assigned", problem.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task A_replaced_deployment_is_served_only_while_the_device_reports_it_active_or_previous()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var old = await world.SeedAsync();
        var current = await world.SeedAsync();
        await world.SupersedeAsync(await world.AssignAsync(device.Id, old));
        await world.AssignAsync(device.Id, current);

        using var notReported = await world.GetManifestAsync(token, old.DeploymentId);
        Assert.Equal(HttpStatusCode.NotFound, notReported.StatusCode);

        // Reported as the previous deployment (only its hash is stored).
        (await world.CheckInAsync(token, new { status = "playing", previous = new { deploymentId = old.DeploymentId, manifestHash = old.ManifestHash } })).Dispose();
        using var previous = await world.GetManifestAsync(token, old.DeploymentId);
        Assert.Equal(HttpStatusCode.OK, previous.StatusCode);
        Assert.Equal(old.Json, await previous.Content.ReadAsStringAsync(Ct));

        // Reported as active.
        (await world.CheckInAsync(token, new { status = "playing", active = new { deploymentId = old.DeploymentId, manifestHash = old.ManifestHash } })).Dispose();
        using var active = await world.GetManifestAsync(token, old.DeploymentId);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);

        // The open one is always served.
        using var desired = await world.GetManifestAsync(token, current.DeploymentId);
        Assert.Equal(HttpStatusCode.OK, desired.StatusCode);
    }

    [Fact]
    public async Task A_replaced_deployment_serves_the_manifest_the_device_reports_by_hash_not_the_repointed_one()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var x = await world.SeedAsync();
        var y = await world.SeedAsync();
        var row = await world.AssignAsync(device.Id, x);
        // A display change repoints X's row to a second manifest (H2); then a deploy of Y supersedes it.
        var h2Json = "{\"schemaVersion\":1,\"rotated\":true}";
        var h2Hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(h2Json)));
        await using (var db = world.Db())
        {
            var manifest = new DeploymentManifest { DeploymentId = x.DeploymentId, ContentHash = h2Hash, ManifestJson = h2Json };
            db.DeploymentManifests.Add(manifest);
            await db.SaveChangesAsync(Ct);
            await db.DeviceDeployments.Where(d => d.Id == row).ExecuteUpdateAsync(u => u.SetProperty(d => d.ManifestId, manifest.Id), Ct);
        }

        await world.SupersedeAsync(row);
        await world.AssignAsync(device.Id, y);
        (await world.CheckInAsync(token, new { status = "playing", active = new { deploymentId = x.DeploymentId, manifestHash = x.ManifestHash } })).Dispose();

        using var response = await world.GetManifestAsync(token, x.DeploymentId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(x.Json, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Retries_and_re_downloads_are_accepted_from_failed_and_staged()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed, DeviceDeploymentStatus.Failed);

        await world.ReportAsync(token, seed, "staged");
        Assert.Equal(DeviceDeploymentStatus.Staged, (await world.RowAsync(id)).Status);

        await world.ReportAsync(token, seed, "downloading");
        Assert.Equal(DeviceDeploymentStatus.Downloading, (await world.RowAsync(id)).Status);
    }

    [Theory]
    [InlineData("bytesDone", "bytesTotal")]
    [InlineData("filesDone", "filesTotal")]
    public async Task Done_above_total_is_a_400_on_the_done_field(string done, string total)
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed);
        var body = World.Report(seed, "downloading");
        body[done] = 10;
        body[total] = 5;

        using var response = await world.SyncStatusAsync(token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.Equal(done, Assert.Single(problem.GetProperty("errors").EnumerateObject()).Name);
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(id)).Status);
    }

    [Fact]
    public async Task Done_is_clamped_to_the_stored_total_when_a_report_leaves_the_total_out()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed);
        await world.ReportAsync(token, seed, "downloading", bytesDone: 1, bytesTotal: 50, filesDone: 1, filesTotal: 4);

        await world.ReportAsync(token, seed, "downloading", bytesDone: 80, filesDone: 9);

        var row = await world.RowAsync(id);
        Assert.Equal((50L, 4), (row.BytesDone, row.FilesDone));
    }

    [Fact]
    public async Task The_manifest_needs_a_device_token_on_the_device_host()
    {
        await using var world = await World.StartAsync(postgres);
        var seed = await world.SeedAsync();

        using var anonymous = await world.Client.GetAsync(TestApi.DeviceHost + "/device/v1/deployments/" + seed.DeploymentId, Ct);
        using var appHost = await world.Client.GetAsync(TestApi.AppHost + "/device/v1/deployments/" + seed.DeploymentId, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, appHost.StatusCode);
    }

    // ---- sync status ----

    [Fact]
    public async Task Progress_and_the_outcome_move_the_row_through_the_state_machine()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed);

        await world.ReportAsync(token, seed, "downloading", bytesDone: 12, bytesTotal: 48, filesDone: 1, filesTotal: 4);
        var downloading = await world.RowAsync(id);
        Assert.Equal((DeviceDeploymentStatus.Downloading, 12L, 48L, 1, 4), (downloading.Status, downloading.BytesDone, downloading.BytesTotal, downloading.FilesDone, downloading.FilesTotal));

        await world.ReportAsync(token, seed, "failed", errorCode: "insufficient_storage", errorMessage: "needs 4.1 GB");
        var failed = await world.RowAsync(id);
        Assert.Equal((DeviceDeploymentStatus.Failed, "insufficient_storage", "needs 4.1 GB"), (failed.Status, failed.ErrorCode, failed.ErrorMessage));
        Assert.Equal(12L, failed.BytesDone);

        // A retry clears the error.
        await world.ReportAsync(token, seed, "downloading", bytesDone: 0, bytesTotal: 48);
        var retry = await world.RowAsync(id);
        Assert.Equal((DeviceDeploymentStatus.Downloading, null, null), (retry.Status, retry.ErrorCode, retry.ErrorMessage));

        await world.ReportAsync(token, seed, "staged", bytesDone: 48, bytesTotal: 48);
        Assert.Equal(DeviceDeploymentStatus.Staged, (await world.RowAsync(id)).Status);

        await world.ReportAsync(token, seed, "active");
        var active = await world.RowAsync(id);
        Assert.Equal(DeviceDeploymentStatus.Active, active.Status);
        Assert.NotNull(active.ActivatedAt);
        Assert.True(active.StatusAt >= active.AssignedAt);
    }

    [Fact]
    public async Task A_failed_row_can_go_straight_to_active_on_a_retry()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed, DeviceDeploymentStatus.Failed);

        await world.ReportAsync(token, seed, "active");

        Assert.Equal(DeviceDeploymentStatus.Active, (await world.RowAsync(id)).Status);
    }

    [Fact]
    public async Task A_report_that_moves_the_row_back_is_ignored()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed, DeviceDeploymentStatus.Active);

        await world.ReportAsync(token, seed, "downloading");
        await world.ReportAsync(token, seed, "staged");
        await world.ReportAsync(token, seed, "failed", errorCode: "late");

        var row = await world.RowAsync(id);
        Assert.Equal((DeviceDeploymentStatus.Active, null), (row.Status, row.ErrorCode));
    }

    [Fact]
    public async Task A_report_for_another_manifest_or_deployment_is_ignored_with_204()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var open = await world.SeedAsync();
        var other = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, open);

        await world.ReportAsync(token, other, "active");
        await world.ReportAsync(token, open with { ManifestHash = "sha256:" + new string('2', 64) }, "active");
        await world.ReportAsync(token, open with { DeploymentId = other.DeploymentId }, "active");

        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(id)).Status);
    }

    [Fact]
    public async Task A_report_never_touches_another_devices_row_or_a_superseded_one()
    {
        // DEV-1: the report names the sibling's deployment and the old one; neither changes.
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var (sibling, _) = await world.PairedDeviceAsync();
        var old = await world.SeedAsync();
        var current = await world.SeedAsync();
        var siblings = await world.SeedAsync();
        var oldRow = await world.AssignAsync(device.Id, old);
        await world.SupersedeAsync(oldRow);
        var currentRow = await world.AssignAsync(device.Id, current);
        var siblingRow = await world.AssignAsync(sibling.Id, siblings);

        await world.ReportAsync(token, old, "active");
        await world.ReportAsync(token, siblings, "active");

        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(oldRow)).Status);
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(siblingRow)).Status);
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(currentRow)).Status);
    }

    [Fact]
    public async Task A_report_waits_for_a_redeploy_that_is_superseding_the_row_and_then_changes_nothing()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var old = await world.SeedAsync();
        var next = await world.SeedAsync();
        var oldRow = await world.AssignAsync(device.Id, old);

        Task<HttpResponseMessage> report;
        Guid nextRow;
        await using (var db = world.Db())
        await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
        {
            // What a deploy does: supersede the open row and insert the new one, not committed yet.
            await db.DeviceDeployments.Where(d => d.Id == oldRow).ExecuteUpdateAsync(u => u.SetProperty(d => d.SupersededAt, DateTimeOffset.UtcNow), Ct);
            var row = new DeviceDeployment { DeviceId = device.Id, DeploymentId = next.DeploymentId, ManifestId = next.ManifestId };
            db.DeviceDeployments.Add(row);
            await db.SaveChangesAsync(Ct);
            nextRow = row.Id;

            report = world.SyncStatusAsync(token, World.Report(old, "active"));
            await Task.Delay(500, Ct);
            Assert.False(report.IsCompleted, "the report waits for the row lock");
            await transaction.CommitAsync(Ct);
        }

        using var response = await report;
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(oldRow)).Status);
        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(nextRow)).Status);

        // The next report, for the new manifest, is applied.
        await world.ReportAsync(token, next, "downloading");
        Assert.Equal(DeviceDeploymentStatus.Downloading, (await world.RowAsync(nextRow)).Status);
    }

    [Fact]
    public async Task A_report_with_no_open_row_is_ignored()
    {
        await using var world = await World.StartAsync(postgres);
        var (_, token) = await world.PairedDeviceAsync();

        await world.ReportAsync(token, await world.SeedAsync(), "active");
    }

    public static TheoryData<string, object?> InvalidReports => new()
    {
        { "manifestHash", "nope" },
        { "manifestHash", "sha256:" + new string('A', 64) },
        { "manifestHash", null },
        { "state", "pending" },
        { "state", "Active" },
        { "state", 3 },
        { "state", null },
        { "deploymentId", null },
        { "bytesDone", -1L },
        { "filesTotal", -5L },
        { "errorCode", new string('x', 201) },
        { "errorMessage", "bad\0message" },
        { "errorMessage", "bidi ‮ override" },
        { "errorMessage", "line\nbreak" },
    };

    [Theory]
    [MemberData(nameof(InvalidReports))]
    public async Task An_invalid_report_is_a_400_on_its_field_and_changes_nothing(string field, object? value)
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed);
        var body = World.Report(seed, "failed");
        body[field] = value;

        using var response = await world.SyncStatusAsync(token, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        if (value is not int)
        {
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(field, Assert.Single(problem.GetProperty("errors").EnumerateObject()).Name);
        }

        Assert.Equal(DeviceDeploymentStatus.Pending, (await world.RowAsync(id)).Status);
    }

    [Fact]
    public async Task Strings_are_counted_in_code_points()
    {
        await using var world = await World.StartAsync(postgres);
        var (device, token) = await world.PairedDeviceAsync();
        var seed = await world.SeedAsync();
        var id = await world.AssignAsync(device.Id, seed);
        // 200 emoji are 400 UTF-16 units but 200 characters.
        var message = string.Concat(Enumerable.Repeat("\U0001F4FA", 200));

        await world.ReportAsync(token, seed, "failed", errorCode: "x", errorMessage: message);

        Assert.Equal(message, (await world.RowAsync(id)).ErrorMessage);
    }

    [Fact]
    public async Task The_sync_status_needs_a_device_token()
    {
        await using var world = await World.StartAsync(postgres);

        using var response = await world.Client.PostAsJsonAsync(TestApi.DeviceHost + "/device/v1/sync-status", new { }, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private sealed record Seed(Guid DeploymentId, Guid ManifestId, string ManifestHash, string Json);

    private sealed class World(WebApplication app, PostgresFixture postgres, SeededTenant tenant) : IAsyncDisposable
    {
        public HttpClient Client { get; } = app.GetTestClient();

        public static async Task<World> StartAsync(PostgresFixture postgres)
        {
            var tenant = await postgres.TenantAsync(Role.Administrator);
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new World(app, postgres, tenant);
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

        public Task<Seed> SeedAsync(string? json = null) => SeedAsync(postgres, tenant.Organization.Id, json);

        /// <summary>A playlist, campaign, deployment and one manifest of this organization.</summary>
        public static async Task<Seed> SeedAsync(PostgresFixture postgres, Guid organizationId, string? json = null)
        {
            json ??= $"{{\"schemaVersion\":1,\"nonce\":\"{Guid.NewGuid()}\"}}";
            var playlist = new Playlist { Name = "Lobby" };
            await using var db = postgres.CreateContext(organizationId);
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
            return new Seed(deployment.Id, manifest.Id, "sha256:" + hash, json);
        }

        public Task<Guid> AssignAsync(Guid deviceId, Seed seed, DeviceDeploymentStatus status = DeviceDeploymentStatus.Pending) =>
            AssignAsync(postgres, tenant.Organization.Id, deviceId, seed, status);

        public static async Task<Guid> AssignAsync(
            PostgresFixture postgres, Guid organizationId, Guid deviceId, Seed seed, DeviceDeploymentStatus status = DeviceDeploymentStatus.Pending)
        {
            await using var db = postgres.CreateContext(organizationId);
            var row = new DeviceDeployment { DeviceId = deviceId, DeploymentId = seed.DeploymentId, ManifestId = seed.ManifestId, Status = status };
            db.DeviceDeployments.Add(row);
            await db.SaveChangesAsync(Ct);
            return row.Id;
        }

        public async Task SupersedeAsync(Guid rowId)
        {
            await using var db = Db();
            await db.DeviceDeployments.Where(d => d.Id == rowId).ExecuteUpdateAsync(u => u.SetProperty(d => d.SupersededAt, DateTimeOffset.UtcNow), Ct);
        }

        public async Task<DeviceDeployment> RowAsync(Guid rowId)
        {
            await using var db = Db();
            return await db.DeviceDeployments.AsNoTracking().SingleAsync(d => d.Id == rowId, Ct);
        }

        public Task<HttpResponseMessage> CheckInAsync(string token, object body) => SendAsync(HttpMethod.Post, "/device/v1/check-in", token, JsonContent.Create(body));

        /// <summary>The check-in's <c>desired</c> (deployment and hash), or null; <paramref name="active"/> is what the device reports.</summary>
        public async Task<(Guid DeploymentId, string ManifestHash)?> DesiredAsync(string token, (Guid DeploymentId, string ManifestHash)? active = null)
        {
            using var response = await CheckInAsync(
                token, new { status = "idle", active = active is { } a ? new { deploymentId = a.DeploymentId, manifestHash = a.ManifestHash } : null });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var desired = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("desired");
            return desired.ValueKind == JsonValueKind.Null
                ? null
                : (desired.GetProperty("deploymentId").GetGuid(), desired.GetProperty("manifestHash").GetString()!);
        }

        public Task<HttpResponseMessage> GetManifestAsync(string token, Guid deploymentId, params (string Name, string Value)[] headers) =>
            SendAsync(HttpMethod.Get, "/device/v1/deployments/" + deploymentId, token, null, headers);

        public static Dictionary<string, object?> Report(
            Seed seed, string state, long? bytesDone = null, long? bytesTotal = null, int? filesDone = null, int? filesTotal = null, string? errorCode = null, string? errorMessage = null) => new()
            {
                ["deploymentId"] = seed.DeploymentId,
                ["manifestHash"] = seed.ManifestHash,
                ["state"] = state,
                ["bytesDone"] = bytesDone,
                ["bytesTotal"] = bytesTotal,
                ["filesDone"] = filesDone,
                ["filesTotal"] = filesTotal,
                ["errorCode"] = errorCode,
                ["errorMessage"] = errorMessage,
            };

        public Task<HttpResponseMessage> SyncStatusAsync(string token, object body) =>
            SendAsync(HttpMethod.Post, "/device/v1/sync-status", token, JsonContent.Create(body));

        /// <summary>A valid report: always <c>204</c>, applied or ignored.</summary>
        public async Task ReportAsync(
            string token, Seed seed, string state, long? bytesDone = null, long? bytesTotal = null, int? filesDone = null, int? filesTotal = null, string? errorCode = null, string? errorMessage = null)
        {
            using var response = await SyncStatusAsync(token, Report(seed, state, bytesDone, bytesTotal, filesDone, filesTotal, errorCode, errorMessage));
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string token, HttpContent? content, params (string Name, string Value)[] headers)
        {
            var request = new HttpRequestMessage(method, TestApi.DeviceHost + path) { Content = content };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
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
