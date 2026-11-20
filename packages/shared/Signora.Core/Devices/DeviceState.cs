using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Signora.Core.Data;
using Signora.Core.Organizations;
using Signora.Core.Tenancy;

namespace Signora.Core.Devices;

/// <summary>What the player reports it is doing (api-spec.md §8.2 <c>status</c>).</summary>
public enum PlayerStatus
{
    Pairing,
    Idle,
    Playing,
    Fallback,
    Error,
}

/// <summary>The device's latest sync state (sync-protocol.md §5).</summary>
public enum SyncState
{
    Idle,
    Downloading,
    Staged,
    Failed,
}

/// <summary>
/// The latest check-in, one row per device, updated in place (database-schema.md §2.3, D15).
/// Everything here is reported by the device, so it is untrusted and display only.
/// </summary>
public sealed class DeviceState : IHasUpdatedAt, ITenantOwned
{
    public Guid DeviceId { get; init; }
    public Guid OrganizationId { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public IPAddress? LastIp { get; set; }
    public string? PlayerVersion { get; set; }
    public string? BootId { get; set; }
    public long? UptimeSeconds { get; set; }
    public bool? ClockSynced { get; set; }
    public PlayerStatus? PlayerStatus { get; set; }

    /// <summary>As reported; no foreign key, because a device may report a stale id.</summary>
    public Guid? ActiveDeploymentId { get; set; }
    public string? ActiveManifestHash { get; set; }
    public string? PreviousManifestHash { get; set; }
    public Guid? CurrentItemId { get; set; }
    public Guid? CurrentAdvertisementId { get; set; }
    public DateTimeOffset? CurrentItemStartedAt { get; set; }
    public SyncState? SyncState { get; set; }
    public string? SyncErrorCode { get; set; }
    public string? SyncErrorMessage { get; set; }

    /// <summary>The last successful activation or no-op confirmation.</summary>
    public DateTimeOffset? LastSyncAt { get; set; }
    public DateTimeOffset? LastPlaybackErrorAt { get; set; }
    public string? LastPlaybackErrorCode { get; set; }

    /// <summary><c>{pendingVersion, failedVersion, failedAt}</c> as JSON (<c>jsonb</c>).</summary>
    public string? UpdateState { get; set; }
    public float? CpuPercent { get; set; }
    public float? MemoryPercent { get; set; }
    public float? CpuTempC { get; set; }

    /// <summary>The raw <c>get_throttled</c> bitmask.</summary>
    public int? ThrottledFlags { get; set; }
    public long? DiskFreeBytes { get; set; }
    public long? DiskTotalBytes { get; set; }
    public bool? DisplayConnected { get; set; }

    /// <summary>The detected display mode.</summary>
    public int? DisplayWidth { get; set; }
    public int? DisplayHeight { get; set; }
    public float? DisplayRefreshHz { get; set; }

    /// <summary>OS, kernel, model, serial, EDID summary and network interfaces as JSON (<c>jsonb</c>).</summary>
    public string? Inventory { get; set; }
    public DateTimeOffset? InventoryAt { get; set; }

    /// <summary>
    /// <c>recorded_at</c> of the device's latest <c>device_heartbeat</c> sample, so the check-in
    /// decides whether to sample without another query (database-schema.md §2.3).
    /// </summary>
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class DeviceStateConfiguration : IEntityTypeConfiguration<DeviceState>
{
    public void Configure(EntityTypeBuilder<DeviceState> e)
    {
        e.ToTable("device_state", t =>
        {
            t.HasCheckConstraint(
                "device_state_player_status_check",
                "player_status IN ('pairing','idle','playing','fallback','error')");
            t.HasCheckConstraint(
                "device_state_sync_state_check",
                "sync_state IN ('idle','downloading','staged','failed')");
        });
        // Updated by every check-in: room on each page for HOT updates.
        e.HasStorageParameter("fillfactor", 70);
        e.HasKey(s => s.DeviceId);
        e.Property(s => s.PlayerStatus).HasConversion<SnakeCaseEnumConverter<PlayerStatus>>();
        e.Property(s => s.SyncState).HasConversion<SnakeCaseEnumConverter<SyncState>>();
        e.Property(s => s.UpdateState).HasColumnType("jsonb");
        e.Property(s => s.Inventory).HasColumnType("jsonb");
        e.HasOne<Device>().WithOne().HasForeignKey<DeviceState>(s => s.DeviceId)
            .OnDelete(DeleteBehavior.Cascade).HasConstraintName("device_state_device_id_fkey");
        e.HasOne<Organization>().WithMany().HasForeignKey(s => s.OrganizationId)
            .OnDelete(DeleteBehavior.NoAction).HasConstraintName("device_state_organization_id_fkey");
    }
}
