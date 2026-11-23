using System.Text.Json;
using System.Text.Json.Serialization;
using Signora.Api.Campaigns;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;

namespace Signora.Api.Devices;

// Shapes of api-spec.md §4.2. Fields of the spec's device detail that are not here yet
// (reported.currentAdvertisement, player.targetVersion) are added with what they need.
// pendingAssignment is on the detail only; the list carries a compact desired (no progress).

internal sealed record Resolution(int Width, int Height);

/// <summary>The device detail (<c>GET /api/v1/devices/{id}</c>).</summary>
internal sealed record DeviceDetail(
    Guid Id,
    string Name,
    string? Location,
    DeviceStatus Status,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? RevokedAt,
    DeviceDisplay Display,
    DeviceReported? Reported,
    DeviceHealth? Health,
    DevicePlayer? Player,
    DeviceInventory? Inventory,
    CampaignRef? Campaign,
    DeviceDesired? Desired,
    DevicePendingInfo? PendingAssignment,
    DateTimeOffset CreatedAt)
{
    /// <param name="links">The campaign the device is a target of (D10), its desired state and a waiting assignment.</param>
    public static DeviceDetail From(DeviceWithStatus row, DeviceLinks links)
    {
        var (d, s) = (row.Device, row.State);
        return new(
            d.Id,
            d.Name,
            d.Location,
            row.Status,
            s?.LastSeenAt,
            d.ActivatedAt,
            d.RevokedAt,
            new DeviceDisplay(
                d.Rotation,
                Override(d),
                d.DefaultFit,
                s is null ? null : new DetectedDisplay(s.DisplayConnected, s.DisplayWidth, s.DisplayHeight, s.DisplayRefreshHz),
                Effective(d, s)),
            DeviceReported.From(s, links.Desired?.ManifestHash),
            DeviceHealth.From(s),
            DevicePlayer.From(s),
            DeviceJson.Parse<DeviceInventory>(s?.Inventory),
            links.Campaign,
            links.Desired,
            links.Pending,
            d.CreatedAt);
    }

    internal static Resolution? Override(Device d) =>
        d is { ResolutionOverrideWidth: { } w, ResolutionOverrideHeight: { } h } ? new Resolution(w, h) : null;

    internal static Resolution Effective(Device d, DeviceState? s)
    {
        var (width, height) = DisplayResolution.Effective(d, s);
        return new Resolution(width, height);
    }
}

internal sealed record DeviceLinks(CampaignRef? Campaign, DeviceDesired? Desired, DevicePendingInfo? Pending);

internal sealed record DesiredProgress(long? BytesDone, long? BytesTotal, int? FilesDone, int? FilesTotal);

internal sealed record DesiredError(string Code, string? Message);

/// <summary>The device's open <c>device_deployment</c> row: what it should play (api-spec.md §4.2). <c>Playlist</c> is null if the playlist was deleted since.</summary>
internal sealed record DeviceDesired(
    Guid DeploymentId,
    int DeploymentVersion,
    CampaignRef Campaign,
    PlaylistRef? Playlist,
    string ManifestHash,
    DateTimeOffset AssignedAt,
    DeviceDeploymentStatus Status,
    DesiredProgress? Progress,
    DesiredError? Error);

/// <summary>An assignment waiting for rotated renditions (D26); the device keeps playing its desired state meanwhile.</summary>
internal sealed record DevicePendingInfo(
    Guid DeploymentId,
    int DeploymentVersion,
    PendingAssignmentStatus Status,
    DesiredError? Error,
    DateTimeOffset AssignedAt);

