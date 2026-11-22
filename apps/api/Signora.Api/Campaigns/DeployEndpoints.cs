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
/// Deploy preview and deploy (api-spec.md §4.6). A preview reads; a deploy is the one
/// <c>SERIALIZABLE</c> transaction of the spec, run again whole on a serialization failure, so every
/// check below is made again against what the conflicting writer committed.
/// </summary>
/// <remarks>
/// Locks, in the order of database-schema.md §4.2: the devices (<c>FOR UPDATE</c>, by id), then the
/// campaigns (<c>FOR UPDATE</c>, by id: this one, which a deploy that changes its audience gives a new
/// <c>updated_at</c>, and each one a device moves out of), then the playlist, the advertisements and
/// the assets (<c>FOR SHARE</c>, <see cref="SnapshotLoader"/>). A campaign is never locked before its devices.
/// </remarks>
internal static class DeployEndpoints
{
    public static RouteGroupBuilder MapDeployEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/campaigns/{id:guid}/deploy-preview", PreviewAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        api.MapPost("/campaigns/{id:guid}/deploy", DeployAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        return api;
    }

    /// <summary>
    /// What a deploy would change, without writing anything. Every read runs in one transaction (a
    /// snapshot, run again on a serialization failure), so the playlist, its advertisements and assets
    /// are one consistent state even while they are edited. Honors <c>If-Match</c> against the campaign
    /// when sent, after the device checks (as a deploy does: <c>400</c> before <c>412</c>).
    /// </summary>
    private static async Task<Results<Ok<DeployPreview>, ValidationProblem, ProblemHttpResult>> PreviewAsync(
        Guid id,
        SignoraDbContext db,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        HttpContext http,
        CancellationToken ct,
        DeployRequest? request = null)
    {
        var errors = new Dictionary<string, string[]>();
        var requested = request?.DeviceIds is null ? null : CampaignEndpoints.ParseDeviceIds(request.DeviceIds, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        return await SerializableTransaction.RunAsync(db, c => PreviewOnceAsync(id, requested, db, time, thresholds.Value, http, c), ct);
    }

    private static async Task<Results<Ok<DeployPreview>, ValidationProblem, ProblemHttpResult>> PreviewOnceAsync(
        Guid id,
        Guid[]? requested,
        SignoraDbContext db,
        TimeProvider time,
        DeviceStatusThresholds thresholds,
        HttpContext http,
        CancellationToken ct)
    {
        var campaign = await db.Campaigns.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (campaign is null)
        {
            return CampaignEndpoints.NotFound();
        }

        var errors = new Dictionary<string, string[]>();
        var ids = requested ?? await TargetsAsync(db, id, ct);
        var selection = await SelectAsync(db, ids, requested is not null, time, thresholds, errors, ct);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (!ETags.IfMatchAllows(http, campaign.Version))
        {
            return CampaignEndpoints.PreconditionFailed();
        }

        var load = await SnapshotLoader.LoadAsync(db, campaign.PlaylistId, ct);
        var blocking = Blocking(load, selection);
        var playlist = new PreviewPlaylist(campaign.PlaylistId, load.PlaylistName, load.ItemCount, load.TotalDurationSeconds);
        if (blocking.Count > 0)
        {
            return TypedResults.Ok(new DeployPreview(playlist, blocking, [], selection.Skipped));
        }

        var version = await NextVersionAsync(db, id, ct);
        var deployment = new Deployment
        {
            CampaignId = id,
            Version = version,
            PlaylistId = campaign.PlaylistId,
            Snapshot = "{}",
            TargetDeviceIds = [],
            CreatedAt = time.GetUtcNow(),
        };
        var plans = await DevicePlanner.PlanAsync(db, deployment, load.Snapshot!, selection.Deployable.Select(d => (d.Device, d.State)).ToList(), ct);

        Guid[] deployableIds = [.. selection.Deployable.Select(d => d.Device.Id)];
        var current = await (
            from dd in db.DeviceDeployments.AsNoTracking()
            where deployableIds.Contains(dd.DeviceId) && dd.SupersededAt == null
            join d in db.Deployments on dd.DeploymentId equals d.Id
            join c in db.Campaigns on d.CampaignId equals c.Id
            select new { dd.DeviceId, Campaign = c.Name, d.Version })
            .ToListAsync(ct);
        var moves = await (
            from t in db.CampaignTargets.AsNoTracking()
            where deployableIds.Contains(t.DeviceId) && t.CampaignId != id
            join c in db.Campaigns on t.CampaignId equals c.Id
            select new { t.DeviceId, c.Id, c.Name })
            .ToListAsync(ct);

        var changes = plans
            .OrderBy(p => p.Device.Name, StringComparer.Ordinal).ThenBy(p => p.Device.Id)
            .Select(p =>
            {
                var row = selection.Deployable.Single(d => d.Device.Id == p.Device.Id);
                var now = current.SingleOrDefault(c => c.DeviceId == p.Device.Id);
                var from = moves.SingleOrDefault(m => m.DeviceId == p.Device.Id);
                return new DeviceChange(
                    new PreviewDevice(p.Device.Id, p.Device.Name, row.Status),
                    now is null ? null : new CurrentlyPlaying(now.Campaign, now.Version),
                    new WillPlay(campaign.Name, version),
                    from is null ? null : new CampaignRef(from.Id, from.Name),
                    p.Manifest?.TotalBytes,
                    p.Preparing);
            })
            .ToList();
        return TypedResults.Ok(new DeployPreview(playlist, [], changes, selection.Skipped));
    }

    /// <summary>
    /// Publishes (api-spec.md §4.6, steps 1 to 6). Honors <c>If-Match</c> against the campaign when
    /// sent. A deploy with nothing blocking always creates its deployment, even if every device has to
    /// wait for rotated renditions.
    /// </summary>
    private static async Task<Results<Created<DeployResult>, ValidationProblem, ProblemHttpResult>> DeployAsync(
        Guid id,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        IBackgroundJobClient jobs,
        ILoggerFactory loggers,
        HttpContext http,
        CancellationToken ct,
        DeployRequest? request = null)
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
            c => DeployOnceAsync(id, requested, userId, db, audit, time, thresholds.Value, http, c),
            ct,
            alsoRetry: e => SerializableTransaction.IsUniqueViolationOn(e, VersionKey));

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

        if (outcome.Blocking is not null)
        {
            return Problems.DeployBlocked(outcome.Blocking);
        }

        // After the commit: the rows are the queue, so a lost enqueue only delays ScheduleRotations' tick.
        if (outcome.Queued > 0)
        {
            RotationScheduling.EnqueueOnce(jobs, self: null, loggers.CreateLogger(typeof(DeployEndpoints)));
        }

        // A deploy that changed the audience gave the campaign a new ETag: say which (xmin changes on every write).
        var version = await db.Campaigns.AsNoTracking().Where(c => c.Id == id).Select(c => (uint?)c.Version).SingleOrDefaultAsync(ct);
        if (version is { } etag)
        {
            ETags.Set(http, etag);
        }

        return TypedResults.Created($"/api/v1/deployments/{outcome.Deployed!.Id}", outcome.Deployed);
    }

    /// <summary>
    /// One attempt at the transaction. It reads everything it checks after taking its locks, saves
    /// its own changes and leaves the commit to <see cref="SerializableTransaction"/>; a refusal
    /// returns before anything is written.
    /// </summary>
    private static async Task<DeployOutcome> DeployOnceAsync(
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
        if (!await db.Campaigns.AnyAsync(c => c.Id == id, ct))
        {
            return DeployOutcome.NotFoundResult;
        }

        // Devices first (§4.2): the ones asked for, or the campaign's targets as they are now.
        var ids = requested ?? await TargetsAsync(db, id, ct);
        var errors = new Dictionary<string, string[]>();
        await CampaignEndpoints.LockDevicesAsync(db, [], errors, ct, also: ids);
        var selection = await SelectAsync(db, ids, requested is not null, time, thresholds, errors, ct);
        if (errors.Count > 0)
        {
            return new DeployOutcome { Errors = errors };
        }

        Guid[] deployableIds = [.. selection.Deployable.Select(d => d.Device.Id).Order()];
        var sources = await CampaignEndpoints.SourcesAsync(db, deployableIds, id, ct);
        var campaign = (await CampaignEndpoints.LockCampaignsAsync(db, [id, .. sources], ct)).SingleOrDefault(c => c.Id == id);
        if (campaign is null)
        {
            return DeployOutcome.NotFoundResult;
        }

        if (!ETags.IfMatchAllows(http, campaign.Version))
        {
            return DeployOutcome.PreconditionFailedResult;
        }

        var load = await SnapshotLoader.LoadAsync(db, campaign.PlaylistId, ct);
        var blocking = Blocking(load, selection);
        if (blocking.Count > 0)
        {
            return new DeployOutcome { Blocking = blocking };
        }

        var snapshot = load.Snapshot!;
        var deployment = new Deployment
        {
            CampaignId = id,
            Version = await NextVersionAsync(db, id, ct),
            PlaylistId = campaign.PlaylistId,
            Snapshot = snapshot.ToJson(),
            TargetDeviceIds = deployableIds,
            ItemCount = snapshot.Items.Count,
            TotalBytes = snapshot.TotalBytes(),
            CreatedBy = userId,
        };
        db.Deployments.Add(deployment);

        // The manifests carry the deployment's created_at, which the save stamps: save it first.
        await db.SaveChangesAsync(ct);

        var plans = await DevicePlanner.PlanAsync(db, deployment, snapshot, selection.Deployable.Select(d => (d.Device, d.State)).ToList(), ct);

        // One manifest row per distinct display (D7); devices with the same bytes share it.
        var manifests = plans.Where(p => !p.Preparing)
            .Select(p => p.Manifest!)
            .DistinctBy(m => m.ContentHash)
            .ToDictionary(
                m => m.ContentHash,
                m => new DeploymentManifest { DeploymentId = deployment.Id, ContentHash = m.ContentHash, ManifestJson = m.Json });
        db.DeploymentManifests.AddRange(manifests.Values);

        // Step 3: a device's earlier wait ends with this assignment, whichever way it goes.
        await db.DevicePendingAssignments.Where(p => deployableIds.Contains(p.DeviceId)).ExecuteDeleteAsync(ct);

        var now = time.GetUtcNow().ToUniversalTime();
        var queued = 0;
        var preparing = plans.Where(p => p.Preparing).ToList();
        foreach (var plan in preparing)
        {
            db.DevicePendingAssignments.Add(new DevicePendingAssignment { DeviceId = plan.Device.Id, DeploymentId = deployment.Id, AssignedBy = userId });
        }

        foreach (var (checksum, rotation) in preparing.SelectMany(p => p.Missing.Select(m => (m, p.Device.Rotation))).Distinct())
        {
            queued += await RotationQueueing.QueueAsync(db, checksum, [rotation], ct);
        }

        // Step 4: the devices that got a manifest replace their open row with a pending one.
        var assigned = plans.Where(p => !p.Preparing).ToList();
        Guid[] assignedIds = [.. assigned.Select(p => p.Device.Id).Order()];
        await db.DeviceDeployments
            .Where(dd => assignedIds.Contains(dd.DeviceId) && dd.SupersededAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(dd => dd.SupersededAt, now), ct);
        foreach (var plan in assigned)
        {
            db.DeviceDeployments.Add(new DeviceDeployment
            {
                DeviceId = plan.Device.Id,
                DeploymentId = deployment.Id,
                ManifestId = manifests[plan.Manifest!.ContentHash].Id,
                AssignedBy = userId,
            });
        }

        // Step 5 (D10): the devices join this campaign's audience and leave any other's.
        var current = await TargetsAsync(db, id, ct);
        var targets = await CampaignEndpoints.SetTargetsAsync(db, audit, campaign, [.. current.Union(deployableIds)], time, ct);
        if (targets is not null)
        {
            // The ETag is the campaign row's version: a change of audience must move it.
            db.Entry(campaign).Property(c => c.UpdatedAt).IsModified = true;
        }

        // Step 6.
        audit.Record("deployment.published", deployment, new Dictionary<string, object?>
        {
            ["campaignId"] = id,
            ["version"] = deployment.Version,
            ["deviceIds"] = assignedIds,
            ["preparingDeviceIds"] = preparing.Select(p => p.Device.Id).Order().ToList(),
            ["skipped"] = selection.Skipped,
            ["manifests"] = manifests.Count,
            ["targets"] = targets,
        });
        await db.SaveChangesAsync(ct);

        return new DeployOutcome
        {
            Queued = queued,
            Deployed = new DeployResult(
                deployment.Id,
                deployment.Version,
                new CampaignRef(campaign.Id, campaign.Name),
                deployment.CreatedAt,
                deployment.ItemCount,
                deployment.TotalBytes,
                assignedIds,
                [.. preparing.Select(p => p.Device.Id).Order()],
                selection.Skipped),
        };
    }

    private static async Task<Guid[]> TargetsAsync(SignoraDbContext db, Guid campaignId, CancellationToken ct) =>
        [.. await db.CampaignTargets.Where(t => t.CampaignId == campaignId).Select(t => t.DeviceId).OrderBy(d => d).ToListAsync(ct)];

    /// <summary>
    /// Per campaign, so the first is 1. Uniqueness rests on the <c>(campaign_id, version)</c> unique index
    /// and the retry (a writer that took the same number fails, as a serialization failure or, if PostgreSQL
    /// reports it so, a unique violation of <see cref="VersionKey"/>, and starts over), not on the
    /// campaign lock: a waiter's snapshot can predate the number the lock holder took.
    /// </summary>
    private const string VersionKey = "deployment_campaign_id_version_key";

    private static async Task<int> NextVersionAsync(SignoraDbContext db, Guid campaignId, CancellationToken ct) =>
        (await db.Deployments.Where(d => d.CampaignId == campaignId).MaxAsync(d => (int?)d.Version, ct) ?? 0) + 1;

    /// <summary>The playlist's reasons, and that there is no one to deploy to.</summary>
    private static List<DeployBlocker> Blocking(SnapshotLoad load, DeviceSelection selection) =>
        selection.Deployable.Count == 0 ? [.. load.Blocking, new DeployBlocker("no_devices")] : [.. load.Blocking];

    /// <summary>
    /// Reads the devices (locked, in a deploy) and splits them: a revoked or not yet activated one is
    /// skipped and the rest can be deployed to. A requested ID that is no device of this organization
    /// is <c>400</c>, the same for an unknown and another organization's.
    /// </summary>
    private static async Task<DeviceSelection> SelectAsync(
        SignoraDbContext db,
        Guid[] ids,
        bool requested,
        TimeProvider time,
        DeviceStatusThresholds thresholds,
        Dictionary<string, string[]> errors,
        CancellationToken ct)
    {
        var rows = await db.DevicesWithStatus(time.GetUtcNow(), thresholds).AsNoTracking()
            .Where(r => ids.Contains(r.Device.Id))
            .OrderBy(r => r.Device.Id)
            .ToListAsync(ct);
        if (requested && rows.Count != ids.Length)
        {
            errors["deviceIds"] = ["Every device must exist."];
        }

        var skipped = rows
            .Where(r => r.Device.RevokedAt is not null || r.Device.ActivatedAt is null)
            .Select(r => new SkippedDevice(r.Device.Id, r.Device.RevokedAt is not null ? "device_revoked" : "device_not_activated"))
            .ToList();
        var deployable = rows.Where(r => r.Device.RevokedAt is null && r.Device.ActivatedAt is not null).ToList();
        return new DeviceSelection(deployable, skipped);
    }

    private sealed record DeviceSelection(IReadOnlyList<DeviceWithStatus> Deployable, IReadOnlyList<SkippedDevice> Skipped);

    /// <summary>What one attempt decided: a refusal (the first that is set) or the new deployment.</summary>
    private sealed class DeployOutcome
    {
        public static readonly DeployOutcome NotFoundResult = new() { NotFound = true };
        public static readonly DeployOutcome PreconditionFailedResult = new() { PreconditionFailed = true };

        public bool NotFound { get; init; }
        public bool PreconditionFailed { get; init; }
        public Dictionary<string, string[]>? Errors { get; init; }
        public IReadOnlyList<DeployBlocker>? Blocking { get; init; }
        public DeployResult? Deployed { get; init; }

        /// <summary>Rotated renditions this attempt queued.</summary>
        public int Queued { get; init; }
    }
}
