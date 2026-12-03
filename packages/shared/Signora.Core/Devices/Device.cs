using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Devices;

/// <summary>
/// A screen (database-schema.md §2.2). Created pending by an admin or by a claim; its status is
/// derived, never stored (§5).
/// </summary>
public sealed class Device : Entity, IHasCreatedAt, IHasUpdatedAt, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public required string Name { get; set; }
    public string? Location { get; set; }

    /// <summary>0, 90, 180 or 270 degrees; applied on the server (D26).</summary>
    public short Rotation { get; set; }

    /// <summary>Both or neither.</summary>
    public int? ResolutionOverrideWidth { get; set; }
    public int? ResolutionOverrideHeight { get; set; }

    /// <summary>Null: the organization's default.</summary>
    public Fit? DefaultFit { get; set; }

    /// <summary>The first successful claim.</summary>
    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>Cleared when the device is claimed again.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? RevokedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public uint Version { get; private set; }
}

internal sealed class DeviceConfiguration : IEntityTypeConfiguration<Device>
{
    public void Configure(EntityTypeBuilder<Device> e)
    {
        e.ToTable("device", t =>
        {
            t.HasCheckConstraint("device_name_check", "length(name) BETWEEN 1 AND 100");
            t.HasCheckConstraint("device_location_check", "length(location) <= 200");
            t.HasCheckConstraint("device_rotation_check", "rotation IN (0,90,180,270)");
            t.HasCheckConstraint("device_default_fit_check", "default_fit IN ('contain','cover','stretch','native')");
            t.HasCheckConstraint(
                "device_resolution_override_check",
                "(resolution_override_width IS NULL) = (resolution_override_height IS NULL)");
            t.HasCheckConstraint(
                "device_resolution_override_width_check",
                "resolution_override_width IS NULL OR resolution_override_width BETWEEN 320 AND 7680");
            t.HasCheckConstraint(
                "device_resolution_override_height_check",
                "resolution_override_height IS NULL OR resolution_override_height BETWEEN 240 AND 4320");
        });
        e.Property(d => d.Rotation).HasDefaultValueSql("0");
        e.Property(d => d.DefaultFit).HasConversion<SnakeCaseEnumConverter<Fit>>();
        e.HasOne<Organization>().WithMany().HasForeignKey(d => d.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_organization_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(d => d.RevokedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_revoked_by_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(d => d.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_created_by_fkey");
        // The device list sorts and filters by name and location (api-spec.md §4.2).
        e.HasIndex(d => new { d.OrganizationId, d.Name }).HasDatabaseName("device_org_name_idx");
        e.HasIndex(d => new { d.OrganizationId, d.Location }).HasDatabaseName("device_org_location_idx");
        e.Property(d => d.Version).IsRowVersion();
    }
}
