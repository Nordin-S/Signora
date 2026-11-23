using Signora.Api.Campaigns;

namespace Signora.Api.Dashboard;

// Shapes of api-spec.md §4.8 (GET /dashboard).

/// <summary>Devices by derived status (database-schema.md §5); revoked devices are not counted.</summary>
internal sealed record DashboardDevices(int Total, int Online, int Offline, int Degraded, int Pending);

internal sealed record DashboardDeployment(
    Guid Id,
    CampaignRef Campaign,
    int Version,
    DateTimeOffset CreatedAt,
    DeploymentDeviceCounts Summary);

/// <summary>
/// What needs attention, derived from the device rows and never stored. <c>update_failed</c> joins in M6
/// with the player updates.
/// </summary>
internal enum DashboardAlertType
{
    DeviceOffline,
    SyncFailed,
    DisplayDisconnected,
}

/// <param name="Code">The error code of a failed sync; null for the other alerts.</param>
/// <param name="Since">
/// When it began: the last check-in of an offline device (its activation if it never checked in), the failure of
/// a sync. Null for a disconnected display, which the device reports without a time.
/// </param>
internal sealed record DashboardAlert(
    DashboardAlertType Type,
    Guid DeviceId,
    string DeviceName,
    string? Code,
    DateTimeOffset? Since);

/// <param name="AlertDeviceCount">How many devices have alerts; more than the alerts name when it exceeds <see cref="DashboardEndpoints.MaxAlertDevices"/>.</param>
internal sealed record DashboardResponse(
    DashboardDevices Devices,
    int ActiveCampaigns,
    int MediaAssets,
    IReadOnlyList<DashboardDeployment> RecentDeployments,
    IReadOnlyList<DashboardAlert> Alerts,
    int AlertDeviceCount);
