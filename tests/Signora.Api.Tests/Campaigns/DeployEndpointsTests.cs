using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Signora.Core.Advertisements;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Playlists;
using Signora.Testing;

namespace Signora.Api.Tests.Campaigns;

/// <summary>
/// api-spec.md §4.6 (deploy-preview and deploy), sync-protocol.md §6 and database-schema.md §2.6.1,
/// against PostgreSQL. Threats DEV-1 (a manifest is per device and tenant) and WEB-2.
/// </summary>
public sealed class DeployEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Deploy

    /// <summary>The exit criterion of #90: 3 devices with 2 distinct rotations, renditions ready, make 2 manifests.</summary>
    [Fact]
    public async Task Three_devices_with_two_rotations_get_two_manifests()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        await api.ReadyRotationAsync(content, 90);
        var (a, b, c) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"), await api.DeviceAsync("C", rotation: 90));
        var campaign = await api.CampaignAsync(content, a, b, c);

        using var response = await api.DeployAsync(campaign);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await ReadAsync(response);
        Assert.Equal(1, result.GetProperty("version").GetInt32());
        Assert.Equal(2, result.GetProperty("itemCount").GetInt32());
        Assert.Equal(new[] { a, b, c }.Order(), Ids(result.GetProperty("assignedDeviceIds")).Order());
        Assert.Empty(result.GetProperty("preparingDeviceIds").EnumerateArray());
        Assert.Equal($"/api/v1/deployments/{result.GetProperty("id").GetGuid()}", response.Headers.Location?.ToString());

        await using var db = api.Db();
        var manifests = await db.DeploymentManifests.ToListAsync(Ct);
        Assert.Equal(2, manifests.Count);
        foreach (var manifest in manifests)
        {
            // The stored text is what the device hashes (sync-protocol.md §6.2).
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ManifestJson))), manifest.ContentHash);
        }

        var rows = await db.DeviceDeployments.ToListAsync(Ct);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(DeviceDeploymentStatus.Pending, r.Status));
        Assert.All(rows, r => Assert.Null(r.SupersededAt));
        Assert.Equal(rows.Single(r => r.DeviceId == a).ManifestId, rows.Single(r => r.DeviceId == b).ManifestId);
        Assert.NotEqual(rows.Single(r => r.DeviceId == a).ManifestId, rows.Single(r => r.DeviceId == c).ManifestId);
        Assert.Equal(api.Tenant.User.Id, rows[0].AssignedBy);

        // Rotation 0 names the rendition itself, rotation 90 its rotated file.
        var rotated = manifests.Single(m => m.Id == rows.Single(r => r.DeviceId == c).ManifestId);
        var plain = manifests.Single(m => m.Id == rows.Single(r => r.DeviceId == a).ManifestId);
        using var rotatedJson = JsonDocument.Parse(rotated.ManifestJson);
        using var plainJson = JsonDocument.Parse(plain.ManifestJson);
        Assert.Equal(90, rotatedJson.RootElement.GetProperty("display").GetProperty("rotation").GetInt32());
        Assert.Equal($"sha256:{content.Renditions[0].ChecksumSha256}", plainJson.RootElement.GetProperty("items")[0].GetProperty("asset").GetProperty("checksum").GetString());
        Assert.NotEqual(
            plainJson.RootElement.GetProperty("items")[0].GetProperty("asset").GetProperty("checksum").GetString(),
            rotatedJson.RootElement.GetProperty("items")[0].GetProperty("asset").GetProperty("checksum").GetString());

        // The deployment is the immutable snapshot (§2.6.1) and names every device it targeted.
        var deployment = await db.Deployments.SingleAsync(Ct);
        Assert.Equal(2, DeploymentSnapshot.FromJson(deployment.Snapshot).Items.Count);
        Assert.Equal(new[] { a, b, c }.Order(), deployment.TargetDeviceIds.Order());
        Assert.Equal(content.Renditions.Sum(r => r.SizeBytes), deployment.TotalBytes);
        Assert.Equal(api.Tenant.User.Id, deployment.CreatedBy);
        Assert.Equal(0, api.Jobs.Rotations());
    }

    [Fact]
    public async Task A_manifest_names_the_deployment_and_its_creation_time_exactly()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);

        using var response = await api.DeployAsync(campaign);

        var id = (await ReadAsync(response)).GetProperty("id").GetGuid();
        await using var db = api.Db();
        var deployment = await db.Deployments.SingleAsync(Ct);
        var manifest = await db.DeploymentManifests.SingleAsync(Ct);
        using var json = JsonDocument.Parse(manifest.ManifestJson);
        Assert.Equal(id, json.RootElement.GetProperty("deploymentId").GetGuid());
        Assert.Equal(campaign, json.RootElement.GetProperty("campaignId").GetGuid());
        Assert.Equal(1, json.RootElement.GetProperty("deploymentVersion").GetInt32());
        Assert.Equal(deployment.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), json.RootElement.GetProperty("createdAt").GetString());
        Assert.Equal(1080, json.RootElement.GetProperty("display").GetProperty("height").GetInt32());
        Assert.Equal(content.Items[0].Id, json.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Deploying_again_supersedes_the_open_row_and_counts_versions_up()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);

        using var first = await api.DeployAsync(campaign);
        using var second = await api.DeployAsync(campaign);

        Assert.Equal(1, (await ReadAsync(first)).GetProperty("version").GetInt32());
        Assert.Equal(2, (await ReadAsync(second)).GetProperty("version").GetInt32());
        await using var db = api.Db();
        var rows = await db.DeviceDeployments.OrderBy(r => r.AssignedAt).ToListAsync(Ct);
        Assert.Equal(2, rows.Count);
        Assert.NotNull(rows[0].SupersededAt);
        Assert.Null(rows[1].SupersededAt);
        Assert.Equal(2, (await db.Deployments.SingleAsync(d => d.Id == rows[1].DeploymentId, Ct)).Version);
    }

    [Fact]
    public async Task A_device_moves_from_its_campaign_to_the_deployed_one()
    {
        await using var api = await Api.StartAsync(postgres);
        var (device, bystander) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"));
        var lunch = await api.CampaignAsync(await api.ContentAsync(), device, bystander);
        var reception = await api.CampaignAsync(await api.ContentAsync());
        var before = await api.EtagAsync(lunch);

        using var response = await api.DeployAsync(reception, device);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([reception], await api.TargetCampaignsAsync(device));
        Assert.Equal([lunch], await api.TargetCampaignsAsync(bystander));
        Assert.NotEqual(before, await api.EtagAsync(lunch));
        await using var db = api.Db();
        var actions = await db.AuditLog.Select(a => new { a.Action, a.TargetId }).ToListAsync(Ct);
        Assert.Contains(actions, a => a.Action == "campaign.updated" && a.TargetId == lunch);
        Assert.Contains(actions, a => a.Action == "deployment.published");
    }

    [Fact]
    public async Task A_deploy_that_changes_the_audience_gives_the_campaign_a_new_etag_and_one_that_does_not_keeps_it()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(await api.ContentAsync(), device);
        var before = await api.EtagAsync(campaign);

        using var again = await api.DeployAsync(campaign);
        using var other = await api.DeployAsync(campaign);

        Assert.Equal(before, await api.EtagAsync(campaign));
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        var stranger = await api.DeviceAsync("Stranger");
        using var added = await api.DeployAsync(campaign, stranger);
        Assert.NotEqual(before, await api.EtagAsync(campaign));
        Assert.Equal([campaign], await api.TargetCampaignsAsync(stranger));
    }

    [Fact]
    public async Task Revoked_and_not_yet_activated_devices_are_skipped_and_stay_where_they_are()
    {
        await using var api = await Api.StartAsync(postgres);
        var (good, pending, revoked) = (await api.DeviceAsync("Good"), await api.DeviceAsync("Pending", activated: false), await api.DeviceAsync("Gone", revoked: true));
        var campaign = await api.CampaignAsync(await api.ContentAsync(), good, pending);

        using var response = await api.DeployAsync(campaign, good, pending, revoked);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await ReadAsync(response);
        Assert.Equal([good], Ids(result.GetProperty("assignedDeviceIds")));
        var skipped = result.GetProperty("skipped").EnumerateArray().ToDictionary(s => s.GetProperty("deviceId").GetGuid(), s => s.GetProperty("reason").GetString());
        Assert.Equal("device_not_activated", skipped[pending]);
        Assert.Equal("device_revoked", skipped[revoked]);
        await using var db = api.Db();
        Assert.Equal([good], await db.DeviceDeployments.Select(r => r.DeviceId).ToListAsync(Ct));
        Assert.Equal([good], (await db.Deployments.SingleAsync(Ct)).TargetDeviceIds);
        Assert.Empty(await api.TargetCampaignsAsync(revoked));
        Assert.Equal([campaign], await api.TargetCampaignsAsync(pending));
    }

    [Fact]
    public async Task Without_a_body_a_deploy_goes_to_the_current_targets()
    {
        await using var api = await Api.StartAsync(postgres);
        var (a, b) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"));
        var campaign = await api.CampaignAsync(await api.ContentAsync(), a);
        var outside = await api.DeviceAsync("Outside");

        using var withoutBody = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy");
        using var nullIds = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", new { deviceIds = (Guid[]?)null });

        Assert.Equal(HttpStatusCode.Created, withoutBody.StatusCode);
        Assert.Equal(HttpStatusCode.Created, nullIds.StatusCode);
        await using var db = api.Db();
        Assert.Equal([a], await db.DeviceDeployments.Where(r => r.SupersededAt == null).Select(r => r.DeviceId).ToListAsync(Ct));
        Assert.Empty(await api.TargetCampaignsAsync(outside));
        Assert.NotEqual(b, a);
    }

    [Fact]
    public async Task A_deploy_audits_who_what_and_to_whom_without_secrets()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(await api.ContentAsync(), device);

        using var response = await api.DeployAsync(campaign);

        var id = (await ReadAsync(response)).GetProperty("id").GetGuid();
        await using var db = api.Db();
        var entry = await db.AuditLog.SingleAsync(a => a.Action == "deployment.published", Ct);
        Assert.Equal(id, entry.TargetId);
        Assert.Equal("deployment", entry.TargetType);
        Assert.Equal(api.Tenant.User.Id, entry.ActorUserId);
        using var details = JsonDocument.Parse(entry.Details);
        Assert.Equal(campaign, details.RootElement.GetProperty("campaignId").GetGuid());
        Assert.Equal(1, details.RootElement.GetProperty("version").GetInt32());
        Assert.Equal([device], Ids(details.RootElement.GetProperty("deviceIds")));
        Assert.Equal(1, details.RootElement.GetProperty("manifests").GetInt32());
    }

    // ---- Blocking

    [Theory]
    [InlineData("playlist_empty")]
    [InlineData("advertisement_disabled")]
    [InlineData("media_not_ready")]
    [InlineData("rendition_missing")]
    [InlineData("advertisement_invalid")]
    public async Task A_playlist_that_cannot_play_blocks_the_deploy_and_writes_nothing(string reason)
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(content, device);
        var elsewhere = await api.CampaignAsync(await api.ContentAsync(), await api.DeviceAsync("Elsewhere"));
        await api.BreakAsync(content, reason);

        using var response = await api.DeployAsync(campaign, device);
        using var preview = await api.PreviewAsync(campaign);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("deploy_blocked", problem.GetProperty("code").GetString());
        Assert.Equal("https://signora.dev/errors/deploy_blocked", problem.GetProperty("type").GetString());
        var blocking = problem.GetProperty("blocking").EnumerateArray().ToList();
        Assert.Equal(reason, Assert.Single(blocking).GetProperty("code").GetString());
        if (reason != "playlist_empty")
        {
            Assert.Equal(content.Ads[1].Id, blocking[0].GetProperty("advertisementId").GetGuid());
        }

        // The preview says the same, with no changes (§4.6).
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var body = await ReadAsync(preview);
        Assert.Equal(reason, Assert.Single(body.GetProperty("blocking").EnumerateArray()).GetProperty("code").GetString());
        Assert.Empty(body.GetProperty("changes").EnumerateArray());

        await using var db = api.Db();
        Assert.False(await db.Deployments.AnyAsync(Ct));
        Assert.False(await db.DeviceDeployments.AnyAsync(Ct));
        Assert.Equal([campaign], await api.TargetCampaignsAsync(device));
        Assert.NotEqual(elsewhere, campaign);
    }

    [Fact]
    public async Task A_deploy_with_no_device_to_reach_is_blocked()
    {
        await using var api = await Api.StartAsync(postgres);
        var revoked = await api.DeviceAsync("Gone", revoked: true);
        var campaign = await api.CampaignAsync(await api.ContentAsync());

        using var empty = await api.DeployAsync(campaign);
        using var onlyRevoked = await api.DeployAsync(campaign, revoked);

        foreach (var response in new[] { empty, onlyRevoked })
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var blocking = (await ReadAsync(response)).GetProperty("blocking").EnumerateArray().ToList();
            Assert.Equal("no_devices", Assert.Single(blocking).GetProperty("code").GetString());
        }

        await using var db = api.Db();
        Assert.False(await db.Deployments.AnyAsync(Ct));
    }

    // ---- Rotated renditions (D26)

    [Fact]
    public async Task A_rotated_device_without_its_renditions_waits_and_keeps_what_it_plays()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        var (plain, turned) = (await api.DeviceAsync("Plain"), await api.DeviceAsync("Turned", rotation: 90));
        var campaign = await api.CampaignAsync(content, plain, turned);

        using var response = await api.DeployAsync(campaign);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var result = await ReadAsync(response);
        Assert.Equal([plain], Ids(result.GetProperty("assignedDeviceIds")));
        Assert.Equal([turned], Ids(result.GetProperty("preparingDeviceIds")));
        var deploymentId = result.GetProperty("id").GetGuid();
        await using var db = api.Db();

        // A pending assignment, one queued rendition per item, and no row or manifest for the waiting device.
        var pending = await db.DevicePendingAssignments.SingleAsync(Ct);
        Assert.Equal((turned, deploymentId, PendingAssignmentStatus.Preparing), (pending.DeviceId, pending.DeploymentId, pending.Status));
        Assert.Equal(api.Tenant.User.Id, pending.AssignedBy);
        var queued = await db.RotatedRenditions.ToListAsync(Ct);
        Assert.Equal(2, queued.Count);
        Assert.All(queued, r => Assert.Equal((RotationStatus.Queued, (short)90), (r.Status, r.Rotation)));
        Assert.Equal(content.Renditions.Select(r => r.ChecksumSha256).Order(), queued.Select(r => r.BaseChecksum).Order());
        Assert.Single(await db.DeploymentManifests.Where(m => m.DeploymentId == deploymentId).ToListAsync(Ct));
        Assert.Empty(await db.DeviceDeployments.Where(r => r.DeviceId == turned).ToListAsync(Ct));

        // The waiting device is still a target, and the deployment names it for a redeploy.
        Assert.Equal([campaign], await api.TargetCampaignsAsync(turned));
        Assert.Contains(turned, (await db.Deployments.SingleAsync(d => d.Id == deploymentId, Ct)).TargetDeviceIds);
        Assert.Equal(1, api.Jobs.Rotations());
    }

    [Fact]
    public async Task A_waiting_device_keeps_its_open_row_and_a_new_assignment_replaces_the_pending_one()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("Turned");
        var campaign = await api.CampaignAsync(content, device);

        // Playing version 1 at rotation 0, then turned.
        using var first = await api.DeployAsync(campaign);
        await using (var db = api.Db())
        {
            await db.Devices.Where(d => d.Id == device).ExecuteUpdateAsync(s => s.SetProperty(d => d.Rotation, (short)90), Ct);
        }

        using var second = await api.DeployAsync(campaign);
        using var third = await api.DeployAsync(campaign);

        await using var check = api.Db();
        var rows = await check.DeviceDeployments.ToListAsync(Ct);
        var row = Assert.Single(rows);
        Assert.Null(row.SupersededAt);
        Assert.Equal((await ReadAsync(first)).GetProperty("id").GetGuid(), row.DeploymentId);
        var pending = await check.DevicePendingAssignments.SingleAsync(Ct);
        Assert.Equal((await ReadAsync(third)).GetProperty("id").GetGuid(), pending.DeploymentId);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Single(await check.RotatedRenditions.ToListAsync(Ct));
    }

    [Fact]
    public async Task A_missing_rendition_is_queued_again_when_it_failed_and_kept_when_it_is_underway()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        var device = await api.DeviceAsync("Turned", rotation: 180);
        var campaign = await api.CampaignAsync(content, device);
        await using (var db = api.Db())
        {
            db.RotatedRenditions.AddRange(
                new RotatedRendition { BaseChecksum = content.Renditions[0].ChecksumSha256, Rotation = 180, Status = RotationStatus.Failed, FailureCode = "corrupt", Attempts = 3 },
                new RotatedRendition { BaseChecksum = content.Renditions[1].ChecksumSha256, Rotation = 180, Status = RotationStatus.Processing, ClaimedAt = DateTimeOffset.UtcNow, Attempts = 1 });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.DeployAsync(campaign);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var check = api.Db();
        var byBase = (await check.RotatedRenditions.ToListAsync(Ct)).ToDictionary(r => r.BaseChecksum);
        var failed = byBase[content.Renditions[0].ChecksumSha256];
        Assert.Equal((RotationStatus.Queued, 0, null), (failed.Status, failed.Attempts, failed.FailureCode));
        Assert.Equal((RotationStatus.Processing, 1), (byBase[content.Renditions[1].ChecksumSha256].Status, byBase[content.Renditions[1].ChecksumSha256].Attempts));
        Assert.Equal(1, api.Jobs.Rotations());
    }

    [Fact]
    public async Task Nothing_is_enqueued_when_every_rendition_is_ready_or_already_queued()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("Turned", rotation: 90);
        var campaign = await api.CampaignAsync(content, device);
        await using (var db = api.Db())
        {
            db.RotatedRenditions.Add(new RotatedRendition { BaseChecksum = content.Renditions[0].ChecksumSha256, Rotation = 90 });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.DeployAsync(campaign);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(0, api.Jobs.Rotations());
        await using var check = api.Db();
        Assert.Single(await check.DevicePendingAssignments.ToListAsync(Ct));
    }

    [Fact]
    public async Task The_job_is_enqueued_after_the_commit_and_a_failing_queue_does_not_undo_the_deploy()
    {
        await using var api = await Api.StartAsync(postgres, jobsDown: true);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("Turned", rotation: 270);
        var campaign = await api.CampaignAsync(content, device);

        using var response = await api.DeployAsync(campaign);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await using var db = api.Db();
        Assert.Single(await db.DevicePendingAssignments.ToListAsync(Ct));
        Assert.Single(await db.RotatedRenditions.Where(r => r.Status == RotationStatus.Queued).ToListAsync(Ct));
    }

    // ---- Preview

    [Fact]
    public async Task A_preview_says_what_would_change_and_changes_nothing()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        var (moving, fresh, turned, pending, revoked) = (
            await api.DeviceAsync("Moving"),
            await api.DeviceAsync("Fresh"),
            await api.DeviceAsync("Turned", rotation: 90),
            await api.DeviceAsync("Pending", activated: false),
            await api.DeviceAsync("Gone", revoked: true));
        var lunch = await api.CampaignAsync("Lunch", await api.ContentAsync(), moving);
        using var played = await api.DeployAsync(lunch);
        var reception = await api.CampaignAsync("Reception", content);
        var etag = await api.EtagAsync(reception);

        using var response = await api.PreviewAsync(reception, moving, fresh, turned, pending, revoked);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var preview = await ReadAsync(response);
        var playlist = preview.GetProperty("playlist");
        Assert.Equal(content.PlaylistId, playlist.GetProperty("id").GetGuid());
        Assert.Equal(2, playlist.GetProperty("itemCount").GetInt32());
        Assert.Equal(20, playlist.GetProperty("totalDurationSeconds").GetInt32());
        Assert.Empty(preview.GetProperty("blocking").EnumerateArray());

        var changes = preview.GetProperty("changes").EnumerateArray().ToDictionary(c => c.GetProperty("device").GetProperty("id").GetGuid());
        Assert.Equal(new[] { moving, fresh, turned }.Order(), changes.Keys.Order());
        var move = changes[moving];
        Assert.Equal("Moving", move.GetProperty("device").GetProperty("name").GetString());
        Assert.Equal("offline", move.GetProperty("device").GetProperty("status").GetString());
        Assert.Equal("Lunch", move.GetProperty("currently").GetProperty("campaign").GetString());
        Assert.Equal("Reception", move.GetProperty("willPlay").GetProperty("campaign").GetString());
        Assert.Equal(1, move.GetProperty("currently").GetProperty("deploymentVersion").GetInt32());
        Assert.Equal(1, move.GetProperty("willPlay").GetProperty("deploymentVersion").GetInt32());
        Assert.Equal(lunch, move.GetProperty("movesFromCampaign").GetProperty("id").GetGuid());
        Assert.Equal(content.Renditions.Sum(r => r.SizeBytes), move.GetProperty("downloadBytesEstimate").GetInt64());
        Assert.False(move.GetProperty("preparing").GetBoolean());
        Assert.Equal(JsonValueKind.Null, changes[fresh].GetProperty("currently").ValueKind);
        Assert.Equal(JsonValueKind.Null, changes[fresh].GetProperty("movesFromCampaign").ValueKind);
        Assert.True(changes[turned].GetProperty("preparing").GetBoolean());
        Assert.Equal(JsonValueKind.Null, changes[turned].GetProperty("downloadBytesEstimate").ValueKind);
        var skipped = preview.GetProperty("skipped").EnumerateArray().ToDictionary(s => s.GetProperty("deviceId").GetGuid(), s => s.GetProperty("reason").GetString());
        Assert.Equal("device_not_activated", skipped[pending]);
        Assert.Equal("device_revoked", skipped[revoked]);

        // Nothing was written, queued or enqueued.
        Assert.Equal(etag, await api.EtagAsync(reception));
        Assert.Equal([lunch], await api.TargetCampaignsAsync(moving));
        await using var db = api.Db();
        Assert.Equal(1, await db.Deployments.CountAsync(Ct));
        Assert.Equal(1, await db.DeviceDeployments.CountAsync(Ct));
        Assert.False(await db.RotatedRenditions.AnyAsync(Ct));
        Assert.False(await db.DevicePendingAssignments.AnyAsync(Ct));
        Assert.Equal(1, await db.AuditLog.CountAsync(a => a.Action == "deployment.published", Ct));
        Assert.Equal(0, api.Jobs.Rotations());
    }

    [Fact]
    public async Task A_preview_without_a_body_uses_the_current_targets_and_unknown_devices_are_400()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(await api.ContentAsync(), device);

        using var response = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy-preview");
        using var unknown = await api.PreviewAsync(campaign, Guid.CreateVersion7());

        Assert.Equal([device], (await ReadAsync(response)).GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("device").GetProperty("id").GetGuid()));
        await AssertInvalidAsync(unknown, "deviceIds");
    }

    // ---- Validation, concurrency control, roles

    [Fact]
    public async Task Unknown_and_other_organizations_devices_are_the_same_400_and_nothing_is_written()
    {
        await using var api = await Api.StartAsync(postgres);
        var good = await api.DeviceAsync("Good");
        var other = await postgres.TenantAsync();
        var foreign = await api.DeviceAsync("Theirs", organization: other.Organization.Id);
        var campaign = await api.CampaignAsync(await api.ContentAsync(), good);

        using var foreignResponse = await api.DeployAsync(campaign, good, foreign);
        using var unknownResponse = await api.DeployAsync(campaign, good, Guid.CreateVersion7());

        var a = await AssertInvalidAsync(foreignResponse, "deviceIds");
        var b = await AssertInvalidAsync(unknownResponse, "deviceIds");
        Assert.Equal(a.GetProperty("errors").GetRawText(), b.GetProperty("errors").GetRawText());
        await using var db = api.Db();
        Assert.False(await db.Deployments.AnyAsync(Ct));
        await using var theirs = postgres.CreateContext(other.Organization.Id);
        Assert.False(await theirs.DeviceDeployments.AnyAsync(Ct));
    }

    [Fact]
    public async Task More_than_500_devices_is_400()
    {
        await using var api = await Api.StartAsync(postgres);
        var campaign = await api.CampaignAsync(await api.ContentAsync());

        using var response = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", new { deviceIds = Enumerable.Range(0, 501).Select(_ => Guid.CreateVersion7()) });

        await AssertInvalidAsync(response, "deviceIds");
    }

    [Fact]
    public async Task If_Match_names_the_campaign_version_and_is_checked_only_when_sent()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(await api.ContentAsync(), device);
        var etag = await api.EtagAsync(campaign);

        using var stalePreview = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy-preview", null, r => r.Headers.TryAddWithoutValidation("If-Match", "\"1\""));
        using var staleDeploy = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", null, r => r.Headers.TryAddWithoutValidation("If-Match", "\"1\""));
        await using (var db = api.Db())
        {
            Assert.False(await db.Deployments.AnyAsync(Ct));
        }

        using var currentPreview = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy-preview", null, r => r.Headers.TryAddWithoutValidation("If-Match", etag));
        using var currentDeploy = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", null, r => r.Headers.TryAddWithoutValidation("If-Match", etag));
        using var anyDeploy = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", null, r => r.Headers.TryAddWithoutValidation("If-Match", "*"));

        Assert.Equal(HttpStatusCode.PreconditionFailed, stalePreview.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleDeploy.StatusCode);
        Assert.Equal("precondition_failed", (await ReadAsync(staleDeploy)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.OK, currentPreview.StatusCode);
        Assert.Equal(HttpStatusCode.Created, currentDeploy.StatusCode);
        Assert.Equal(HttpStatusCode.Created, anyDeploy.StatusCode);
    }

    [Fact]
    public async Task An_unknown_campaign_is_404_and_editors_and_viewers_cannot_deploy()
    {
        await using var admin = await Api.StartAsync(postgres);
        var campaign = await admin.CampaignAsync(await admin.ContentAsync(), await admin.DeviceAsync("A"));
        await using var editor = await Api.StartAsync(postgres, Role.Editor, admin.Tenant);
        await using var viewer = await Api.StartAsync(postgres, Role.Viewer, admin.Tenant);

        using var unknown = await admin.SendAsync(HttpMethod.Post, $"/campaigns/{Guid.CreateVersion7()}/deploy");
        using var unknownPreview = await admin.SendAsync(HttpMethod.Post, $"/campaigns/{Guid.CreateVersion7()}/deploy-preview");

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknownPreview.StatusCode);
        foreach (var api in new[] { editor, viewer })
        {
            using var deploy = await api.DeployAsync(campaign);
            using var preview = await api.PreviewAsync(campaign);
            Assert.Equal(HttpStatusCode.Forbidden, deploy.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
        }

        await using var db = admin.Db();
        Assert.False(await db.Deployments.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_bad_device_is_400_before_a_stale_If_Match_is_412_in_both()
    {
        await using var api = await Api.StartAsync(postgres);
        var campaign = await api.CampaignAsync(await api.ContentAsync(), await api.DeviceAsync("A"));
        var body = new { deviceIds = new[] { Guid.CreateVersion7() } };

        using var preview = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy-preview", body, r => r.Headers.TryAddWithoutValidation("If-Match", "\"1\""));
        using var deploy = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", body, r => r.Headers.TryAddWithoutValidation("If-Match", "\"1\""));

        await AssertInvalidAsync(preview, "deviceIds");
        await AssertInvalidAsync(deploy, "deviceIds");
    }

    [Fact]
    public async Task The_deploy_response_carries_the_campaigns_new_etag()
    {
        await using var api = await Api.StartAsync(postgres);
        var campaign = await api.CampaignAsync(await api.ContentAsync());
        var device = await api.DeviceAsync("A");
        var before = await api.EtagAsync(campaign);

        using var response = await api.DeployAsync(campaign, device);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotEqual(before, response.Headers.ETag?.Tag);
        Assert.Equal(await api.EtagAsync(campaign), response.Headers.ETag?.Tag);
    }

    [Fact]
    public async Task A_blocked_previews_duration_counts_the_items_that_resolve()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync(2);
        var campaign = await api.CampaignAsync(content, await api.DeviceAsync("A"));
        await api.BreakAsync(content, "media_not_ready");

        using var response = await api.PreviewAsync(campaign);

        var playlist = (await ReadAsync(response)).GetProperty("playlist");
        Assert.Equal(2, playlist.GetProperty("itemCount").GetInt32());
        Assert.Equal(10, playlist.GetProperty("totalDurationSeconds").GetInt32());
    }

    /// <summary>The preview reads one snapshot: switching the campaign's playlist and deleting the old one meanwhile never gives a 500.</summary>
    [Fact]
    public async Task A_preview_survives_the_playlist_being_switched_and_deleted()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync(await api.ContentAsync(), device);

        var previews = Enumerable.Range(0, 20).Select(async _ =>
        {
            using var response = await api.PreviewAsync(campaign);
            return response.StatusCode;
        }).ToList();
        for (var i = 0; i < 5; i++)
        {
            var next = await api.ContentAsync();
            using var patch = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{campaign}", new { playlistId = next.PlaylistId });
            Assert.Equal(HttpStatusCode.OK, patch.StatusCode);
        }

        Assert.All(await Task.WhenAll(previews), status => Assert.Equal(HttpStatusCode.OK, status));
    }

    /// <summary>Threat WEB-2: no antiforgery header, no deploy.</summary>
    [Fact]
    public async Task A_deploy_without_the_antiforgery_header_is_refused()
    {
        await using var api = await Api.StartAsync(postgres);
        var campaign = await api.CampaignAsync(await api.ContentAsync(), await api.DeviceAsync("A"));

        using var deploy = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", null, r => r.Headers.Remove("X-XSRF-TOKEN"));
        using var preview = await api.SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy-preview", null, r => r.Headers.Remove("X-XSRF-TOKEN"));

        foreach (var response in new[] { deploy, preview })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("antiforgery_failed", (await ReadAsync(response)).GetProperty("code").GetString());
        }

        await using var db = api.Db();
        Assert.False(await db.Deployments.AnyAsync(Ct));
    }

    [Fact]
    public async Task Another_organizations_campaign_is_404_and_leaves_its_devices_alone()
    {
        await using var api = await Api.StartAsync(postgres);
        var other = await postgres.TenantAsync();
        var theirs = await postgres.CampaignAsync(other.Organization.Id);
        var mine = await api.DeviceAsync("Mine");

        using var deploy = await api.DeployAsync(theirs.Id, mine);

        Assert.Equal(HttpStatusCode.NotFound, deploy.StatusCode);
        await using var db = api.Db();
        Assert.False(await db.DeviceDeployments.AnyAsync(Ct));
    }

    // ---- Concurrency

    [Fact]
    public async Task Deploys_of_one_campaign_at_the_same_time_get_distinct_versions()
    {
        await using var api = await Api.StartAsync(postgres);
        var content = await api.ContentAsync();
        var devices = new[] { await api.DeviceAsync("A"), await api.DeviceAsync("B"), await api.DeviceAsync("C") };
        var campaign = await api.CampaignAsync(content, devices);

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => api.DeployAsync(campaign)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        await using var db = api.Db();
        Assert.Equal([1, 2, 3], (await db.Deployments.Select(d => d.Version).ToListAsync(Ct)).Order());
        var open = await db.DeviceDeployments.Where(r => r.SupersededAt == null).ToListAsync(Ct);
        Assert.Equal(3, open.Count);
        Assert.Single(open.Select(r => r.DeploymentId).Distinct());
        Assert.Equal(9, await db.DeviceDeployments.CountAsync(Ct));
    }

    [Fact]
    public async Task Two_campaigns_deployed_to_the_same_devices_at_once_leave_each_device_in_one_campaign_with_its_deployment()
    {
        await using var api = await Api.StartAsync(postgres);
        var devices = new[] { await api.DeviceAsync("A"), await api.DeviceAsync("B"), await api.DeviceAsync("C") };
        var one = await api.CampaignAsync(await api.ContentAsync());
        var two = await api.CampaignAsync(await api.ContentAsync());

        var responses = await Task.WhenAll(api.DeployAsync(one, devices), api.DeployAsync(two, devices));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        await using var db = api.Db();
        foreach (var device in devices)
        {
            var targets = await api.TargetCampaignsAsync(device);
            var open = await db.DeviceDeployments.SingleAsync(r => r.DeviceId == device && r.SupersededAt == null, Ct);
            var campaign = (await db.Deployments.SingleAsync(d => d.Id == open.DeploymentId, Ct)).CampaignId;
            Assert.Equal([campaign], targets);
        }

        Assert.Equal(2, await db.Deployments.CountAsync(Ct));
    }

    // ---- Helpers

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static Guid[] Ids(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetGuid())];

    private static async Task<JsonElement> AssertInvalidAsync(HttpResponseMessage response, string field)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("validation_failed", problem.GetProperty("code").GetString());
        Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), problem.GetRawText());
        return problem;
    }

    /// <summary>A playlist with its advertisements, their assets and renditions.</summary>
    internal sealed record Content(
        Guid PlaylistId,
        IReadOnlyList<Advertisement> Ads,
        IReadOnlyList<MediaAsset> Assets,
        IReadOnlyList<MediaRendition> Renditions,
        IReadOnlyList<PlaylistItem> Items);

    /// <summary>
    /// Real Hangfire storage in a schema of its own (created by signora_owner), so a test sees only its
    /// own jobs; no server runs, so enqueued jobs stay enqueued. <see cref="RotationScheduling"/> needs
    /// the storage's locks and hash, so a stand-in client would not do. The API builds its own client
    /// on it: a client made outside a host would pick up Hangfire's static logger of a host that is gone.
    /// </summary>
    internal sealed class TestJobs
    {
        private TestJobs(PostgreSqlStorage storage) => Storage = storage;

        public PostgreSqlStorage Storage { get; }

        /// <param name="unreachable">Storage whose database is down, so an enqueue throws.</param>
        public static TestJobs Create(PostgresFixture postgres, bool unreachable = false)
        {
            var options = new PostgreSqlStorageOptions
            {
                SchemaName = "hangfire_test_" + Guid.CreateVersion7().ToString("N"),
                PrepareSchemaIfNecessary = !unreachable,
            };
            var connectionString = unreachable ? TestApi.UnreachableDatabase : postgres.OwnerConnectionString;
            return new TestJobs(new PostgreSqlStorage(new NpgsqlConnectionFactory(connectionString, options), options));
        }

        /// <summary>The <see cref="ProcessRotations"/> jobs waiting to run.</summary>
        public int Rotations() =>
            Storage.GetMonitoringApi().EnqueuedJobs("media", 0, 1000).Count(j => j.Value.Job?.Type == typeof(ProcessRotations));
    }

    internal sealed class Api(WebApplication app, PostgresFixture postgres, SeededTenant tenant, TestJobs jobs) : IAsyncDisposable
    {
        private readonly HttpClient _client = app.GetTestClient();

        public SeededTenant Tenant => tenant;

        public TestJobs Jobs => jobs;

        /// <summary>An Administrator; with <paramref name="of"/>, another member of that tenant.</summary>
        public static async Task<Api> StartAsync(PostgresFixture postgres, Role role = Role.Administrator, SeededTenant? of = null, bool jobsDown = false)
        {
            var tenant = of is null
                ? await postgres.TenantAsync(role)
                : of with { Membership = new Membership { Role = role } };
            var jobs = TestJobs.Create(postgres, jobsDown);
            var app = await TestApi.StartAsync(
                connectionString: postgres.AppConnectionString,
                testAuth: true,
                configure: builder => builder.Services.AddSingleton<JobStorage>(jobs.Storage));
            return new Api(app, postgres, tenant, jobs);
        }

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        public async Task<Guid> DeviceAsync(string name, short rotation = 0, bool activated = true, bool revoked = false, Guid? organization = null)
        {
            var device = new Device
            {
                Name = name,
                Rotation = rotation,
                ActivatedAt = activated ? DateTimeOffset.UtcNow : null,
                RevokedAt = revoked ? DateTimeOffset.UtcNow : null,
            };
            await using var db = postgres.CreateContext(organization ?? tenant.Organization.Id);
            db.Devices.Add(device);
            await db.SaveChangesAsync(Ct);
            return device.Id;
        }

        /// <summary>A playlist of <paramref name="count"/> image advertisements (10 s each), every one ready with its rendition.</summary>
        public async Task<Content> ContentAsync(int count = 1)
        {
            var ads = new List<Advertisement>();
            var assets = new List<MediaAsset>();
            var renditions = new List<MediaRendition>();
            for (var i = 0; i < count; i++)
            {
                var (asset, rendition) = await postgres.ImageAssetAsync(tenant.Organization.Id);
                assets.Add(asset);
                renditions.Add(rendition);
                ads.Add(new Advertisement { Name = $"Ad {i}", MediaAssetId = asset.Id, DurationSeconds = 10 });
            }

            var playlist = new Playlist { Name = "Playlist " + Guid.CreateVersion7().ToString("N")[^8..] };
            var items = ads.Select((ad, i) => new PlaylistItem { PlaylistId = playlist.Id, AdvertisementId = ad.Id, Position = i }).ToList();
            await using var db = Db();
            db.Advertisements.AddRange(ads);
            db.Playlists.Add(playlist);
            await db.SaveChangesAsync(Ct);
            db.PlaylistItems.AddRange(items);
            await db.SaveChangesAsync(Ct);
            return new Content(playlist.Id, ads, assets, renditions, items);
        }

        /// <summary>A campaign named <c>Lunch</c> or <c>Reception</c> by its position, targeting <paramref name="devices"/>.</summary>
        public Task<Guid> CampaignAsync(Content content, params Guid[] devices) =>
            CampaignAsync("Campaign " + Guid.CreateVersion7().ToString("N")[^6..], content, devices);

        public async Task<Guid> CampaignAsync(string name, Content content, params Guid[] devices)
        {
            using var response = await SendAsync(HttpMethod.Post, "/campaigns", new { name, playlistId = content.PlaylistId, deviceIds = devices });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadAsync(response)).GetProperty("id").GetGuid();
        }

        public async Task ReadyRotationAsync(Content content, short rotation)
        {
            await using var db = Db();
            foreach (var rendition in content.Renditions)
            {
                var checksum = Seed.Checksum();
                db.RotatedRenditions.Add(new RotatedRendition
                {
                    BaseChecksum = rendition.ChecksumSha256,
                    Rotation = rotation,
                    Status = RotationStatus.Ready,
                    StorageKey = $"renditions/{tenant.Organization.Id}/{checksum}.jpg",
                    ChecksumSha256 = checksum,
                    SizeBytes = 5000,
                    Width = 1080,
                    Height = 1920,
                    CompletedAt = DateTimeOffset.UtcNow,
                });
            }

            await db.SaveChangesAsync(Ct);
        }

        /// <summary>Makes the second advertisement of <paramref name="content"/> (the only one for an empty playlist) a reason that blocks.</summary>
        public async Task BreakAsync(Content content, string reason)
        {
            await using var db = Db();
            var ad = content.Ads[^1].Id;
            var asset = content.Assets[^1].Id;
            switch (reason)
            {
                case "playlist_empty":
                    await db.PlaylistItems.Where(i => i.PlaylistId == content.PlaylistId).ExecuteDeleteAsync(Ct);
                    break;
                case "advertisement_disabled":
                    await db.Advertisements.Where(a => a.Id == ad).ExecuteUpdateAsync(s => s.SetProperty(a => a.Enabled, false), Ct);
                    break;
                case "media_not_ready":
                    await db.MediaAssets.Where(a => a.Id == asset).ExecuteUpdateAsync(s => s.SetProperty(a => a.Status, MediaAssetStatus.Processing), Ct);
                    break;
                case "rendition_missing":
                    await db.MediaRenditions.Where(r => r.MediaAssetId == asset).ExecuteDeleteAsync(Ct);
                    break;
                case "advertisement_invalid":
                    await db.Advertisements.Where(a => a.Id == ad).ExecuteUpdateAsync(s => s.SetProperty(a => a.DurationSeconds, (int?)null), Ct);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(reason));
            }
        }

        public async Task<List<Guid>> TargetCampaignsAsync(Guid device)
        {
            await using var db = Db();
            return await db.CampaignTargets.Where(t => t.DeviceId == device).Select(t => t.CampaignId).ToListAsync(Ct);
        }

        public async Task<string?> EtagAsync(Guid campaign)
        {
            using var response = await SendAsync(HttpMethod.Get, $"/campaigns/{campaign}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return response.Headers.ETag?.Tag;
        }

        public Task<HttpResponseMessage> DeployAsync(Guid campaign, params Guid[] devices) =>
            SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy", new { deviceIds = devices.Length == 0 ? null : devices });

        public Task<HttpResponseMessage> PreviewAsync(Guid campaign, params Guid[] devices) =>
            SendAsync(HttpMethod.Post, $"/campaigns/{campaign}/deploy-preview", new { deviceIds = devices.Length == 0 ? null : devices });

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
