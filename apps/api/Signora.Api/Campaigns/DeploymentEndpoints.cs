using Hangfire;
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
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Api.Campaigns;

/// <summary>
/// Deployments as history and status (api-spec.md §4.6): the list, one deployment's devices with desired
/// against reported, and the redeploy that re-assigns an existing snapshot (rollback).
/// </summary>
/// <remarks>
/// A redeploy runs the deploy's assignment (<see cref="DeploymentAssignment"/>) on the stored snapshot,
/// in the same lock order (database-schema.md §4.2): the devices (<c>FOR UPDATE</c>, by id), then the
/// campaigns (<c>FOR UPDATE</c>, by id: the deployment's and each one a device moves out of), then the
/// renditions the snapshot names (<c>FOR SHARE</c>, by id), which a purge of a deleted asset needs to
/// delete. It reads neither the live playlist nor the advertisements, so it needs no lock on them.
/// </remarks>
internal static class DeploymentEndpoints
{
    public static RouteGroupBuilder MapDeploymentEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/deployments", ListAsync);
        api.MapGet("/deployments/{id:guid}", GetAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapPost("/deployments/{id:guid}/redeploy", RedeployAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        return api;
    }

    /// <summary>Newest first, by creation time and then id (both descend, so the order is total).</summary>
    private static async Task<Results<Ok<DeploymentList>, ValidationProblem>> ListAsync(
        SignoraDbContext db,
        CancellationToken ct,
        Guid? campaignId = null,
        int? limit = null,
        string? cursor = null)
    {
        var errors = new Dictionary<string, string[]>();
        var size = limit ?? CampaignEndpoints.DefaultLimit;
        if (size is < 1 or > CampaignEndpoints.MaxLimit)
        {
            errors["limit"] = [$"Must be between 1 and {CampaignEndpoints.MaxLimit}."];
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

        var query = db.Deployments.AsNoTracking();
        if (campaignId is { } campaign)
        {
            query = query.Where(d => d.CampaignId == campaign);
        }

        if (after is not null)
        {
            var at = after.At;
            query = query.Where(d => d.CreatedAt < at || (d.CreatedAt == at && d.Id.CompareTo(after.Id) < 0));
        }

        // One statement, so the page is consistent with itself.
        var rows = await (
            from d in query
            join c in db.Campaigns on d.CampaignId equals c.Id
            orderby d.CreatedAt descending, d.Id descending
            select new { d.Id, d.Version, d.CampaignId, d.ItemCount, d.TotalBytes, d.CreatedAt, Campaign = c.Name, TargetCount = d.TargetDeviceIds.Length })
            .Take(size + 1)
            .ToListAsync(ct);
        var page = rows.Take(size).ToList();
        var next = rows.Count > size ? TimeCursor.For(page[^1].CreatedAt, page[^1].Id).Encode() : null;
        return TypedResults.Ok(new DeploymentList(
            [.. page.Select(r => new DeploymentListItem(
                r.Id,
                r.Version,
                new CampaignRef(r.CampaignId, r.Campaign),
                r.ItemCount,
                r.TotalBytes,
                r.TargetCount,
                r.CreatedAt))],
            next));
    }

    /// <summary>
    /// The ETag is the campaign's, the one a redeploy checks <c>If-Match</c> against ("redeploy what I
    /// saw"): a deployment never changes, so its own row version would say nothing.
    /// </summary>
    private static async Task<Results<Ok<DeploymentStatus>, ProblemHttpResult>> GetAsync(
        Guid id,
        SignoraDbContext db,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var read = await SerializableTransaction.RunAsync(db, c => StatusAsync(id, db, time, thresholds.Value, c), ct);
        if (read is null)
        {
            return CampaignEndpoints.NotFound();
        }

        ETags.Set(http, read.CampaignVersion);
        return TypedResults.Ok(read.Status);
    }

    private sealed record StatusRead(DeploymentStatus Status, uint CampaignVersion);

    /// <summary>
    /// The deployment with, per device, what it is assigned and what it reports, read in one
    /// transaction so the rows and the devices are one state. A device appears once: waiting for this
    /// deployment's renditions (<c>preparing</c>, <c>preparing_failed</c>) wins over its rows, then
    /// its open row, then its latest closed one (<c>superseded</c>).
    /// </summary>
    private static async Task<StatusRead?> StatusAsync(
        Guid id, SignoraDbContext db, TimeProvider time, DeviceStatusThresholds thresholds, CancellationToken ct)
    {
        var deployment = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        if (deployment is null)
        {
            return null;
        }

        var campaign = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == deployment.CampaignId, ct);
        var creator = deployment.CreatedBy is { } userId
            ? await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new DeploymentCreator(u.Id, u.Email)).SingleOrDefaultAsync(ct)
            : null;

        var assigned = await (
            from dd in db.DeviceDeployments.AsNoTracking()
            where dd.DeploymentId == id
            join m in db.DeploymentManifests.AsNoTracking() on dd.ManifestId equals m.Id
            select new { Row = dd, m.ContentHash })
            .ToListAsync(ct);
        var latest = assigned
            .GroupBy(a => a.Row.DeviceId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderBy(a => a.Row.SupersededAt is null ? 0 : 1).ThenByDescending(a => a.Row.AssignedAt).ThenByDescending(a => a.Row.Id).First());
        var waiting = await db.DevicePendingAssignments.AsNoTracking().Where(p => p.DeploymentId == id).ToDictionaryAsync(p => p.DeviceId, ct);

        Guid[] deviceIds = [.. latest.Keys.Union(waiting.Keys)];
        var devices = await db.DevicesWithStatus(time.GetUtcNow(), thresholds).AsNoTracking()
            .Where(r => deviceIds.Contains(r.Device.Id))
            .OrderBy(r => r.Device.Name).ThenBy(r => r.Device.Id)
            .ToListAsync(ct);

        var rows = new List<DeploymentDeviceRow>(devices.Count);
        foreach (var device in devices)
        {
            var who = new DeploymentDevice(device.Device.Id, device.Device.Name, device.Status);
            var reported = device.State?.ActiveManifestHash is { } hash ? "sha256:" + hash : null;
            if (waiting.TryGetValue(device.Device.Id, out var pending))
            {
                var failed = pending.Status == PendingAssignmentStatus.Failed;
                rows.Add(new DeploymentDeviceRow(
                    who,
                    null,
                    failed ? DeploymentDeviceStatus.PreparingFailed : DeploymentDeviceStatus.Preparing,
                    null,
                    null,
                    failed ? new DeploymentError(pending.ErrorCode ?? "rendition_failed", null) : null,
                    reported,
                    null));
                continue;
            }

            var (row, manifestHash) = (latest[device.Device.Id].Row, latest[device.Device.Id].ContentHash);
            var superseded = row.SupersededAt is not null;
            rows.Add(new DeploymentDeviceRow(
                who,
                "sha256:" + manifestHash,
                superseded ? DeploymentDeviceStatus.Superseded : Open(row.Status),
                superseded ? row.Status : null,
                row.BytesDone is null && row.BytesTotal is null && row.FilesDone is null && row.FilesTotal is null
                    ? null
                    : new DeploymentProgress(row.BytesDone, row.BytesTotal, row.FilesDone, row.FilesTotal),
                row.ErrorCode is null ? null : new DeploymentError(row.ErrorCode, row.ErrorMessage),
                reported,
                row.ActivatedAt));
        }

        int Count(DeploymentDeviceStatus status) => rows.Count(r => r.Status == status);
        var counts = new DeploymentDeviceCounts(
            rows.Count,
            Count(DeploymentDeviceStatus.Preparing),
            Count(DeploymentDeviceStatus.PreparingFailed),
            Count(DeploymentDeviceStatus.Pending),
            Count(DeploymentDeviceStatus.Downloading),
            Count(DeploymentDeviceStatus.Staged),
            Count(DeploymentDeviceStatus.Active),
            Count(DeploymentDeviceStatus.Failed),
            Count(DeploymentDeviceStatus.Superseded));
        return new StatusRead(
            new DeploymentStatus(
                deployment.Id,
                deployment.Version,
                new CampaignRef(campaign.Id, campaign.Name),
                deployment.CreatedAt,
                creator,
                deployment.ItemCount,
                deployment.TotalBytes,
                counts,
                rows),
            campaign.Version);
    }

