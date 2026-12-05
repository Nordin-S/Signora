using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Deployments;

public enum PendingAssignmentStatus
{
    Preparing,
    Failed,
}

/// <summary>
/// An assignment waiting for rotated renditions (D26, database-schema.md §2.6): at most one per
/// device, and the device's open <see cref="DeviceDeployment"/> is untouched until it resolves.
/// </summary>
public sealed class DevicePendingAssignment : ITenantOwned
{
    public Guid DeviceId { get; init; }
    public Guid OrganizationId { get; set; }
    public Guid DeploymentId { get; set; }
    public PendingAssignmentStatus Status { get; set; } = PendingAssignmentStatus.Preparing;

    /// <summary><c>rendition_failed</c>.</summary>
    public string? ErrorCode { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
    public Guid? AssignedBy { get; set; }
}

internal sealed class DevicePendingAssignmentConfiguration : IEntityTypeConfiguration<DevicePendingAssignment>
{
    public void Configure(EntityTypeBuilder<DevicePendingAssignment> e)
    {
        e.ToTable("device_pending_assignment", t =>
            t.HasCheckConstraint("device_pending_assignment_status_check", "status IN ('preparing','failed')"));
        e.HasKey(a => a.DeviceId);
        // The SQL default lives only in the database (database-schema.md): re-add it by hand in any migration that alters this column.
        e.Property(a => a.Status)
            .HasConversion<SnakeCaseEnumConverter<PendingAssignmentStatus>>();
        e.Property(a => a.AssignedAt).HasDefaultValueSql("now()");
        e.HasOne<Device>().WithOne().HasForeignKey<DevicePendingAssignment>(a => a.DeviceId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("device_pending_assignment_device_id_fkey");
        e.HasOne<Organization>().WithMany().HasForeignKey(a => a.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_pending_assignment_organization_id_fkey");
        e.HasOne<Deployment>().WithMany().HasForeignKey(a => a.DeploymentId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_pending_assignment_deployment_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(a => a.AssignedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_pending_assignment_assigned_by_fkey");
        e.HasIndex(a => a.DeploymentId).HasDatabaseName("device_pending_assignment_deployment_idx");
    }
}
