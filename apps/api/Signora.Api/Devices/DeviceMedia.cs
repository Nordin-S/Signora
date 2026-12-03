using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Storage;

namespace Signora.Api.Devices;

/// <summary>
/// <c>POST /device/v1/media-urls</c> (api-spec.md §8.4, sync-protocol.md §7 step 3, decision D20): presigned
/// GET URLs for the renditions a device may fetch. The device and the tenant come from the token only
/// (security.md DEV-1). The URLs are credentials (MEDIA-2): they live in the response and nowhere else.
/// </summary>
internal static class DeviceMedia
{
    public const int MaxChecksums = 100;

    /// <summary>The lifetime of a media URL (MEDIA-2; blueprint principle 2).</summary>
    public static readonly TimeSpan UrlLifetime = TimeSpan.FromMinutes(15);

    public static RouteGroupBuilder MapDeviceMediaEndpoints(this RouteGroupBuilder device)
    {
        device.MapPost("/media-urls", MediaUrlsAsync);
        return device;
    }

    /// <summary>
    /// Allowed checksums are those of the manifests the device may read (<see cref="DeviceSync.ReadableManifestsAsync"/>:
    /// its open deployment and the deployments it reports as active or previous) plus the organization's
    /// fallback for the device's rotation. Anything else, a foreign or an unknown checksum alike, or one without
    /// a ready rendition, is <c>denied</c>, so the answer leaks nothing about what exists.
    /// </summary>
    private static async Task<Results<Ok<MediaUrlsResponse>, ValidationProblem>> MediaUrlsAsync(
        MediaUrlsRequest request, SignoraDbContext db, ObjectStorage storage, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var requested = Validate(request, errors);
        if (requested is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var manifest in await DeviceSync.ReadableManifestsAsync(db, deviceId, ct))
        {
            AddChecksums(manifest, allowed);
        }

        var rotation = await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => (int)d.Rotation).SingleAsync(ct);
        if (await CheckIn.ResolveFallbackAsync(db, rotation, ct) is { } fallback)
        {
            allowed.Add(fallback.Checksum);
        }

        var candidates = requested.Where(allowed.Contains).Select(c => c["sha256:".Length..]).ToList();
        var files = new Dictionary<string, (string Key, long SizeBytes)>(StringComparer.Ordinal);
        if (candidates.Count > 0)
        {
            // A checksum names one file within the organization; the global filter keeps the lookup in the tenant.
            foreach (var r in await db.MediaRenditions.AsNoTracking()
                .Where(r => candidates.Contains(r.ChecksumSha256))
                .Select(r => new { r.ChecksumSha256, r.StorageKey, r.SizeBytes })
                .ToListAsync(ct))
            {
                files.TryAdd(r.ChecksumSha256, (r.StorageKey, r.SizeBytes));
            }

            foreach (var r in await db.RotatedRenditions.AsNoTracking()
                .Where(r => r.Status == RotationStatus.Ready && r.ChecksumSha256 != null && candidates.Contains(r.ChecksumSha256))
                .Select(r => new { Checksum = r.ChecksumSha256!, Key = r.StorageKey!, Size = r.SizeBytes ?? 0 })
                .ToListAsync(ct))
            {
                files.TryAdd(r.Checksum, (r.Key, r.Size));
            }
        }

        var urls = new List<MediaUrl>();
        var denied = new List<string>();
        foreach (var checksum in requested)
        {
            if (allowed.Contains(checksum) && files.TryGetValue(checksum["sha256:".Length..], out var file))
            {
                var url = await storage.PresignGetAsync(file.Key, UrlLifetime);
                urls.Add(new MediaUrl(checksum, url.Url.AbsoluteUri, file.SizeBytes, url.ExpiresAt.ToUniversalTime()));
            }
            else
            {
                denied.Add(checksum);
            }
        }

        // The URLs are credentials: nothing between here and the device may keep them.
        http.Response.Headers.CacheControl = "no-store, no-transform";
        return TypedResults.Ok(new MediaUrlsResponse(urls, denied));
    }

    /// <summary>The distinct requested checksums in request order, or null with <paramref name="errors"/> filled.</summary>
    private static List<string>? Validate(MediaUrlsRequest request, Dictionary<string, string[]> errors)
    {
        if (request.Checksums is not { Count: > 0 } checksums)
        {
            errors["checksums"] = ["1 to 100 checksums."];
            return null;
        }

        if (checksums.Count > MaxChecksums)
        {
            errors["checksums"] = ["At most 100 checksums."];
            return null;
        }

        for (var i = 0; i < checksums.Count; i++)
        {
            if (checksums[i] is not { } value || !CheckIn.ChecksumPattern().IsMatch(value))
            {
                errors[$"checksums[{i}]"] = ["sha256:<64 lowercase hex>."];
            }
        }

        return errors.Count > 0 ? null : [.. checksums.Distinct(StringComparer.Ordinal).Cast<string>()];
    }

    /// <summary>Adds the asset and fallback checksums of a stored manifest.</summary>
    private static void AddChecksums(string manifestJson, HashSet<string> into)
    {
        using var document = JsonDocument.Parse(manifestJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (root.TryGetProperty("fallback", out var fallback))
        {
            AddChecksum(fallback, into);
        }

        if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("asset", out var asset))
                {
                    AddChecksum(asset, into);
                }
            }
        }
    }

    private static void AddChecksum(JsonElement holder, HashSet<string> into)
    {
        if (holder.ValueKind == JsonValueKind.Object
            && holder.TryGetProperty("checksum", out var checksum)
            && checksum.ValueKind == JsonValueKind.String
            && checksum.GetString() is { } value
            && CheckIn.ChecksumPattern().IsMatch(value))
        {
            into.Add(value);
        }
    }
}

/// <summary>api-spec.md §8.4. The list is nullable here and checked in <c>Validate</c>, so a missing one is a 400.</summary>
internal sealed class MediaUrlsRequest
{
    public List<string?>? Checksums { get; init; }
}

internal sealed record MediaUrl(string Checksum, string Url, long SizeBytes, DateTimeOffset ExpiresAt);

internal sealed record MediaUrlsResponse(List<MediaUrl> Urls, List<string> Denied);
