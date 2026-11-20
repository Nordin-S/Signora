using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Advertisements;

/// <summary>
/// A media asset with its playback settings (database-schema.md §2.5). The application enforces
/// the cross-table rule: images need <see cref="DurationSeconds"/>, videos leave it null (MVP).
/// </summary>
public sealed class Advertisement : Entity, IHasCreatedAt, IHasUpdatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public required string Name { get; set; }
    public Guid MediaAssetId { get; set; }
    public int? DurationSeconds { get; set; }

    /// <summary>Null: inherit from the device or organization.</summary>
    public Fit? Fit { get; set; }

    /// <summary>Null: inherit from the organization.</summary>
    public string? BackgroundColor { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL <c>xmin</c>; the management API exposes it as the ETag.</summary>
    public uint Version { get; private set; }
}

internal sealed class AdvertisementConfiguration : IEntityTypeConfiguration<Advertisement>
{
    public void Configure(EntityTypeBuilder<Advertisement> e)
    {
        e.ToTable("advertisement", t =>
        {
            t.HasCheckConstraint("advertisement_name_check", "length(name) BETWEEN 1 AND 200");
            t.HasCheckConstraint("advertisement_duration_seconds_check", "duration_seconds BETWEEN 1 AND 3600");
            t.HasCheckConstraint("advertisement_fit_check", "fit IN ('contain','cover','stretch','native')");
            t.HasCheckConstraint("advertisement_background_color_check", "background_color ~ '^#[0-9a-f]{6}$'");
        });
        e.Property(a => a.Fit).HasConversion<SnakeCaseEnumConverter<Fit>>();
        // The CLR default is true too, so EF sends false explicitly and omits only true.
        e.Property(a => a.Enabled).HasDefaultValueSql("true").HasSentinel(true);
        e.HasOne<Organization>().WithMany().HasForeignKey(a => a.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("advertisement_organization_id_fkey");
        // Deleting an asset is blocked while an advertisement uses it (§4.2).
        e.HasOne<MediaAsset>().WithMany().HasForeignKey(a => a.MediaAssetId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("advertisement_media_asset_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(a => a.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("advertisement_created_by_fkey");
        // The advertisement list sorts by name.
        e.HasIndex(a => new { a.OrganizationId, a.Name }).HasDatabaseName("advertisement_org_name_idx");
        // The deletion guard on media_asset (§4.2).
        e.HasIndex(a => a.MediaAssetId).HasDatabaseName("advertisement_media_idx");
        e.Property(a => a.Version).IsRowVersion();
    }
}
