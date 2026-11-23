using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Testing;
using Harness = Signora.Api.Tests.Campaigns.DeployEndpointsTests.Api;

namespace Signora.Api.Tests.Campaigns;

/// <summary>
/// api-spec.md §4.6 (GET /deployments, GET /deployments/{id}, redeploy) and §4.2 (<c>desired</c>),
/// sync-protocol.md §9, against PostgreSQL. Threats WEB-2 and WEB-5.
/// </summary>
public sealed class DeploymentEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static Guid[] Ids(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetGuid())];

    private static async Task<Guid> DeployIdAsync(Harness api, Guid campaign, params Guid[] devices)
    {
        using var response = await api.DeployAsync(campaign, devices);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await ReadAsync(response)).GetProperty("id").GetGuid();
    }

    private static JsonElement DeviceRow(JsonElement status, Guid device) =>
        status.GetProperty("devices").EnumerateArray().Single(d => d.GetProperty("device").GetProperty("id").GetGuid() == device);

    // ---- GET /deployments/{id}

    [Fact]
    public async Task The_location_of_a_deploy_resolves_to_the_status_with_desired_against_reported()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (a, b) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"));
        var campaign = await api.CampaignAsync(content, a, b);
        using var deploy = await api.DeployAsync(campaign);
        var location = deploy.Headers.Location!.ToString();
        await using (var db = api.Db())
        {
            var row = await db.DeviceDeployments.SingleAsync(r => r.DeviceId == a, Ct);
            row.Status = DeviceDeploymentStatus.Downloading;
            row.BytesTotal = 100;
            row.BytesDone = 40;
            row.FilesTotal = 2;
            row.FilesDone = 1;
            var other = await db.DeviceDeployments.SingleAsync(r => r.DeviceId == b, Ct);
            other.Status = DeviceDeploymentStatus.Failed;
            other.ErrorCode = "insufficient_storage";
            other.ErrorMessage = "full";
            db.DeviceStates.Add(new DeviceState { DeviceId = a, ActiveManifestHash = new string('a', 64), LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, location["/api/v1".Length..]);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Headers.ETag);
        var status = await ReadAsync(response);
        Assert.Equal(1, status.GetProperty("version").GetInt32());
        Assert.Equal(campaign, status.GetProperty("campaign").GetProperty("id").GetGuid());
        Assert.Equal(api.Tenant.User.Id, status.GetProperty("createdBy").GetProperty("id").GetGuid());
        var summary = status.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("total").GetInt32());
        Assert.Equal(1, summary.GetProperty("downloading").GetInt32());
        Assert.Equal(1, summary.GetProperty("failed").GetInt32());
        var rowA = DeviceRow(status, a);
        Assert.Equal("downloading", rowA.GetProperty("status").GetString());
        Assert.StartsWith("sha256:", rowA.GetProperty("manifestHash").GetString(), StringComparison.Ordinal);
        Assert.Equal(40, rowA.GetProperty("progress").GetProperty("bytesDone").GetInt64());
        Assert.Equal("sha256:" + new string('a', 64), rowA.GetProperty("reportedManifestHash").GetString());
        var rowB = DeviceRow(status, b);
        Assert.Equal("failed", rowB.GetProperty("status").GetString());
        Assert.Equal("insufficient_storage", rowB.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, rowB.GetProperty("reportedManifestHash").ValueKind);
    }

    [Fact]
    public async Task Devices_waiting_for_renditions_are_listed_as_preparing_without_a_manifest_hash()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (plain, waiting, failed) = (await api.DeviceAsync("Plain"), await api.DeviceAsync("Waiting", rotation: 90), await api.DeviceAsync("Failed", rotation: 180));
        var campaign = await api.CampaignAsync(content, plain, waiting, failed);
        var id = await DeployIdAsync(api, campaign);
        await using (var db = api.Db())
        {
            await db.DevicePendingAssignments.Where(p => p.DeviceId == failed)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PendingAssignmentStatus.Failed).SetProperty(p => p.ErrorCode, "rendition_failed"), Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, $"/deployments/{id}");

        var status = await ReadAsync(response);
        Assert.Equal("pending", DeviceRow(status, plain).GetProperty("status").GetString());
        var preparing = DeviceRow(status, waiting);
        Assert.Equal("preparing", preparing.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, preparing.GetProperty("manifestHash").ValueKind);
        var preparingFailed = DeviceRow(status, failed);
        Assert.Equal("preparing_failed", preparingFailed.GetProperty("status").GetString());
        Assert.Equal("rendition_failed", preparingFailed.GetProperty("error").GetProperty("code").GetString());
        var summary = status.GetProperty("summary");
        Assert.Equal((3, 1, 1, 1), (summary.GetProperty("total").GetInt32(), summary.GetProperty("preparing").GetInt32(), summary.GetProperty("preparingFailed").GetInt32(), summary.GetProperty("pending").GetInt32()));
    }

    [Fact]
    public async Task A_device_appears_once_and_a_superseded_row_keeps_its_last_status()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        var first = await DeployIdAsync(api, campaign);
        await using (var db = api.Db())
        {
            await db.DeviceDeployments.Where(r => r.DeviceId == device)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DeviceDeploymentStatus.Active), Ct);
        }

        // Redeploying the same deployment twice leaves two closed rows and one open row for it.
        using (await api.SendAsync(HttpMethod.Post, $"/deployments/{first}/redeploy", new { }))
        {
        }

        using (await api.SendAsync(HttpMethod.Post, $"/deployments/{first}/redeploy", new { }))
        {
        }

        var second = await DeployIdAsync(api, campaign);

        using var firstStatus = await api.SendAsync(HttpMethod.Get, $"/deployments/{first}");
        using var secondStatus = await api.SendAsync(HttpMethod.Get, $"/deployments/{second}");

        var old = await ReadAsync(firstStatus);
        Assert.Single(old.GetProperty("devices").EnumerateArray());
        var row = DeviceRow(old, device);
        Assert.Equal("superseded", row.GetProperty("status").GetString());
        Assert.Equal(1, old.GetProperty("summary").GetProperty("superseded").GetInt32());
        var current = DeviceRow(await ReadAsync(secondStatus), device);
        Assert.Equal("pending", current.GetProperty("status").GetString());
    }

    [Fact]
    public async Task An_unknown_deployment_is_404()
    {
        await using var api = await Harness.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Get, $"/deployments/{Guid.CreateVersion7()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---- GET /deployments

    [Fact]
    public async Task The_list_pages_newest_first_without_gaps_or_repeats()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var campaign = await api.CampaignAsync(content, await api.DeviceAsync("A"));
        var other = await api.CampaignAsync(content, await api.DeviceAsync("B"));
        List<Guid> made = [];
        for (var i = 0; i < 5; i++)
        {
            made.Add(await DeployIdAsync(api, campaign));
        }

        var elsewhere = await DeployIdAsync(api, other);

        List<Guid> seen = [];
        string? cursor = null;
        do
        {
            using var page = await api.SendAsync(HttpMethod.Get, $"/deployments?campaignId={campaign}&limit=2" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            var body = await ReadAsync(page);
            seen.AddRange(body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
            cursor = body.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(Enumerable.Reverse(made), seen);
        using var all = await api.SendAsync(HttpMethod.Get, "/deployments");
        var items = (await ReadAsync(all)).GetProperty("items");
        Assert.Equal(6, items.GetArrayLength());
        Assert.Equal(elsewhere, items[0].GetProperty("id").GetGuid());
        Assert.Equal(other, items[0].GetProperty("campaign").GetProperty("id").GetGuid());
        Assert.Equal(1, items[0].GetProperty("targetDeviceCount").GetInt32());
    }

    [Theory]
    [InlineData("limit=0", "limit")]
    [InlineData("limit=201", "limit")]
    [InlineData("cursor=not-a-cursor", "cursor")]
    [InlineData("cursor=e30", "cursor")]
    public async Task Bad_paging_parameters_are_400(string query, string field)
    {
        await using var api = await Harness.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Get, "/deployments?" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True((await ReadAsync(response)).GetProperty("errors").TryGetProperty(field, out _));
    }

    // ---- Redeploy

    [Fact]
    public async Task A_redeploy_rolls_a_device_back_to_the_same_snapshot_and_reuses_the_manifests()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        var v1 = await DeployIdAsync(api, campaign);
        var v2 = await DeployIdAsync(api, campaign);
        await using var db = api.Db();
        var manifestsBefore = await db.DeploymentManifests.Where(m => m.DeploymentId == v1).Select(m => new { m.Id, m.ContentHash }).ToListAsync(Ct);
        var snapshotBefore = (await db.Deployments.SingleAsync(d => d.Id == v1, Ct)).Snapshot;

        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{v1}/redeploy", new { deviceIds = new[] { device } });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal($"/api/v1/deployments/{v1}", response.Headers.Location?.ToString());
        Assert.NotNull(response.Headers.ETag);
        var status = await ReadAsync(response);
        Assert.Equal(v1, status.GetProperty("id").GetGuid());
        Assert.Equal("pending", DeviceRow(status, device).GetProperty("status").GetString());
        Assert.Empty(status.GetProperty("skipped").EnumerateArray());

        // The snapshot and its manifests are untouched; no deployment was made; v2's row is history.
        Assert.Equal(2, await db.Deployments.CountAsync(Ct));
        Assert.Equal(snapshotBefore, (await db.Deployments.SingleAsync(d => d.Id == v1, Ct)).Snapshot);
        Assert.Equal(manifestsBefore.Select(m => m.Id), await db.DeploymentManifests.Where(m => m.DeploymentId == v1).Select(m => m.Id).ToListAsync(Ct));
        var open = await db.DeviceDeployments.SingleAsync(r => r.DeviceId == device && r.SupersededAt == null, Ct);
        Assert.Equal(v1, open.DeploymentId);
        Assert.Equal(manifestsBefore[0].Id, open.ManifestId);
        Assert.Equal(DeviceDeploymentStatus.Pending, open.Status);
        Assert.Equal(api.Tenant.User.Id, open.AssignedBy);
        Assert.Equal(3, await db.DeviceDeployments.CountAsync(r => r.DeviceId == device, Ct));
        Assert.Equal(v2, (await db.DeviceDeployments.Where(r => r.DeviceId == device && r.DeploymentId == v2).SingleAsync(Ct)).DeploymentId);

        var audit = await db.AuditLog.SingleAsync(a => a.Action == "deployment.redeployed", Ct);
        Assert.Equal(v1, audit.TargetId);
        Assert.Equal("deployment", audit.TargetType);
        Assert.Contains(device.ToString(), audit.Details, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_redeploy_leaves_a_device_that_already_has_the_deployment_and_manifest_as_it_is()
    {
        await using var api = await Harness.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var id = await DeployIdAsync(api, await api.CampaignAsync(await api.ContentAsync(), device));
        var activated = DateTimeOffset.UtcNow.AddMinutes(-5);
        await using var db = api.Db();
        await db.DeviceDeployments.ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DeviceDeploymentStatus.Active).SetProperty(r => r.ActivatedAt, activated), Ct);
        var before = await db.DeviceDeployments.AsNoTracking().SingleAsync(Ct);

        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var row = await db.DeviceDeployments.AsNoTracking().SingleAsync(Ct);
        Assert.Equal((before.Id, DeviceDeploymentStatus.Active, before.ActivatedAt, (DateTimeOffset?)null), (row.Id, row.Status, row.ActivatedAt, row.SupersededAt));
        Assert.Equal("active", DeviceRow(await ReadAsync(response), device).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Without_a_body_a_redeploy_goes_to_the_deployments_targets_and_skips_revoked_devices()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (a, b) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"));
        var campaign = await api.CampaignAsync(content, a, b);
        var id = await DeployIdAsync(api, campaign);
        await using (var db = api.Db())
        {
            await db.Devices.Where(d => d.Id == b).ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, DateTimeOffset.UtcNow), Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var skipped = (await ReadAsync(response)).GetProperty("skipped").EnumerateArray().Single();
        Assert.Equal((b, "device_revoked"), (skipped.GetProperty("deviceId").GetGuid(), skipped.GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task A_redeploy_moves_the_device_back_into_the_deployments_campaign()
    {
        await using var api = await Harness.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var lunch = await api.CampaignAsync("Lunch", await api.ContentAsync(), device);
        var id = await DeployIdAsync(api, lunch);
        var reception = await api.CampaignAsync("Reception", await api.ContentAsync());
        await DeployIdAsync(api, reception, device);
        Assert.Equal([reception], await api.TargetCampaignsAsync(device));

        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy", new { deviceIds = new[] { device } });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([lunch], await api.TargetCampaignsAsync(device));
    }

    [Fact]
    public async Task A_redeploy_waits_for_missing_rotations_like_a_deploy()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var turned = await api.DeviceAsync("Turned", rotation: 90);
        var campaign = await api.CampaignAsync(content, turned);
        var id = await DeployIdAsync(api, campaign);
        await using var db = api.Db();
        await db.DevicePendingAssignments.ExecuteDeleteAsync(Ct);
        await db.RotatedRenditions.ExecuteDeleteAsync(Ct);

        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var status = await ReadAsync(response);
        Assert.Equal("preparing", DeviceRow(status, turned).GetProperty("status").GetString());
        Assert.Equal(turned, (await db.DevicePendingAssignments.SingleAsync(Ct)).DeviceId);
        Assert.Equal(1, await db.RotatedRenditions.CountAsync(Ct));
        Assert.Equal(1, api.Jobs.Rotations());
    }

    [Fact]
    public async Task A_purged_rendition_is_409_media_purged_and_nothing_is_written()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var id = await DeployIdAsync(api, await api.CampaignAsync(content, device));
        await using var db = api.Db();
        await db.MediaRenditions.ExecuteDeleteAsync(Ct);
        var before = await db.DeviceDeployments.CountAsync(Ct);

        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("media_purged", (await ReadAsync(response)).GetProperty("code").GetString());
        Assert.Equal(before, await db.DeviceDeployments.CountAsync(Ct));
        Assert.Empty(await db.AuditLog.Where(a => a.Action == "deployment.redeployed").ToListAsync(Ct));
    }

    [Fact]
    public async Task Nothing_to_assign_is_409_deploy_blocked_no_devices()
    {
        await using var api = await Harness.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var id = await DeployIdAsync(api, await api.CampaignAsync(await api.ContentAsync(), device));
        await using var db = api.Db();
        await db.Devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.RevokedAt, DateTimeOffset.UtcNow), Ct);

        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("deploy_blocked", problem.GetProperty("code").GetString());
        Assert.Equal("no_devices", problem.GetProperty("blocking")[0].GetProperty("code").GetString());
    }

    [Fact]
    public async Task Checks_run_as_404_then_400_then_412_and_If_Match_names_the_campaign()
    {
        await using var api = await Harness.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(await api.ContentAsync(), device);
        var id = await DeployIdAsync(api, campaign);

        using var missing = await api.SendAsync(HttpMethod.Post, $"/deployments/{Guid.CreateVersion7()}/redeploy");
        using var unknownDevice = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy", new { deviceIds = new[] { Guid.CreateVersion7() } }, r => r.Headers.TryAddWithoutValidation("If-Match", "\"1\""));
        using var stale = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy", new { }, r => r.Headers.TryAddWithoutValidation("If-Match", "\"1\""));
        using var detail = await api.SendAsync(HttpMethod.Get, $"/deployments/{id}");
        var etag = detail.Headers.ETag!.Tag;
        using var fresh = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy", new { }, r => r.Headers.TryAddWithoutValidation("If-Match", etag));

        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknownDevice.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.Created, fresh.StatusCode);
        Assert.Equal(etag, await api.EtagAsync(campaign));
    }

    [Fact]
    public async Task More_than_500_devices_is_400_and_editors_and_viewers_cannot_redeploy()
    {
        await using var admin = await Harness.StartAsync(postgres);
        var id = await DeployIdAsync(admin, await admin.CampaignAsync(await admin.ContentAsync(), await admin.DeviceAsync("A")));
        await using var viewer = await Harness.StartAsync(postgres, Role.Viewer, admin.Tenant);
        await using var editor = await Harness.StartAsync(postgres, Role.Editor, admin.Tenant);

        using var tooMany = await admin.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy", new { deviceIds = Enumerable.Range(0, 501).Select(_ => Guid.CreateVersion7()) });
        using var asViewer = await viewer.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy");
        using var asEditor = await editor.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy");
        using var read = await viewer.SendAsync(HttpMethod.Get, $"/deployments/{id}");

        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, asViewer.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, asEditor.StatusCode);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    public async Task A_redeploy_without_the_antiforgery_header_is_refused()
    {
        await using var api = await Harness.StartAsync(postgres);
        var id = await DeployIdAsync(api, await api.CampaignAsync(await api.ContentAsync(), await api.DeviceAsync("A")));
        using var response = await api.SendAsync(HttpMethod.Post, $"/deployments/{id}/redeploy", null, r => r.Headers.Remove("X-XSRF-TOKEN"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("antiforgery_failed", (await ReadAsync(response)).GetProperty("code").GetString());
        await using var db = api.Db();
        Assert.Empty(await db.AuditLog.Where(a => a.Action == "deployment.redeployed").ToListAsync(Ct));
    }

    // ---- desired in GET /devices/{id}

    [Fact]
    public async Task The_device_detail_has_desired_and_a_waiting_assignment()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (plain, turned) = (await api.DeviceAsync("Plain"), await api.DeviceAsync("Turned", rotation: 90));
        var campaign = await api.CampaignAsync("Reception", content, plain, turned);
        var id = await DeployIdAsync(api, campaign);

        using var response = await api.SendAsync(HttpMethod.Get, $"/devices/{plain}");
        using var waiting = await api.SendAsync(HttpMethod.Get, $"/devices/{turned}");

        var desired = (await ReadAsync(response)).GetProperty("desired");
        Assert.Equal(id, desired.GetProperty("deploymentId").GetGuid());
        Assert.Equal(1, desired.GetProperty("deploymentVersion").GetInt32());
        Assert.Equal("Reception", desired.GetProperty("campaign").GetProperty("name").GetString());
        Assert.Equal(content.PlaylistId, desired.GetProperty("playlist").GetProperty("id").GetGuid());
        Assert.StartsWith("sha256:", desired.GetProperty("manifestHash").GetString(), StringComparison.Ordinal);
        Assert.Equal("pending", desired.GetProperty("status").GetString());
        var other = await ReadAsync(waiting);
        Assert.Equal(JsonValueKind.Null, other.GetProperty("desired").ValueKind);
        var pending = other.GetProperty("pendingAssignment");
        Assert.Equal((id, "preparing"), (pending.GetProperty("deploymentId").GetGuid(), pending.GetProperty("status").GetString()));
    }

    // ---- desired and inSync in GET /devices

    [Fact]
    public async Task The_device_list_has_a_compact_desired_and_whether_the_device_is_in_sync()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (synced, behind, bare, unseen) = (await api.DeviceAsync("A synced"), await api.DeviceAsync("B behind"), await api.DeviceAsync("C bare"), await api.DeviceAsync("D unseen"));
        var campaign = await api.CampaignAsync("Reception", content, synced, behind, unseen);
        var id = await DeployIdAsync(api, campaign);
        await using (var db = api.Db())
        {
            var hash = await db.DeploymentManifests.AsNoTracking()
                .Where(m => db.DeviceDeployments.Any(r => r.DeviceId == synced && r.ManifestId == m.Id))
                .Select(m => m.ContentHash).SingleAsync(Ct);
            await db.DeviceDeployments.Where(r => r.DeviceId == behind).ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, DeviceDeploymentStatus.Failed).SetProperty(r => r.ErrorCode, "insufficient_storage")
                    .SetProperty(r => r.BytesDone, 5L).SetProperty(r => r.BytesTotal, 10L), Ct);
            db.DeviceStates.Add(new DeviceState { DeviceId = synced, ActiveManifestHash = hash, LastSeenAt = DateTimeOffset.UtcNow });
            db.DeviceStates.Add(new DeviceState { DeviceId = behind, ActiveManifestHash = new string('1', 64), LastSeenAt = DateTimeOffset.UtcNow });
            db.DeviceStates.Add(new DeviceState { DeviceId = bare, ActiveManifestHash = new string('2', 64), LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, "/devices");

        var items = (await ReadAsync(response)).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString()!);
        var desired = items["A synced"].GetProperty("desired");
        Assert.Equal(id, desired.GetProperty("deploymentId").GetGuid());
        Assert.Equal("Reception", desired.GetProperty("campaign").GetProperty("name").GetString());
        Assert.Equal(content.PlaylistId, desired.GetProperty("playlist").GetProperty("id").GetGuid());
        Assert.False(desired.TryGetProperty("progress", out _));
        Assert.True(items["A synced"].GetProperty("reported").GetProperty("inSync").GetBoolean());
        Assert.False(items["B behind"].GetProperty("reported").GetProperty("inSync").GetBoolean());
        Assert.Equal("insufficient_storage", items["B behind"].GetProperty("desired").GetProperty("error").GetProperty("code").GetString());
        // Nothing assigned: no desired and nothing to be in sync with.
        Assert.Equal(JsonValueKind.Null, items["C bare"].GetProperty("desired").ValueKind);
        Assert.Equal(JsonValueKind.Null, items["C bare"].GetProperty("reported").GetProperty("inSync").ValueKind);
        // Assigned but never checked in: no reported state.
        Assert.Equal(JsonValueKind.Null, items["D unseen"].GetProperty("reported").ValueKind);
        Assert.Equal("pending", items["D unseen"].GetProperty("desired").GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_device_detail_has_in_sync_too()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        await DeployIdAsync(api, campaign);
        await using (var db = api.Db())
        {
            db.DeviceStates.Add(new DeviceState { DeviceId = device, ActiveManifestHash = new string('1', 64), LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, $"/devices/{device}");

        Assert.False((await ReadAsync(response)).GetProperty("reported").GetProperty("inSync").GetBoolean());
    }

    [Fact]
    public async Task The_device_list_says_when_a_newer_assignment_waits_for_renditions()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (plain, turned) = (await api.DeviceAsync("A plain"), await api.DeviceAsync("B turned", rotation: 90));
        var campaign = await api.CampaignAsync("Reception", content, plain, turned);
        await DeployIdAsync(api, campaign);

        using var response = await api.SendAsync(HttpMethod.Get, "/devices");

        var items = (await ReadAsync(response)).GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("name").GetString()!);
        Assert.False(items["A plain"].GetProperty("hasPendingAssignment").GetBoolean());
        Assert.True(items["B turned"].GetProperty("hasPendingAssignment").GetBoolean());
    }
}
