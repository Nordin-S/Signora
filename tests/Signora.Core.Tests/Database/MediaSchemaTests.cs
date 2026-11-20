using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Core.Advertisements;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Testing;

namespace Signora.Core.Tests.Database;

/// <summary>The constraints of database-schema.md §2.4 and §2.5 (advertisement).</summary>
public sealed class MediaSchemaTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Profiles_are_stored_as_their_snake_case_names()
    {
        var tenant = await postgres.TenantAsync();
        var (_, rendition) = await postgres.ImageAssetAsync(tenant.Organization.Id);

        await using var db = postgres.CreateContext(tenant.Organization.Id);
        var profile = await db.Database
            .SqlQuery<string>($"SELECT profile AS \"Value\" FROM media_rendition WHERE id = {rendition.Id}")
            .SingleAsync(Ct);

        Assert.Equal("image_1080p", profile);
        Assert.Equal(RenditionProfile.Image_1080p, (await db.MediaRenditions.SingleAsync(r => r.Id == rendition.Id, Ct)).Profile);
    }

    [Fact]
    public async Task An_asset_has_one_rendition_per_profile()
    {
        var tenant = await postgres.TenantAsync();
        var (asset, rendition) = await postgres.ImageAssetAsync(tenant.Organization.Id);

        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.MediaRenditions.Add(new MediaRendition
        {
            MediaAssetId = asset.Id,
            Profile = rendition.Profile,
            StorageKey = rendition.StorageKey,
            ChecksumSha256 = rendition.ChecksumSha256,
            SizeBytes = rendition.SizeBytes,
            MimeType = rendition.MimeType,
            Width = rendition.Width,
            Height = rendition.Height,
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.UniqueViolation, "media_rendition_media_asset_id_profile_key");
    }

    /// <summary>§4.3: purging hard-deletes the asset row, and its renditions go with it.</summary>
    [Fact]
    public async Task Hard_deleting_an_asset_deletes_its_renditions()
    {
        var tenant = await postgres.TenantAsync();
        var (asset, rendition) = await postgres.ImageAssetAsync(tenant.Organization.Id);

        await using var db = postgres.CreateContext(tenant.Organization.Id);
        await db.MediaAssets.Where(a => a.Id == asset.Id).ExecuteDeleteAsync(Ct);

        Assert.False(await db.MediaRenditions.AnyAsync(r => r.Id == rendition.Id, Ct));
    }

    /// <summary>§4.2 guards in the API; the foreign key is the backstop.</summary>
    [Fact]
    public async Task An_asset_used_by_an_advertisement_cannot_be_hard_deleted()
    {
        var tenant = await postgres.TenantAsync();
        var (asset, _) = await postgres.ImageAssetAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.Advertisements.Add(new Advertisement { Name = "Poster", MediaAssetId = asset.Id, DurationSeconds = 10 });
        await db.SaveChangesAsync(Ct);

        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            db.MediaAssets.Where(a => a.Id == asset.Id).ExecuteDeleteAsync(Ct));

        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, error.SqlState);
        Assert.Equal("advertisement_media_asset_id_fkey", error.ConstraintName);
    }

    [Fact]
    public async Task Advertisements_are_enabled_by_default_and_can_be_created_disabled()
    {
        var tenant = await postgres.TenantAsync();
        var (asset, _) = await postgres.ImageAssetAsync(tenant.Organization.Id);
        var enabled = new Advertisement { Name = "On", MediaAssetId = asset.Id, DurationSeconds = 10 };
        var disabled = new Advertisement { Name = "Off", MediaAssetId = asset.Id, DurationSeconds = 10, Enabled = false };
        await using (var db = postgres.CreateContext(tenant.Organization.Id))
        {
            db.Advertisements.AddRange(enabled, disabled);
            await db.SaveChangesAsync(Ct);
        }

        await using var check = postgres.CreateContext(tenant.Organization.Id);
        Assert.True((await check.Advertisements.SingleAsync(a => a.Id == enabled.Id, Ct)).Enabled);
        Assert.False((await check.Advertisements.SingleAsync(a => a.Id == disabled.Id, Ct)).Enabled);
    }

    public static TheoryData<int?, string?, string> MalformedAdvertisements => new()
    {
        { 0, null, "advertisement_duration_seconds_check" },
        { 3601, null, "advertisement_duration_seconds_check" },
        { 10, "#FFFFFF", "advertisement_background_color_check" },
        { 10, "white", "advertisement_background_color_check" },
    };

    [Theory]
    [MemberData(nameof(MalformedAdvertisements))]
    public async Task Malformed_advertisements_are_rejected(int? durationSeconds, string? backgroundColor, string constraint)
    {
        var tenant = await postgres.TenantAsync();
        var (asset, _) = await postgres.ImageAssetAsync(tenant.Organization.Id);

        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.Advertisements.Add(new Advertisement
        {
            Name = "Bad",
            MediaAssetId = asset.Id,
            DurationSeconds = durationSeconds,
            BackgroundColor = backgroundColor,
        });

        await AssertViolatesAsync(db, PostgresErrorCodes.CheckViolation, constraint);
    }

    [Fact]
    public async Task The_fallback_must_be_an_existing_asset()
    {
        var tenant = await postgres.TenantAsync();
        var (asset, _) = await postgres.ImageAssetAsync(tenant.Organization.Id);
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        var organization = await db.CurrentOrganization.SingleAsync(Ct);

        organization.FallbackAssetId = asset.Id;
        await db.SaveChangesAsync(Ct);
        organization.FallbackAssetId = Guid.CreateVersion7();

        await AssertViolatesAsync(db, PostgresErrorCodes.ForeignKeyViolation, "organization_fallback_asset_id_fkey");
    }

    [Fact]
    public async Task A_ready_rotated_rendition_needs_its_file()
    {
        var tenant = await postgres.TenantAsync();
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.RotatedRenditions.Add(new RotatedRendition { BaseChecksum = Seed.Checksum(), Rotation = 90, Status = RotationStatus.Ready });

        await AssertViolatesAsync(db, PostgresErrorCodes.CheckViolation, "rotated_rendition_ready_check");
    }

    [Theory]
    [InlineData((short)0)]
    [InlineData((short)45)]
    public async Task Only_quarter_turns_are_rotated(short rotation)
    {
        var tenant = await postgres.TenantAsync();
        await using var db = postgres.CreateContext(tenant.Organization.Id);
        db.RotatedRenditions.Add(new RotatedRendition { BaseChecksum = Seed.Checksum(), Rotation = rotation });

        await AssertViolatesAsync(db, PostgresErrorCodes.CheckViolation, "rotated_rendition_rotation_check");
    }

    /// <summary>The queueing upsert of §2.6.1: an existing row is kept, a failed one is queued again.</summary>
    [Fact]
    public async Task Queueing_a_rotation_keeps_an_existing_row_and_retries_a_failed_one()
    {
        var tenant = await postgres.TenantAsync();
        var organizationId = tenant.Organization.Id;
        var baseChecksum = Seed.Checksum();
        var failed = new RotatedRendition
        {
            BaseChecksum = baseChecksum,
            Rotation = 90,
            Status = RotationStatus.Failed,
            FailureCode = "base_missing",
            Attempts = 1,
            ClaimedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
        };
        var claimedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        var processing = new RotatedRendition
        {
            BaseChecksum = baseChecksum,
            Rotation = 180,
            Status = RotationStatus.Processing,
            Attempts = 2,
            ClaimedAt = claimedAt,
        };
        var checksum = Seed.Checksum();
        var ready = new RotatedRendition
        {
            BaseChecksum = baseChecksum,
            Rotation = 270,
            Status = RotationStatus.Ready,
            Attempts = 1,
            StorageKey = $"renditions/{organizationId}/{checksum}.jpg",
            ChecksumSha256 = checksum,
            SizeBytes = 4321,
            Width = 1080,
            Height = 1920,
            CompletedAt = DateTimeOffset.UtcNow,
        };
        await using (var db = postgres.CreateContext(organizationId))
        {
            db.RotatedRenditions.AddRange(failed, processing, ready);
            await db.SaveChangesAsync(Ct);
        }

        await using (var db = postgres.CreateContext(organizationId))
        {
            foreach (var rotation in new short[] { 90, 180, 270 })
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO rotated_rendition (id, organization_id, base_checksum, rotation)
                    VALUES ({Guid.CreateVersion7()}, {organizationId}, {baseChecksum}, {rotation})
                    ON CONFLICT (organization_id, base_checksum, rotation) DO UPDATE
                      SET status = 'queued', attempts = 0, failure_code = NULL, claimed_at = NULL, completed_at = NULL
                      WHERE rotated_rendition.status = 'failed'
                    """,
                    Ct);
            }
        }

        await using var check = postgres.CreateContext(organizationId);
        var rows = await check.RotatedRenditions.AsNoTracking()
            .Where(r => r.BaseChecksum == baseChecksum).OrderBy(r => r.Rotation).ToListAsync(Ct);
        Assert.Equal([failed.Id, processing.Id, ready.Id], rows.Select(r => r.Id));

        // The failed row is queued again from scratch.
        Assert.Equal(RotationStatus.Queued, rows[0].Status);
        Assert.Equal(0, rows[0].Attempts);
        Assert.Null(rows[0].FailureCode);
        Assert.Null(rows[0].ClaimedAt);
        Assert.Null(rows[0].CompletedAt);

        // A claimed or finished row is left alone.
        Assert.Equal(RotationStatus.Processing, rows[1].Status);
        Assert.Equal(2, rows[1].Attempts);
        Assert.Equal(claimedAt.UtcTicks / 10, rows[1].ClaimedAt!.Value.UtcTicks / 10);
        Assert.Equal(RotationStatus.Ready, rows[2].Status);
        Assert.Equal(1, rows[2].Attempts);
        Assert.Equal(checksum, rows[2].ChecksumSha256);
        Assert.NotNull(rows[2].CompletedAt);
    }

    /// <summary>§4.2: a deleted asset is hidden everywhere; only the soft-delete filter can be bypassed.</summary>
    [Fact]
    public async Task Soft_deleted_assets_are_hidden_but_stay_tenant_filtered()
    {
        var tenant = await postgres.TenantAsync();
        var other = await postgres.TenantAsync();
        var (asset, _) = await postgres.ImageAssetAsync(tenant.Organization.Id);
        var (foreign, _) = await postgres.ImageAssetAsync(other.Organization.Id);
        foreach (var (organizationId, id) in new[] { (tenant.Organization.Id, asset.Id), (other.Organization.Id, foreign.Id) })
        {
            await using var db = postgres.CreateContext(organizationId);
            await db.MediaAssets.Where(a => a.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.DeletedAt, DateTimeOffset.UtcNow), Ct);
        }

        await using var check = postgres.CreateContext(tenant.Organization.Id);
        var ids = new[] { asset.Id, foreign.Id };

        Assert.False(await check.MediaAssets.AnyAsync(a => ids.Contains(a.Id), Ct));
        Assert.Equal(
            [asset.Id],
            await check.MediaAssets.IgnoreQueryFilters([SignoraDbContext.SoftDeleteFilter])
                .Where(a => ids.Contains(a.Id)).Select(a => a.Id).ToListAsync(Ct));
    }

    private static async Task AssertViolatesAsync(DbContext db, string sqlState, string constraint)
    {
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        var postgresError = Assert.IsType<PostgresException>(error.InnerException);
        Assert.Equal(sqlState, postgresError.SqlState);
        Assert.Equal(constraint, postgresError.ConstraintName);
    }
}
