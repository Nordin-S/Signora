using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Api.Auth;
using Signora.Api.Errors;
using Signora.Api.Hosting;
using Signora.Core.Advertisements;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Api.Advertisements;

/// <summary>
/// Advertisements in the management API (api-spec.md §4.4): a media asset plus how it plays. Tenant
/// isolation comes from the query filters alone; the media asset ID of a request is resolved
/// through them too, so another organization's asset is simply not found (database-schema.md §3).
/// </summary>
internal static partial class AdvertisementEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static RouteGroupBuilder MapAdvertisementEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/advertisements", ListAsync);
        api.MapPost("/advertisements", CreateAsync).RequireMinimumRole(Role.Editor);
        api.MapGet("/advertisements/{id:guid}", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapPatch("/advertisements/{id:guid}", UpdateAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        api.MapDelete("/advertisements/{id:guid}", DeleteAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        return api;
    }

    /// <summary>
    /// Sorted by name, then id. <paramref name="q"/> matches the name (case-insensitive substring),
    /// <paramref name="kind"/> the media kind.
    /// </summary>
    private static async Task<Results<Ok<AdvertisementList>, ValidationProblem>> ListAsync(
        SignoraDbContext db,
        CancellationToken ct,
        string? q = null,
        string? kind = null,
        bool? enabled = null,
        int? limit = null,
        string? cursor = null)
    {
        var errors = new Dictionary<string, string[]>();
        MediaKind? mediaKind = kind switch
        {
            "image" => MediaKind.Image,
            "video" => MediaKind.Video,
            _ => null,
        };
        if (kind is not null && mediaKind is null)
        {
            errors["kind"] = ["One of image, video."];
        }

        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"Must be between 1 and {MaxLimit}."];
        }

        // PostgreSQL text cannot hold \0; the other control characters match no name.
        if (q is not null && q.Trim().Any(char.IsControl))
        {
            errors["q"] = ["No control characters."];
        }

        var after = cursor is null ? null : NameCursor.Parse(cursor);
        if (cursor is not null && after is null)
        {
            errors["cursor"] = ["Not a cursor from this list."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var query = WithMedia(db);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + LikePattern.Escape(q.Trim()) + "%";
            query = query.Where(r => EF.Functions.ILike(r.Ad.Name, pattern, @"\"));
        }

        if (mediaKind is { } k)
        {
            query = query.Where(r => r.Media.Kind == k);
        }

        if (enabled is { } e)
        {
            query = query.Where(r => r.Ad.Enabled == e);
        }

        if (after is not null)
        {
            query = query.Where(r => string.Compare(r.Ad.Name, after.Name) > 0
                || (r.Ad.Name == after.Name && r.Ad.Id.CompareTo(after.Id) > 0));
        }

        var rows = await query.OrderBy(r => r.Ad.Name).ThenBy(r => r.Ad.Id).Take(size + 1).ToListAsync(ct);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? new NameCursor(page[^1].Ad.Name, page[^1].Ad.Id).Encode() : null;
        return TypedResults.Ok(new AdvertisementList([.. page.Select(r => AdvertisementListItem.From(r.Ad, r.Media))], next));
    }

    private static async Task<Results<Created<AdvertisementDetail>, ValidationProblem>> CreateAsync(
        CreateAdvertisementRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        var ad = new Advertisement { Name = "", CreatedBy = UserId(http) };
        var update = new UpdateAdvertisementRequest
        {
            Name = request.Name,
            DurationSeconds = request.DurationSeconds,
            Fit = request.Fit,
            BackgroundColor = request.BackgroundColor,
            Enabled = request.Enabled ?? true,
        };
        var errors = new Dictionary<string, string[]>();
        Apply(update, ad, errors);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var media = await ResolveMediaAsync(db, request.MediaAssetId, errors, ct);
        if (media is not null)
        {
            ad.MediaAssetId = media.Id;
            CheckDuration(ad, media, errors);
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        db.Advertisements.Add(ad);
        audit.Record("advertisement.created", ad);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var detail = await DetailAsync(db, ad, media!, ct);
        ETags.Set(http, ad.Version);
        return TypedResults.Created($"/api/v1/advertisements/{ad.Id}", detail);
    }

    private static async Task<Results<Ok<AdvertisementDetail>, ProblemHttpResult>> GetAsync(
        Guid id,
        SignoraDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        var row = await WithMedia(db).SingleOrDefaultAsync(r => r.Ad.Id == id, ct);
        if (row is null)
        {
            return NotFound();
        }

        ETags.Set(http, row.Ad.Version);
        return TypedResults.Ok(await DetailAsync(db, row.Ad, row.Media, ct));
    }

    /// <summary>Honors <c>If-Match</c> when sent (api-spec.md §2).</summary>
    private static async Task<Results<Ok<AdvertisementDetail>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateAdvertisementRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Locked, like the delete: a playlist write share-locks the advertisement before it adds an
        // item, so the override check below cannot miss one. The tenant filter applies only outside
        // the raw SQL (EF wraps it in a subquery, so the lock would come first), so the SQL repeats it.
        var organizationId = db.Tenant.OrganizationId;
        var ad = await db.Advertisements
            .FromSql($"""
                SELECT *, xmin FROM advertisement
                WHERE id = {id} AND organization_id = {organizationId}
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(ct);
        if (ad is null)
        {
            return NotFound();
        }

        if (!ETags.IfMatchAllows(http, ad.Version))
        {
            return PreconditionFailed();
        }

        var errors = new Dictionary<string, string[]>();
        Apply(request, ad, errors);

        MediaAsset? media;
        if (request.Sent(nameof(request.MediaAssetId)) && request.MediaAssetId != ad.MediaAssetId)
        {
            media = await ResolveMediaAsync(db, request.MediaAssetId ?? Guid.Empty, errors, ct);
            if (media is not null)
            {
                ad.MediaAssetId = media.Id;
                // Playlist items may override the duration of images only (database-schema.md §2.5).
                if (media.Kind == MediaKind.Video
                    && await db.PlaylistItems.AnyAsync(i => i.AdvertisementId == id && i.DurationSecondsOverride != null, ct))
                {
                    errors["mediaAssetId"] = ["A playlist item overrides this advertisement's duration. Remove the override from the playlist items first."];
                }
            }
        }
        else
        {
            // Its asset cannot be deleted while it is referenced (database-schema.md §4.2).
            media = await db.MediaAssets.AsNoTracking().SingleAsync(m => m.Id == ad.MediaAssetId, ct);
        }

        if (media is not null)
        {
            CheckDuration(ad, media, errors);
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (db.ChangeTracker.HasChanges())
        {
            audit.Record("advertisement.updated", ad);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Changed by someone else since it was read.
                return PreconditionFailed();
            }
        }

        await transaction.CommitAsync(ct);
        ETags.Set(http, ad.Version);
        return TypedResults.Ok(await DetailAsync(db, ad, media!, ct));
    }

    /// <summary>
    /// Hard delete (database-schema.md §1). <c>409 in_use</c> while a playlist item references it
    /// (§4.2). The row is locked first, and a playlist write share-locks the advertisements it
    /// uses, so an item added at the same time either commits before the check or finds the
    /// advertisement gone. Honors <c>If-Match</c> when sent.
    /// </summary>
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The tenant filter applies only outside the raw SQL (EF wraps it in a subquery, so the lock
        // would come first), so the SQL repeats it. xmin is a system column, so * leaves it out.
        var organizationId = db.Tenant.OrganizationId;
        var ad = await db.Advertisements
            .FromSql($"""
                SELECT *, xmin FROM advertisement
                WHERE id = {id} AND organization_id = {organizationId}
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(ct);
        if (ad is null)
        {
            return NotFound();
        }

        if (!ETags.IfMatchAllows(http, ad.Version))
        {
            return PreconditionFailed();
        }

        var playlists = await db.PlaylistItems.AsNoTracking().Where(i => i.AdvertisementId == id)
            .Select(i => i.PlaylistId).Distinct().OrderBy(p => p).ToListAsync(ct);
        if (playlists.Count > 0)
        {
            return Problems.InUse(
                playlists.Count == 1 ? "The advertisement is used by 1 playlist." : $"The advertisement is used by {playlists.Count} playlists.",
                "playlist",
                playlists);
        }

        db.Advertisements.Remove(ad);
        audit.Record("advertisement.deleted", ad, new Dictionary<string, object?>
        {
            ["name"] = ad.Name,
            ["mediaAssetId"] = ad.MediaAssetId,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    private static IQueryable<AdvertisementWithMedia> WithMedia(SignoraDbContext db) =>
        db.Advertisements.AsNoTracking().Join(
            db.MediaAssets.AsNoTracking(),
            a => a.MediaAssetId,
            m => m.Id,
            (a, m) => new AdvertisementWithMedia { Ad = a, Media = m });

    /// <summary>
    /// The asset <paramref name="id"/> of this organization, if it is ready; else null with
    /// <paramref name="errors"/> filled. An asset of another organization, or a deleted one, is not
    /// found (database-schema.md §3, step 6). The row stays share-locked until the transaction ends,
    /// so a concurrent media delete waits and then finds this advertisement (§4.2).
    /// </summary>
    private static async Task<MediaAsset?> ResolveMediaAsync(
        SignoraDbContext db, Guid id, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        if (id == Guid.Empty)
        {
            errors["mediaAssetId"] = ["Required."];
            return null;
        }

        // The tenant and soft-delete filters apply on top of the raw SQL, but only outside it: EF
        // wraps it in a subquery, so the lock would be taken first. The SQL repeats both, so only a
        // row this request may see is locked. xmin is a system column, so * leaves it out.
        var organizationId = db.Tenant.OrganizationId;
        var media = await db.MediaAssets
            .FromSql($"""
                SELECT *, xmin FROM media_asset
                WHERE id = {id} AND organization_id = {organizationId} AND deleted_at IS NULL
                FOR SHARE
                """)
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (media is null)
        {
            errors["mediaAssetId"] = ["No such media asset."];
            return null;
        }

        if (media.Status != MediaAssetStatus.Ready)
        {
            errors["mediaAssetId"] = ["The media is not ready."];
            return null;
        }

        return media;
    }

    /// <summary>
    /// Validates and applies the scalar fields <paramref name="request"/> sent (database-schema.md
    /// §2.5 checks). The name is trimmed; colors are stored in lowercase.
    /// </summary>
    private static void Apply(UpdateAdvertisementRequest request, Advertisement ad, Dictionary<string, string[]> errors)
    {
        if (request.Sent(nameof(request.Name)))
        {
            // Characters as PostgreSQL's length() counts them: code points, not UTF-16 units.
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.EnumerateRunes().Count() > 200)
            {
                errors["name"] = ["Required, at most 200 characters."];
            }
            else if (name.Any(char.IsControl))
            {
                // PostgreSQL text cannot hold \0, and no name needs a tab or a line break.
                errors["name"] = ["No control characters."];
            }
            else
            {
                ad.Name = name;
            }
        }

        if (request.Sent(nameof(request.DurationSeconds)))
        {
            if (request.DurationSeconds is < 1 or > 3600)
            {
                errors["durationSeconds"] = ["Between 1 and 3600 seconds."];
            }
            else
            {
                ad.DurationSeconds = request.DurationSeconds;
            }
        }

        if (request.Sent(nameof(request.Fit)))
        {
            ad.Fit = request.Fit;
        }

        if (request.Sent(nameof(request.BackgroundColor)))
        {
            if (request.BackgroundColor is { } color && !HexColor().IsMatch(color))
            {
                errors["backgroundColor"] = ["A color as #rrggbb."];
            }
            else
            {
                ad.BackgroundColor = request.BackgroundColor?.ToLowerInvariant();
            }
        }

        if (request.Sent(nameof(request.Enabled)))
        {
            if (request.Enabled is not { } enabled)
            {
                errors["enabled"] = ["Required."];
            }
            else
            {
                ad.Enabled = enabled;
            }
        }
    }

    /// <summary>Images need a duration; videos play to completion, so they have none (MVP, database-schema.md §2.5).</summary>
    private static void CheckDuration(Advertisement ad, MediaAsset media, Dictionary<string, string[]> errors)
    {
        if (errors.ContainsKey("durationSeconds"))
        {
            return;
        }

        if (media.Kind == MediaKind.Image && ad.DurationSeconds is null)
        {
            errors["durationSeconds"] = ["Required for an image."];
        }
        else if (media.Kind == MediaKind.Video && ad.DurationSeconds is not null)
        {
            errors["durationSeconds"] = ["Must be null for a video: it plays to completion."];
        }
    }

    private static async Task<AdvertisementDetail> DetailAsync(
        SignoraDbContext db, Advertisement ad, MediaAsset media, CancellationToken ct) =>
        AdvertisementDetail.From(ad, media, await AspectWarningsAsync(db, media, ct));

    /// <summary>
    /// api-spec.md §4.4: screens whose effective orientation (sync-protocol.md §6.3, turned by the
    /// device's rotation) differs from the media's. Until deployments exist (M3) no device's desired
    /// deployment contains the ad, so every advertisement is compared like a new one: with all
    /// devices that are not revoked. Square media, or media without a size, warns about nothing.
    /// </summary>
    private static async Task<IReadOnlyList<AspectWarning>> AspectWarningsAsync(
        SignoraDbContext db, MediaAsset media, CancellationToken ct)
    {
        if (media is not { Width: int mediaWidth and > 0, Height: int mediaHeight and > 0 } || mediaWidth == mediaHeight)
        {
            return [];
        }

        var mediaPortrait = mediaHeight > mediaWidth;
        var devices = await db.Devices.AsNoTracking()
            .Where(d => d.RevokedAt == null)
            .LeftJoin(db.DeviceStates.AsNoTracking(), d => d.Id, s => s.DeviceId, (d, s) => new { Device = d, State = s })
            .ToListAsync(ct);

        return [.. devices
            .Select(r =>
            {
                var (width, height) = DisplayResolution.Effective(r.Device, r.State);
                return r.Device.Rotation is 90 or 270 ? (Width: height, Height: width) : (Width: width, Height: height);
            })
            .Where(screen => screen.Width != screen.Height && screen.Height > screen.Width != mediaPortrait)
            .GroupBy(screen => screen)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key.Width)
            .ThenBy(g => g.Key.Height)
            .Select(g => new AspectWarning(g.Count(), Describe(g.Key.Width, g.Key.Height), Describe(mediaWidth, mediaHeight)))];
    }

    private static string Describe(int width, int height) =>
        $"{width}x{height} ({(height > width ? "portrait" : "landscape")})";

    private static Guid UserId(HttpContext http) => Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value);

    private static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult PreconditionFailed() => TypedResults.Problem(statusCode: StatusCodes.Status412PreconditionFailed);

    // \z, not $: $ also matches before a final line break.
    [GeneratedRegex(@"^#[0-9a-fA-F]{6}\z")]
    private static partial Regex HexColor();

    private sealed class AdvertisementWithMedia
    {
        public required Advertisement Ad { get; init; }
        public required MediaAsset Media { get; init; }
    }
}