    internal static DeploymentDeviceStatus Open(DeviceDeploymentStatus status) => status switch
    {
        DeviceDeploymentStatus.Pending => DeploymentDeviceStatus.Pending,
        DeviceDeploymentStatus.Downloading => DeploymentDeviceStatus.Downloading,
        DeviceDeploymentStatus.Staged => DeploymentDeviceStatus.Staged,
        DeviceDeploymentStatus.Active => DeploymentDeviceStatus.Active,
        DeviceDeploymentStatus.Failed => DeploymentDeviceStatus.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    /// <summary>
    /// Assigns the deployment's snapshot again (api-spec.md §4.6). Checks run in the order of a deploy:
    /// <c>404</c>, then <c>400</c> for the devices, then <c>412</c> against the campaign's ETag when
    /// <c>If-Match</c> is sent. The new status carries the campaign's ETag after the assignment.
    /// </summary>
    private static async Task<Results<Created<RedeployResult>, ValidationProblem, ProblemHttpResult>> RedeployAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        IBackgroundJobClient jobs,
        ILoggerFactory loggers,
        HttpContext http,
        CancellationToken ct,
        RedeployRequest? request = null)
    {
        var errors = new Dictionary<string, string[]>();
        var requested = request?.DeviceIds is null ? null : CampaignEndpoints.ParseDeviceIds(request.DeviceIds, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var userId = CampaignEndpoints.UserId(http);
        var outcome = await SerializableTransaction.RunAsync(
            db,
            c => RedeployOnceAsync(id, requested, userId, db, audit, time, thresholds.Value, http, c),
            ct,
            alsoRetry: DeploymentAssignment.IsKeyRace);

        if (outcome.NotFound)
        {
            return CampaignEndpoints.NotFound();
        }

        if (outcome.PreconditionFailed)
        {
            return CampaignEndpoints.PreconditionFailed();
        }

        if (outcome.Errors is not null)
        {
            return TypedResults.ValidationProblem(outcome.Errors);
        }

        if (outcome.Purged)
        {
            return Problems.MediaPurged();
        }

        if (outcome.Blocking is not null)
        {
            return Problems.DeployBlocked(outcome.Blocking);
        }

        // After the commit: the rows are the queue, so a lost enqueue only delays ScheduleRotations' tick.
        if (outcome.Queued > 0)
        {
            RotationScheduling.EnqueueOnce(jobs, self: null, loggers.CreateLogger(typeof(DeploymentEndpoints)));
        }

        var read = await SerializableTransaction.RunAsync(db, c => StatusAsync(id, db, time, thresholds.Value, c), ct);
        ETags.Set(http, read!.CampaignVersion);
        return TypedResults.Created($"/api/v1/deployments/{id}", RedeployResult.From(read.Status, outcome.Skipped));
    }

    private static async Task<RedeployOutcome> RedeployOnceAsync(
        Guid id,
        Guid[]? requested,
        Guid userId,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        DeviceStatusThresholds thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var deployment = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        if (deployment is null)
        {
            return new RedeployOutcome { NotFound = true };
        }

        // Devices first (§4.2): the ones asked for, or those the deployment targeted.
        var ids = requested ?? deployment.TargetDeviceIds;
        var errors = new Dictionary<string, string[]>();
        await CampaignEndpoints.LockDevicesAsync(db, [], errors, ct, also: ids);
        var selection = await DeployEndpoints.SelectAsync(db, ids, requested is not null, time, thresholds, errors, ct);
        if (errors.Count > 0)
        {
            return new RedeployOutcome { Errors = errors };
        }

        Guid[] deployableIds = [.. selection.Deployable.Select(d => d.Device.Id).Order()];
        var sources = await CampaignEndpoints.SourcesAsync(db, deployableIds, deployment.CampaignId, ct);
        var campaign = (await CampaignEndpoints.LockCampaignsAsync(db, [deployment.CampaignId, .. sources], ct))
            .SingleOrDefault(c => c.Id == deployment.CampaignId);
        if (campaign is null)
        {
            return new RedeployOutcome { NotFound = true };
        }

        if (!ETags.IfMatchAllows(http, campaign.Version))
        {
            return new RedeployOutcome { PreconditionFailed = true };
        }

        if (selection.Deployable.Count == 0)
        {
            return new RedeployOutcome { Blocking = [new DeployBlocker("no_devices")] };
        }

        // Every file of the snapshot must still be stored. The rows are share-locked until the commit, so a
        // purge (which deletes them with their asset) waits for this transaction or finds the assignment.
        var snapshot = DeploymentSnapshot.FromJson(deployment.Snapshot);
        string[] checksums = [.. snapshot.Checksums()];
        var organizationId = db.Tenant.OrganizationId;
        var stored = await db.MediaRenditions
            .FromSql($"""
                SELECT * FROM media_rendition
                WHERE checksum_sha256 = ANY({checksums}) AND organization_id = {organizationId}
                ORDER BY id FOR SHARE
                """)
            .AsNoTracking()
            .Select(r => r.ChecksumSha256)
            .Distinct()
            .ToListAsync(ct);
        if (checksums.Except(stored).Any())
        {
            return new RedeployOutcome { Purged = true };
        }

        var assignment = await DeploymentAssignment.AssignAsync(db, audit, time, userId, deployment, snapshot, campaign, selection.Deployable, ct);
        audit.Record("deployment.redeployed", "deployment", deployment.Id, new Dictionary<string, object?>
        {
            ["campaignId"] = deployment.CampaignId,
            ["version"] = deployment.Version,
            ["deviceIds"] = assignment.AssignedDeviceIds,
            ["preparingDeviceIds"] = assignment.PreparingDeviceIds,
            ["skipped"] = selection.Skipped,
            ["manifests"] = assignment.Manifests,
            ["newManifests"] = assignment.NewManifests,
            ["targets"] = assignment.Targets,
        });
        await db.SaveChangesAsync(ct);
        return new RedeployOutcome { Queued = assignment.Queued, Skipped = selection.Skipped };
    }

    /// <summary>What one attempt decided: a refusal (the first that is set) or the assignment.</summary>
    private sealed class RedeployOutcome
    {
        public bool NotFound { get; init; }
        public bool PreconditionFailed { get; init; }
        public bool Purged { get; init; }
        public Dictionary<string, string[]>? Errors { get; init; }
        public IReadOnlyList<DeployBlocker>? Blocking { get; init; }
        public IReadOnlyList<SkippedDevice> Skipped { get; init; } = [];
        public int Queued { get; init; }
    }
}
