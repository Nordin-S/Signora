using Microsoft.EntityFrameworkCore;
using Signora.Core.Deployments;
using Signora.Core.Playlists;
using Signora.Core.Tenancy;
using Signora.Testing;

namespace Signora.Core.Tests.Tenancy;

/// <summary>database-schema.md §3 for playlists and deployments: another tenant's rows can be neither read nor written.</summary>
public sealed class DeploymentTenantIsolationTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Rows(
        Playlist Playlist,
        PlaylistItem Item,
        Campaign Campaign,
        CampaignTarget Target,
        Deployment Deployment,
        DeploymentManifest Manifest,
        DeviceDeployment DeviceDeployment,
        DevicePendingAssignment Pending)
    {
        public object[] All => [Playlist, Item, Campaign, Target, Deployment, Manifest, DeviceDeployment, Pending];
    }

    [Fact]
    public async Task Another_tenants_rows_are_hidden()
    {
        var a = await postgres.TenantAsync();
        var rows = await SeedAsync((await postgres.TenantAsync()).Organization.Id);

        await using var asA = postgres.CreateContext(a.Organization.Id);
        await using var none = postgres.CreateContext();

        foreach (var db in new[] { asA, none })
        {
            Assert.Null(await db.Playlists.FindAsync([rows.Playlist.Id], Ct));
            Assert.Null(await db.PlaylistItems.FindAsync([rows.Item.Id], Ct));
            Assert.Null(await db.Campaigns.FindAsync([rows.Campaign.Id], Ct));
            Assert.Null(await db.CampaignTargets.FindAsync([rows.Target.CampaignId, rows.Target.DeviceId], Ct));
            Assert.Null(await db.Deployments.FindAsync([rows.Deployment.Id], Ct));
            Assert.Null(await db.DeploymentManifests.FindAsync([rows.Manifest.Id], Ct));
            Assert.Null(await db.DeviceDeployments.FindAsync([rows.DeviceDeployment.Id], Ct));
            Assert.Null(await db.DevicePendingAssignments.FindAsync([rows.Pending.DeviceId], Ct));
        }
    }

    [Fact]
    public async Task Another_tenants_rows_cannot_be_written()
    {
        var a = await postgres.TenantAsync();
        var rows = await SeedAsync((await postgres.TenantAsync()).Organization.Id);

        foreach (var row in rows.All)
        {
            await using var db = postgres.CreateContext(a.Organization.Id);
            db.Update(row);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Fact]
    public async Task New_rows_are_stamped_with_the_current_tenant()
    {
        var tenant = await postgres.TenantAsync();

        var rows = await SeedAsync(tenant.Organization.Id);

        Assert.All(rows.All.Cast<ITenantOwned>(), row => Assert.Equal(tenant.Organization.Id, row.OrganizationId));
    }

    private async Task<Rows> SeedAsync(Guid organizationId)
    {
        var (device, _) = await postgres.PairedDeviceAsync(organizationId);
        var (playlist, advertisement) = await postgres.PlaylistAsync(organizationId);
        var campaign = new Campaign { Name = "Spring", PlaylistId = playlist.Id };
        var item = new PlaylistItem { PlaylistId = playlist.Id, AdvertisementId = advertisement.Id, Position = 0 };
        var target = new CampaignTarget { CampaignId = campaign.Id, DeviceId = device.Id };
        await using (var db = postgres.CreateContext(organizationId))
        {
            db.AddRange(campaign, item, target);
            await db.SaveChangesAsync(Ct);
        }

        var (deployment, manifest) = await postgres.DeploymentAsync(campaign);
        var assignment = new DeviceDeployment { DeviceId = device.Id, DeploymentId = deployment.Id, ManifestId = manifest.Id };
        var pending = new DevicePendingAssignment { DeviceId = device.Id, DeploymentId = deployment.Id };
        await using (var db = postgres.CreateContext(organizationId))
        {
            db.AddRange(assignment, pending);
            await db.SaveChangesAsync(Ct);
        }

        return new Rows(playlist, item, campaign, target, deployment, manifest, assignment, pending);
    }
}
