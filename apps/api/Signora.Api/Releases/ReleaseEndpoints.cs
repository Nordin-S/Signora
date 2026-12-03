using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Api.Media;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Releases;
using Signora.Core.Storage;

namespace Signora.Api.Releases;

/// <summary>
/// Player releases (api-spec.md §4.7), for platform admins only. The release machine builds and signs
/// the bundle offline (D28); the dashboard PUTs it straight to object storage and then publishes.
/// The server stores the signature and never signs (security.md REL-1). The table is a platform
/// table without a tenant filter, so the policy on every route is the whole access check.
/// </summary>
internal static partial class ReleaseEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    /// <summary>A sanity cap on a declared size; the bundle is a few tens of MB (player-spec.md §9).</summary>
    public const long MaxSizeBytes = 1L << 30;

    public const int MaxNotesLength = 2000;

    public const string ContentType = "application/zstd";

    /// <summary>Same as a media upload: long enough for a slow link (infrastructure.md §6).</summary>
    public static readonly TimeSpan UploadLifetime = MediaEndpoints.UploadLifetime;

    /// <summary>Serializes publishes: the key of the transaction-level advisory lock.</summary>
    private const long PublishLockKey = 0x5349_474E_5245_4C31; // "SIGNREL1"

    private const string VersionKey = "player_release_version_key";

    public static RouteGroupBuilder MapReleaseEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/system/player-releases", ListAsync).RequirePlatformAdmin();
        api.MapPost("/system/player-releases", CreateAsync).RequirePlatformAdmin()
            .ProducesProblem(StatusCodes.Status409Conflict);
        api.MapPost("/system/player-releases/{id:guid}/publish", PublishAsync).RequirePlatformAdmin()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        api.MapDelete("/system/player-releases/{id:guid}", DeleteAsync).RequirePlatformAdmin()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        return api;
    }

    /// <summary>Newest first (<c>created_at</c>, then <c>id</c>).</summary>
    private static async Task<Results<Ok<PlayerReleaseList>, ValidationProblem>> ListAsync(
        SignoraDbContext db, CancellationToken ct, int? limit = null, string? cursor = null)
    {
        var errors = new Dictionary<string, string[]>();
        var size = limit ?? DefaultLimit;
        if (size is < 1 or > MaxLimit)
        {
            errors["limit"] = [$"Must be between 1 and {MaxLimit}."];
        }

        var after = cursor is null ? null : TimeCursor.Parse(cursor);
        if (cursor is not null && after is null)
        {
            errors["cursor"] = ["Not a cursor from this list."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var query = db.PlayerReleases.AsNoTracking();
        if (after is not null)
        {
            var at = after.At;
            query = query.Where(r => r.CreatedAt < at || (r.CreatedAt == at && r.Id.CompareTo(after.Id) < 0));
        }

        var rows = await query.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(size + 1).ToListAsync(ct);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? TimeCursor.For(page[^1].CreatedAt, page[^1].Id).Encode() : null;
        return TypedResults.Ok(new PlayerReleaseList([.. page.Select(PlayerReleaseInfo.From)], next));
    }

    /// <summary>
    /// Records the release as <c>uploaded</c> and returns the presigned PUT for the bundle. The
    /// storage key is derived from the release id and version, never taken from the request. A version that exists
    /// is <c>409 version_exists</c>, whether the check or the unique index catches it.
    /// </summary>
    private static async Task<Results<Created<CreatePlayerReleaseResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreatePlayerReleaseRequest request,
        SignoraDbContext db,
        ObjectStorage storage,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var notes = Validate(request, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (await db.PlayerReleases.AnyAsync(r => r.Version == request.Version, ct))
        {
            return VersionExists();
        }

        var id = Guid.CreateVersion7();
        var release = new PlayerRelease
        {
            Id = id,
            Version = request.Version!,
            StorageKey = PlayerRelease.KeyFor(id, request.Version!),
            Sha256 = request.Sha256!,
            SizeBytes = request.SizeBytes!.Value,
            Signature = request.Signature!,
            SigningKeyId = request.SigningKeyId!,
            Notes = notes,
            CreatedBy = Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value),
        };
        db.PlayerReleases.Add(release);
        audit.Record("release.created", release, new Dictionary<string, object?>
        {
            ["version"] = release.Version,
            ["sha256"] = release.Sha256,
            ["sizeBytes"] = release.SizeBytes,
            ["signingKeyId"] = release.SigningKeyId,
        }, platform: true);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: VersionKey })
        {
            return VersionExists();
        }

        var put = await storage.PresignPutAsync(release.StorageKey, ContentType, UploadLifetime);
        var upload = new UploadTarget("PUT", put.Url, new Dictionary<string, string> { ["Content-Type"] = ContentType }, put.ExpiresAt);
        ETags.Set(http, release.RowVersion);
        return TypedResults.Created((string?)null, new CreatePlayerReleaseResponse(PlayerReleaseInfo.From(release), upload));
    }

    /// <summary>
    /// Makes the release current and the previous current one <c>retired</c>, in one transaction.
    /// The object is checked first (a HEAD is a network call, so outside the lock; the row's key
    /// and size never change). Then a transaction-level advisory lock serializes publishes, so two
    /// of them cannot both see "no current release", and the row is locked and read again before
    /// anything is written. The unique index on <c>status = 'current'</c> backs this up. A release
    /// that is already current is <c>409 already_current</c>; a retired one may be published again
    /// (a rollback is just a different current version, sync-protocol.md §12).
    /// </summary>
    private static async Task<Results<Ok<PlayerReleaseInfo>, ProblemHttpResult>> PublishAsync(
        Guid id,
        SignoraDbContext db,
        ObjectStorage storage,
        AuditTrail audit,
        TimeProvider time,
        HttpContext http,
        CancellationToken ct)
    {
        var found = await db.PlayerReleases.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (found is null)
        {
            return NotFound();
        }

        var size = await storage.GetSizeAsync(found.StorageKey, ct);
        if (size is null)
        {
            return Conflict("upload_incomplete", "The bundle has not been uploaded.");
        }

        if (size != found.SizeBytes)
        {
            return Conflict("upload_incomplete", $"The uploaded bundle has {size} bytes, not the {found.SizeBytes} declared. Upload it again.");
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({PublishLockKey})", ct);
            var release = await db.PlayerReleases
                .FromSql($"SELECT *, xmin FROM player_release WHERE id = {id} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (release is null)
            {
                return NotFound();
            }

            if (release.Status == PlayerReleaseStatus.Current)
            {
                return Conflict("already_current", "This release is already the current one.");
            }

            var previous = await db.PlayerReleases.AsNoTracking()
                .Where(r => r.Status == PlayerReleaseStatus.Current)
                .Select(r => r.Version)
                .SingleOrDefaultAsync(ct);
            await db.PlayerReleases
                .Where(r => r.Status == PlayerReleaseStatus.Current)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, PlayerReleaseStatus.Retired), ct);
            release.Status = PlayerReleaseStatus.Current;
            release.PublishedAt = time.GetUtcNow();
            audit.Record("release.published", release, new Dictionary<string, object?>
            {
                ["version"] = release.Version,
                ["previousVersion"] = previous,
            }, platform: true);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }

        // xmin changes with every update, so the response reads the committed row.
        var current = await db.PlayerReleases.AsNoTracking().SingleAsync(r => r.Id == id, ct);
        ETags.Set(http, current.RowVersion);
        return TypedResults.Ok(PlayerReleaseInfo.From(current));
    }

    /// <summary>
    /// Deletes a release that was never published (<c>uploaded</c>): a hard delete, because no device
    /// ever saw it. The row is locked first, so a publish cannot slip in between the status check
    /// and the delete (it then finds no row: 404). A <c>current</c> or <c>retired</c> release is
    /// <c>409 not_deletable</c>. The object goes first, inside the lock (deleting a missing object
    /// succeeds): a storage failure leaves everything as it was, so the call can be repeated. The
    /// version is free again afterwards. Honors <c>If-Match</c> when sent.
    /// </summary>
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id,
        SignoraDbContext db,
        ObjectStorage storage,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var release = await db.PlayerReleases
            .FromSql($"SELECT *, xmin FROM player_release WHERE id = {id} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
        if (release is null)
        {
            return NotFound();
        }

        if (!ETags.IfMatchAllows(http, release.RowVersion))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status412PreconditionFailed);
        }

        if (release.Status != PlayerReleaseStatus.Uploaded)
        {
            return Conflict("not_deletable", "Only a release that was never published can be deleted.");
        }

        await storage.DeleteAsync(release.StorageKey, ct);
        db.PlayerReleases.Remove(release);
        audit.Record("release.deleted", release, new Dictionary<string, object?>
        {
            ["version"] = release.Version,
        }, platform: true);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>The trimmed notes (null when empty); <paramref name="errors"/> is filled for every broken field.</summary>
    private static string? Validate(CreatePlayerReleaseRequest request, Dictionary<string, string[]> errors)
    {
        if (request.Version is not { } version || !VersionPattern().IsMatch(version))
        {
            errors["version"] = ["major.minor.patch, for example 1.2.0."];
        }

        if (request.Sha256 is not { } sha256 || !Sha256Pattern().IsMatch(sha256))
        {
            errors["sha256"] = ["64 lowercase hex characters."];
        }

        if (request.SizeBytes is not { } sizeBytes || sizeBytes < 1 || sizeBytes > MaxSizeBytes)
        {
            errors["sizeBytes"] = [$"Between 1 and {MaxSizeBytes} bytes."];
        }

        // An Ed25519 signature is 64 bytes: 88 characters of base64.
        if (request.Signature is not { Length: 88 } signature || !IsBase64Of64Bytes(signature))
        {
            errors["signature"] = ["A base64 Ed25519 signature (64 bytes)."];
        }

        // The key ID names a file, /etc/signora/release-keys/<id>.pub, on the device.
        if (request.SigningKeyId is not { } keyId || !KeyIdPattern().IsMatch(keyId))
        {
            errors["signingKeyId"] = ["1 to 64 letters, digits, - or _."];
        }

        var notes = request.Notes?.Trim();
        if (notes is not null)
        {
            if (notes.EnumerateRunes().Count() > MaxNotesLength)
            {
                errors["notes"] = [$"At most {MaxNotesLength} characters."];
            }
            else if (notes.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            {
                errors["notes"] = ["No control characters."];
            }
        }

        return string.IsNullOrEmpty(notes) ? null : notes;
    }

    private static bool IsBase64Of64Bytes(string value)
    {
        Span<byte> bytes = stackalloc byte[66];
        return Convert.TryFromBase64String(value, bytes, out var written) && written == 64;
    }

    private static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult VersionExists() => Conflict("version_exists", "A release with this version already exists.");

    private static ProblemHttpResult Conflict(string code, string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = code });

    // \z, not $: $ also matches before a final line break.
    [GeneratedRegex(@"^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}\z")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[0-9a-f]{64}\z")]
    private static partial Regex Sha256Pattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z")]
    private static partial Regex KeyIdPattern();
}

