using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Signora.Core.CrossTenant;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Testing;

namespace Signora.Core.Tests.CrossTenant;

/// <summary>
/// database-schema.md §4.1, <c>PurgeStaleUploads</c>: run like the worker runs it, without a tenant,
/// on a database of its own (it deletes across organizations).
/// </summary>
public sealed class PurgeStaleUploadsTests(PostgresFixture postgres, GarageFixture garage) : IClassFixture<GarageFixture>, IAsyncLifetime
{
    private string _database = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _database = await postgres.CreateDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task Uploads_left_unfinished_for_24_hours_lose_their_object_and_row_in_every_organization()
    {
        var a = await OrganizationAsync();
        var b = await OrganizationAsync();
        var staleA = await AssetAsync(a, MediaAssetStatus.Uploading, withObject: true);
        var staleB = await AssetAsync(b, MediaAssetStatus.Uploading, withObject: false);
        var staleDeleted = await AssetAsync(a, MediaAssetStatus.Uploading, withObject: false, deleted: true);
        var processing = await AssetAsync(a, MediaAssetStatus.Processing, withObject: true);
        var recent = await AssetAsync(b, MediaAssetStatus.Uploading, withObject: true, ageHours: 23);

        await using (var db = PostgresFixture.CreateContext(_database, null))
        {
            await new PurgeStaleUploads(db, garage.Storage, TimeProvider.System, NullLogger<PurgeStaleUploads>.Instance).RunAsync(Ct);
        }

        await using var check = PostgresFixture.CreateContext(_database, null);
        var left = await check.MediaAssets.IgnoreQueryFilters().Select(m => m.Id).ToListAsync(Ct);
        Assert.Equal(new[] { processing.Id, recent.Id }.Order(), left.Order());
        Assert.Null(await garage.Storage.GetSizeAsync(staleA.StorageKey, Ct));
        Assert.NotNull(await garage.Storage.GetSizeAsync(processing.StorageKey, Ct));
        Assert.NotNull(await garage.Storage.GetSizeAsync(recent.StorageKey, Ct));
        Assert.DoesNotContain(staleB.Id, left);
        Assert.DoesNotContain(staleDeleted.Id, left);
    }

    private async Task<Guid> OrganizationAsync()
    {
        var organization = new Organization { Name = "Tenant " + Guid.CreateVersion7().ToString()[..8] };
        await using var db = PostgresFixture.CreateContext(_database, null);
        db.Organizations.Add(organization);
        await db.SaveChangesAsync(Ct);
        return organization.Id;
    }

    /// <param name="ageHours">How long ago the upload started.</param>
    private async Task<MediaAsset> AssetAsync(Guid organizationId, MediaAssetStatus status, bool withObject, bool deleted = false, int ageHours = 25)
    {
        var asset = new MediaAsset
        {
            Kind = MediaKind.Image,
            Name = "a.jpg",
            OriginalFilename = "a.jpg",
            MimeType = "image/jpeg",
            SizeBytes = 5,
            StorageKey = "",
            Status = status,
            DeletedAt = deleted ? DateTimeOffset.UtcNow : null,
        };
        asset.StorageKey = $"originals/{organizationId}/{asset.Id}";
        await using (var db = PostgresFixture.CreateContext(_database, organizationId))
        {
            db.MediaAssets.Add(asset);
            await db.SaveChangesAsync(Ct);
            // created_at comes from the timestamp interceptor; move it to the age this case needs.
            var createdAt = DateTimeOffset.UtcNow.AddHours(-ageHours);
            await db.MediaAssets.IgnoreQueryFilters().Where(m => m.Id == asset.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.CreatedAt, createdAt), Ct);
        }

        if (withObject)
        {
            var file = Path.GetTempFileName();
            await File.WriteAllTextAsync(file, "bytes", Ct);
            await garage.Storage.UploadAsync(asset.StorageKey, file, "image/jpeg", Ct);
            File.Delete(file);
        }

        return asset;
    }
}
