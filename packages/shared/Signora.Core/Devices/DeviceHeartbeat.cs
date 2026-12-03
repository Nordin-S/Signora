using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Devices;

/// <summary>
/// Sampled check-in history: at most one row per device per 5 minutes, or when the player status
/// changes; kept 30 days (database-schema.md §2.3, §4.1).
/// </summary>
public sealed class DeviceHeartbeat : Entity, ITenantOwned
{
    public Guid OrganizationId { get; set; }
    public Guid DeviceId { get; init; }
    public DateTimeOffset RecordedAt { get; init; }
    public PlayerStatus? PlayerStatus { get; init; }
    public float? CpuPercent { get; init; }
    public float? MemoryPercent { get; init; }
    public float? CpuTempC { get; init; }
    public long? DiskFreeBytes { get; init; }
    public string? ActiveManifestHash { get; init; }
}

internal sealed class DeviceHeartbeatConfiguration : IEntityTypeConfiguration<DeviceHeartbeat>
{
    public void Configure(EntityTypeBuilder<DeviceHeartbeat> e)
    {
        e.ToTable("device_heartbeat");
        e.Property(h => h.PlayerStatus).HasConversion<SnakeCaseEnumConverter<PlayerStatus>>();
        e.HasOne<Organization>().WithMany().HasForeignKey(h => h.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_heartbeat_organization_id_fkey");
        e.HasOne<Device>().WithMany().HasForeignKey(h => h.DeviceId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("device_heartbeat_device_id_fkey");
        // A device's history, newest first; PruneHeartbeats deletes by age.
        e.HasIndex(h => new { h.DeviceId, h.RecordedAt })
            .IsDescending(false, true)
            .HasDatabaseName("device_heartbeat_device_time_idx");
        e.HasIndex(h => h.RecordedAt).HasDatabaseName("device_heartbeat_time_idx");
    }
}