/// <summary>
/// <c>POST /api/v1/system/player-releases</c>: the fields of <c>release.json</c>. Every member is nullable
/// so that a missing one is a <c>400 validation_failed</c> naming the field, not a binding failure.
/// </summary>
internal sealed class CreatePlayerReleaseRequest
{
    public string? Version { get; init; }
    public string? Sha256 { get; init; }
    public long? SizeBytes { get; init; }
    public string? Signature { get; init; }
    public string? SigningKeyId { get; init; }
    public string? Notes { get; init; }
}

internal sealed record PlayerReleaseInfo(
    Guid Id,
    string Version,
    string Sha256,
    long SizeBytes,
    string Signature,
    string SigningKeyId,
    PlayerReleaseStatus Status,
    string? Notes,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PublishedAt)
{
    public static PlayerReleaseInfo From(PlayerRelease r) =>
        new(r.Id, r.Version, r.Sha256, r.SizeBytes, r.Signature, r.SigningKeyId, r.Status, r.Notes, r.CreatedAt, r.PublishedAt);
}

internal sealed record PlayerReleaseList(IReadOnlyList<PlayerReleaseInfo> Items, string? NextCursor);

/// <summary>The release and where the dashboard PUTs the bundle (a credential: returned once, never stored or logged).</summary>
internal sealed record CreatePlayerReleaseResponse(PlayerReleaseInfo Release, UploadTarget Upload);
