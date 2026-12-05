using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Media;

namespace Signora.Core.Organizations;

/// <summary>How content fills the screen (product-spec §8). Org default, overridable per device.</summary>
public enum Fit
{
    Contain,
    Cover,
    Stretch,
    Native,
}

/// <summary>A tenant. Not tenant-owned itself (database-schema.md §3).</summary>
public sealed class Organization : Entity, IHasCreatedAt, IHasUpdatedAt
{
    public required string Name { get; set; }
    public Fit DefaultFit { get; set; } = Fit.Contain;
    public string DefaultBackgroundColor { get; set; } = "#000000";

    /// <summary>Image shown when nothing can play.</summary>
    public Guid? FallbackAssetId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL <c>xmin</c>; the management API exposes it as the ETag.</summary>
    public uint Version { get; private set; }
}

internal sealed class OrganizationConfiguration : IEntityTypeConfiguration<Organization>
{
    public void Configure(EntityTypeBuilder<Organization> e)
    {
        e.ToTable("organization", t =>
        {
            t.HasCheckConstraint("organization_name_check", "length(name) BETWEEN 1 AND 200");
            t.HasCheckConstraint(
                "organization_default_fit_check",
                "default_fit IN ('contain','cover','stretch','native')");
            t.HasCheckConstraint(
                "organization_default_background_color_check",
                "default_background_color ~ '^#[0-9a-f]{6}$'");
        });
        // The SQL default lives only in the database (database-schema.md): re-add it by hand in any migration that alters this column.
        e.Property(o => o.DefaultFit)
            .HasConversion<SnakeCaseEnumConverter<Fit>>();
        e.Property(o => o.DefaultBackgroundColor).HasDefaultValueSql("'#000000'");
        e.HasOne<MediaAsset>().WithMany().HasForeignKey(o => o.FallbackAssetId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("organization_fallback_asset_id_fkey");
        e.Property(o => o.Version).IsRowVersion();
    }
}
