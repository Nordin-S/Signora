using System.Text.Json;
using System.Text.Json.Serialization;
using Signora.Core.Organizations;

namespace Signora.Core.Deployments;

/// <summary>
/// What every target device of a deployment shares (database-schema.md §2.6.1): the playlist's items
/// with their advertisement fields resolved, the rotation-0 rendition each one points at, the
/// organization's defaults and the fallback, all as of the publish. Stored as <c>deployment.snapshot</c>
/// (jsonb) and never changed, so a display change re-resolves a manifest from it without reading the
/// live playlist, advertisements or organization.
/// </summary>
/// <param name="Defaults">The organization's defaults at the publish; a device re-resolving later must not see newer ones.</param>
/// <param name="Fallback">The organization's fallback image as its rotation-0 rendition, or null (black).</param>
public sealed record DeploymentSnapshot(
    SnapshotDefaults Defaults,
    SnapshotFallback? Fallback,
    IReadOnlyList<SnapshotItem> Items)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static DeploymentSnapshot FromJson(string json) =>
        JsonSerializer.Deserialize<DeploymentSnapshot>(json, Options)
            ?? throw new JsonException("A deployment snapshot cannot be null.");

    /// <summary>The distinct rotation-0 checksums (bare hex) of the items and the fallback.</summary>
    public IReadOnlyList<string> Checksums() =>
        [.. Items.Select(i => i.Asset.Checksum).Concat(Fallback is null ? [] : [Fallback.Checksum]).Distinct()];

    /// <summary>The sum of the sizes of <see cref="Checksums"/>: what a device with an empty cache downloads at rotation 0.</summary>
    public long TotalBytes() =>
        Items.Select(i => (i.Asset.Checksum, i.Asset.SizeBytes))
            .Concat(Fallback is null ? [] : [(Fallback.Checksum, Fallback.SizeBytes)])
            .DistinctBy(f => f.Checksum)
            .Sum(f => f.SizeBytes);
}

public sealed record SnapshotDefaults(Fit Fit, string Background);

public sealed record SnapshotFallback(string Checksum, string MimeType, long SizeBytes);

/// <param name="Id">The <c>playlist_item</c> ID, stable across redeploys (sync-protocol.md §6.2).</param>
/// <param name="Type"><c>image</c> or <c>video</c>.</param>
/// <param name="DurationSeconds">Images only: the item's override, else the advertisement's. Null for video.</param>
/// <param name="Fit">The advertisement's own; null inherits from the device or the defaults.</param>
/// <param name="Background">The advertisement's own; null inherits from the defaults.</param>
public sealed record SnapshotItem(
    Guid Id,
    Guid AdvertisementId,
    string Type,
    SnapshotAsset Asset,
    int? DurationSeconds,
    Fit? Fit,
    string? Background);

/// <param name="Checksum">Bare hex of the rotation-0 rendition.</param>
/// <param name="Rendition">The profile name: <c>image_1080p</c> or <c>h264_1080p30</c>.</param>
public sealed record SnapshotAsset(
    string Checksum,
    string MimeType,
    long SizeBytes,
    int Width,
    int Height,
    int? DurationMs,
    string Rendition);
