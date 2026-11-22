using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Core.Advertisements;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Playlists;

namespace Signora.Api.Playlists;

/// <summary>
/// Playlists in the management API (api-spec.md §4.5): an ordered list of advertisements, replaced
/// as a whole by <c>PUT</c>. Tenant isolation comes from the query filters; advertisement IDs of a
/// request are resolved through them too, so another organization's is simply not found
/// (database-schema.md §3).
/// </summary>
internal static class PlaylistEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static RouteGroupBuilder MapPlaylistEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/playlists", ListAsync);
        api.MapPost("/playlists", CreateAsync).RequireMinimumRole(Role.Editor);
        api.MapGet("/playlists/{id:guid}", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapPut("/playlists/{id:guid}", ReplaceAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status428PreconditionRequired);
        api.MapDelete("/playlists/{id:guid}", DeleteAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        return api;
    }

    /// <summary>Sorted by name, then id.</summary>
    private static async Task<Results<Ok<PlaylistList>, ValidationProblem>> ListAsync(
        SignoraDbContext db,
        CancellationToken ct,
        int? limit = null,
        string? cursor = null)
    {
        var errors = new Dictionary<string, string[]>();
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"Must be between 1 and {MaxLimit}."];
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

        var query = db.Playlists.AsNoTracking();
        if (after is not null)
        {
            query = query.Where(p => string.Compare(p.Name, after.Name) > 0
                || (p.Name == after.Name && p.Id.CompareTo(after.Id) > 0));
        }

        var rows = await query.OrderBy(p => p.Name).ThenBy(p => p.Id).Take(size + 1).ToListAsync(ct);
        var page = rows.Take(size).ToList();
        var items = await LoadItemsAsync(db, [.. page.Select(p => p.Id)], ct);
        var next = rows.Count > size ? new NameCursor(page[^1].Name, page[^1].Id).Encode() : null;
        return TypedResults.Ok(new PlaylistList(
            [.. page.Select(p =>
            {
                var own = items.GetValueOrDefault(p.Id) ?? [];
                return new PlaylistListItem(p.Id, p.Name, own.Count, own.Sum(i => i.EffectiveDurationSeconds ?? 0), p.CreatedAt, p.UpdatedAt);
            })],
            next));
    }

    private static async Task<Results<Created<PlaylistDetail>, ValidationProblem>> CreateAsync(
        PlaylistRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var playlist = new Playlist { Name = "", CreatedBy = UserId(http) };
        ApplyName(request, playlist, errors);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var resolved = await ResolveItemsAsync(db, request, existing: null, errors, ct);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        db.Playlists.Add(playlist);
        for (var position = 0; position < resolved.Count; position++)
        {
            db.PlaylistItems.Add(new PlaylistItem
            {
                PlaylistId = playlist.Id,
                AdvertisementId = resolved[position].AdvertisementId,
                Position = position,
                DurationSecondsOverride = resolved[position].Override,
            });
        }

        audit.Record("playlist.created", playlist, new Dictionary<string, object?>
        {
            ["name"] = playlist.Name,
            ["itemCount"] = resolved.Count,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var detail = await DetailAsync(db, playlist, ct);
        ETags.Set(http, playlist.Version);
        return TypedResults.Created($"/api/v1/playlists/{playlist.Id}", detail);
    }

    private static async Task<Results<Ok<PlaylistDetail>, ProblemHttpResult>> GetAsync(
        Guid id,
        SignoraDbContext db,
        HttpContext http,
        CancellationToken ct)
    {
        var playlist = await db.Playlists.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, ct);
        if (playlist is null)
        {
            return NotFound();
        }

        ETags.Set(http, playlist.Version);
        return TypedResults.Ok(await DetailAsync(db, playlist, ct));
    }

    /// <summary>
    /// Replaces the name and the whole item list in one transaction, positions rewritten from 0
    /// (database-schema.md §2.5). <c>If-Match</c> is required. The playlist row is locked first, so
    /// the version checked is the one written over and a concurrent delete waits for this commit.
    /// </summary>
    private static async Task<Results<Ok<PlaylistDetail>, ValidationProblem, ProblemHttpResult>> ReplaceAsync(
        Guid id,
        PlaylistRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var playlist = await LockAsync(db, id, ct);
        if (playlist is null)
        {
            return NotFound();
        }

        if (http.Request.Headers.IfMatch.Count == 0)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status428PreconditionRequired,
                detail: "Send the playlist's ETag in If-Match.");
        }

        if (!ETags.IfMatchAllows(http, playlist.Version))
        {
            return PreconditionFailed();
        }

        var errors = new Dictionary<string, string[]>();
        var oldName = playlist.Name;
        ApplyName(request, playlist, errors);

        var existing = await db.PlaylistItems.Where(i => i.PlaylistId == id).ToDictionaryAsync(i => i.Id, ct);
        var resolved = await ResolveItemsAsync(db, request, existing, errors, ct);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var kept = resolved.Where(r => r.ItemId is not null).Select(r => r.ItemId!.Value).ToHashSet();
        foreach (var gone in existing.Values.Where(i => !kept.Contains(i.Id)))
        {
            db.PlaylistItems.Remove(gone);
        }

        for (var position = 0; position < resolved.Count; position++)
        {
            var r = resolved[position];
            if (r.ItemId is { } itemId)
            {
                var item = existing[itemId];
                item.AdvertisementId = r.AdvertisementId;
                item.Position = position;
                item.DurationSecondsOverride = r.Override;
            }
            else
            {
                db.PlaylistItems.Add(new PlaylistItem
                {
                    PlaylistId = id,
                    AdvertisementId = r.AdvertisementId,
                    Position = position,
                    DurationSecondsOverride = r.Override,
                });
            }
        }

        // Items changing alone would leave the playlist row untouched, and with it xmin, the ETag.
        db.Entry(playlist).Property(p => p.UpdatedAt).IsModified = true;
        audit.Record("playlist.updated", playlist, new Dictionary<string, object?>
        {
            ["itemCount"] = resolved.Count,
            ["nameChanged"] = oldName != playlist.Name,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        ETags.Set(http, playlist.Version);
        return TypedResults.Ok(await DetailAsync(db, playlist, ct));
    }

    /// <summary>
    /// Hard delete; its items go with it. <c>409 in_use</c> while a campaign uses it (database-schema.md
    /// §4.2). The row is locked first, and whatever starts referencing a playlist share-locks it, so a
    /// campaign created at the same time either commits before the check or finds the playlist gone.
    /// Honors <c>If-Match</c> when sent.
    /// </summary>
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var playlist = await LockAsync(db, id, ct);
        if (playlist is null)
        {
            return NotFound();
        }

        if (!ETags.IfMatchAllows(http, playlist.Version))
        {
            return PreconditionFailed();
        }

        var campaigns = await db.Campaigns.AsNoTracking().Where(c => c.PlaylistId == id)
            .OrderBy(c => c.Id).Select(c => c.Id).ToListAsync(ct);
        if (campaigns.Count > 0)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                detail: campaigns.Count == 1 ? "The playlist is used by 1 campaign." : $"The playlist is used by {campaigns.Count} campaigns.",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "in_use",
                    ["references"] = campaigns.Select(c => new { type = "campaign", id = c }).ToList(),
                });
        }

        db.Playlists.Remove(playlist);
        audit.Record("playlist.deleted", playlist, new Dictionary<string, object?> { ["name"] = playlist.Name });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// The playlist, tracked and locked until the transaction ends. The tenant filter applies only
    /// outside the raw SQL (EF wraps it in a subquery, so the lock would come first), so the SQL
    /// repeats it. xmin is a system column, so * leaves it out.
    /// </summary>
    private static Task<Playlist?> LockAsync(SignoraDbContext db, Guid id, CancellationToken ct)
    {
        var organizationId = db.Tenant.OrganizationId;
        return db.Playlists
            .FromSql($"""
                SELECT *, xmin FROM playlist
                WHERE id = {id} AND organization_id = {organizationId}
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>The validated name, trimmed. Characters as PostgreSQL's length() counts them: code points.</summary>
    private static void ApplyName(PlaylistRequest request, Playlist playlist, Dictionary<string, string[]> errors)
    {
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
            playlist.Name = name;
        }
    }

    private sealed record ResolvedItem(Guid? ItemId, Guid AdvertisementId, int? Override);

    /// <summary>
    /// Validates the items of <paramref name="request"/> and share-locks their advertisements until
    /// the transaction ends, so a concurrent advertisement delete (which locks the row and then looks
    /// for playlist items) either sees the new item or finds the advertisement gone here
    /// (database-schema.md §4.2). Locks go in id order, so two playlists cannot deadlock. An
    /// advertisement of another organization is the same error as an unknown one. Problems are added
    /// to <paramref name="errors"/>, keyed <c>items[i].field</c>.
    /// </summary>
    /// <param name="existing">The playlist's current items by ID; null for a new playlist, whose items take no ID.</param>
    private static async Task<List<ResolvedItem>> ResolveItemsAsync(
        SignoraDbContext db,
        PlaylistRequest request,
        Dictionary<Guid, PlaylistItem>? existing,
        Dictionary<string, string[]> errors,
        CancellationToken ct)
    {
        var resolved = new List<ResolvedItem>();
        if (request.Items is not { } items)
        {
            errors["items"] = ["Required."];
            return resolved;
        }

        var usedIds = new HashSet<Guid>();
        var requested = new List<(int Index, Guid AdvertisementId, int? Override)>();
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is not { } item)
            {
                errors[$"items[{i}]"] = ["Required."];
                continue;
            }

            Guid? itemId = null;
            if (item.Id is { } id)
            {
                if (existing is null || !existing.ContainsKey(id))
                {
                    errors[$"items[{i}].id"] = ["Not an item of this playlist."];
                }
                else if (!usedIds.Add(id))
                {
                    errors[$"items[{i}].id"] = ["Listed twice."];
                }
                else
                {
                    itemId = id;
                }
            }

            if (item.DurationSecondsOverride is < 1 or > 3600)
            {
                errors[$"items[{i}].durationSecondsOverride"] = ["Between 1 and 3600 seconds."];
            }

            if (item.AdvertisementId is not { } advertisementId || advertisementId == Guid.Empty)
            {
                errors[$"items[{i}].advertisementId"] = ["Required."];
                continue;
            }

            requested.Add((i, advertisementId, item.DurationSecondsOverride));
            resolved.Add(new ResolvedItem(itemId, advertisementId, item.DurationSecondsOverride));
        }

        if (requested.Count == 0)
        {
            return resolved;
        }

        // The tenant filter applies on top of the raw SQL, but only outside it, so the SQL repeats it:
        // only a row this request may see is locked.
        var organizationId = db.Tenant.OrganizationId;
        var ids = requested.Select(r => r.AdvertisementId).Distinct().Order().ToArray();
        var advertisements = await db.Advertisements
            .FromSql($"""
                SELECT *, xmin FROM advertisement
                WHERE id = ANY({ids}) AND organization_id = {organizationId}
                ORDER BY id
                FOR SHARE
                """)
            .AsNoTracking()
            .ToDictionaryAsync(a => a.Id, ct);
        var mediaIds = advertisements.Values.Select(a => a.MediaAssetId).Distinct().ToArray();
        var kinds = await db.MediaAssets.AsNoTracking().Where(m => mediaIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Kind, ct);

        foreach (var (index, advertisementId, durationOverride) in requested)
        {
            if (!advertisements.TryGetValue(advertisementId, out var advertisement))
            {
                errors[$"items[{index}].advertisementId"] = ["No such advertisement."];
            }
            else if (durationOverride is not null && kinds.GetValueOrDefault(advertisement.MediaAssetId) == MediaKind.Video
                && !errors.ContainsKey($"items[{index}].durationSecondsOverride"))
            {
                errors[$"items[{index}].durationSecondsOverride"] = ["Not allowed on a video: it plays to completion."];
            }
        }

        return resolved;
    }

    private sealed record ItemRow(
        Guid Id,
        int Position,
        Advertisement Advertisement,
        MediaKind Kind,
        int? Override,
        int? EffectiveDurationSeconds);

    /// <summary>The items of the playlists in <paramref name="playlistIds"/>, in position order.</summary>
    private static async Task<Dictionary<Guid, List<ItemRow>>> LoadItemsAsync(
        SignoraDbContext db, Guid[] playlistIds, CancellationToken ct)
    {
        var rows = await db.PlaylistItems.AsNoTracking()
            .Where(i => playlistIds.Contains(i.PlaylistId))
            .Join(db.Advertisements.AsNoTracking(), i => i.AdvertisementId, a => a.Id, (i, a) => new { Item = i, Ad = a })
            .Join(db.MediaAssets.AsNoTracking(), r => r.Ad.MediaAssetId, m => m.Id, (r, m) => new { r.Item, r.Ad, Media = m })
            .OrderBy(r => r.Item.Position)
            .ToListAsync(ct);

        // A video plays its rendition, so its length is the rendition's (the original's is only the fallback).
        var videoIds = rows.Where(r => r.Media.Kind == MediaKind.Video).Select(r => r.Media.Id).Distinct().ToArray();
        var renditionMs = await db.MediaRenditions.AsNoTracking()
            .Where(r => videoIds.Contains(r.MediaAssetId) && r.Profile == RenditionProfile.H264_1080p30)
            .ToDictionaryAsync(r => r.MediaAssetId, r => r.DurationMs, ct);

        var result = new Dictionary<Guid, List<ItemRow>>();
        foreach (var r in rows)
        {
            int? effective;
            if (r.Media.Kind == MediaKind.Image)
            {
                effective = r.Item.DurationSecondsOverride ?? r.Ad.DurationSeconds;
            }
            else
            {
                effective = (renditionMs.GetValueOrDefault(r.Media.Id) ?? r.Media.DurationMs) is { } ms ? (ms + 999) / 1000 : null;
            }

            if (!result.TryGetValue(r.Item.PlaylistId, out var list))
            {
                result[r.Item.PlaylistId] = list = [];
            }

            list.Add(new ItemRow(r.Item.Id, r.Item.Position, r.Ad, r.Media.Kind, r.Item.DurationSecondsOverride, effective));
        }

        return result;
    }

    private static async Task<PlaylistDetail> DetailAsync(SignoraDbContext db, Playlist playlist, CancellationToken ct)
    {
        var rows = (await LoadItemsAsync(db, [playlist.Id], ct)).GetValueOrDefault(playlist.Id) ?? [];
        var campaigns = await db.Campaigns.AsNoTracking().Where(c => c.PlaylistId == playlist.Id)
            .OrderBy(c => c.Name).ThenBy(c => c.Id).Select(c => new CampaignReference(c.Id, c.Name)).ToListAsync(ct);

        return new PlaylistDetail(
            playlist.Id,
            playlist.Name,
            [.. rows.Select(r => new PlaylistItemDetail(
                r.Id,
                r.Position,
                new PlaylistItemAdvertisement(r.Advertisement.Id, r.Advertisement.Name, r.Kind, r.Advertisement.Enabled),
                r.Override,
                r.EffectiveDurationSeconds))],
            rows.Sum(r => r.EffectiveDurationSeconds ?? 0),
            [.. rows.Where(r => !r.Advertisement.Enabled).Select(r => new PlaylistWarning("advertisement_disabled", r.Id))],
            campaigns,
            playlist.CreatedAt,
            playlist.UpdatedAt);
    }

    private static Guid UserId(HttpContext http) => Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value);

    private static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult PreconditionFailed() => TypedResults.Problem(statusCode: StatusCodes.Status412PreconditionFailed);
}
