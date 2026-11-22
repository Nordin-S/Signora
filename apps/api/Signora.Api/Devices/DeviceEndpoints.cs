using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Signora.Api.Auth;
using Signora.Api.Campaigns;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;

namespace Signora.Api.Devices;

/// <summary>
/// Devices in the management API (api-spec.md §4.2): list, create, read, update, claim and revoke.
/// Tenant isolation comes from the query filters alone: another organization's device is simply
/// not found (database-schema.md §3).
/// </summary>
internal static class DeviceEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static IServiceCollection AddDevices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<DeviceStatusThresholds>().Bind(configuration.GetSection(DeviceStatusThresholds.Section));
        services.AddScoped<ClaimablePairings>();
        services.AddClaimRateLimit();
        return services;
    }

    public static RouteGroupBuilder MapDeviceEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/devices", ListAsync);
        api.MapPost("/devices", CreateAsync).RequireMinimumRole(Role.Administrator);
        api.MapGet("/devices/{id:guid}", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapPatch("/devices/{id:guid}", UpdateAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        api.MapPost("/devices/claim", ClaimAsync).RequireMinimumRole(Role.Administrator)
            .RequireRateLimiting(ClaimRateLimit.Policy)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
        api.MapPost("/devices/{id:guid}/revoke", RevokeAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    /// <summary>
    /// Sorted by name, then id. <paramref name="status"/> takes several values, comma-separated or
    /// repeated; without it, revoked devices are left out.
    /// </summary>
    private static async Task<Results<Ok<DeviceList>, ValidationProblem>> ListAsync(
        SignoraDbContext db,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        CancellationToken ct,
        string? q = null,
        [FromQuery] string[]? status = null,
        string? location = null,
        Guid? campaignId = null,
        int? limit = null,
        string? cursor = null)
    {
        var errors = new Dictionary<string, string[]>();
        var statuses = ParseStatuses(status, errors);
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

        var query = db.DevicesWithStatus(time.GetUtcNow(), thresholds.Value).AsNoTracking();
        query = statuses.Count > 0
            ? query.Where(r => statuses.Contains(r.Status))
            : query.Where(r => r.Status != DeviceStatus.Revoked);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + LikePattern.Escape(q.Trim()) + "%";
            query = query.Where(r => EF.Functions.ILike(r.Device.Name, pattern, @"\")
                || (r.Device.Location != null && EF.Functions.ILike(r.Device.Location, pattern, @"\")));
        }

        // Stored trimmed (see Apply), so compare trimmed; an empty value filters nothing, like q.
        if (!string.IsNullOrWhiteSpace(location))
        {
            var exact = location.Trim();
            query = query.Where(r => r.Device.Location == exact);
        }

        // The targets are tenant-filtered, so another organization's campaign matches nothing.
        if (campaignId is { } campaign)
        {
            query = query.Where(r => db.CampaignTargets.Any(t => t.CampaignId == campaign && t.DeviceId == r.Device.Id));
        }

        if (after is not null)
        {
            query = query.Where(r => string.Compare(r.Device.Name, after.Name) > 0
                || (r.Device.Name == after.Name && r.Device.Id.CompareTo(after.Id) > 0));
        }

        var rows = await query.OrderBy(r => r.Device.Name).ThenBy(r => r.Device.Id).Take(size + 1).ToListAsync(ct);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? new NameCursor(page[^1].Device.Name, page[^1].Device.Id).Encode() : null;
        return TypedResults.Ok(new DeviceList([.. page.Select(DeviceListItem.From)], next));
    }

    private static async Task<Results<Created<DeviceDetail>, ValidationProblem>> CreateAsync(
        CreateDeviceRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var device = NewDevice(request, UserId(http), errors);
        if (device is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        db.Devices.Add(device);
        audit.Record("device.created", device);
        await db.SaveChangesAsync(ct);

        var detail = await FindAsync(db, device.Id, time, thresholds.Value, ct);
        return TypedResults.Created($"/api/v1/devices/{device.Id}", detail);
    }

    private static async Task<Results<Ok<DeviceDetail>, ProblemHttpResult>> GetAsync(
        Guid id,
        SignoraDbContext db,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var detail = await FindRowAsync(db, id, time, thresholds.Value, ct);
        if (detail is null)
        {
            return NotFound();
        }

        ETags.Set(http, detail.Device.Version);
        return TypedResults.Ok(DeviceDetail.From(detail, await LinksAsync(db, id, ct)));
    }

    /// <summary>
    /// Honors <c>If-Match</c> when sent (api-spec.md §2). A display change will re-resolve the desired
    /// manifest (D7) once deployments exist.
    /// </summary>
    private static async Task<Results<Ok<DeviceDetail>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateDeviceRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var device = await db.Devices.SingleOrDefaultAsync(d => d.Id == id, ct);
        if (device is null)
        {
            return NotFound();
        }

        if (!ETags.IfMatchAllows(http, device.Version))
        {
            return PreconditionFailed();
        }

        var errors = new Dictionary<string, string[]>();
        Apply(request, device, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (db.ChangeTracker.HasChanges())
        {
            audit.Record("device.updated", device);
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

        var row = (await FindRowAsync(db, id, time, thresholds.Value, ct))!;
        ETags.Set(http, row.Device.Version);
        return TypedResults.Ok(DeviceDetail.From(row, await LinksAsync(db, id, ct)));
    }

    /// <summary>
    /// Binds the pairing's key to a new device, or to an existing pending or revoked one, in one
    /// transaction (api-spec.md §4.2). Every reason a code cannot be claimed is the same
    /// <c>404 pairing_code_invalid</c> (security.md PAIR-1, PAIR-8).
    /// </summary>
    private static async Task<Results<Created<DeviceDetail>, ValidationProblem, ProblemHttpResult>> ClaimAsync(
        ClaimDeviceRequest request,
        SignoraDbContext db,
        ClaimablePairings pairings,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var userId = UserId(http);
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.Code))
        {
            errors["code"] = ["Required."];
        }

        Device? device;
        if (request.DeviceId is { } deviceId)
        {
            if (errors.Count > 0)
            {
                return TypedResults.ValidationProblem(errors);
            }

            device = await db.Devices.SingleOrDefaultAsync(d => d.Id == deviceId, ct);
            if (device is null)
            {
                return NotFound();
            }

            if (await db.DeviceCredentials.AnyAsync(c => c.DeviceId == deviceId && c.Status == CredentialStatus.Active, ct))
            {
                return DeviceHasCredential();
            }
        }
        else
        {
            device = NewDevice(new CreateDeviceRequest(request.Name!, request.Location, request.Rotation, request.ResolutionOverride, request.DefaultFit), userId, errors);
            if (device is null || errors.Count > 0)
            {
                return TypedResults.ValidationProblem(errors);
            }
        }

        var now = time.GetUtcNow();
        var code = ClaimCode.Normalize(request.Code);
        var pairing = code is null ? null : await pairings.FindAsync(code, now, ct);
        if (pairing is null)
        {
            return PairingCodeInvalid();
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Lock every open pairing of this key, in one order, before anything else: concurrent
        // claims of two codes for the same key then queue here instead of deadlocking on the
        // credential insert and the delete below. The one that waits finds its pairing gone.
        await db.Database.ExecuteSqlAsync(
            $"SELECT 1 FROM device_pairing WHERE key_fingerprint = {pairing.KeyFingerprint} AND claimed_at IS NULL ORDER BY id FOR UPDATE",
            ct);

        // Take the pairing, conditionally: of concurrent claims of one code, one wins and the
        // others find it claimed.
        var taken = await db.DevicePairings
            .Where(p => p.Id == pairing.Id && p.ClaimedAt == null && p.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ClaimedAt, now), ct);
        if (taken == 0)
        {
            return PairingCodeInvalid();
        }

        var isNew = request.DeviceId is null;
        if (isNew)
        {
            db.Devices.Add(device);
            audit.Record("device.created", device);
        }

        device.ActivatedAt ??= now;
        device.RevokedAt = null;
        device.RevokedBy = null;
        pairing.ClaimedAt = now;
        pairing.ClaimedBy = userId;
        pairing.OrganizationId = db.Tenant.OrganizationId;
        pairing.DeviceId = device.Id;
        db.DeviceCredentials.Add(new DeviceCredential
        {
            DeviceId = device.Id,
            PublicKey = pairing.PublicKey,
            KeyFingerprint = pairing.KeyFingerprint,
            Status = CredentialStatus.Active,
            PairingId = pairing.Id,
        });
        audit.Record("device.claimed", device, new Dictionary<string, object?>
        {
            ["pairingId"] = pairing.Id,
            ["keyFingerprint"] = pairing.KeyFingerprint,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } unique)
        {
            // A concurrent claim bound this device, or this key, first.
            return unique.ConstraintName == "device_credential_one_active_key" ? DeviceHasCredential() : PairingCodeInvalid();
        }
        catch (DbUpdateConcurrencyException)
        {
            // The device changed since it was read, and nothing was bound. Bound by a concurrent
            // claim: 409. Otherwise (renamed, revoked): 412, and the admin tries again.
            await transaction.RollbackAsync(ct);
            var bound = await db.DeviceCredentials.AnyAsync(c => c.DeviceId == device.Id && c.Status == CredentialStatus.Active, ct);
            return bound ? DeviceHasCredential() : PreconditionFailed();
        }

        // The key's other open pairings can never be claimed now.
        await db.DevicePairings
            .Where(p => p.KeyFingerprint == pairing.KeyFingerprint && p.ClaimedAt == null)
            .ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);

        var detail = await FindAsync(db, device.Id, time, thresholds.Value, ct);
        return TypedResults.Created($"/api/v1/devices/{device.Id}", detail);
    }

    /// <summary>
    /// database-schema.md §2.2, in one transaction: the device and its active credential are revoked
    /// and its access tokens deleted, so its next request is <c>401</c> and its next token attempt
    /// <c>403 device_revoked</c> (security.md TOK-6). Revoking a revoked device changes nothing.
    /// It is also removed from its campaign's targets. Superseding its open deployment and deleting its
    /// pending assignment join this transaction (#93).
    /// </summary>
    private static async Task<Results<Ok<DeviceDetail>, ProblemHttpResult>> RevokeAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            // Locked until commit, so a concurrent revoke waits and then sees it revoked, and a
            // concurrent PATCH cannot change the row between this read and the save. The tenant
            // filter still applies on top of the raw SQL. xmin is a system column, so * leaves it out.
            var device = await db.Devices
                .FromSql($"SELECT *, xmin FROM device WHERE id = {id} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
            if (device is null)
            {
                return NotFound();
            }

            if (device.RevokedAt is not null)
            {
                return TypedResults.Ok((await FindAsync(db, id, time, thresholds.Value, ct))!);
            }

            var now = time.GetUtcNow();
            var userId = UserId(http);
            device.RevokedAt = now;
            device.RevokedBy = userId;
            var credentials = await db.DeviceCredentials
                .Where(c => c.DeviceId == id && c.Status == CredentialStatus.Active)
                .ToListAsync(ct);
            foreach (var credential in credentials)
            {
                credential.Status = CredentialStatus.Revoked;
                credential.RevokedAt = now;
                credential.RevokedBy = userId;
            }

            // Out of its campaign's audience (database-schema.md §2.2), which changes that campaign's ETag.
            var campaignIds = await db.CampaignTargets.Where(t => t.DeviceId == id).Select(t => t.CampaignId).ToListAsync(ct);
            if (campaignIds.Count > 0)
            {
                await db.CampaignTargets.Where(t => t.DeviceId == id).ExecuteDeleteAsync(ct);
                await db.Campaigns.Where(c => campaignIds.Contains(c.Id))
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, now.ToUniversalTime()), ct);
            }

            audit.Record("device.revoked", device, campaignIds.Count == 0
                ? null
                : new Dictionary<string, object?> { ["removedFromCampaignIds"] = campaignIds });
            await db.SaveChangesAsync(ct);
            await db.DeviceAccessTokens.Where(t => t.DeviceId == id).ExecuteDeleteAsync(ct);
            await transaction.CommitAsync(ct);
        }

        return TypedResults.Ok((await FindAsync(db, id, time, thresholds.Value, ct))!);
    }

    private static Task<DeviceWithStatus?> FindRowAsync(
        SignoraDbContext db, Guid id, TimeProvider time, DeviceStatusThresholds thresholds, CancellationToken ct) =>
        db.DevicesWithStatus(time.GetUtcNow(), thresholds).AsNoTracking().Where(r => r.Device.Id == id).SingleOrDefaultAsync(ct);

    private static async Task<DeviceDetail?> FindAsync(
        SignoraDbContext db, Guid id, TimeProvider time, DeviceStatusThresholds thresholds, CancellationToken ct) =>
        await FindRowAsync(db, id, time, thresholds, ct) is { } row ? DeviceDetail.From(row, await LinksAsync(db, id, ct)) : null;

    /// <summary>The campaign the device targets (D10), its desired state (open row) and a waiting assignment.</summary>
    private static async Task<DeviceLinks> LinksAsync(SignoraDbContext db, Guid deviceId, CancellationToken ct)
    {
        var campaign = await db.CampaignTargets.AsNoTracking()
            .Where(t => t.DeviceId == deviceId)
            .Join(db.Campaigns.AsNoTracking(), t => t.CampaignId, c => c.Id, (t, c) => new CampaignRef(c.Id, c.Name))
            .SingleOrDefaultAsync(ct);
        var open = await (
            from dd in db.DeviceDeployments.AsNoTracking()
            where dd.DeviceId == deviceId && dd.SupersededAt == null
            join d in db.Deployments.AsNoTracking() on dd.DeploymentId equals d.Id
            join c in db.Campaigns.AsNoTracking() on d.CampaignId equals c.Id
            join m in db.DeploymentManifests.AsNoTracking() on dd.ManifestId equals m.Id
            select new
            {
                Row = dd,
                d.Version,
                Campaign = new CampaignRef(c.Id, c.Name),
                d.PlaylistId,
                m.ContentHash,
            })
            .SingleOrDefaultAsync(ct);
        DeviceDesired? desired = null;
        if (open is not null)
        {
            var playlist = await db.Playlists.AsNoTracking().Where(p => p.Id == open.PlaylistId)
                .Select(p => new PlaylistRef(p.Id, p.Name)).SingleOrDefaultAsync(ct);
            var row = open.Row;
            desired = new DeviceDesired(
                row.DeploymentId,
                open.Version,
                open.Campaign,
                playlist,
                "sha256:" + open.ContentHash,
                row.AssignedAt,
                row.Status,
                row.BytesDone is null && row.BytesTotal is null && row.FilesDone is null && row.FilesTotal is null
                    ? null
                    : new DesiredProgress(row.BytesDone, row.BytesTotal, row.FilesDone, row.FilesTotal),
                row.ErrorCode is null ? null : new DesiredError(row.ErrorCode, row.ErrorMessage));
        }

        var pending = await (
            from p in db.DevicePendingAssignments.AsNoTracking()
            where p.DeviceId == deviceId
            join d in db.Deployments.AsNoTracking() on p.DeploymentId equals d.Id
            select new DevicePendingInfo(
                p.DeploymentId,
                d.Version,
                p.Status,
                p.ErrorCode == null ? null : new DesiredError(p.ErrorCode, null),
                p.AssignedAt))
            .SingleOrDefaultAsync(ct);
        return new DeviceLinks(campaign, desired, pending);
    }

    /// <summary>A pending device from <paramref name="request"/>, or null with <paramref name="errors"/> filled.</summary>
    private static Device? NewDevice(CreateDeviceRequest request, Guid userId, Dictionary<string, string[]> errors)
    {
        var device = new Device { Name = "", CreatedBy = userId };
        Apply(
            new UpdateDeviceRequest
            {
                Name = request.Name,
                Location = request.Location,
                Rotation = request.Rotation ?? 0,
                ResolutionOverride = request.ResolutionOverride,
                DefaultFit = request.DefaultFit,
            },
            device,
            errors);
        return errors.Count > 0 ? null : device;
    }

    /// <summary>
    /// Validates and applies the fields <paramref name="request"/> sent (database-schema.md §2.2
    /// checks). Names and locations are trimmed; an empty location clears it.
    /// </summary>
    private static void Apply(UpdateDeviceRequest request, Device device, Dictionary<string, string[]> errors)
    {
        if (request.Sent(nameof(request.Name)))
        {
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 100)
            {
                errors["name"] = ["Required, at most 100 characters."];
            }
            else
            {
                device.Name = name;
            }
        }

        if (request.Sent(nameof(request.Location)))
        {
            var location = request.Location?.Trim();
            if (location?.Length > 200)
            {
                errors["location"] = ["At most 200 characters."];
            }
            else
            {
                device.Location = string.IsNullOrEmpty(location) ? null : location;
            }
        }

        if (request.Sent(nameof(request.Rotation)))
        {
            if (request.Rotation is not (0 or 90 or 180 or 270))
            {
                errors["rotation"] = ["One of 0, 90, 180, 270."];
            }
            else
            {
                device.Rotation = (short)request.Rotation.Value;
            }
        }

        if (request.Sent(nameof(request.ResolutionOverride)))
        {
            if (request.ResolutionOverride is { Width: < 320 or > 7680 } or { Height: < 240 or > 4320 })
            {
                errors["resolutionOverride"] = ["Width 320 to 7680, height 240 to 4320."];
            }
            else
            {
                device.ResolutionOverrideWidth = request.ResolutionOverride?.Width;
                device.ResolutionOverrideHeight = request.ResolutionOverride?.Height;
            }
        }

        if (request.Sent(nameof(request.DefaultFit)))
        {
            device.DefaultFit = request.DefaultFit;
        }
    }

    private static List<DeviceStatus> ParseStatuses(string[]? values, Dictionary<string, string[]> errors)
    {
        var statuses = new List<DeviceStatus>();
        foreach (var value in (values ?? []).SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
        {
            // Exact snake_case values only: Enum.TryParse would also take numbers.
            var status = Enum.GetValues<DeviceStatus>().Cast<DeviceStatus?>()
                .FirstOrDefault(s => JsonNamingPolicy.SnakeCaseLower.ConvertName(s.ToString()!) == value);
            if (status is null)
            {
                errors["status"] = ["Values: pending, online, offline, degraded, revoked."];
                continue;
            }

            statuses.Add(status.Value);
        }

        return statuses;
    }

    private static Guid UserId(HttpContext http) => Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value);

    private static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult PreconditionFailed() => TypedResults.Problem(statusCode: StatusCodes.Status412PreconditionFailed);

    private static ProblemHttpResult PairingCodeInvalid() => Problem(
        StatusCodes.Status404NotFound,
        "pairing_code_invalid",
        "The code is unknown, expired or already used. Check the code on the screen.");

    private static ProblemHttpResult DeviceHasCredential() => Problem(
        StatusCodes.Status409Conflict,
        "device_has_credential",
        "The device is already paired. Revoke it before pairing it again.");

    private static ProblemHttpResult Problem(int status, string code, string detail) => TypedResults.Problem(
        statusCode: status,
        detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
