using Signora.Core.Media;

namespace Signora.Api.Media;

// Shapes of api-spec.md §4.3.

/// <summary><c>POST /api/v1/media/uploads</c>.</summary>
internal sealed record StartUploadRequest(string Filename, string MimeType, long SizeBytes);

/// <summary>The asset (<c>uploading</c>) and where the browser PUTs the file.</summary>
internal sealed record StartUploadResponse(MediaAssetDetail Asset, UploadTarget Upload);

/// <summary>
/// A presigned PUT. The browser sends exactly <see cref="Headers"/>: the content type is signed.
/// The URL is a credential (security.md MEDIA-2): returned once, never stored or logged.
/// </summary>
internal sealed record UploadTarget(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

/// <summary><c>PATCH /api/v1/media/{id}</c>.</summary>
internal sealed record UpdateMediaRequest(string Name);

/// <summary>The media asset, in the list and the detail.</summary>
internal sealed record MediaAssetDetail(
    Guid Id,
    string Name,
    MediaKind Kind,
    string MimeType,
    long SizeBytes,
    int? Width,
    int? Height,
    int? DurationMs,
    MediaAssetStatus Status,
    MediaFailure? Failure,
    IReadOnlyList<MediaRenditionInfo> Renditions,
    IReadOnlyList<MediaRotationInfo> Rotations,
    MediaUsage UsedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ProcessedAt);

/// <summary>Why processing failed: <c>unsupported_codec</c>, <c>too_long</c>, <c>corrupt</c>, …</summary>
internal sealed record MediaFailure(string Code, string? Message);

internal sealed record MediaRenditionInfo(
    RenditionProfile Profile,
    string Checksum,
    long SizeBytes,
    string MimeType,
    int Width,
    int Height,
    int? DurationMs);

/// <summary>A rotated rendition of the asset's rendition (D26).</summary>
internal sealed record MediaRotationInfo(int Rotation, RotationStatus Status);

internal sealed record MediaUsage(int Advertisements);

internal sealed record MediaList(IReadOnlyList<MediaAssetDetail> Items, string? NextCursor);