/// <summary>A device in the list: the detail without <c>inventory</c> and <c>display.detected</c>.</summary>
internal sealed record DeviceListItem(
    Guid Id,
    string Name,
    string? Location,
    DeviceStatus Status,
    DateTimeOffset? LastSeenAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? RevokedAt,
    DeviceListDisplay Display,
    DeviceReported? Reported,
    DeviceHealth? Health,
    DevicePlayer? Player,
    DeviceListDesired? Desired,
    bool HasPendingAssignment,
    DateTimeOffset CreatedAt)
{
    /// <param name="waiting">A newer assignment waits for rotated renditions (D26): <c>pendingAssignment</c> on the detail.</param>
    public static DeviceListItem From(DeviceWithStatus row, DeviceListDesired? desired, bool waiting)
    {
        var (d, s) = (row.Device, row.State);
        return new(
            d.Id,
            d.Name,
            d.Location,
            row.Status,
            s?.LastSeenAt,
            d.ActivatedAt,
            d.RevokedAt,
            new DeviceListDisplay(d.Rotation, DeviceDetail.Override(d), d.DefaultFit, DeviceDetail.Effective(d, s)),
            DeviceReported.From(s, desired?.ManifestHash),
            DeviceHealth.From(s),
            DevicePlayer.From(s),
            desired,
            waiting,
            d.CreatedAt);
    }
}

/// <summary>The device's desired state in the list: <see cref="DeviceDesired"/> without <c>progress</c>.</summary>
internal sealed record DeviceListDesired(
    Guid DeploymentId,
    int DeploymentVersion,
    CampaignRef Campaign,
    PlaylistRef? Playlist,
    string ManifestHash,
    DateTimeOffset AssignedAt,
    DeviceDeploymentStatus Status,
    DesiredError? Error);

internal sealed record DeviceList(IReadOnlyList<DeviceListItem> Items, string? NextCursor);

internal sealed record DeviceDisplay(
    int Rotation,
    Resolution? ResolutionOverride,
    Fit? DefaultFit,
    DetectedDisplay? Detected,
    Resolution Effective);

internal sealed record DeviceListDisplay(int Rotation, Resolution? ResolutionOverride, Fit? DefaultFit, Resolution Effective);

/// <summary>The display mode the device detected. Null before its first check-in.</summary>
internal sealed record DetectedDisplay(bool? Connected, int? Width, int? Height, float? RefreshHz);

/// <summary>What the device last reported. Null before its first check-in.</summary>
internal sealed record DeviceReported(
    PlayerStatus? PlayerStatus,
    Guid? DeploymentId,
    string? ManifestHash,
    bool? InSync,
    DateTimeOffset? LastSyncAt,
    bool? ClockSynced)
{
    /// <param name="desiredHash">
    /// The manifest hash of the device's desired state (<c>sha256:&lt;hex&gt;</c>), or null when nothing is
    /// assigned. <c>InSync</c> is then null; otherwise whether the device reports playing exactly that manifest.
    /// </param>
    public static DeviceReported? From(DeviceState? s, string? desiredHash)
    {
        if (s is null)
        {
            return null;
        }

        var reported = Checksum(s.ActiveManifestHash);
        return new(
            s.PlayerStatus,
            s.ActiveDeploymentId,
            reported,
            desiredHash is null ? null : reported == desiredHash,
            s.LastSyncAt,
            s.ClockSynced);
    }

    /// <summary>Stored as bare hex (database-schema.md §1), sent as <c>sha256:&lt;hex&gt;</c> (api-spec.md §2).</summary>
    private static string? Checksum(string? hex) => hex is null ? null : "sha256:" + hex;
}

internal sealed record DeviceHealth(
    float? CpuPercent,
    float? MemoryPercent,
    float? CpuTempC,
    bool? Throttled,
    long? DiskFreeBytes,
    long? DiskTotalBytes,
    long? UptimeSeconds)
{
    /// <summary>
    /// Bits 0–3 of <c>vcgencmd get_throttled</c>: under-voltage, frequency capped, throttled or soft
    /// temperature limit <em>now</em>. The higher bits only say it happened since boot.
    /// </summary>
    private const int ThrottledNow = 0xF;

    public static DeviceHealth? From(DeviceState? s) => s is null
        ? null
        : new(
            s.CpuPercent,
            s.MemoryPercent,
            s.CpuTempC,
            s.ThrottledFlags is { } flags ? (flags & ThrottledNow) != 0 : null,
            s.DiskFreeBytes,
            s.DiskTotalBytes,
            s.UptimeSeconds);
}

internal sealed record DevicePlayer(string? Version, PlayerUpdateState? UpdateState)
{
    public static DevicePlayer? From(DeviceState? s) => s is null
        ? null
        : new(s.PlayerVersion, DeviceJson.Parse<PlayerUpdateState>(s.UpdateState));
}

