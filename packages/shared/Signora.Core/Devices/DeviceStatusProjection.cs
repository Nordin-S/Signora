using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;

namespace Signora.Core.Devices;

/// <summary>A device's derived status (database-schema.md §5). Never stored.</summary>
public enum DeviceStatus
{
    Pending,
    Online,
    Offline,
    Degraded,
    Revoked,
}

/// <summary>
/// The thresholds of the derived status, from <c>Signora:DeviceStatus</c> (database-schema.md §5).
/// The defaults are the documented ones.
/// </summary>
public sealed class DeviceStatusThresholds
{
    public const string Section = "Signora:DeviceStatus";

    /// <summary>A device not seen for longer is offline.</summary>
    public TimeSpan OfflineAfter { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>A playback error more recent than this makes the device degraded.</summary>
    public TimeSpan PlaybackErrorWindow { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>A device, its latest reported state (none before the first check-in) and its derived status.</summary>
public sealed class DeviceWithStatus
{
    public required Device Device { get; init; }
    public DeviceState? State { get; init; }
    public DeviceStatus Status { get; init; }
}

/// <summary>
/// The one place the device status is computed (database-schema.md §5). It is a query, so the
/// device list, the dashboard counts and the status filter all run it in the database.
/// </summary>
public static class DeviceStatusProjection
{
    public static IQueryable<DeviceWithStatus> DevicesWithStatus(
        this SignoraDbContext db,
        DateTimeOffset now,
        DeviceStatusThresholds thresholds)
    {
        // Npgsql writes timestamptz only with a zero offset.
        var offlineBefore = (now - thresholds.OfflineAfter).ToUniversalTime();
        var playbackErrorAfter = (now - thresholds.PlaybackErrorWindow).ToUniversalTime();
        return db.Devices.LeftJoin(
            db.DeviceStates,
            d => d.Id,
            s => s.DeviceId,
            (d, s) => new DeviceWithStatus
            {
                Device = d,
                State = s,
                Status = d.RevokedAt != null ? DeviceStatus.Revoked
                    : d.ActivatedAt == null ? DeviceStatus.Pending
                    : s == null || s.LastSeenAt < offlineBefore ? DeviceStatus.Offline
                    : s.SyncState == SyncState.Failed
                        || s.PlayerStatus == PlayerStatus.Fallback
                        || s.PlayerStatus == PlayerStatus.Error
                        || s.LastPlaybackErrorAt > playbackErrorAfter
                        || s.DisplayConnected == false ? DeviceStatus.Degraded
                    : DeviceStatus.Online,
            });
    }
}
