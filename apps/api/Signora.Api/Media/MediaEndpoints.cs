using System.Buffers.Text;
using System.Text.Json;
using Hangfire;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Media;
using Signora.Core.Organizations;
using Signora.Core.Storage;

namespace Signora.Api.Media;

/// <summary>
/// The media library (api-spec.md §4.3): uploads go from the browser straight to object storage
/// with a presigned PUT, never through the API; the worker turns the original into a rendition.
/// Tenant isolation comes from the query filters alone, and deleted assets are hidden by the
/// soft-delete filter (database-schema.md §3, §4.2).
/// </summary>
internal static partial class MediaEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxNameLength = 255;

    /// <summary>Long enough for 2 GB on a slow link (infrastructure.md §6).</summary>
    public static readonly TimeSpan UploadLifetime = TimeSpan.FromHours(1);

    /// <summary>Thumbnails and previews (infrastructure.md §6).</summary>
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    /// <summary>The allowed originals and their kind (database-schema.md §2.4).</summary>
    private static readonly Dictionary<string, MediaKind> MimeTypes = new(StringComparer.Ordinal)
    {
        ["image/jpeg"] = MediaKind.Image,
        ["image/png"] = MediaKind.Image,
        ["image/webp"] = MediaKind.Image,
        ["video/mp4"] = MediaKind.Video,
        ["video/quicktime"] = MediaKind.Video,
    };

    public static RouteGroupBuilder MapMediaEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/media/uploads", StartUploadAsync).RequireMinimumRole(Role.Editor);
        api.MapPost("/media/{id:guid}/complete", CompleteAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        api.MapGet("/media", ListAsync);
        api.MapGet("/media/{id:guid}", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapPatch("/media/{id:guid}", UpdateAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        api.MapDelete("/media/{id:guid}", DeleteAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        api.MapPost("/media/{id:guid}/reprocess", ReprocessAsync).RequireMinimumRole(Role.Editor)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        api.MapGet("/media/{id:guid}/thumbnail", ThumbnailAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapGet("/media/{id:guid}/preview", PreviewAsync).ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    /// <summary>
    /// Creates the asset (<c>uploading</c>) and presigns a PUT of its original. Nothing is audited
    /// yet: <c>media.uploaded</c> is recorded by <see cref="CompleteAsync"/>, once the file is there.
    /// </summary>
    private static async Task<Results<Created<StartUploadResponse>, ValidationProblem, ProblemHttpResult>> StartUploadAsync(
        StartUploadRequest request,
        SignoraDbContext db,
        ObjectStorage storage,
        IOptions<MediaSettings> settings,
        HttpContext http,
        CancellationToken ct)
    {
        var filename = request.Filename?.Trim();
        if (NameError(filename) is { } filenameError)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["filename"] = [filenameError] });
        }

        if (request.SizeBytes < 1)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["sizeBytes"] = ["Must be positive."] });
        }

        if (request.MimeType is null || !MimeTypes.TryGetValue(request.MimeType, out var kind))
        {
            return Problem(
                StatusCodes.Status400BadRequest,
                "unsupported_media_type",
                "Upload a JPEG, PNG or WebP image, or an MP4 or MOV video.");
        }

        var max = settings.Value.MaxUploadBytes;
        if (request.SizeBytes > max)
        {
            return Problem(
                StatusCodes.Status400BadRequest,
                "file_too_large",
                $"The file is larger than the limit of {max} bytes.",
                new Dictionary<string, object?> { ["limit"] = max });
        }

        var organizationId = db.Tenant.OrganizationId!.Value;
        var asset = new MediaAsset
        {
            Kind = kind,
            Name = filename!,
            OriginalFilename = filename!,
            MimeType = request.MimeType,
            SizeBytes = request.SizeBytes,
            StorageKey = "",
            UploadedBy = UserId(http),
        };
        asset.StorageKey = $"originals/{organizationId}/{asset.Id}";
        db.MediaAssets.Add(asset);
        await db.SaveChangesAsync(ct);

        var put = await storage.PresignPutAsync(asset.StorageKey, asset.MimeType, UploadLifetime);
        var upload = new UploadTarget(
            "PUT",
            put.Url,
            new Dictionary<string, string> { ["Content-Type"] = asset.MimeType },
            put.ExpiresAt);
        var detail = (await FindAsync(db, asset.Id, ct))!;
        return TypedResults.Created($"/api/v1/media/{asset.Id}", new StartUploadResponse(detail, upload));
    }

    /// <summary>
    /// Checks that the original is there with the declared size (security.md MEDIA-6), sets
    /// <c>processing</c> and enqueues the pipeline. A wrong size deletes the object, so the browser
    /// uploads it again. Completing an asset that is past <c>uploading</c> changes nothing, so a
    /// retried call is harmless. The status moves under a row lock, so of concurrent completes one
    /// moves it and enqueues, and every one answers with the asset past <c>uploading</c>.
    /// </summary>
    private static async Task<Results<Ok<MediaAssetDetail>, ProblemHttpResult>> CompleteAsync(
        Guid id,
        SignoraDbContext db,
        ObjectStorage storage,
        IBackgroundJobClient jobs,
        AuditTrail audit,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var found = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (found is null)
        {
            return NotFound();
        }

        if (found.Status == MediaAssetStatus.Uploading)
        {
            // Outside the lock: a HEAD is a network call.
            var size = await storage.GetSizeAsync(found.StorageKey, ct);
            if (size is null)
            {
                return UploadIncomplete("The file has not been uploaded.");
            }

            if (size != found.SizeBytes)
            {
                await storage.DeleteAsync(found.StorageKey, ct);
                return UploadIncomplete($"The uploaded file has {size} bytes, not the {found.SizeBytes} declared. Upload it again.");
            }

            MediaAsset? moved = null;
            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                var asset = await LockAsync(db, id, ct);
                if (asset is null)
                {
                    return NotFound();
                }

                if (asset.Status == MediaAssetStatus.Uploading)
                {
                    asset.Status = MediaAssetStatus.Processing;
                    audit.Record("media.uploaded", asset, new Dictionary<string, object?>
                    {
                        ["name"] = asset.Name,
                        ["mimeType"] = asset.MimeType,
                        ["sizeBytes"] = asset.SizeBytes,
                    });
                    await db.SaveChangesAsync(ct);
                    moved = asset;
                }

                await transaction.CommitAsync(ct);
            }

            if (moved is not null)
            {
                Enqueue(jobs, moved, loggers);
            }
        }

        return await FindAsync(db, id, ct) is { } detail ? TypedResults.Ok(detail) : NotFound();
    }

    /// <summary>Newest first. <c>q</c> matches the name (case-insensitive substring).</summary>
    private static async Task<Results<Ok<MediaList>, ValidationProblem>> ListAsync(
        SignoraDbContext db,
        CancellationToken ct,
        string? q = null,
        string? kind = null,
        string? status = null,
        int? limit = null,
        string? cursor = null)
    {
        var errors = new Dictionary<string, string[]>();
        var kindFilter = ParseEnum<MediaKind>(kind, "kind", errors);
        var statusFilter = ParseEnum<MediaAssetStatus>(status, "status", errors);
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"Must be between 1 and {MaxLimit}."];
        }

        // PostgreSQL text cannot hold \0; the other control characters match no name.
        if (q is not null && q.Any(char.IsControl))
        {
            errors["q"] = ["No control characters."];
        }

        var after = cursor is null ? null : ListCursor.Parse(cursor);
        if (cursor is not null && after is null)
        {
            errors["cursor"] = ["Not a cursor from this list."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var query = db.MediaAssets.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + LikePattern.Escape(q.Trim()) + "%";
            query = query.Where(a => EF.Functions.ILike(a.Name, pattern, @"\"));
        }

        if (kindFilter is { } k)
        {
            query = query.Where(a => a.Kind == k);
        }

        if (statusFilter is { } s)
        {
            query = query.Where(a => a.Status == s);
        }

        if (after is not null)
        {
            query = query.Where(a => a.CreatedAt < after.CreatedAt
                || (a.CreatedAt == after.CreatedAt && a.Id.CompareTo(after.Id) < 0));
        }

        var rows = await query.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(size + 1).ToListAsync(ct);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? new ListCursor(page[^1].CreatedAt, page[^1].Id).Encode() : null;
        return TypedResults.Ok(new MediaList(await DetailsAsync(db, page, ct), next));
    }

    private static async Task<Results<Ok<MediaAssetDetail>, ProblemHttpResult>> GetAsync(
        Guid id, SignoraDbContext db, HttpContext http, CancellationToken ct)
    {
        var asset = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (asset is null)
        {
            return NotFound();
        }

        ETags.Set(http, asset.Version);
        return TypedResults.Ok((await DetailsAsync(db, [asset], ct))[0]);
    }

    /// <summary>Renames the asset; honors <c>If-Match</c> when sent (api-spec.md §2).</summary>
    private static async Task<Results<Ok<MediaAssetDetail>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateMediaRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        var asset = await db.MediaAssets.SingleOrDefaultAsync(a => a.Id == id, ct);
        if (asset is null)
        {
            return NotFound();
        }

        if (!ETags.IfMatchAllows(http, asset.Version))
        {
            return PreconditionFailed();
        }

        var name = request.Name?.Trim();
        if (NameError(name) is { } nameError)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["name"] = [nameError] });
        }

        asset.Name = name!;
        if (db.ChangeTracker.HasChanges())
        {
            audit.Record("media.updated", asset);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return PreconditionFailed();
            }
        }

        var current = await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct);
        if (current is null)
        {
            return NotFound();
        }

        ETags.Set(http, current.Version);
        return TypedResults.Ok((await DetailsAsync(db, [current], ct))[0]);
    }

    /// <summary>
    /// Soft delete (database-schema.md §4.2): refused while an advertisement uses the asset or it is
    /// the organization's fallback. The objects stay until the purge job finds them unreferenced (§4.3).
    /// The asset is locked first, so an advertisement or fallback that takes it concurrently (both
    /// share-lock it) either commits before the check or no longer finds it. Honors <c>If-Match</c>.
    /// </summary>
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        HttpContext http,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var asset = await LockAsync(db, id, ct);
        if (asset is null)
        {
            return NotFound();
        }

        if (!ETags.IfMatchAllows(http, asset.Version))
        {
            return PreconditionFailed();
        }

        var advertisements = await db.Advertisements.Where(a => a.MediaAssetId == id)
            .OrderBy(a => a.Id).Select(a => a.Id).ToListAsync(ct);
        if (advertisements.Count > 0)
        {
            return Problem(
                StatusCodes.Status409Conflict,
                "in_use",
                advertisements.Count == 1 ? "The asset is used by 1 advertisement." : $"The asset is used by {advertisements.Count} advertisements.",
                new Dictionary<string, object?>
                {
                    ["references"] = advertisements.Select(a => new { type = "advertisement", id = a }).ToList(),
                });
        }

        if (await db.CurrentOrganization.AnyAsync(o => o.FallbackAssetId == id, ct))
        {
            return Problem(
                StatusCodes.Status409Conflict,
                "in_use",
                "The asset is the organization's fallback screen.",
                new Dictionary<string, object?>
                {
                    ["references"] = new[] { new { type = "organization", id = db.Tenant.OrganizationId } },
                });
        }

        asset.DeletedAt = time.GetUtcNow();
        audit.Record("media.deleted", asset, new Dictionary<string, object?> { ["name"] = asset.Name });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Runs the pipeline again: for a failed asset, after a profile change, or for one stuck in
    /// <c>processing</c> (a lost enqueue). An asset whose upload never completed has nothing to
    /// process. Under a row lock; honors <c>If-Match</c>.
    /// </summary>
    private static async Task<Results<Ok<MediaAssetDetail>, ProblemHttpResult>> ReprocessAsync(
        Guid id,
        SignoraDbContext db,
        IBackgroundJobClient jobs,
        AuditTrail audit,
        ILoggerFactory loggers,
        HttpContext http,
        CancellationToken ct)
    {
        MediaAsset asset;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var locked = await LockAsync(db, id, ct);
            if (locked is null)
            {
                return NotFound();
            }

            if (!ETags.IfMatchAllows(http, locked.Version))
            {
                return PreconditionFailed();
            }

            if (locked.Status == MediaAssetStatus.Uploading)
            {
                return UploadIncomplete("The upload has not been completed.");
            }

            locked.Status = MediaAssetStatus.Processing;
            locked.FailureCode = null;
            locked.FailureMessage = null;
            audit.Record("media.reprocessed", locked);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            asset = locked;
        }

        Enqueue(jobs, asset, loggers);
        return await FindAsync(db, id, ct) is { } detail ? TypedResults.Ok(detail) : NotFound();
    }

    /// <summary>302 to the thumbnail (security.md MEDIA-2: a fresh 15-minute URL, never logged).</summary>
    private static async Task<Results<PresignedRedirect, ProblemHttpResult>> ThumbnailAsync(
        Guid id, SignoraDbContext db, ObjectStorage storage, CancellationToken ct)
    {
        var key = await db.MediaAssets.Where(a => a.Id == id).Select(a => a.ThumbnailKey).SingleOrDefaultAsync(ct);
        return key is null ? NotFound() : new PresignedRedirect(await storage.PresignGetAsync(key, PreviewLifetime));
    }

    /// <summary>302 to the rendition, for <c>&lt;img&gt;</c> and <c>&lt;video&gt;</c> (security.md MEDIA-2).</summary>
    private static async Task<Results<PresignedRedirect, ProblemHttpResult>> PreviewAsync(
        Guid id, SignoraDbContext db, ObjectStorage storage, CancellationToken ct)
    {
        // Through the asset, so the soft-delete filter applies.
        var key = await db.MediaAssets.Where(a => a.Id == id)
            .SelectMany(a => db.MediaRenditions.Where(r => r.MediaAssetId == a.Id).OrderBy(r => r.Profile).Select(r => r.StorageKey))
            .FirstOrDefaultAsync(ct);
        return key is null ? NotFound() : new PresignedRedirect(await storage.PresignGetAsync(key, PreviewLifetime));
    }

    /// <summary>
    /// On the <c>media</c> queue (the job's <c>[Queue]</c>), after the commit. A failed enqueue is
    /// logged and not an error to the editor: the asset stays <c>processing</c>, and
    /// <c>reprocess</c> recovers it (api-spec.md §4.3).
    /// </summary>
    private static void Enqueue(IBackgroundJobClient jobs, MediaAsset asset, ILoggerFactory loggers)
    {
        var organizationId = asset.OrganizationId;
        var assetId = asset.Id;
        try
        {
            jobs.Enqueue<ProcessMediaAsset>(job => job.RunAsync(organizationId, assetId, CancellationToken.None));
        }
        catch (Exception e)
        {
            LogEnqueueFailed(loggers.CreateLogger(typeof(MediaEndpoints)), e, assetId);
        }
    }

    [LoggerMessage(LogLevel.Error, "Enqueueing the pipeline for media asset {AssetId} failed; it stays processing until reprocessed")]
    private static partial void LogEnqueueFailed(ILogger logger, Exception exception, Guid assetId);

    /// <summary>
    /// The asset, tracked and locked until the transaction ends. The tenant and soft-delete filters
    /// apply only outside the raw SQL (EF wraps it in a subquery, so the lock comes first), so the
    /// SQL repeats both: only a row this request may see is locked. xmin is a system column, so *
    /// leaves it out.
    /// </summary>
    private static Task<MediaAsset?> LockAsync(SignoraDbContext db, Guid id, CancellationToken ct)
    {
        var organizationId = db.Tenant.OrganizationId;
        return db.MediaAssets
            .FromSql($"""
                SELECT *, xmin FROM media_asset
                WHERE id = {id} AND organization_id = {organizationId} AND deleted_at IS NULL
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(ct);
    }

    private static async Task<MediaAssetDetail?> FindAsync(SignoraDbContext db, Guid id, CancellationToken ct) =>
        await db.MediaAssets.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, ct) is { } asset
            ? (await DetailsAsync(db, [asset], ct))[0]
            : null;

    /// <summary>The assets with their renditions, rotations and usage, in three queries for any number.</summary>
    private static async Task<List<MediaAssetDetail>> DetailsAsync(SignoraDbContext db, List<MediaAsset> assets, CancellationToken ct)
    {
        var ids = assets.Select(a => a.Id).ToList();
        var renditions = await db.MediaRenditions.AsNoTracking()
            .Where(r => ids.Contains(r.MediaAssetId))
            .OrderBy(r => r.Profile)
            .ToListAsync(ct);
        var checksums = renditions.Select(r => r.ChecksumSha256).Distinct().ToList();
        var rotations = await db.RotatedRenditions.AsNoTracking()
            .Where(r => checksums.Contains(r.BaseChecksum))
            .OrderBy(r => r.Rotation)
            .Select(r => new { r.BaseChecksum, r.Rotation, r.Status })
            .ToListAsync(ct);
        var usage = await db.Advertisements
            .Where(a => ids.Contains(a.MediaAssetId))
            .GroupBy(a => a.MediaAssetId)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Id, g => g.Count, ct);

        return [.. assets.Select(a =>
        {
            var own = renditions.Where(r => r.MediaAssetId == a.Id).ToList();
            var bases = own.Select(r => r.ChecksumSha256).ToHashSet();
            return new MediaAssetDetail(
                a.Id,
                a.Name,
                a.Kind,
                a.MimeType,
                a.SizeBytes,
                a.Width,
                a.Height,
                a.DurationMs,
                a.Status,
                a.FailureCode is { } code ? new MediaFailure(code, a.FailureMessage) : null,
                [.. own.Select(r => new MediaRenditionInfo(
                    r.Profile, "sha256:" + r.ChecksumSha256, r.SizeBytes, r.MimeType, r.Width, r.Height, r.DurationMs))],
                [.. rotations.Where(r => bases.Contains(r.BaseChecksum)).Select(r => new MediaRotationInfo(r.Rotation, r.Status))],
                new MediaUsage(usage.GetValueOrDefault(a.Id)),
                a.CreatedAt,
                a.ProcessedAt);
        })];
    }

    /// <summary>
    /// As for advertisement names: length in code points (as PostgreSQL's <c>length()</c> counts),
    /// and no control characters (PostgreSQL text cannot hold \0, and no name needs a line break).
    /// </summary>
    private static string? NameError(string? name) =>
        string.IsNullOrEmpty(name) || name.EnumerateRunes().Count() > MaxNameLength
            ? $"Required, at most {MaxNameLength} characters."
            : name.Any(char.IsControl) ? "No control characters." : null;

    /// <summary>Exact snake_case values only: <see cref="Enum.TryParse{TEnum}(string, out TEnum)"/> would also take numbers.</summary>
    private static TEnum? ParseEnum<TEnum>(string? value, string field, Dictionary<string, string[]> errors)
        where TEnum : struct, Enum
    {
        if (value is null)
        {
            return null;
        }

        var names = Enum.GetValues<TEnum>().ToDictionary(v => JsonNamingPolicy.SnakeCaseLower.ConvertName(v.ToString()), v => v);
        if (names.TryGetValue(value, out var parsed))
        {
            return parsed;
        }

        errors[field] = [$"Values: {string.Join(", ", names.Keys)}."];
        return null;
    }

    private static Guid UserId(HttpContext http) => Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value);

    private static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult PreconditionFailed() => TypedResults.Problem(statusCode: StatusCodes.Status412PreconditionFailed);

    private static ProblemHttpResult UploadIncomplete(string detail) =>
        Problem(StatusCodes.Status409Conflict, "upload_incomplete", detail);

    private static ProblemHttpResult Problem(int status, string code, string detail, Dictionary<string, object?>? extensions = null)
    {
        extensions ??= [];
        extensions["code"] = code;
        return TypedResults.Problem(statusCode: status, detail: detail, extensions: extensions);
    }

    /// <summary>The opaque list cursor: the last item's sort key, <c>(createdAt, id)</c>, as base64url JSON.</summary>
    private sealed record ListCursor(DateTimeOffset CreatedAt, Guid Id)
    {
        public string Encode() => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(this));

        public static ListCursor? Parse(string cursor)
        {
            try
            {
                return JsonSerializer.Deserialize<ListCursor>(Base64Url.DecodeFromChars(cursor)) is { Id: var id } parsed && id != Guid.Empty ? parsed : null;
            }
            catch (Exception e) when (e is FormatException or JsonException)
            {
                return null;
            }
        }
    }
}

/// <summary><c>Media:*</c> (infrastructure.md §7).</summary>
internal sealed class MediaSettings
{
    public const string Section = "Media";

    /// <summary>2 GiB.</summary>
    public long MaxUploadBytes { get; set; } = 2L * 1024 * 1024 * 1024;
}
