using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Devices;

/// <summary>The MVP device commands (D17).</summary>
public enum DeviceCommandType
{
    Reboot,
    UploadLogs,
}

/// <summary>
/// <c>pending</c> until a check-in takes it, <c>delivered</c> until the device answers, then
/// <c>succeeded</c> or <c>failed</c>; <c>expired</c> when nobody answered in time (api-spec.md §8.2).
/// </summary>
public enum DeviceCommandStatus
{
    Pending,
    Delivered,
    Succeeded,
    Failed,
    Expired,
}

/// <summary>
/// A command an administrator issued to one device (database-schema.md §2.3, D17). The device
/// takes it with its next check-in and reports a result in a later one.
/// </summary>
public sealed class DeviceCommand : Entity, IHasCreatedAt, ITenantOwned
{
    /// <summary>How long a command waits for its device, from issue to expiry.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>At most this many commands are open (pending or delivered) per device.</summary>
    public const int MaxOpenPerDevice = 5;

    public Guid OrganizationId { get; set; }
    public Guid DeviceId { get; init; }
    public DeviceCommandType Type { get; init; }

    /// <summary>jsonb: <c>{}</c> for a reboot, <c>{"sinceHours":n}</c> for <c>upload_logs</c>.</summary>
    public required string Payload { get; init; }

    public DeviceCommandStatus Status { get; set; } = DeviceCommandStatus.Pending;

    /// <summary>jsonb, reported by the device and normalized by the server: <c>{logId?, error?}</c>.</summary>
    public string? Result { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public Guid? CreatedBy { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? DeliveredAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

internal sealed class DeviceCommandConfiguration : IEntityTypeConfiguration<DeviceCommand>
{
    public void Configure(EntityTypeBuilder<DeviceCommand> e)
    {
        e.ToTable("device_command", t =>
        {
            t.HasCheckConstraint("device_command_type_check", "type IN ('reboot','upload_logs')");
            t.HasCheckConstraint("device_command_status_check", "status IN ('pending','delivered','succeeded','failed','expired')");
        });
        e.Property(c => c.Type).HasConversion<SnakeCaseEnumConverter<DeviceCommandType>>();
        // The SQL default lives only in the database (database-schema.md): re-add it by hand in any migration that alters this column.
        e.Property(c => c.Status)
            .HasConversion<SnakeCaseEnumConverter<DeviceCommandStatus>>();
        e.Property(c => c.Payload).HasColumnType("jsonb").HasDefaultValueSql("'{}'");
        e.Property(c => c.Result).HasColumnType("jsonb");
        e.HasOne<Organization>().WithMany().HasForeignKey(c => c.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_command_organization_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(c => c.DeviceId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("device_command_device_id_fkey");
        e.HasOne<AppUser>().WithMany().HasForeignKey(c => c.CreatedBy)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_command_created_by_fkey");
        // The open commands of a device: the check-in's delivery and the open-command limit.
        e.HasIndex(c => c.DeviceId).HasFilter("status IN ('pending','delivered')").HasDatabaseName("device_command_pending_idx");
    }
}
