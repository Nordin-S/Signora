using Signora.Core.Media;

namespace Signora.Api.Playlists;

// Shapes of api-spec.md §4.5.

/// <summary>A playlist in the list: no items, only what the list needs to show them.</summary>
internal sealed record PlaylistListItem(
    Guid Id,
    string Name,
    int ItemCount,
    int TotalDurationSeconds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

internal sealed record PlaylistList(IReadOnlyList<PlaylistListItem> Items, string? NextCursor);

/// <summary>The advertisement of a playlist item, enough to show the row.</summary>
internal sealed record PlaylistItemAdvertisement(Guid Id, string Name, MediaKind Kind, bool Enabled);

/// <param name="EffectiveDurationSeconds">
/// Images: the override, else the advertisement's duration. Videos: the rendition's length rounded
/// up (the override never applies). Null only if a video has no known length.
/// </param>
internal sealed record PlaylistItemDetail(
    Guid Id,
    int Position,
    PlaylistItemAdvertisement Advertisement,
    int? DurationSecondsOverride,
    int? EffectiveDurationSeconds);

internal sealed record PlaylistWarning(string Code, Guid ItemId);

internal sealed record CampaignReference(Guid Id, string Name);

/// <summary>The playlist detail: returned by GET, POST and PUT, with an ETag.</summary>
internal sealed record PlaylistDetail(
    Guid Id,
    string Name,
    IReadOnlyList<PlaylistItemDetail> Items,
    int TotalDurationSeconds,
    IReadOnlyList<PlaylistWarning> Warnings,
    IReadOnlyList<CampaignReference> UsedByCampaigns,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>An item of a request. <see cref="Id"/> names an existing item of the playlist (PUT only).</summary>
internal sealed record PlaylistItemRequest(Guid? Id, Guid? AdvertisementId, int? DurationSecondsOverride);

/// <summary>The body of <c>POST /playlists</c> and <c>PUT /playlists/{id}</c>; the order of items is their position.</summary>
internal sealed record PlaylistRequest(string? Name, IReadOnlyList<PlaylistItemRequest?>? Items);
