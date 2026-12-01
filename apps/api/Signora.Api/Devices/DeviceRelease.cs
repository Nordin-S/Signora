using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Releases;
using Signora.Core.Storage;

namespace Signora.Api.Devices;

/// <summary>
/// <c>GET /device/v1/release</c> (api-spec.md §8.7, sync-protocol.md §12 step 1): the current signed
/// player release, with a presigned GET for the bundle. The release is global, so there is no
/// tenant to check; the device token is what lets the request in. The agent verifies the checksum and
/// the signature itself (security.md REL-1), so nothing here is trusted by the device.
/// </summary>
internal static class DeviceRelease
{
    /// <summary>The lifetime of a bundle URL (MEDIA-2; blueprint principle 2).</summary>
    public static readonly TimeSpan UrlLifetime = TimeSpan.FromMinutes(15);

    public static RouteGroupBuilder MapDeviceReleaseEndpoint(this RouteGroupBuilder device)
    {
        device.MapGet("/release", GetAsync);
        return device;
    }

    private static async Task<Results<Ok<DeviceReleaseResponse>, NoContent>> GetAsync(
        SignoraDbContext db, ObjectStorage storage, HttpContext http, CancellationToken ct)
    {
        var release = await db.PlayerReleases.AsNoTracking().SingleOrDefaultAsync(r => r.Status == PlayerReleaseStatus.Current, ct);
        if (release is null)
        {
            return TypedResults.NoContent();
        }

        var url = await storage.PresignGetAsync(release.StorageKey, UrlLifetime);
        // The URL is a credential: nothing between here and the device may keep it.
        http.Response.Headers.CacheControl = "no-store, no-transform";
        return TypedResults.Ok(new DeviceReleaseResponse(
            release.Version,
            release.Sha256,
            release.SizeBytes,
            release.Signature,
            release.SigningKeyId,
            url.Url.AbsoluteUri,
            url.ExpiresAt.ToUniversalTime()));
    }
}

internal sealed record DeviceReleaseResponse(
    string Version,
    string Sha256,
    long SizeBytes,
    string Signature,
    string SigningKeyId,
    string Url,
    DateTimeOffset UrlExpiresAt);