internal sealed record PlayerUpdateState(string? PendingVersion, string? FailedVersion, DateTimeOffset? FailedAt);

/// <summary>The inventory the device reports (api-spec.md §8.2). Device-supplied: display as text only.</summary>
internal sealed record DeviceInventory(
    string? Model,
    string? Serial,
    string? Os,
    string? Kernel,
    string? RendererVersion,
    string? MpvVersion,
    IReadOnlyList<DeviceNetworkInterface>? Network,
    DeviceEdid? Edid,
    IReadOnlyList<string>? Modes);

internal sealed record DeviceNetworkInterface(string? Name, string? Mac, IReadOnlyList<string>? Ipv4, string? WifiSsid, int? SignalDbm);

internal sealed record DeviceEdid(string? Manufacturer, string? Model, string? Serial, string? PreferredMode);

/// <summary>
/// <c>POST /api/v1/devices</c>, and the new device of a claim. Rotation in degrees (0, 90, 180, 270).
/// </summary>
internal sealed record CreateDeviceRequest(
    string Name,
    string? Location,
    int? Rotation,
    Resolution? ResolutionOverride,
    Fit? DefaultFit);

/// <summary>
/// <c>PATCH /api/v1/devices/{id}</c>: only the fields sent change, and <c>null</c> clears a
/// nullable one. The setters record which fields the body had.
/// </summary>
internal sealed class UpdateDeviceRequest
{
    private readonly HashSet<string> _sent = [];

    public string? Name { get; set { field = value; _sent.Add(nameof(Name)); } }
    public string? Location { get; set { field = value; _sent.Add(nameof(Location)); } }
    public int? Rotation { get; set { field = value; _sent.Add(nameof(Rotation)); } }
    public Resolution? ResolutionOverride { get; set { field = value; _sent.Add(nameof(ResolutionOverride)); } }
    public Fit? DefaultFit { get; set { field = value; _sent.Add(nameof(DefaultFit)); } }

    public bool Sent(string property) => _sent.Contains(property);
}

/// <summary>
/// <c>POST /api/v1/devices/bulk-update</c> (api-spec.md §4.2): the same change for up to 500 devices,
/// all or none.
/// </summary>
internal sealed class BulkUpdateDevicesRequest
{
    public Guid[]? DeviceIds { get; set; }
    public BulkDeviceChanges? Changes { get; set; }
}

/// <summary>The fields a bulk update can change: only the ones sent, and <c>null</c> clears a nullable one.</summary>
internal sealed class BulkDeviceChanges
{
    private readonly HashSet<string> _sent = [];

    public string? Location { get; set { field = value; _sent.Add(nameof(Location)); } }
    public int? Rotation { get; set { field = value; _sent.Add(nameof(Rotation)); } }
    public Fit? DefaultFit { get; set { field = value; _sent.Add(nameof(DefaultFit)); } }

    [JsonIgnore]
    public bool Any => _sent.Count > 0;

    public UpdateDeviceRequest ToUpdate()
    {
        var update = new UpdateDeviceRequest();
        if (_sent.Contains(nameof(Location)))
        {
            update.Location = Location;
        }

        if (_sent.Contains(nameof(Rotation)))
        {
            update.Rotation = Rotation;
        }

        if (_sent.Contains(nameof(DefaultFit)))
        {
            update.DefaultFit = DefaultFit;
        }

        return update;
    }
}

/// <summary>The devices a bulk update changed, and those of them whose new assignment waits for renditions.</summary>
internal sealed record BulkUpdateResult(IReadOnlyList<Guid> UpdatedDeviceIds, IReadOnlyList<Guid> PreparingDeviceIds);

/// <summary>
/// <c>POST /api/v1/devices/claim</c>. With <see cref="DeviceId"/>, claims into that pending or revoked
/// device and leaves its settings as they are; without, creates a device from the other fields.
/// </summary>
internal sealed record ClaimDeviceRequest(
    string Code,
    Guid? DeviceId,
    string? Name,
    string? Location,
    int? Rotation,
    Resolution? ResolutionOverride,
    Fit? DefaultFit);

/// <summary>Device-reported JSON columns, read leniently: they are display only, and a bad one must not break the page.</summary>
internal static class DeviceJson
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static T? Parse<T>(string? json)
        where T : class
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
