using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Deployments;

public enum DeviceDeploymentStatus
{
    Pending,
    Downloading,
    Staged,
    Active,
    Failed,
}

/// <summary>
/// The desired state of a device, with history (database-schema.md §2.6): exactly one open row
/// (<see cref="SupersededAt"/> null) per device. Which manifest it points at changes in place on a
/// display change (D7); progress and status change as the device reports.
/// </summary>
public sealed class DeviceDeployment : Entity, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid DeviceId { get; set; }
    public Guid DeploymentId { get; set; }
    public Guid ManifestId { get; set; }
    public DeviceDeploymentStatus Status { get; set; } = DeviceDeploymentStatus.Pending;
    public long? BytesTotal { get; set; }
    public long? BytesDone { get; set; }
    public int? FilesTotal { get; set; }
    public int? FilesDone { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
    public Guid? AssignedBy { get; set; }
    public DateTimeOffset StatusAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }

    /// <summary>Set when replaced; the row then becomes history.</summary>
    public DateTimeOffset? SupersededAt { get; set; }
}

internal sealed class DeviceDeploymentConfiguration : IEntityTypeConfiguration<DeviceDeployment>
{
    public void Configure(EntityTypeBuilder<DeviceDeployment> e)
    {
        e.ToTable("device_deployment", t =>
            t.HasCheckConstraint(
                "device_deployment_status_check",
                "status IN ('pending','downloading','staged','active','failed')"));
        // The SQL default lives only in the database (database-schema.md): re-add it by hand in any migration that alters this column.
        e.Property(d => d.Status)
            .HasConversion<SnakeCaseEnumConverter<DeviceDeploymentStatus>>();
        e.Property(d => d.AssignedAt).HasDefaultValueSql("now()");
        e.Property(d => d.StatusAt).HasDefaultValueSql("now()");
        e.HasOne<Organization>().WithMany().HasForeignKey(d => d.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_deployment_organization_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(d => d.DeviceId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("device_deployment_device_id_fkey");
        e.HasOne<Deployment>().WithMany().HasForeignKey(d => d.DeploymentId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_deployment_deployment_id_fkey");
        e.HasOne<DeploymentManifest>().WithMany().HasForeignKey(d => d.ManifestId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_deployment_manifest_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(d => d.AssignedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_deployment_assigned_by_fkey");
        // Exactly one open row per device.
        e.HasIndex(d => d.DeviceId).IsUnique().HasFilter("superseded_at IS NULL")
            .HasDatabaseName("device_deployment_open_key");
        // The deletion guard on campaign (§4.2).
        e.HasIndex(d => d.DeploymentId).HasDatabaseName("device_deployment_deployment_idx");
    }
}
