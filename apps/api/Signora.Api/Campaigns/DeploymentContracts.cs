using Signora.Core.Deployments;
using Signora.Core.Devices;

namespace Signora.Api.Campaigns;

// Shapes of api-spec.md §4.6 (GET /deployments, GET /deployments/{id}, redeploy).

/// <summary>A deployment in <c>GET /deployments</c>.</summary>
internal sealed record DeploymentListItem(
    Guid Id,
    int Version,
    CampaignRef Campaign,
    int ItemCount,
    long TotalBytes,
    int TargetDeviceCount,
    DateTimeOffset CreatedAt);

internal sealed record DeploymentList(IReadOnlyList<DeploymentListItem> Items, string? NextCursor);

/// <summary>
/// What a device does with a deployment. <c>preparing</c> and <c>preparing_failed</c> are a
/// <c>device_pending_assignment</c> for it (D26); <c>superseded</c> is a row a later assignment closed.
/// The others are the row's own status.
/// </summary>
internal enum DeploymentDeviceStatus
{
    Preparing,
    PreparingFailed,
    Pending,
    Downloading,
    Staged,
    Active,
    Failed,
    Superseded,
}

internal sealed record DeploymentDevice(Guid Id, string Name, DeviceStatus Status);

internal sealed record DeploymentProgress(long? BytesDone, long? BytesTotal, int? FilesDone, int? FilesTotal);

internal sealed record DeploymentError(string Code, string? Message);

/// <param name="ManifestHash">
/// <c>sha256:&lt;hex&gt;</c> of the manifest the device is assigned; null while it is
/// <c>preparing</c> or <c>preparing_failed</c> (it has none for this deployment yet).
/// </param>
/// <param name="LastStatus">The status a superseded row kept when it was closed; null otherwise.</param>
/// <param name="ReportedManifestHash">What the device says it plays (any deployment), so desired and reported can be compared.</param>
internal sealed record DeploymentDeviceRow(
    DeploymentDevice Device,
    string? ManifestHash,
    DeploymentDeviceStatus Status,
    DeviceDeploymentStatus? LastStatus,
    DeploymentProgress? Progress,
    DeploymentError? Error,
    string? ReportedManifestHash,
    DateTimeOffset? ActivatedAt);

/// <summary>One count per <see cref="DeploymentDeviceStatus"/>; a device is counted once.</summary>
internal sealed record DeploymentDeviceCounts(
    int Total,
    int Preparing,
    int PreparingFailed,
    int Pending,
    int Downloading,
    int Staged,
    int Active,
    int Failed,
    int Superseded);

internal sealed record DeploymentCreator(Guid Id, string Email);

/// <summary>The full status of a deployment: <c>GET /deployments/{id}</c> and the redeploy's <c>201</c>.</summary>
internal sealed record DeploymentStatus(
    Guid Id,
    int Version,
    CampaignRef Campaign,
    DateTimeOffset CreatedAt,
    DeploymentCreator? CreatedBy,
    int ItemCount,
    long TotalBytes,
    DeploymentDeviceCounts Summary,
    IReadOnlyList<DeploymentDeviceRow> Devices);

/// <summary>
/// The redeploy's <c>201</c>: the deployment's status after the assignment (the same fields as
/// <see cref="DeploymentStatus"/>) and the devices it left alone (<c>device_revoked</c>,
/// <c>device_not_activated</c>), as a deploy reports them.
/// </summary>
internal sealed record RedeployResult(
    Guid Id,
    int Version,
    CampaignRef Campaign,
    DateTimeOffset CreatedAt,
    DeploymentCreator? CreatedBy,
    int ItemCount,
    long TotalBytes,
    DeploymentDeviceCounts Summary,
    IReadOnlyList<DeploymentDeviceRow> Devices,
    IReadOnlyList<SkippedDevice> Skipped)
{
    public static RedeployResult From(DeploymentStatus s, IReadOnlyList<SkippedDevice> skipped) => new(
        s.Id, s.Version, s.Campaign, s.CreatedAt, s.CreatedBy, s.ItemCount, s.TotalBytes, s.Summary, s.Devices, skipped);
}

/// <summary><c>POST /deployments/{id}/redeploy</c>; without <see cref="DeviceIds"/> (or null) the deployment's target devices.</summary>
internal sealed record RedeployRequest(Guid[]? DeviceIds);
