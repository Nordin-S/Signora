using Microsoft.EntityFrameworkCore;
using Signora.Core.Advertisements;
using Signora.Core.Media;
using Signora.Core.Tenancy;
using Signora.Testing;

namespace Signora.Core.Tests.Tenancy;

/// <summary>database-schema.md §3 for the media tables: another tenant's rows can be neither read nor written.</summary>
public sealed class MediaTenantIsolationTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Another_tenants_media_rows_are_hidden()
    {
        var a = await postgres.TenantAsync();
        var rows = await SeedMediaAsync((await postgres.TenantAsync()).Organization.Id);

        await using var asA = postgres.CreateContext(a.Organization.Id);
        await using var none = postgres.CreateContext();

        foreach (var db in new[] { asA, none })
        {
            Assert.Null(await db.MediaAssets.FindAsync([rows.Asset.Id], Ct));
            Assert.Null(await db.MediaRenditions.FindAsync([rows.Rendition.Id], Ct));
            Assert.Null(await db.RotatedRenditions.FindAsync([rows.Rotated.Id], Ct));
            Assert.Null(await db.Advertisements.FindAsync([rows.Advertisement.Id], Ct));
        }
    }

    [Fact]
    public async Task Another_tenants_media_rows_cannot_be_written()
    {
        var a = await postgres.TenantAsync();
        var rows = await SeedMediaAsync((await postgres.TenantAsync()).Organization.Id);

        foreach (var row in new object[] { rows.Asset, rows.Rendition, rows.Rotated, rows.Advertisement })
        {
            await using var db = postgres.CreateContext(a.Organization.Id);
            db.Update(row);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
        }
    }

    [Fact]
    public async Task New_media_rows_are_stamped_with_the_current_tenant()
    {
        var tenant = await postgres.TenantAsync();

        var rows = await SeedMediaAsync(tenant.Organization.Id);

        Assert.All(
            new ITenantOwned[] { rows.Asset, rows.Rendition, rows.Rotated, rows.Advertisement },
            row => Assert.Equal(tenant.Organization.Id, row.OrganizationId));
    }

    private async Task<(MediaAsset Asset, MediaRendition Rendition, RotatedRendition Rotated, Advertisement Advertisement)> SeedMediaAsync(Guid organizationId)
    {
        var (asset, rendition) = await postgres.ImageAssetAsync(organizationId);
        var rotated = new RotatedRendition { BaseChecksum = rendition.ChecksumSha256, Rotation = 90 };
        var advertisement = new Advertisement { Name = "Poster", MediaAssetId = asset.Id, DurationSeconds = 10 };
        await using var db = postgres.CreateContext(organizationId);
        db.AddRange(rotated, advertisement);
        await db.SaveChangesAsync(Ct);
        return (asset, rendition, rotated, advertisement);
    }
}
