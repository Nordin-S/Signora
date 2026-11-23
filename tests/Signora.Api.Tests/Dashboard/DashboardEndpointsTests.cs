using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Testing;
using Harness = Signora.Api.Tests.Campaigns.DeployEndpointsTests.Api;

namespace Signora.Api.Tests.Dashboard;

/// <summary>api-spec.md §4.8: the dashboard, against PostgreSQL.</summary>
public sealed class DashboardEndpointsTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    [Fact]
    public async Task An_empty_organization_has_zero_counts_and_a_viewer_can_read_it()
    {
        await using var api = await Harness.StartAsync(postgres, Role.Viewer);

        using var response = await api.SendAsync(HttpMethod.Get, "/dashboard");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal(0, body.GetProperty("devices").GetProperty("total").GetInt32());
        Assert.Equal(0, body.GetProperty("activeCampaigns").GetInt32());
        Assert.Equal(0, body.GetProperty("mediaAssets").GetInt32());
        Assert.Empty(body.GetProperty("recentDeployments").EnumerateArray());
        Assert.Empty(body.GetProperty("alerts").EnumerateArray());
    }

    [Fact]
    public async Task Devices_are_counted_by_derived_status_and_revoked_ones_are_left_out()
    {
        await using var api = await Harness.StartAsync(postgres);
        var (online, offline, degraded, pending, revoked) = (
            await api.DeviceAsync("Online"),
            await api.DeviceAsync("Offline"),
            await api.DeviceAsync("Degraded"),
            await api.DeviceAsync("Pending", activated: false),
            await api.DeviceAsync("Revoked", revoked: true));
        var now = DateTimeOffset.UtcNow;
        await using (var db = api.Db())
        {
            db.DeviceStates.AddRange(
                new DeviceState { DeviceId = online, LastSeenAt = now },
                new DeviceState { DeviceId = offline, LastSeenAt = now.AddHours(-1) },
                new DeviceState { DeviceId = degraded, LastSeenAt = now, PlayerStatus = PlayerStatus.Fallback });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, "/dashboard");

        var devices = (await ReadAsync(response)).GetProperty("devices");
        Assert.Equal(
            (4, 1, 1, 1, 1),
            (
                devices.GetProperty("total").GetInt32(),
                devices.GetProperty("online").GetInt32(),
                devices.GetProperty("offline").GetInt32(),
                devices.GetProperty("degraded").GetInt32(),
                devices.GetProperty("pending").GetInt32()));
        _ = (pending, revoked);
    }

    [Fact]
    public async Task Alerts_are_derived_from_offline_failed_and_disconnected_devices()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (lobby, full, dark, fine, seenNever) = (
            await api.DeviceAsync("Lobby"),
            await api.DeviceAsync("Full"),
            await api.DeviceAsync("Dark"),
            await api.DeviceAsync("Fine"),
            await api.DeviceAsync("Never seen"));
        var campaign = await api.CampaignAsync(content, full);
        using (var deploy = await api.DeployAsync(campaign))
        {
            Assert.Equal(HttpStatusCode.Created, deploy.StatusCode);
        }

        var now = DateTimeOffset.UtcNow;
        var lastSeen = now.AddHours(-2);
        await using (var db = api.Db())
        {
            await db.DeviceDeployments.Where(r => r.DeviceId == full).ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, DeviceDeploymentStatus.Failed).SetProperty(r => r.ErrorCode, "insufficient_storage"), Ct);
            db.DeviceStates.AddRange(
                new DeviceState { DeviceId = lobby, LastSeenAt = lastSeen },
                new DeviceState { DeviceId = full, LastSeenAt = now, SyncState = SyncState.Failed },
                new DeviceState { DeviceId = dark, LastSeenAt = now, DisplayConnected = false },
                new DeviceState { DeviceId = fine, LastSeenAt = now, DisplayConnected = true });
            await db.SaveChangesAsync(Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, "/dashboard");

        var body = await ReadAsync(response);
        Assert.Equal(4, body.GetProperty("alertDeviceCount").GetInt32());
        var alerts = body.GetProperty("alerts").EnumerateArray()
            .Select(a => (
                Type: a.GetProperty("type").GetString(),
                Device: a.GetProperty("deviceId").GetGuid(),
                Code: a.GetProperty("code").GetString(),
                Since: a.GetProperty("since").ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : a.GetProperty("since").GetDateTimeOffset()))
            .ToList();
        Assert.Equal(4, alerts.Count);
        Assert.Contains(alerts, a => a is { Type: "device_offline" } && a.Device == lobby && a.Since is { } s && (s - lastSeen).Duration() < TimeSpan.FromSeconds(1));
        // Never seen: since its activation.
        Assert.Contains(alerts, a => a is { Type: "device_offline", Since: not null } && a.Device == seenNever);
        Assert.Contains(alerts, a => a is { Type: "sync_failed", Code: "insufficient_storage", Since: not null } && a.Device == full);
        Assert.Contains(alerts, a => a is { Type: "display_disconnected", Since: null } && a.Device == dark);
        Assert.DoesNotContain(alerts, a => a.Device == fine);
    }

    [Fact]
    public async Task Recent_deployments_carry_their_summary_and_active_campaigns_are_counted()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var (a, b) = (await api.DeviceAsync("A"), await api.DeviceAsync("B"));
        var campaign = await api.CampaignAsync("Reception", content, a, b);
        using (var deploy = await api.DeployAsync(campaign))
        {
            Assert.Equal(HttpStatusCode.Created, deploy.StatusCode);
        }

        await using (var db = api.Db())
        {
            await db.DeviceDeployments.Where(r => r.DeviceId == a).ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, DeviceDeploymentStatus.Active), Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, "/dashboard");

        var body = await ReadAsync(response);
        Assert.Equal(1, body.GetProperty("activeCampaigns").GetInt32());
        await using var check = api.Db();
        Assert.Equal(await check.MediaAssets.CountAsync(Ct), body.GetProperty("mediaAssets").GetInt32());
        var recent = Assert.Single(body.GetProperty("recentDeployments").EnumerateArray());
        Assert.Equal("Reception", recent.GetProperty("campaign").GetProperty("name").GetString());
        Assert.Equal(1, recent.GetProperty("version").GetInt32());
        var summary = recent.GetProperty("summary");
        Assert.Equal((2, 1, 1), (summary.GetProperty("total").GetInt32(), summary.GetProperty("active").GetInt32(), summary.GetProperty("pending").GetInt32()));
    }

    [Fact]
    public async Task A_campaign_whose_devices_moved_on_is_no_longer_active()
    {
        await using var api = await Harness.StartAsync(postgres);
        var content = await api.ContentAsync();
        var device = await api.DeviceAsync("A");
        var campaign = await api.CampaignAsync("Reception", content, device);
        using (var deploy = await api.DeployAsync(campaign))
        {
            Assert.Equal(HttpStatusCode.Created, deploy.StatusCode);
        }

        await using (var db = api.Db())
        {
            await db.DeviceDeployments.Where(r => r.DeviceId == device).ExecuteUpdateAsync(s => s.SetProperty(r => r.SupersededAt, DateTimeOffset.UtcNow), Ct);
        }

        using var response = await api.SendAsync(HttpMethod.Get, "/dashboard");

        var body = await ReadAsync(response);
        Assert.Equal(0, body.GetProperty("activeCampaigns").GetInt32());
        var summary = Assert.Single(body.GetProperty("recentDeployments").EnumerateArray()).GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("superseded").GetInt32());
    }
}
