using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Signora.Core.Devices;
using Signora.Core.Organizations;

namespace Signora.Core.Deployments;

/// <summary>
/// One device's display as manifests resolve it (sync-protocol.md §6.3): the rotation, the output
/// mode in landscape terms and the device's own default fit.
/// </summary>
public sealed record DisplayTarget(short Rotation, int Width, int Height, Fit? DefaultFit)
{
    public static DisplayTarget For(Device device, DeviceState? state)
    {
        var (width, height) = DisplayResolution.Effective(device, state);
        return new DisplayTarget(device.Rotation, width, height, device.DefaultFit);
    }
}

/// <summary>A rotated rendition that is ready: its own file, which the manifest names instead of the rotation-0 one.</summary>
public sealed record RotatedFile(string Checksum, long SizeBytes, int? Width, int? Height);

/// <summary>
/// The exact bytes of a manifest as text and their SHA-256 (lowercase hex, the ETag);
/// <see cref="TotalBytes"/> is the sum of the distinct files it names.
/// </summary>
public sealed record BuiltManifest(string Json, string ContentHash, long TotalBytes);

/// <summary>
/// A manifest, or the rotation-0 checksums (bare hex) whose rotated rendition for the device is not ready.
/// </summary>
public sealed record ManifestOutcome(BuiltManifest? Manifest, IReadOnlyList<string> Missing);

// The wire shapes of sync-protocol.md §6.1. Properties are written in declaration order, so the order
// here is the format. Nothing in them is free text: ids, checksums, MIME types, numbers, the fit enum
// and a colour that the database checks (security.md MEDIA-5).
public sealed record ManifestDocument(
    int SchemaVersion,
    Guid DeploymentId,
    int DeploymentVersion,
    Guid CampaignId,
    string CreatedAt,
    ManifestDisplay Display,
    ManifestFallback? Fallback,
    IReadOnlyList<ManifestItem> Items);

public sealed record ManifestDisplay(int Rotation, int Width, int Height);

public sealed record ManifestFallback(string Checksum, string MimeType, long SizeBytes);

public sealed record ManifestItem(
    Guid Id,
    Guid AdvertisementId,
    string Type,
    ManifestAsset Asset,
    int? DurationSeconds,
    Fit Fit,
    string Background);

public sealed record ManifestAsset(
    string Checksum,
    string MimeType,
    long SizeBytes,
    int Width,
    int Height,
    int? DurationMs,
    string Rendition);

/// <summary>
/// Combines a deployment's snapshot with one device's display into the manifest that device is served
/// (database-schema.md §2.6.1, sync-protocol.md §6). A pure function: the same input gives the same
/// bytes, so devices with the same display share one manifest row, and a display change that lands on
/// the same bytes changes nothing. The API's deploy and the worker's resolver both call it.
/// </summary>
public static class ManifestBuilder
{
    public const int SchemaVersion = 1;

    /// <summary>System.Text.Json, declaration order, no indentation, nulls included (sync-protocol.md §6.2).</summary>
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    /// <param name="rotatedFile">
    /// For a rotated display (90, 180, 270): the ready rotated rendition of a rotation-0 checksum, or
    /// null. Not called for rotation 0, whose manifest names the snapshot's files.
    /// </param>
    public static ManifestOutcome Build(
        Deployment deployment,
        DeploymentSnapshot snapshot,
        DisplayTarget display,
        Func<string, RotatedFile?> rotatedFile)
    {
        var missing = new List<string>();
        var rotated = display.Rotation != 0;

        // The file of a rotation-0 rendition for this display, or null (and noted) when its rotated one is not ready.
        (string Checksum, long Size, int Width, int Height)? Resolve(string checksum, long size, int width, int height)
        {
            if (!rotated)
            {
                return (checksum, size, width, height);
            }

            if (rotatedFile(checksum) is not { } file)
            {
                if (!missing.Contains(checksum))
                {
                    missing.Add(checksum);
                }

                return null;
            }

            // The rendition's own size when the worker recorded it; else the base turned by the angle.
            var swap = display.Rotation != 180;
            return (file.Checksum, file.SizeBytes, file.Width ?? (swap ? height : width), file.Height ?? (swap ? width : height));
        }

        ManifestFallback? fallback = null;
        if (snapshot.Fallback is { } f && Resolve(f.Checksum, f.SizeBytes, 0, 0) is { } fallbackFile)
        {
            fallback = new ManifestFallback(Prefixed(fallbackFile.Checksum), f.MimeType, fallbackFile.Size);
        }

        var items = new List<ManifestItem>(snapshot.Items.Count);
        foreach (var item in snapshot.Items)
        {
            var a = item.Asset;
            if (Resolve(a.Checksum, a.SizeBytes, a.Width, a.Height) is not { } file)
            {
                continue;
            }

            items.Add(new ManifestItem(
                item.Id,
                item.AdvertisementId,
                item.Type,
                new ManifestAsset(Prefixed(file.Checksum), a.MimeType, file.Size, file.Width, file.Height, a.DurationMs, a.Rendition),
                item.DurationSeconds,
                item.Fit ?? display.DefaultFit ?? snapshot.Defaults.Fit,
                item.Background ?? snapshot.Defaults.Background));
        }

        if (missing.Count > 0)
        {
            return new ManifestOutcome(null, missing);
        }

        var document = new ManifestDocument(
            SchemaVersion,
            deployment.Id,
            deployment.Version,
            deployment.CampaignId,
            Millis(deployment.CreatedAt),
            new ManifestDisplay(display.Rotation, display.Width, display.Height),
            fallback,
            items);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, Options);
        var totalBytes = items.Select(i => (i.Asset.Checksum, i.Asset.SizeBytes))
            .Concat(fallback is null ? [] : [(fallback.Checksum, fallback.SizeBytes)])
            .DistinctBy(file => file.Checksum)
            .Sum(file => file.SizeBytes);
        return new ManifestOutcome(
            new BuiltManifest(Encoding.UTF8.GetString(bytes), Convert.ToHexStringLower(SHA256.HashData(bytes)), totalBytes),
            []);
    }

    private static string Prefixed(string hex) => "sha256:" + hex;

    /// <summary><c>2026-11-15T10:00:00.000Z</c>: the instant cut to milliseconds, so a re-resolution from the stored row repeats it.</summary>
    private static string Millis(DateTimeOffset instant)
    {
        var utc = instant.UtcDateTime;
        return new DateTime(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc)
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    }
}
