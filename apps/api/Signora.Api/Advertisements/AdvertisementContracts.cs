using Signora.Core.Advertisements;
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Api.Advertisements;

// Shapes of api-spec.md §4.4.

/// <summary>The advertisement's media asset, enough to show and validate it without a second request.</summary>
internal sealed record AdvertisementMedia(
    Guid Id,
    string Name,
    MediaKind Kind,
    MediaAssetStatus Status,
    int? Width,
    int? Height,
    int? DurationMs)
{
    public static AdvertisementMedia From(MediaAsset m) => new(m.Id, m.Name, m.Kind, m.Status, m.Width, m.Height, m.DurationMs);
}

/// <summary>An advertisement in the list: the detail without <c>aspectWarnings</c>.</summary>
internal sealed record AdvertisementListItem(
    Guid Id,
    string Name,
    AdvertisementMedia Media,
    int? DurationSeconds,
    Fit? Fit,
    string? BackgroundColor,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static AdvertisementListItem From(Advertisement a, MediaAsset m) => new(
        a.Id, a.Name, AdvertisementMedia.From(m), a.DurationSeconds, a.Fit, a.BackgroundColor, a.Enabled, a.CreatedAt, a.UpdatedAt);
}

internal sealed record AdvertisementList(IReadOnlyList<AdvertisementListItem> Items, string? NextCursor);

/// <summary>The advertisement detail (<c>GET /api/v1/advertisements/{id}</c>), also returned by create and update.</summary>
internal sealed record AdvertisementDetail(
    Guid Id,
    string Name,
    AdvertisementMedia Media,
    int? DurationSeconds,
    Fit? Fit,
    string? BackgroundColor,
    bool Enabled,
    IReadOnlyList<AspectWarning> AspectWarnings,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static AdvertisementDetail From(Advertisement a, MediaAsset m, IReadOnlyList<AspectWarning> warnings) => new(
        a.Id, a.Name, AdvertisementMedia.From(m), a.DurationSeconds, a.Fit, a.BackgroundColor, a.Enabled, warnings, a.CreatedAt, a.UpdatedAt);
}

/// <summary>Screens whose orientation differs from the media's, grouped by effective resolution. Advisory only.</summary>
/// <param name="Screen">The rotated effective resolution, e.g. <c>1080x1920 (portrait)</c>.</param>
/// <param name="Media">The original's size, e.g. <c>1920x1080 (landscape)</c>.</param>
internal sealed record AspectWarning(int DeviceCount, string Screen, string Media);

/// <summary>
/// <c>POST /api/v1/advertisements</c>. <see cref="DurationSeconds"/> is required for an image and
/// must be null for a video; null <see cref="Fit"/> and <see cref="BackgroundColor"/> inherit.
/// </summary>
internal sealed record CreateAdvertisementRequest(
    string Name,
    Guid MediaAssetId,
    int? DurationSeconds,
    Fit? Fit,
    string? BackgroundColor,
    bool? Enabled);

/// <summary>
/// <c>PATCH /api/v1/advertisements/{id}</c>: only the fields sent change, and <c>null</c> clears a
/// nullable one. The setters record which fields the body had.
/// </summary>
internal sealed class UpdateAdvertisementRequest
{
    private readonly HashSet<string> _sent = [];

    public string? Name { get; set { field = value; _sent.Add(nameof(Name)); } }
    public Guid? MediaAssetId { get; set { field = value; _sent.Add(nameof(MediaAssetId)); } }
    public int? DurationSeconds { get; set { field = value; _sent.Add(nameof(DurationSeconds)); } }
    public Fit? Fit { get; set { field = value; _sent.Add(nameof(Fit)); } }
    public string? BackgroundColor { get; set { field = value; _sent.Add(nameof(BackgroundColor)); } }
    public bool? Enabled { get; set { field = value; _sent.Add(nameof(Enabled)); } }

    public bool Sent(string property) => _sent.Contains(property);
}
