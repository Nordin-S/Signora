using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Deployments;
using Signora.Core.Media;
using Signora.Testing;
using TestApiClient = Signora.Api.Tests.Campaigns.DeployEndpointsTests.Api;

namespace Signora.Api.Tests.Devices;

/// <summary>
/// A display change re-resolves the desired manifest (D7, D26), in bulk too, and revocation ends a
/// device's deployment (api-spec.md §4.2, database-schema.md §2.2 and §2.6.1). Threats WEB-2 and WEB-5.
/// </summary>
public sealed class DisplayChangeTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_rotation_with_ready_renditions_repoints_the_open_row_to_a_new_manifest()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        await api.ReadyRotationAsync(content, 90);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        using var deployed = await api.DeployAsync(campaign);
        Assert.Equal(HttpStatusCode.Created, deployed.StatusCode);
        await using (var db = api.Db())
        {
            await db.DeviceDeployments.ExecuteUpdateAsync(
                s => s.SetProperty(d => d.Status, DeviceDeploymentStatus.Active).SetProperty(d => d.FilesDone, 2), Ct);
        }

        using var patched = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 });

        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        await using var check = api.Db();
        var row = await check.DeviceDeployments.SingleAsync(Ct);
        Assert.Null(row.SupersededAt);
        Assert.Equal((DeviceDeploymentStatus.Pending, null), (row.Status, row.FilesDone));
        var manifests = await check.DeploymentManifests.ToListAsync(Ct);
        Assert.Equal(2, manifests.Count);
        using var json = JsonDocument.Parse(manifests.Single(m => m.Id == row.ManifestId).ManifestJson);
        Assert.Equal(90, json.RootElement.GetProperty("display").GetProperty("rotation").GetInt32());
        Assert.Empty(await check.DevicePendingAssignments.ToListAsync(Ct));
        Assert.Equal(0, api.Jobs.Rotations());

        // Back to rotation 0: the first manifest again, not a new row.
        var turned = row.ManifestId;
        using var back = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 0 });
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        await using var again = api.Db();
        Assert.Equal(2, await again.DeploymentManifests.CountAsync(Ct));
        Assert.NotEqual(turned, (await again.DeviceDeployments.SingleAsync(Ct)).ManifestId);
    }

    [Fact]
    public async Task A_rotation_without_renditions_waits_queues_them_and_leaves_the_open_row()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        using var deployed = await api.DeployAsync(campaign);
        var deploymentId = (await ReadAsync(deployed)).GetProperty("id").GetGuid();
        Guid before;
        await using (var db = api.Db())
        {
            before = (await db.DeviceDeployments.SingleAsync(Ct)).ManifestId;
        }

        using var patched = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 });

        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        var body = await ReadAsync(patched);
        Assert.Equal("preparing", body.GetProperty("pendingAssignment").GetProperty("status").GetString());
        await using var check = api.Db();
        var row = await check.DeviceDeployments.SingleAsync(Ct);
        Assert.Equal((before, null), (row.ManifestId, row.SupersededAt));
        var pending = await check.DevicePendingAssignments.SingleAsync(Ct);
        Assert.Equal((device, deploymentId, api.Tenant.User.Id), (pending.DeviceId, pending.DeploymentId, pending.AssignedBy));
        var queued = await check.RotatedRenditions.ToListAsync(Ct);
        Assert.Equal(2, queued.Count);
        Assert.All(queued, r => Assert.Equal((RotationStatus.Queued, (short)90), (r.Status, r.Rotation)));
        Assert.Equal(1, api.Jobs.Rotations());
        Assert.Equal(1, await check.DeploymentManifests.CountAsync(Ct));
    }

    [Fact]
    public async Task Without_a_deployment_only_the_device_changes()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var device = await api.DeviceAsync("A");

        using var patched = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 270, defaultFit = "cover" });

        Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
        await using var check = api.Db();
        Assert.Empty(await check.DevicePendingAssignments.ToListAsync(Ct));
        Assert.Empty(await check.RotatedRenditions.ToListAsync(Ct));
        Assert.Equal(0, api.Jobs.Rotations());
        Assert.Equal((short)270, (await check.Devices.SingleAsync(Ct)).Rotation);
    }

    /// <summary>database-schema.md §2.6.1: a waiting deploy is never dropped, and the latest assignment wins.</summary>
    [Fact]
    public async Task A_display_change_while_a_deploy_is_pending_resolves_that_deploy()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        using var first = await api.DeployAsync(campaign);
        var firstId = (await ReadAsync(first)).GetProperty("id").GetGuid();

        // Turned without renditions, then deployed again: version 2 waits.
        using var turned = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 });
        using var second = await api.DeployAsync(campaign);
        var secondId = (await ReadAsync(second)).GetProperty("id").GetGuid();
        await using (var db = api.Db())
        {
            Assert.Equal(secondId, (await db.DevicePendingAssignments.SingleAsync(Ct)).DeploymentId);
        }

        // Still waiting: a display change replaces the row, and it keeps naming version 2, not the open row's.
        using var stillWaiting = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { defaultFit = "cover" });
        Assert.Equal(HttpStatusCode.OK, stillWaiting.StatusCode);
        await using (var db = api.Db())
        {
            Assert.Equal(secondId, (await db.DevicePendingAssignments.SingleAsync(Ct)).DeploymentId);
            Assert.Equal(firstId, (await db.DeviceDeployments.SingleAsync(Ct)).DeploymentId);
        }

        // The renditions come, and the next display change assigns version 2 at once.
        await using (var db = api.Db())
        {
            await db.RotatedRenditions.ExecuteUpdateAsync(
                s => s
                    .SetProperty(r => r.Status, RotationStatus.Ready)
                    .SetProperty(r => r.ChecksumSha256, r => r.BaseChecksum.Replace("a", "b"))
                    .SetProperty(r => r.SizeBytes, 5000L)
                    .SetProperty(r => r.Width, 1080)
                    .SetProperty(r => r.Height, 1920)
                    .SetProperty(r => r.StorageKey, "renditions/x.jpg"),
                Ct);
        }

        using var ready = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { defaultFit = "stretch" });

        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        await using var check = api.Db();
        Assert.Empty(await check.DevicePendingAssignments.ToListAsync(Ct));
        var rows = await check.DeviceDeployments.OrderBy(d => d.Id).ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        Assert.NotNull(rows.Single(r => r.DeploymentId == firstId).SupersededAt);
        var open = rows.Single(r => r.SupersededAt is null);
        Assert.Equal((secondId, DeviceDeploymentStatus.Pending), (open.DeploymentId, open.Status));
    }

    /// <summary>The waiting deploy keeps who assigned it and since when, whoever changes the display.</summary>
    [Fact]
    public async Task Replacing_the_pending_row_keeps_its_assignor_and_time()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        using var first = await api.DeployAsync(campaign);
        using var turned = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 });
        var since = DateTimeOffset.UtcNow.AddHours(-3);
        await using (var db = api.Db())
        {
            await db.DevicePendingAssignments.ExecuteUpdateAsync(
                s => s.SetProperty(p => p.AssignedAt, since).SetProperty(p => p.AssignedBy, (Guid?)null), Ct);
        }

        using var again = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { defaultFit = "cover" });

        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        await using var check = api.Db();
        var pending = await check.DevicePendingAssignments.SingleAsync(Ct);
        Assert.Null(pending.AssignedBy);
        Assert.Equal(since.ToUnixTimeMilliseconds(), pending.AssignedAt.ToUnixTimeMilliseconds());
    }

    /// <summary>A pending row that can never resolve must not stop the device from being changed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_broken_pending_row_does_not_block_a_display_change(bool bulk)
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync();
        await api.ReadyRotationAsync(content, 90);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        using var first = await api.DeployAsync(campaign);
        var firstId = (await ReadAsync(first)).GetProperty("id").GetGuid();
        await using (var db = api.Db())
        {
            await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.Rotation, (short)180), Ct);
        }

        // A waiting deploy whose snapshot does not read, marked failed as the resolver would.
        using var second = await api.DeployAsync(campaign);
        var secondId = (await ReadAsync(second)).GetProperty("id").GetGuid();
        await using (var db = api.Db())
        {
            await db.Deployments.Where(d => d.Id == secondId).ExecuteUpdateAsync(s => s.SetProperty(d => d.Snapshot, "\"nope\""), Ct);
            await db.DevicePendingAssignments.ExecuteUpdateAsync(
                s => s.SetProperty(p => p.Status, PendingAssignmentStatus.Failed).SetProperty(p => p.ErrorCode, "internal_error"), Ct);
        }

        using var response = bulk
            ? await api.SendAsync(HttpMethod.Post, "/devices/bulk-update", new { deviceIds = new[] { device }, changes = new { rotation = 90 } })
            : await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = api.Db();
        Assert.Equal((short)90, (await check.Devices.SingleAsync(Ct)).Rotation);
        Assert.Empty(await check.DevicePendingAssignments.ToListAsync(Ct));

        // The open row's deployment was re-resolved for the new rotation.
        var row = await check.DeviceDeployments.SingleAsync(Ct);
        Assert.Equal((firstId, DeviceDeploymentStatus.Pending), (row.DeploymentId, row.Status));
        var manifest = await check.DeploymentManifests.SingleAsync(m => m.Id == row.ManifestId, Ct);
        using var json = JsonDocument.Parse(manifest.ManifestJson);
        Assert.Equal(90, json.RootElement.GetProperty("display").GetProperty("rotation").GetInt32());
    }

    [Fact]
    public async Task If_Match_is_honored_when_sent()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var device = await api.DeviceAsync("A");

        using var stale = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 }, r => r.Headers.TryAddWithoutValidation("If-Match", "\"1\""));
        using var plain = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 });

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
    }

    [Theory]
    [InlineData("name", "Bad\0name")]
    [InlineData("name", "Bad\nname")]
    [InlineData("location", "Bad\0place")]
    public async Task Names_and_locations_refuse_control_characters(string field, string value)
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var device = await api.DeviceAsync("A");

        using var response = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new Dictionary<string, string> { [field] = value });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Lengths_count_code_points()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var device = await api.DeviceAsync("A");

        // 100 astral characters are 200 UTF-16 units but 100 code points, which PostgreSQL accepts.
        using var response = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { name = string.Concat(Enumerable.Repeat("\U0001F4FA", 100)) });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---- Bulk update

    [Fact]
    public async Task A_bulk_update_changes_every_device_re_resolves_each_and_is_audited_once()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync();
        await api.ReadyRotationAsync(content, 90);
        var (a, b, idle) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"), await api.DeviceAsync("Idle"));
        var campaign = await api.CampaignAsync(content, a, b);
        using var deployed = await api.DeployAsync(campaign);

        using var response = await api.SendAsync(
            HttpMethod.Post,
            "/devices/bulk-update",
            new { deviceIds = new[] { a, b, idle }, changes = new { location = "Lobby", rotation = 90 } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal(new[] { a, b, idle }.Order(), body.GetProperty("updatedDeviceIds").EnumerateArray().Select(e => e.GetGuid()).Order());
        Assert.Empty(body.GetProperty("preparingDeviceIds").EnumerateArray());
        await using var check = api.Db();
        Assert.All(await check.Devices.ToListAsync(Ct), d => Assert.Equal(("Lobby", (short)90), (d.Location, d.Rotation)));
        var rows = await check.DeviceDeployments.ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        Assert.Single(rows.Select(r => r.ManifestId).Distinct());
        Assert.Equal(2, await check.DeploymentManifests.CountAsync(Ct));
        var audit = await check.AuditLog.SingleAsync(l => l.Action == "device.bulk_updated", Ct);
        Assert.Equal(api.Tenant.User.Id, audit.ActorUserId);
        Assert.Equal(0, await check.AuditLog.CountAsync(l => l.Action == "device.updated", Ct));
    }

    [Fact]
    public async Task A_bulk_rotation_without_renditions_makes_the_devices_wait()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (a, b) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"));
        var campaign = await api.CampaignAsync(content, a);
        using var deployed = await api.DeployAsync(campaign);

        using var response = await api.SendAsync(
            HttpMethod.Post, "/devices/bulk-update", new { deviceIds = new[] { a, b }, changes = new { rotation = 180 } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal([a], body.GetProperty("preparingDeviceIds").EnumerateArray().Select(e => e.GetGuid()));
        await using var check = api.Db();
        Assert.Equal([a], await check.DevicePendingAssignments.Select(p => p.DeviceId).ToListAsync(Ct));
        Assert.Single(await check.RotatedRenditions.ToListAsync(Ct));
        Assert.Equal(1, api.Jobs.Rotations());
    }

    [Fact]
    public async Task A_bulk_update_with_one_bad_device_or_field_changes_nothing()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var other = await postgres.TenantAsync(Signora.Core.Organizations.Role.Administrator);
        var foreignDevice = new Signora.Core.Devices.Device { Name = "Foreign" };
        await using (var otherDb = postgres.CreateContext(other.Organization.Id))
        {
            otherDb.Devices.Add(foreignDevice);
            await otherDb.SaveChangesAsync(Ct);
        }

        var foreign = foreignDevice.Id;
        var a = await api.DeviceAsync("A");

        using var unknown = await api.SendAsync(HttpMethod.Post, "/devices/bulk-update", new { deviceIds = new[] { a, foreign }, changes = new { rotation = 90 } });
        using var badField = await api.SendAsync(HttpMethod.Post, "/devices/bulk-update", new { deviceIds = new[] { a }, changes = new { rotation = 45 } });
        using var noChanges = await api.SendAsync(HttpMethod.Post, "/devices/bulk-update", new { deviceIds = new[] { a }, changes = new { } });
        using var noDevices = await api.SendAsync(HttpMethod.Post, "/devices/bulk-update", new { deviceIds = Array.Empty<Guid>(), changes = new { rotation = 90 } });
        using var tooMany = await api.SendAsync(HttpMethod.Post, "/devices/bulk-update", new { deviceIds = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()), changes = new { rotation = 90 } });

        foreach (var response in new[] { unknown, badField, noChanges, noDevices, tooMany })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Equal(["deviceIds"], (await ReadAsync(unknown)).GetProperty("errors").EnumerateObject().Select(p => p.Name));
        await using var check = api.Db();
        Assert.Equal((short)0, (await check.Devices.SingleAsync(Ct)).Rotation);
        Assert.False(await check.AuditLog.AnyAsync(l => l.Action == "device.bulk_updated", Ct));
    }

    [Fact]
    public async Task A_viewer_cannot_bulk_update()
    {
        await using var api = await TestApiClient.StartAsync(postgres, Signora.Core.Organizations.Role.Viewer);

        using var response = await api.SendAsync(HttpMethod.Post, "/devices/bulk-update", new { deviceIds = new[] { Guid.NewGuid() }, changes = new { rotation = 90 } });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---- Revocation

    [Fact]
    public async Task Revoking_supersedes_the_open_row_and_deletes_the_waiting_assignment()
    {
        await using var api = await TestApiClient.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        using var deployed = await api.DeployAsync(campaign);
        using var turned = await api.SendAsync(HttpMethod.Patch, $"/devices/{device}", new { rotation = 90 });
        await using (var db = api.Db())
        {
            Assert.Single(await db.DevicePendingAssignments.ToListAsync(Ct));
        }

        using var revoked = await api.SendAsync(HttpMethod.Post, $"/devices/{device}/revoke");

        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        var body = await ReadAsync(revoked);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("desired").ValueKind);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("pendingAssignment").ValueKind);
        await using var check = api.Db();
        Assert.NotNull((await check.DeviceDeployments.SingleAsync(Ct)).SupersededAt);
        Assert.Empty(await check.DevicePendingAssignments.ToListAsync(Ct));
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
}
