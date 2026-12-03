using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Api.Tests.Campaigns;

/// <summary>api-spec.md §4.6 (campaign CRUD) and the campaign parts of §4.2: campaigns in the management API.</summary>
public sealed class CampaignEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ---- Create, read

    [Fact]
    public async Task An_administrator_creates_a_campaign_with_its_audience()
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.PlaylistAsync();
        var (d1, d2) = (await api.DeviceAsync("Lobby"), await api.DeviceAsync("Cafe"));

        using var response = await api.SendAsync(HttpMethod.Post, "/campaigns", new
        {
            name = "  Reception ",
            playlistId = playlist,
            deviceIds = new[] { d1, d2, d1 },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag?.Tag);
        var campaign = await ReadAsync(response);
        var id = campaign.GetProperty("id").GetGuid();
        Assert.Equal($"/api/v1/campaigns/{id}", response.Headers.Location?.ToString());
        Assert.Equal("Reception", campaign.GetProperty("name").GetString());
        Assert.Equal(playlist, campaign.GetProperty("playlist").GetProperty("id").GetGuid());
        Assert.Equal(["Cafe", "Lobby"], campaign.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Equal("pending", campaign.GetProperty("targets")[0].GetProperty("status").GetString());
        Assert.Empty(campaign.GetProperty("deployments").EnumerateArray());

        await using var db = api.Db();
        Assert.Equal(api.Tenant.User.Id, (await db.Campaigns.SingleAsync(c => c.Id == id, Ct)).CreatedBy);
        Assert.Equal(["campaign.created"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    [Fact]
    public async Task The_audience_is_optional()
    {
        await using var api = await Api.StartAsync(postgres);

        using var response = await api.SendAsync(HttpMethod.Post, "/campaigns", new { name = "Empty", playlistId = await api.PlaylistAsync() });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Empty((await ReadAsync(response)).GetProperty("targets").EnumerateArray());
    }

    [Theory]
    [InlineData("""{"name": ""}""", "name")]
    [InlineData("""{"name": "   "}""", "name")]
    [InlineData("""{"name": "NAME"}""", "name")]
    [InlineData("""{"name": "Ad\u0000"}""", "name")]
    [InlineData("""{"name": "A\nd"}""", "name")]
    [InlineData("""{"name": "Ok", "playlistId": "00000000-0000-0000-0000-000000000000"}""", "playlistId")]
    [InlineData("""{"name": "Ok", "playlistId": "6f1d5f0e-2d52-4d49-8a43-7f4d6c3c1111"}""", "playlistId")]
    [InlineData("""{"name": "Ok", "deviceIds": ["6f1d5f0e-2d52-4d49-8a43-7f4d6c3c1111"]}""", "deviceIds")]
    public async Task Invalid_campaigns_are_400(string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);
        var json = body.Replace("NAME", new string('x', 201), StringComparison.Ordinal);
        if (!json.Contains("playlistId", StringComparison.Ordinal))
        {
            json = json.Replace("{", $$"""{"playlistId": "{{await api.PlaylistAsync()}}", """, StringComparison.Ordinal);
        }

        using var response = await api.SendAsync(HttpMethod.Post, "/campaigns", Json(json));

        await AssertInvalidAsync(response, field);
    }

    /// <summary>The limit counts characters as PostgreSQL does: an emoji is one, not two UTF-16 units.</summary>
    [Fact]
    public async Task A_name_of_200_characters_beyond_the_bmp_is_valid()
    {
        await using var api = await Api.StartAsync(postgres);
        var name = string.Concat(Enumerable.Repeat("\U0001F600", 150));

        using var response = await api.SendAsync(HttpMethod.Post, "/campaigns", new { name, playlistId = await api.PlaylistAsync() });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(name, (await ReadAsync(response)).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Another_organizations_playlist_is_the_same_400_as_an_unknown_one()
    {
        await using var api = await Api.StartAsync(postgres);
        var other = await postgres.TenantAsync();
        var (foreign, _) = await postgres.PlaylistAsync(other.Organization.Id);

        using var foreignResponse = await api.SendAsync(HttpMethod.Post, "/campaigns", new { name = "X", playlistId = foreign.Id });
        using var unknownResponse = await api.SendAsync(HttpMethod.Post, "/campaigns", new { name = "X", playlistId = Guid.CreateVersion7() });

        Assert.Equal(await ReadAsync(unknownResponse) is var u ? Errors(u) : "", Errors(await ReadAsync(foreignResponse)));
        Assert.Equal(HttpStatusCode.BadRequest, foreignResponse.StatusCode);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("another organization")]
    [InlineData("revoked")]
    public async Task Devices_that_are_unknown_foreign_or_revoked_are_the_same_400(string scenario)
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.PlaylistAsync();
        var good = await api.DeviceAsync("Good");
        var bad = scenario switch
        {
            "unknown" => Guid.CreateVersion7(),
            "another organization" => await api.DeviceAsync("Theirs", organization: (await postgres.TenantAsync()).Organization.Id),
            _ => await api.DeviceAsync("Gone", revoked: true),
        };

        using var response = await api.SendAsync(HttpMethod.Post, "/campaigns", new { name = "X", playlistId = playlist, deviceIds = new[] { good, bad } });

        var problem = await AssertInvalidAsync(response, "deviceIds");
        Assert.Equal("Every device must exist and not be revoked.", problem.GetProperty("errors").GetProperty("deviceIds")[0].GetString());
        await using var db = api.Db();
        Assert.False(await db.Campaigns.AnyAsync(Ct));
    }

    [Fact]
    public async Task Viewers_read_and_editors_cannot_write()
    {
        await using var admin = await Api.StartAsync(postgres);
        var id = await admin.CreateAsync("Seeded");

        foreach (var role in new[] { Role.Viewer, Role.Editor })
        {
            await using var api = await Api.StartAsync(postgres, role, admin.Tenant);
            using var list = await api.SendAsync(HttpMethod.Get, "/campaigns");
            using var get = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");
            using var post = await api.SendAsync(HttpMethod.Post, "/campaigns", new { name = "X", playlistId = Guid.CreateVersion7() });
            using var patch = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { name = "X" });
            using var delete = await api.SendAsync(HttpMethod.Delete, $"/campaigns/{id}");

            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, post.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, patch.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, delete.StatusCode);
        }
    }

    [Fact]
    public async Task An_unknown_campaign_is_404()
    {
        await using var api = await Api.StartAsync(postgres);
        var id = Guid.CreateVersion7();

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Patch, HttpMethod.Delete })
        {
            using var response = await api.SendAsync(method, $"/campaigns/{id}", method == HttpMethod.Patch ? new { name = "X" } : null);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    // ---- List

    [Fact]
    public async Task The_list_has_the_target_count_and_the_latest_deployment()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var plain = await api.CreateAsync("A plain one");
        var deployed = await api.CreateAsync("Deployed", device);
        await using (var db = api.Db())
        {
            var campaign = await db.Campaigns.SingleAsync(c => c.Id == deployed, Ct);
            await postgres.DeploymentAsync(campaign, 1);
            await postgres.DeploymentAsync(campaign, 2);
        }

        using var response = await api.SendAsync(HttpMethod.Get, "/campaigns");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = (await ReadAsync(response)).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([plain, deployed], items.Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(0, items[0].GetProperty("targetCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("latestDeployment").ValueKind);
        Assert.Equal(1, items[1].GetProperty("targetCount").GetInt32());
        Assert.Equal(2, items[1].GetProperty("latestDeployment").GetProperty("version").GetInt32());
        Assert.Equal("Deployed", items[1].GetProperty("name").GetString());
        Assert.False(string.IsNullOrEmpty(items[1].GetProperty("playlist").GetProperty("name").GetString()));
    }

    [Fact]
    public async Task The_list_pages_by_name()
    {
        await using var api = await Api.StartAsync(postgres);
        var ids = new List<Guid> { await api.CreateAsync("B"), await api.CreateAsync("A"), await api.CreateAsync("C") };

        using var first = await api.SendAsync(HttpMethod.Get, "/campaigns?limit=2");
        var page = await ReadAsync(first);
        var cursor = page.GetProperty("nextCursor").GetString();
        using var second = await api.SendAsync(HttpMethod.Get, $"/campaigns?limit=2&cursor={Uri.EscapeDataString(cursor!)}");
        var rest = await ReadAsync(second);

        Assert.Equal([ids[1], ids[0]], page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal([ids[2]], rest.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("nextCursor").ValueKind);
        using var bad = await api.SendAsync(HttpMethod.Get, "/campaigns?limit=0&cursor=zzz");
        var problem = await AssertInvalidAsync(bad, "limit");
        Assert.True(problem.GetProperty("errors").TryGetProperty("cursor", out _));
    }

    [Fact]
    public async Task The_detail_has_the_deployment_history_newest_first()
    {
        await using var api = await Api.StartAsync(postgres);
        var id = await api.CreateAsync("Deployed");
        await using (var db = api.Db())
        {
            var campaign = await db.Campaigns.SingleAsync(c => c.Id == id, Ct);
            await postgres.DeploymentAsync(campaign, 1);
            await postgres.DeploymentAsync(campaign, 2);
        }

        using var response = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");

        Assert.Matches("^\"[0-9]+\"$", response.Headers.ETag?.Tag);
        var campaign2 = await ReadAsync(response);
        Assert.Equal([2, 1], campaign2.GetProperty("deployments").EnumerateArray().Select(d => d.GetProperty("version").GetInt32()));
    }

    // ---- D10: a device is in at most one campaign

    [Fact]
    public async Task A_device_added_to_another_campaign_moves_there()
    {
        await using var api = await Api.StartAsync(postgres);
        var (d1, d2) = (await api.DeviceAsync("One"), await api.DeviceAsync("Two"));
        var first = await api.CreateAsync("First", d1, d2);

        var second = await api.CreateAsync("Second", d1);

        Assert.Equal([second], await api.TargetCampaignsAsync(d1));
        Assert.Equal([first], await api.TargetCampaignsAsync(d2));
        await using var db = api.Db();
        var audit = await db.AuditLog.Where(a => a.TargetId == first && a.Action == "campaign.updated").SingleAsync(Ct);
        Assert.Contains(d1.ToString(), audit.Details, StringComparison.Ordinal);
        Assert.Contains(second.ToString(), audit.Details, StringComparison.Ordinal);
        var created = await db.AuditLog.SingleAsync(a => a.TargetId == second && a.Action == "campaign.created", Ct);
        Assert.Contains(first.ToString(), created.Details, StringComparison.Ordinal);

        using var detail = await api.SendAsync(HttpMethod.Get, $"/devices/{d1}");
        Assert.Equal(second, (await ReadAsync(detail)).GetProperty("campaign").GetProperty("id").GetGuid());
    }

    /// <summary>The campaign a device leaves changes too, so a client holding its old version cannot move the device back unseen.</summary>
    [Theory]
    [InlineData("post")]
    [InlineData("patch")]
    public async Task A_campaign_a_device_moves_out_of_gets_a_new_etag(string how)
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var first = await api.CreateAsync("First", device);
        using var before = await api.SendAsync(HttpMethod.Get, $"/campaigns/{first}");
        var stale = before.Headers.ETag!.Tag;

        if (how == "post")
        {
            await api.CreateAsync("Second", device);
        }
        else
        {
            var second = await api.CreateAsync("Second");
            using var moved = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{second}", new { deviceIds = new[] { device } });
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
        }

        using var current = await api.SendAsync(HttpMethod.Get, $"/campaigns/{first}");
        using var rejected = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{first}", new { deviceIds = new[] { device } }, r => r.Headers.IfMatch.ParseAdd(stale));
        Assert.NotEqual(stale, current.Headers.ETag?.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, rejected.StatusCode);
    }

    [Fact]
    public async Task A_revoked_device_leaves_its_campaign()
    {
        await using var api = await Api.StartAsync(postgres);
        var (keep, gone) = (await api.DeviceAsync("Keep"), await api.DeviceAsync("Gone"));
        var id = await api.CreateAsync("Campaign", keep, gone);
        using var before = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");

        using var revoke = await api.SendAsync(HttpMethod.Post, $"/devices/{gone}/revoke");

        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        using var after = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");
        Assert.Equal([keep], (await ReadAsync(after)).GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
        Assert.NotEqual(before.Headers.ETag?.Tag, after.Headers.ETag?.Tag);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(revoke)).GetProperty("campaign").ValueKind);
        await using (var db = api.Db())
        {
            var audit = await db.AuditLog.SingleAsync(a => a.TargetId == gone && a.Action == "device.revoked", Ct);
            Assert.Contains(id.ToString(), audit.Details, StringComparison.Ordinal);
        }

        // The rest of the audience, sent back as it was read, is accepted.
        using var resend = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { deviceIds = new[] { keep } });
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);
    }

    [Fact]
    public async Task Concurrent_writes_targeting_the_same_devices_leave_each_in_one_campaign()
    {
        await using var api = await Api.StartAsync(postgres);
        var devices = new[] { await api.DeviceAsync("A"), await api.DeviceAsync("B"), await api.DeviceAsync("C") };
        var playlist = await api.PlaylistAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            // Opposite orders, so that unordered locking would deadlock.
            var ids = i % 2 == 0 ? devices : devices.Reverse().ToArray();
            using var response = await api.SendAsync(HttpMethod.Post, "/campaigns", new { name = $"C{i}", playlistId = playlist, deviceIds = ids });
            return response.StatusCode;
        }));

        Assert.All(responses, status => Assert.Equal(HttpStatusCode.Created, status));
        await using var db = api.Db();
        var targets = await db.CampaignTargets.ToListAsync(Ct);
        Assert.Equal(3, targets.Count);
        Assert.Equal(3, targets.Select(t => t.DeviceId).Distinct().Count());
        Assert.Single(targets.Select(t => t.CampaignId).Distinct());
    }

    /// <summary>A revocation in flight holds the device row: the write waits for it, then finds the device revoked.</summary>
    [Fact]
    public async Task A_device_revoked_while_the_write_runs_is_rejected()
    {
        await using var api = await Api.StartAsync(postgres);
        var playlist = await api.PlaylistAsync();
        var device = await api.DeviceAsync("Racing");

        await using var db = api.Db();
        await using var revocation = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM device WHERE id = {device} FOR UPDATE", Ct);
        var create = api.SendAsync(HttpMethod.Post, "/campaigns", new { name = "X", playlistId = playlist, deviceIds = new[] { device } });
        await Task.Delay(500, Ct);
        Assert.False(create.IsCompleted, "The write must wait for the revocation.");
        await db.Database.ExecuteSqlAsync($"UPDATE device SET revoked_at = now() WHERE id = {device}", Ct);
        await revocation.CommitAsync(Ct);

        using var response = await create;
        await AssertInvalidAsync(response, "deviceIds");
        Assert.False(await db.CampaignTargets.AnyAsync(Ct));
    }

    // ---- Update

    [Fact]
    public async Task A_patch_changes_only_the_fields_sent_and_nothing_on_screen()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var id = await api.CreateAsync("Before", device);
        var other = await api.PlaylistAsync();

        using var renamed = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { name = " After " });
        using var swapped = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { playlistId = other });

        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var detail = await ReadAsync(swapped);
        Assert.Equal("After", detail.GetProperty("name").GetString());
        Assert.Equal(other, detail.GetProperty("playlist").GetProperty("id").GetGuid());
        Assert.Equal([device], detail.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("id").GetGuid()));
        await using var db = api.Db();
        Assert.False(await db.Deployments.AnyAsync(Ct));
        Assert.False(await db.DeviceDeployments.AnyAsync(Ct));
        Assert.False(await db.DevicePendingAssignments.AnyAsync(Ct));
        var audit = await db.AuditLog.Where(a => a.TargetId == id && a.Action == "campaign.updated").Select(a => a.Details).ToListAsync(Ct);
        Assert.Equal(2, audit.Count);
        Assert.Contains(audit, d => d.Contains("\"name\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_audience_is_replaced_and_changes_the_etag()
    {
        await using var api = await Api.StartAsync(postgres);
        var (d1, d2, d3) = (await api.DeviceAsync("One"), await api.DeviceAsync("Two"), await api.DeviceAsync("Three"));
        var id = await api.CreateAsync("Campaign", d1, d2);
        using var before = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");

        using var response = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { deviceIds = new[] { d2, d3 } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(before.Headers.ETag?.Tag, response.Headers.ETag?.Tag);
        Assert.Equal(["Three", "Two"], (await ReadAsync(response)).GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        Assert.Empty(await api.TargetCampaignsAsync(d1));

        using var emptied = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { deviceIds = Array.Empty<Guid>() });
        Assert.Empty((await ReadAsync(emptied)).GetProperty("targets").EnumerateArray());
    }

    [Fact]
    public async Task A_patch_that_changes_nothing_writes_nothing()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var id = await api.CreateAsync("Same", device);
        using var before = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");

        using var response = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { name = "Same", deviceIds = new[] { device } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(before.Headers.ETag?.Tag, response.Headers.ETag?.Tag);
        await using var db = api.Db();
        Assert.Equal(["campaign.created"], await db.AuditLog.Where(a => a.TargetId == id).Select(a => a.Action).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_patch_moves_devices_from_other_campaigns()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var first = await api.CreateAsync("First", device);
        var second = await api.CreateAsync("Second");

        using var response = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{second}", new { deviceIds = new[] { device } });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal([second], await api.TargetCampaignsAsync(device));
        Assert.NotEqual(first, second);
    }

    [Theory]
    [InlineData("""{"name": null}""", "name")]
    [InlineData("""{"name": ""}""", "name")]
    [InlineData("""{"name": "A\u0000"}""", "name")]
    [InlineData("""{"playlistId": null}""", "playlistId")]
    [InlineData("""{"playlistId": "6f1d5f0e-2d52-4d49-8a43-7f4d6c3c1111"}""", "playlistId")]
    [InlineData("""{"deviceIds": null}""", "deviceIds")]
    [InlineData("""{"deviceIds": ["6f1d5f0e-2d52-4d49-8a43-7f4d6c3c1111"]}""", "deviceIds")]
    public async Task Invalid_patches_are_400_and_change_nothing(string body, string field)
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var id = await api.CreateAsync("Keep", device);

        using var response = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", Json(body));

        await AssertInvalidAsync(response, field);
        using var after = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");
        var detail = await ReadAsync(after);
        Assert.Equal("Keep", detail.GetProperty("name").GetString());
        Assert.Single(detail.GetProperty("targets").EnumerateArray());
    }

    [Fact]
    public async Task More_than_500_devices_are_400()
    {
        await using var api = await Api.StartAsync(postgres);
        var id = await api.CreateAsync("Big");

        using var response = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { deviceIds = Enumerable.Range(0, 501).Select(_ => Guid.CreateVersion7()) });

        await AssertInvalidAsync(response, "deviceIds");
    }

    [Fact]
    public async Task If_match_is_honored_when_sent_and_never_required()
    {
        await using var api = await Api.StartAsync(postgres);
        var id = await api.CreateAsync("Etag");
        using var get = await api.SendAsync(HttpMethod.Get, $"/campaigns/{id}");
        var etag = get.Headers.ETag!.Tag;

        using var first = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { name = "One" }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var stale = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { name = "Two" }, r => r.Headers.IfMatch.ParseAdd(etag));
        using var staleDelete = await api.SendAsync(HttpMethod.Delete, $"/campaigns/{id}", configure: r => r.Headers.IfMatch.ParseAdd(etag));
        using var without = await api.SendAsync(HttpMethod.Patch, $"/campaigns/{id}", new { name = "Three" });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.NotEqual(etag, first.Headers.ETag?.Tag);
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleDelete.StatusCode);
        Assert.Equal(HttpStatusCode.OK, without.StatusCode);
        Assert.Equal("Three", (await ReadAsync(without)).GetProperty("name").GetString());
    }

    // ---- Delete

    [Fact]
    public async Task Deleting_a_campaign_removes_it_and_its_audience()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var id = await api.CreateAsync("Doomed", device);

        using var response = await api.SendAsync(HttpMethod.Delete, $"/campaigns/{id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await using var db = api.Db();
        Assert.False(await db.Campaigns.AnyAsync(Ct));
        Assert.False(await db.CampaignTargets.AnyAsync(Ct));
        Assert.True(await db.Devices.AnyAsync(d => d.Id == device, Ct));
        var deleted = await db.AuditLog.SingleAsync(a => a.TargetId == id && a.Action == "campaign.deleted", Ct);
        Assert.Contains(device.ToString(), deleted.Details, StringComparison.Ordinal);
        Assert.Contains("removedDeviceIds", deleted.Details, StringComparison.Ordinal);
    }

    /// <summary>
    /// Devices before campaigns, as for a write: a delete waits on a device a writer holds without
    /// having locked the campaign, so a writer that moves the device and then needs the campaign
    /// cannot deadlock with it.
    /// </summary>
    [Fact]
    public async Task A_delete_locks_the_audiences_devices_before_the_campaign()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var id = await api.CreateAsync("Doomed", device);

        await using var db = api.Db();
        await using var writer = await db.Database.BeginTransactionAsync(Ct);
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM device WHERE id = {device} FOR UPDATE", Ct);
        var delete = api.SendAsync(HttpMethod.Delete, $"/campaigns/{id}");
        await Task.Delay(500, Ct);

        Assert.False(delete.IsCompleted, "The delete must wait for the device.");
        // Were the campaign locked already, this would fail at once.
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM campaign WHERE id = {id} FOR UPDATE NOWAIT", Ct);
        await writer.CommitAsync(Ct);
        using var response = await delete;
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task A_campaign_on_screen_is_in_use()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var id = await api.CreateAsync("Live", device);
        await using (var db = api.Db())
        {
            var campaign = await db.Campaigns.SingleAsync(c => c.Id == id, Ct);
            var (deployment, manifest) = await postgres.DeploymentAsync(campaign);
            db.DeviceDeployments.Add(new DeviceDeployment { DeviceId = device, DeploymentId = deployment.Id, ManifestId = manifest.Id });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Delete, $"/campaigns/{id}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("in_use", problem.GetProperty("code").GetString());
        Assert.Equal(device, problem.GetProperty("references")[0].GetProperty("id").GetGuid());
        await using var check = api.Db();
        Assert.True(await check.Campaigns.AnyAsync(Ct));
    }

    [Fact]
    public async Task A_campaign_with_a_pending_assignment_is_in_use()
    {
        await using var api = await Api.StartAsync(postgres);
        var device = await api.DeviceAsync("Lobby");
        var id = await api.CreateAsync("Waiting", device);
        await using (var db = api.Db())
        {
            var campaign = await db.Campaigns.SingleAsync(c => c.Id == id, Ct);
            var (deployment, _) = await postgres.DeploymentAsync(campaign);
            db.DevicePendingAssignments.Add(new DevicePendingAssignment { DeviceId = device, DeploymentId = deployment.Id });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Delete, $"/campaigns/{id}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("in_use", (await ReadAsync(response)).GetProperty("code").GetString());
    }

    /// <summary>
    /// Not in the docs: deployments are history with a foreign key to their campaign, so a campaign
    /// that was ever deployed cannot be deleted even once nothing shows it.
    /// </summary>
    [Fact]
    public async Task A_campaign_that_was_deployed_is_kept_as_history()
    {
        await using var api = await Api.StartAsync(postgres);
        var id = await api.CreateAsync("Old");
        await using (var db = api.Db())
        {
            await postgres.DeploymentAsync(await db.Campaigns.SingleAsync(c => c.Id == id, Ct));
        }

        using var response = await api.SendAsync(HttpMethod.Delete, $"/campaigns/{id}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await ReadAsync(response);
        Assert.Equal("in_use", problem.GetProperty("code").GetString());
        Assert.Equal("deployment", problem.GetProperty("references")[0].GetProperty("type").GetString());
    }

    // ---- Devices

    [Fact]
    public async Task The_device_list_filters_by_campaign()
    {
        await using var api = await Api.StartAsync(postgres);
        var (inside, outside) = (await api.DeviceAsync("In"), await api.DeviceAsync("Out"));
        var id = await api.CreateAsync("Campaign", inside);
        var other = await postgres.TenantAsync();
        var foreign = await postgres.CampaignAsync(other.Organization.Id);

        using var response = await api.SendAsync(HttpMethod.Get, $"/devices?campaignId={id}");
        using var foreignResponse = await api.SendAsync(HttpMethod.Get, $"/devices?campaignId={foreign.Id}");
        using var all = await api.SendAsync(HttpMethod.Get, "/devices");
        using var malformed = await api.SendAsync(HttpMethod.Get, "/devices?campaignId=nope");

        Assert.Equal([inside], (await ReadAsync(response)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetGuid()));
        Assert.Empty((await ReadAsync(foreignResponse)).GetProperty("items").EnumerateArray());
        Assert.Equal(2, (await ReadAsync(all)).GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.NotEqual(inside, outside);
    }

    [Fact]
    public async Task The_device_detail_names_its_campaign_or_null()
    {
        await using var api = await Api.StartAsync(postgres);
        var (inside, outside) = (await api.DeviceAsync("In"), await api.DeviceAsync("Out"));
        var id = await api.CreateAsync("Reception", inside);

        using var inDetail = await api.SendAsync(HttpMethod.Get, $"/devices/{inside}");
        using var outDetail = await api.SendAsync(HttpMethod.Get, $"/devices/{outside}");

        var campaign = (await ReadAsync(inDetail)).GetProperty("campaign");
        Assert.Equal(id, campaign.GetProperty("id").GetGuid());
        Assert.Equal("Reception", campaign.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(outDetail)).GetProperty("campaign").ValueKind);
    }

    // ---- Helpers

    private static StringContent Json(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    private static string Errors(JsonElement problem) => problem.GetProperty("errors").GetRawText();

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

        /// <summary>An Administrator; with <paramref name="of"/>, another member of that tenant.</summary>
        public static async Task<Api> StartAsync(PostgresFixture postgres, Role role = Role.Administrator, SeededTenant? of = null)
        {
            var tenant = of is null
                ? await postgres.TenantAsync(role)
                : of with { Membership = new Membership { Role = role } };
            var app = await TestApi.StartAsync(connectionString: postgres.AppConnectionString, testAuth: true);
            return new Api(app, postgres, tenant);
        }

        public Signora.Core.Data.SignoraDbContext Db() => postgres.CreateContext(tenant.Organization.Id);

        public async Task<Guid> PlaylistAsync() => (await postgres.PlaylistAsync(tenant.Organization.Id)).Playlist.Id;

        public async Task<Guid> DeviceAsync(string name, bool revoked = false, Guid? organization = null)
        {
            var device = new Device { Name = name, RevokedAt = revoked ? DateTimeOffset.UtcNow : null };
            await using var db = postgres.CreateContext(organization ?? tenant.Organization.Id);
            db.Devices.Add(device);
            await db.SaveChangesAsync(Ct);
            return device.Id;
        }

        public async Task<Guid> CreateAsync(string name, params Guid[] devices)
        {
            using var response = await SendAsync(HttpMethod.Post, "/campaigns", new { name, playlistId = await PlaylistAsync(), deviceIds = devices });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await ReadAsync(response)).GetProperty("id").GetGuid();
        }

        public async Task<List<Guid>> TargetCampaignsAsync(Guid device)
        {
            await using var db = Db();
            return await db.CampaignTargets.Where(t => t.DeviceId == device).Select(t => t.CampaignId).ToListAsync(Ct);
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
