using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Core.Deployments;

/// <summary>Why a deploy cannot go ahead (api-spec.md §4.6): <c>409 deploy_blocked</c>, or <c>blocking</c> in a preview.</summary>
/// <param name="Code">
/// <c>playlist_empty</c>, <c>advertisement_disabled</c>, <c>media_not_ready</c>, <c>rendition_missing</c>
/// (the rotation-0 file), <c>advertisement_invalid</c> (an image without a duration) or <c>no_devices</c>.
/// </param>
public sealed record DeployBlocker(string Code, Guid? AdvertisementId = null, Guid? MediaAssetId = null);

/// <summary>
/// A playlist as a deploy sees it. <see cref="Snapshot"/> is null while anything <see cref="Blocking"/>
/// remains. <see cref="TotalDurationSeconds"/> (images' durations plus videos' lengths, rounded to whole
/// seconds) counts the items that resolved, blocked or not.
/// </summary>
public sealed record SnapshotLoad(
    string PlaylistName,
    int ItemCount,
    int TotalDurationSeconds,
    IReadOnlyList<DeployBlocker> Blocking,
    DeploymentSnapshot? Snapshot);

/// <summary>
/// Step 1 of the deploy transaction (api-spec.md §4.6): the playlist, its advertisements, their
/// assets and renditions, as a snapshot (database-schema.md §2.6.1). The playlist, the advertisements
/// and the assets are read <c>FOR SHARE</c> in the lock order of database-schema.md §4.2 (playlist,
/// advertisements by id, assets by id), so inside the deploy transaction nothing they rest on can
/// change or be deleted before it commits. Outside a transaction (a preview) each lock ends with its
/// statement.
/// </summary>
public static class SnapshotLoader
{
    public static async Task<SnapshotLoad> LoadAsync(SignoraDbContext db, Guid playlistId, CancellationToken ct)
    {
        var organizationId = db.Tenant.OrganizationId;
        var playlist = await db.Playlists
            .FromSql($"SELECT *, xmin FROM playlist WHERE id = {playlistId} AND organization_id = {organizationId} FOR SHARE")
            .AsNoTracking()
            .SingleAsync(ct);
        var items = await db.PlaylistItems.AsNoTracking()
            .Where(i => i.PlaylistId == playlistId)
            .OrderBy(i => i.Position)
            .ToListAsync(ct);
        if (items.Count == 0)
        {
            return new SnapshotLoad(playlist.Name, 0, 0, [new DeployBlocker("playlist_empty")], null);
        }

        Guid[] adIds = [.. items.Select(i => i.AdvertisementId).Distinct().Order()];
        var ads = (await db.Advertisements
            .FromSql($"SELECT *, xmin FROM advertisement WHERE id = ANY({adIds}) AND organization_id = {organizationId} ORDER BY id FOR SHARE")
            .AsNoTracking()
            .ToListAsync(ct)).ToDictionary(a => a.Id);

        var organization = await db.CurrentOrganization.AsNoTracking().SingleAsync(ct);
        Guid[] assetIds = [.. ads.Values.Select(a => a.MediaAssetId).Concat(organization.FallbackAssetId is { } f ? [f] : []).Distinct().Order()];
        var assets = (await db.MediaAssets
            .FromSql($"""
                SELECT *, xmin FROM media_asset
                WHERE id = ANY({assetIds}) AND organization_id = {organizationId} AND deleted_at IS NULL
                ORDER BY id FOR SHARE
                """)
            .AsNoTracking()
            .ToListAsync(ct)).ToDictionary(a => a.Id);
        var renditions = (await db.MediaRenditions.AsNoTracking()
            .Where(r => assetIds.Contains(r.MediaAssetId))
            .ToListAsync(ct)).ToDictionary(r => (r.MediaAssetId, r.Profile));

        var blocking = new List<DeployBlocker>();
        var snapshotItems = new List<SnapshotItem>(items.Count);
        foreach (var item in items)
        {
            // The foreign key keeps the advertisement there, and the share lock keeps it.
            var ad = ads[item.AdvertisementId];
            if (!ad.Enabled)
            {
                blocking.Add(new DeployBlocker("advertisement_disabled", ad.Id));
            }

            if (!assets.TryGetValue(ad.MediaAssetId, out var asset) || asset.Status != MediaAssetStatus.Ready)
            {
                blocking.Add(new DeployBlocker("media_not_ready", ad.Id, ad.MediaAssetId));
                continue;
            }

            var profile = asset.Kind == MediaKind.Video ? RenditionProfile.H264_1080p30 : RenditionProfile.Image_1080p;
            if (!renditions.TryGetValue((asset.Id, profile), out var rendition))
            {
                blocking.Add(new DeployBlocker("rendition_missing", ad.Id, asset.Id));
                continue;
            }

            // Videos play to the end in the MVP; an override on one is ignored (database-schema.md §2.5).
            var duration = asset.Kind == MediaKind.Video ? null : item.DurationSecondsOverride ?? ad.DurationSeconds;
            if (asset.Kind == MediaKind.Image && duration is null)
            {
                blocking.Add(new DeployBlocker("advertisement_invalid", ad.Id));
                continue;
            }

            snapshotItems.Add(new SnapshotItem(
                item.Id,
                ad.Id,
                asset.Kind == MediaKind.Video ? "video" : "image",
                new SnapshotAsset(
                    rendition.ChecksumSha256,
                    rendition.MimeType,
                    rendition.SizeBytes,
                    rendition.Width,
                    rendition.Height,
                    rendition.DurationMs,
                    SnakeCaseEnumConverter<RenditionProfile>.ToText(profile)),
                duration,
                ad.Fit,
                ad.BackgroundColor));
        }

        var totalSeconds = (int)Math.Round(snapshotItems.Sum(i => i.DurationSeconds is { } s ? s * 1000L : i.Asset.DurationMs ?? 0) / 1000.0);
        if (blocking.Count > 0)
        {
            return new SnapshotLoad(playlist.Name, items.Count, totalSeconds, [.. blocking.Distinct()], null);
        }

        // A fallback that is gone or not an image with a rendition means black, as no fallback does.
        SnapshotFallback? fallback = null;
        if (organization.FallbackAssetId is { } fallbackId
            && assets.TryGetValue(fallbackId, out var fallbackAsset)
            && fallbackAsset is { Kind: MediaKind.Image, Status: MediaAssetStatus.Ready }
            && renditions.TryGetValue((fallbackId, RenditionProfile.Image_1080p), out var fallbackRendition))
        {
            fallback = new SnapshotFallback(fallbackRendition.ChecksumSha256, fallbackRendition.MimeType, fallbackRendition.SizeBytes);
        }

        var snapshot = new DeploymentSnapshot(new SnapshotDefaults(organization.DefaultFit, organization.DefaultBackgroundColor), fallback, snapshotItems);
        return new SnapshotLoad(playlist.Name, items.Count, totalSeconds, [], snapshot);
    }
}
