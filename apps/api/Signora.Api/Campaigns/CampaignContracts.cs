using Signora.Core.Devices;

namespace Signora.Api.Campaigns;

// Shapes of api-spec.md §4.6 (campaign rows) and §4.2 (`campaign` on the device detail).

/// <summary>A campaign as another resource names it.</summary>
internal sealed record CampaignRef(Guid Id, string Name);

internal sealed record PlaylistRef(Guid Id, string Name);

/// <summary>A deployment of a campaign, without its snapshot. None exists before deploy (§4.6).</summary>
internal sealed record DeploymentSummary(
    Guid Id,
    int Version,
    int ItemCount,
    long TotalBytes,
    int TargetDeviceCount,
    DateTimeOffset CreatedAt);

/// <summary>A campaign in the list: its audience as a count, and its newest deployment (null until it has one).</summary>
internal sealed record CampaignListItem(
    Guid Id,
    string Name,
    PlaylistRef Playlist,
    int TargetCount,
    DeploymentSummary? LatestDeployment,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal sealed record CampaignList(IReadOnlyList<CampaignListItem> Items, string? NextCursor);

/// <summary>A device in a campaign's audience.</summary>
internal sealed record CampaignTargetDevice(Guid Id, string Name, string? Location, DeviceStatus Status);

/// <summary>
/// The campaign detail, also returned by create and update. <see cref="Deployments"/> are the
/// newest 50, newest first; <c>GET /deployments?campaignId=</c> pages through all of them.
/// </summary>
internal sealed record CampaignDetail(
    Guid Id,
    string Name,
    PlaylistRef Playlist,
    IReadOnlyList<CampaignTargetDevice> Targets,
    IReadOnlyList<DeploymentSummary> Deployments,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary><c>POST /api/v1/campaigns</c>. Without <see cref="DeviceIds"/> the audience is empty.</summary>
internal sealed record CreateCampaignRequest(string? Name, Guid PlaylistId, Guid[]? DeviceIds);

/// <summary>
/// <c>PATCH /api/v1/campaigns/{id}</c>: only the fields sent change. <see cref="DeviceIds"/> replaces
/// the whole audience. The setters record which fields the body had.
/// </summary>
internal sealed class UpdateCampaignRequest
{
    private readonly HashSet<string> _sent = [];

    public string? Name { get; set { field = value; _sent.Add(nameof(Name)); } }
    public Guid? PlaylistId { get; set { field = value; _sent.Add(nameof(PlaylistId)); } }
    public Guid[]? DeviceIds { get; set { field = value; _sent.Add(nameof(DeviceIds)); } }

    public bool Sent(string property) => _sent.Contains(property);
}
