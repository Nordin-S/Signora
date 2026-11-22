using Signora.Core.Deployments;
using Signora.Core.Devices;

namespace Signora.Api.Campaigns;

// Shapes of api-spec.md §4.6 (deploy-preview and deploy).

/// <summary>
/// The body of <c>deploy-preview</c> and <c>deploy</c>. Without <see cref="DeviceIds"/> (or null) the
/// campaign's current targets; a listed device that targets another campaign moves here (D10).
/// </summary>
internal sealed record DeployRequest(Guid[]? DeviceIds);

internal sealed record PreviewPlaylist(Guid Id, string Name, int ItemCount, int TotalDurationSeconds);

internal sealed record PreviewDevice(Guid Id, string Name, DeviceStatus Status);

/// <summary>What the device has as desired state now: the campaign's name and its deployment's version.</summary>
internal sealed record CurrentlyPlaying(string Campaign, int DeploymentVersion);

internal sealed record WillPlay(string Campaign, int DeploymentVersion);

/// <summary>
/// One device a deploy would assign. <see cref="DownloadBytesEstimate"/> is what the device downloads
/// with an empty cache (null while <see cref="Preparing"/>): rotated renditions must be made first (D26).
/// </summary>
internal sealed record DeviceChange(
    PreviewDevice Device,
    CurrentlyPlaying? Currently,
    WillPlay WillPlay,
    CampaignRef? MovesFromCampaign,
    long? DownloadBytesEstimate,
    bool Preparing);

/// <summary><see cref="Reason"/> is <c>device_revoked</c> or <c>device_not_activated</c>.</summary>
internal sealed record SkippedDevice(Guid DeviceId, string Reason);

/// <summary>
/// <see cref="Blocking"/> lists why a deploy would be refused (<c>409 deploy_blocked</c>), with no
/// <see cref="Changes"/> then.
/// </summary>
internal sealed record DeployPreview(
    PreviewPlaylist Playlist,
    IReadOnlyList<DeployBlocker> Blocking,
    IReadOnlyList<DeviceChange> Changes,
    IReadOnlyList<SkippedDevice> Skipped);

/// <summary>
/// The new deployment (<c>201</c>). A minimal status; <c>GET /deployments/{id}</c> has the full one.
/// <see cref="AssignedDeviceIds"/> got a manifest and a pending desired state; <see cref="PreparingDeviceIds"/>
/// wait for rotated renditions and keep what they play (D26).
/// </summary>
internal sealed record DeployResult(
    Guid Id,
    int Version,
    CampaignRef Campaign,
    DateTimeOffset CreatedAt,
    int ItemCount,
    long TotalBytes,
    IReadOnlyList<Guid> AssignedDeviceIds,
    IReadOnlyList<Guid> PreparingDeviceIds,
    IReadOnlyList<SkippedDevice> Skipped);
