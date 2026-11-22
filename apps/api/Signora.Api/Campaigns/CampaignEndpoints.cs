using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Signora.Api.Auth;
using Signora.Api.Errors;
using Signora.Api.Hosting;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Playlists;

namespace Signora.Api.Campaigns;

/// <summary>
/// Campaigns in the management API (api-spec.md §4.6, without deploy): a playlist and the devices it
/// is meant for. Writing one changes nothing on screen; only a deploy does. Tenant isolation comes
/// from the query filters alone; the playlist and device IDs of a request are resolved through them
/// too, so another organization's are simply not found (database-schema.md §3, step 6).
/// </summary>
/// <remarks>
/// Locks, always in this order: the devices (<c>FOR UPDATE</c>, by id: the requested ones and those
/// the campaign targets now), then the campaigns (<c>FOR UPDATE</c>, by id: this one and every one a
/// device moves out of), then the playlist (<c>FOR SHARE</c>). Whatever else changes a device's
/// campaign target (a deploy, D10) or revokes it takes the device row first as well, so two writers
/// of one device queue up and the second sees the first's result; while a device is locked its
/// target cannot change, so the campaigns it leaves are known. A campaign's own targets change only
/// under its row lock, except that a revocation removes one. A deploy (<see cref="DeployEndpoints"/>) locks the
/// campaign row (<c>FOR UPDATE</c>) after its devices and before it inserts a deployment, so that the delete
/// guard below cannot miss it. A campaign a device leaves gets a new <c>updated_at</c>, so its ETag changes.
/// </remarks>
internal static class CampaignEndpoints
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxDevices = 500;
    private const int HistoryLimit = 50;
    private const int ReferenceLimit = 50;

    public static RouteGroupBuilder MapCampaignEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/campaigns", ListAsync);
        api.MapPost("/campaigns", CreateAsync).RequireMinimumRole(Role.Administrator);
        api.MapGet("/campaigns/{id:guid}", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapPatch("/campaigns/{id:guid}", UpdateAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        api.MapDelete("/campaigns/{id:guid}", DeleteAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        return api;
    }

    /// <summary>Sorted by name, then id.</summary>
    private static async Task<Results<Ok<CampaignList>, ValidationProblem>> ListAsync(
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

        var query = db.Campaigns.AsNoTracking();
        if (after is not null)
        {
            query = query.Where(c => string.Compare(c.Name, after.Name) > 0
                || (c.Name == after.Name && c.Id.CompareTo(after.Id) > 0));
        }

        var rows = await query
            .OrderBy(c => c.Name).ThenBy(c => c.Id)
            .Take(size + 1)
            .Select(c => new
            {
                Campaign = c,
                PlaylistName = db.Playlists.Where(p => p.Id == c.PlaylistId).Select(p => p.Name).Single(),
                TargetCount = db.CampaignTargets.Count(t => t.CampaignId == c.Id),
            })
            .ToListAsync(ct);
        var page = rows.Take(size).ToList();

        // The newest deployment of each campaign of the page.
        var ids = page.Select(r => r.Campaign.Id).ToList();
        var latest = (await db.Deployments.AsNoTracking()
            .Where(d => ids.Contains(d.CampaignId)
                && d.Version == db.Deployments.Where(o => o.CampaignId == d.CampaignId).Max(o => o.Version))
            .Select(d => new { d.CampaignId, d.Id, d.Version, d.ItemCount, d.TotalBytes, TargetCount = d.TargetDeviceIds.Length, d.CreatedAt })
            .ToListAsync(ct))
            .ToDictionary(d => d.CampaignId, d => new DeploymentSummary(d.Id, d.Version, d.ItemCount, d.TotalBytes, d.TargetCount, d.CreatedAt));

        var next = rows.Count > size ? new NameCursor(page[^1].Campaign.Name, page[^1].Campaign.Id).Encode() : null;
        return TypedResults.Ok(new CampaignList(
            [.. page.Select(r => new CampaignListItem(
                r.Campaign.Id,
                r.Campaign.Name,
                new PlaylistRef(r.Campaign.PlaylistId, r.PlaylistName),
                r.TargetCount,
                latest.GetValueOrDefault(r.Campaign.Id),
                r.Campaign.CreatedAt,
                r.Campaign.UpdatedAt))],
            next));
    }

    private static async Task<Results<Created<CampaignDetail>, ValidationProblem>> CreateAsync(
        CreateCampaignRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var campaign = new Campaign { Name = "", CreatedBy = UserId(http) };
        ApplyName(request.Name, campaign, errors);
        var deviceIds = ParseDeviceIds(request.DeviceIds ?? [], errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockDevicesAsync(db, deviceIds, errors, ct);
        await LockCampaignsAsync(db, await SourcesAsync(db, deviceIds, campaign.Id, ct), ct);
        var playlist = await ResolvePlaylistAsync(db, request.PlaylistId, errors, ct);
        if (playlist is not null)
        {
            campaign.PlaylistId = playlist.Id;
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        db.Campaigns.Add(campaign);
        var targets = await SetTargetsAsync(db, audit, campaign, deviceIds, time, ct);
        audit.Record("campaign.created", campaign, new Dictionary<string, object?>
        {
            ["name"] = campaign.Name,
            ["playlistId"] = campaign.PlaylistId,
            ["targets"] = targets,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        var detail = await DetailAsync(db, campaign, time, thresholds.Value, ct);
        ETags.Set(http, campaign.Version);
        return TypedResults.Created($"/api/v1/campaigns/{campaign.Id}", detail);
    }

    private static async Task<Results<Ok<CampaignDetail>, ProblemHttpResult>> GetAsync(
        Guid id,
        SignoraDbContext db,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var campaign = await db.Campaigns.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (campaign is null)
        {
            return NotFound();
        }

        ETags.Set(http, campaign.Version);
        return TypedResults.Ok(await DetailAsync(db, campaign, time, thresholds.Value, ct));
    }

    /// <summary>
    /// Honors <c>If-Match</c> when sent (api-spec.md §2). The campaign is locked first, so the version
    /// it is compared with cannot change before the write. A PATCH changes nothing on screen: no
    /// deployment is made or touched. <c>deviceIds</c> replaces the audience; a device that targets
    /// another campaign moves here (D10).
    /// </summary>
    private static async Task<Results<Ok<CampaignDetail>, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateCampaignRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        Guid[]? deviceIds = null;
        if (request.Sent(nameof(request.DeviceIds)))
        {
            deviceIds = request.DeviceIds is null ? null : ParseDeviceIds(request.DeviceIds, errors);
            if (deviceIds is null)
            {
                errors.TryAdd("deviceIds", ["Required."]);
            }
        }

        if (request.Sent(nameof(request.PlaylistId)) && request.PlaylistId is null)
        {
            errors["playlistId"] = ["Required."];
        }

        var shapeErrors = errors;

        // A concurrent writer can add a target to this campaign between the unlocked read that picks
        // the devices to lock and the campaign lock; the attempt then starts over (never more than
        // a few times in practice).
        for (var attempt = 0; attempt < 5; attempt++)
        {
            db.ChangeTracker.Clear();
            errors = new Dictionary<string, string[]>(shapeErrors);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);

            // Devices first: the requested ones and those the campaign targets now (removals).
            var lockedTargets = deviceIds is null
                ? null
                : await db.CampaignTargets.Where(t => t.CampaignId == id).Select(t => t.DeviceId).ToListAsync(ct);
            if (deviceIds is not null)
            {
                await LockDevicesAsync(db, deviceIds, errors, ct, lockedTargets);
            }

            var sources = deviceIds is null ? [] : await SourcesAsync(db, deviceIds, id, ct);
            var campaign = (await LockCampaignsAsync(db, [id, .. sources], ct)).SingleOrDefault(c => c.Id == id);
            if (campaign is null)
            {
                return NotFound();
            }

            if (lockedTargets is not null
                && (await db.CampaignTargets.Where(t => t.CampaignId == id).Select(t => t.DeviceId).ToListAsync(ct)).Except(lockedTargets).Any())
            {
                continue;
            }

            if (!ETags.IfMatchAllows(http, campaign.Version))
            {
                return PreconditionFailed();
            }

            if (request.Sent(nameof(request.Name)))
            {
                ApplyName(request.Name, campaign, errors);
            }

            if (request.PlaylistId is { } playlistId && playlistId != campaign.PlaylistId)
            {
                var playlist = await ResolvePlaylistAsync(db, playlistId, errors, ct);
                if (playlist is not null)
                {
                    campaign.PlaylistId = playlist.Id;
                }
            }

            if (errors.Count > 0)
            {
                return TypedResults.ValidationProblem(errors);
            }

            var targets = deviceIds is null ? null : await SetTargetsAsync(db, audit, campaign, deviceIds, time, ct);
            if (targets is not null)
            {
                // The ETag is the campaign row's version: a change of audience alone must move it too.
                db.Entry(campaign).Property(c => c.UpdatedAt).IsModified = true;
            }

            db.ChangeTracker.DetectChanges();
            if (db.Entry(campaign).State == EntityState.Modified)
            {
                audit.Record("campaign.updated", campaign, targets is null ? null : new Dictionary<string, object?> { ["targets"] = targets });
                await db.SaveChangesAsync(ct);
            }

            await transaction.CommitAsync(ct);
            ETags.Set(http, campaign.Version);
            return TypedResults.Ok(await DetailAsync(db, campaign, time, thresholds.Value, ct));
        }

        throw new InvalidOperationException("The campaign's audience kept changing while it was locked.");
    }

    /// <summary>
    /// Hard delete (database-schema.md §1). <c>409 in_use</c> while a device's open deployment or a
    /// pending assignment belongs to the campaign (§4.2). A deployment is history that cannot lose its
    /// campaign (<c>deployment.campaign_id</c> has no cascade), so one that was ever deployed is
    /// kept too. Honors <c>If-Match</c> when sent.
    /// </summary>
    private static async Task<Results<NoContent, ProblemHttpResult>> DeleteAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        // Lock order as for a write (devices, then campaigns): the cascade deletes the audience's
        // rows, and a writer that moves one of those devices holds the device and waits for this
        // campaign. A target added between the unlocked read and the lock starts the attempt over.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            db.ChangeTracker.Clear();
            if (await TryDeleteAsync(id, db, audit, http, ct) is { } result)
            {
                return result;
            }
        }

        throw new InvalidOperationException("The campaign's audience kept changing while it was locked.");
    }

    /// <summary>One attempt of <see cref="DeleteAsync"/>; null if the audience changed and it must start over.</summary>
    private static async Task<Results<NoContent, ProblemHttpResult>?> TryDeleteAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        HttpContext http,
        CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var targets = await db.CampaignTargets.Where(t => t.CampaignId == id).Select(t => t.DeviceId).ToListAsync(ct);
        await LockDevicesAsync(db, [], new Dictionary<string, string[]>(), ct, targets);
        var campaign = await LockAsync(db, id, ct);
        if (campaign is null)
        {
            return NotFound();
        }

        if ((await db.CampaignTargets.Where(t => t.CampaignId == id).Select(t => t.DeviceId).ToListAsync(ct)).Except(targets).Any())
        {
            return null;
        }

        if (!ETags.IfMatchAllows(http, campaign.Version))
        {
            return PreconditionFailed();
        }

        var active = await db.DeviceDeployments
            .Where(dd => dd.SupersededAt == null && db.Deployments.Any(d => d.Id == dd.DeploymentId && d.CampaignId == id))
            .Select(dd => dd.DeviceId)
            .Union(db.DevicePendingAssignments
                .Where(pa => db.Deployments.Any(d => d.Id == pa.DeploymentId && d.CampaignId == id))
                .Select(pa => pa.DeviceId))
            .OrderBy(deviceId => deviceId)
            .Take(ReferenceLimit)
            .ToListAsync(ct);
        if (active.Count > 0)
        {
            return Problems.InUse("The campaign is on screen, or about to be, on at least one device.", "device", active);
        }

        var deployments = await db.Deployments.Where(d => d.CampaignId == id)
            .OrderByDescending(d => d.Version).Select(d => d.Id).Take(ReferenceLimit).ToListAsync(ct);
        if (deployments.Count > 0)
        {
            return Problems.InUse("The campaign has been deployed; its deployments are kept as history.", "deployment", deployments);
        }

        // The cascade removes the audience; the audit entry says whom.
        var removed = await db.CampaignTargets.Where(t => t.CampaignId == id).Select(t => t.DeviceId).OrderBy(d => d).ToListAsync(ct);
        db.Campaigns.Remove(campaign);
        audit.Record("campaign.deleted", campaign, new Dictionary<string, object?>
        {
            ["name"] = campaign.Name,
            ["playlistId"] = campaign.PlaylistId,
            ["removedDeviceIds"] = removed,
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// The campaign, locked until the transaction ends (<c>FOR UPDATE</c>). The tenant filter applies
    /// on top of the raw SQL, but only outside it, so the SQL repeats it: only a row this request may
    /// see is locked. xmin is a system column, so * leaves it out.
    /// </summary>
    private static Task<Campaign?> LockAsync(SignoraDbContext db, Guid id, CancellationToken ct)
    {
        var organizationId = db.Tenant.OrganizationId;
        return db.Campaigns
            .FromSql($"SELECT *, xmin FROM campaign WHERE id = {id} AND organization_id = {organizationId} FOR UPDATE")
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// The playlist <paramref name="id"/> of this organization; else null with <paramref name="errors"/>
    /// filled. Another organization's playlist is the same <c>400</c> as an unknown one. The row stays
    /// share-locked until the transaction ends, so a concurrent playlist delete waits and then finds
    /// this campaign (database-schema.md §4.2).
    /// </summary>
    private static async Task<Playlist?> ResolvePlaylistAsync(
        SignoraDbContext db, Guid id, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        if (id == Guid.Empty)
        {
            errors["playlistId"] = ["Required."];
            return null;
        }

        var organizationId = db.Tenant.OrganizationId;
        var playlist = await db.Playlists
            .FromSql($"SELECT *, xmin FROM playlist WHERE id = {id} AND organization_id = {organizationId} FOR SHARE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (playlist is null)
        {
            errors["playlistId"] = ["No such playlist."];
        }

        return playlist;
    }

    /// <summary>
    /// Locks the devices (<c>FOR UPDATE</c>, in id order, so concurrent writers cannot deadlock): the
    /// <paramref name="deviceIds"/> requested, which must all be this organization's and not revoked,
    /// and <paramref name="also"/> (the devices a PATCH removes, whatever their state). A revocation
    /// that races waits for this transaction or is seen here. An unknown device, another
    /// organization's and a revoked one are one answer.
    /// </summary>
    internal static async Task LockDevicesAsync(
        SignoraDbContext db,
        Guid[] deviceIds,
        Dictionary<string, string[]> errors,
        CancellationToken ct,
        IReadOnlyCollection<Guid>? also = null)
    {
        Guid[] all = [.. deviceIds.Union(also ?? [])];
        if (all.Length == 0 || errors.ContainsKey("deviceIds"))
        {
            return;
        }

        var organizationId = db.Tenant.OrganizationId;
        var found = await db.Devices
            .FromSql($"""
                SELECT *, xmin FROM device
                WHERE id = ANY({all}) AND organization_id = {organizationId}
                ORDER BY id FOR UPDATE
                """)
            .AsNoTracking()
            .Select(d => new { d.Id, Revoked = d.RevokedAt != null })
            .ToListAsync(ct);
        if (deviceIds.Any(d => !found.Any(f => f.Id == d && !f.Revoked)))
        {
            errors["deviceIds"] = ["Every device must exist and not be revoked."];
        }
    }

    /// <summary>
    /// The other campaigns that <paramref name="deviceIds"/> target. Read once the devices are locked,
    /// when no one can change that.
    /// </summary>
    internal static Task<List<Guid>> SourcesAsync(SignoraDbContext db, Guid[] deviceIds, Guid campaignId, CancellationToken ct) =>
        db.CampaignTargets.Where(t => deviceIds.Contains(t.DeviceId) && t.CampaignId != campaignId)
            .Select(t => t.CampaignId).Distinct().ToListAsync(ct);

    /// <summary>
    /// Locks the campaigns (<c>FOR UPDATE</c>, in id order) and returns them tracked. The tenant
    /// filter applies on top of the raw SQL, but only outside it, so the SQL repeats it.
    /// </summary>
    internal static Task<List<Campaign>> LockCampaignsAsync(SignoraDbContext db, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        Guid[] all = [.. ids.Distinct()];
        var organizationId = db.Tenant.OrganizationId;
        return db.Campaigns
            .FromSql($"SELECT *, xmin FROM campaign WHERE id = ANY({all}) AND organization_id = {organizationId} ORDER BY id FOR UPDATE")
            .ToListAsync(ct);
    }

    /// <summary>
    /// Makes <paramref name="desired"/> the campaign's audience (the devices are locked and valid).
    /// A device of another campaign leaves it for this one (D10), and that campaign gets its own
    /// audit entry. Returns what changed for the audit entry, or null if nothing did.
    /// </summary>
    internal static async Task<Dictionary<string, object?>?> SetTargetsAsync(
        SignoraDbContext db, AuditTrail audit, Campaign campaign, Guid[] desired, TimeProvider time, CancellationToken ct)
    {
        var current = await db.CampaignTargets.Where(t => t.CampaignId == campaign.Id).Select(t => t.DeviceId).ToListAsync(ct);
        var added = desired.Except(current).ToList();
        var removed = current.Except(desired).ToList();
        if (added.Count == 0 && removed.Count == 0)
        {
            return null;
        }

        if (removed.Count > 0)
        {
            await db.CampaignTargets.Where(t => t.CampaignId == campaign.Id && removed.Contains(t.DeviceId)).ExecuteDeleteAsync(ct);
        }

        // None of the added devices targets this campaign, so any row is another campaign's.
        var moved = added.Count == 0
            ? []
            : await db.CampaignTargets.Where(t => added.Contains(t.DeviceId))
                .Select(t => new { t.DeviceId, t.CampaignId }).ToListAsync(ct);
        if (moved.Count > 0)
        {
            await db.CampaignTargets.Where(t => added.Contains(t.DeviceId)).ExecuteDeleteAsync(ct);

            // Their audience changed, so their ETag must (they are locked). ExecuteUpdate bypasses the
            // timestamp interceptor.
            var now = time.GetUtcNow().ToUniversalTime();
            var fromIds = moved.Select(m => m.CampaignId).Distinct().ToList();
            await db.Campaigns.Where(c => fromIds.Contains(c.Id)).ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, now), ct);
            foreach (var from in moved.GroupBy(m => m.CampaignId))
            {
                audit.Record("campaign.updated", "campaign", from.Key, new Dictionary<string, object?>
                {
                    ["targets"] = new Dictionary<string, object?>
                    {
                        ["removedDeviceIds"] = from.Select(m => m.DeviceId).Order().ToList(),
                        ["movedToCampaignId"] = campaign.Id,
                    },
                });
            }
        }

        db.CampaignTargets.AddRange(added.Select(d => new CampaignTarget { CampaignId = campaign.Id, DeviceId = d }));
        return new Dictionary<string, object?>
        {
            ["addedDeviceIds"] = added.Order().ToList(),
            ["removedDeviceIds"] = removed.Order().ToList(),
            ["movedFrom"] = moved.Select(m => new { deviceId = m.DeviceId, campaignId = m.CampaignId }).OrderBy(m => m.deviceId).ToList(),
        };
    }

    /// <summary>At most 500 devices (as bulk update); a repeated ID counts once.</summary>
    internal static Guid[] ParseDeviceIds(Guid[] ids, Dictionary<string, string[]> errors)
    {
        var distinct = ids.Distinct().ToArray();
        if (distinct.Length > MaxDevices)
        {
            errors["deviceIds"] = [$"At most {MaxDevices} devices."];
        }

        return distinct;
    }

    /// <summary>The trimmed name, 1 to 200 characters as PostgreSQL's length() counts them, without control characters.</summary>
    private static void ApplyName(string? value, Campaign campaign, Dictionary<string, string[]> errors)
    {
        var name = value?.Trim();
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
            campaign.Name = name;
        }
    }

    private static async Task<CampaignDetail> DetailAsync(
        SignoraDbContext db, Campaign campaign, TimeProvider time, DeviceStatusThresholds thresholds, CancellationToken ct)
    {
        var playlistName = await db.Playlists.AsNoTracking().Where(p => p.Id == campaign.PlaylistId).Select(p => p.Name).SingleAsync(ct);
        var targets = await db.DevicesWithStatus(time.GetUtcNow(), thresholds).AsNoTracking()
            .Where(r => db.CampaignTargets.Any(t => t.CampaignId == campaign.Id && t.DeviceId == r.Device.Id))
            .OrderBy(r => r.Device.Name).ThenBy(r => r.Device.Id)
            .Select(r => new CampaignTargetDevice(r.Device.Id, r.Device.Name, r.Device.Location, r.Status))
            .ToListAsync(ct);
        var deployments = await db.Deployments.AsNoTracking()
            .Where(d => d.CampaignId == campaign.Id)
            .OrderByDescending(d => d.Version)
            .Take(HistoryLimit)
            .Select(d => new { d.Id, d.Version, d.ItemCount, d.TotalBytes, TargetCount = d.TargetDeviceIds.Length, d.CreatedAt })
            .ToListAsync(ct);
        return new CampaignDetail(
            campaign.Id,
            campaign.Name,
            new PlaylistRef(campaign.PlaylistId, playlistName),
            targets,
            [.. deployments.Select(d => new DeploymentSummary(d.Id, d.Version, d.ItemCount, d.TotalBytes, d.TargetCount, d.CreatedAt))],
            campaign.CreatedAt,
            campaign.UpdatedAt);
    }

    internal static Guid UserId(HttpContext http) => Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value);

    internal static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    internal static ProblemHttpResult PreconditionFailed() => TypedResults.Problem(statusCode: StatusCodes.Status412PreconditionFailed);
}
