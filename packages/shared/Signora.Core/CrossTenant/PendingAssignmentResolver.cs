using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Media;
using Signora.Core.Tenancy;

namespace Signora.Core.CrossTenant;

/// <summary>What one pass over a pending assignment decided.</summary>
public enum PendingResolution
{
    /// <summary>The row was gone or replaced by the time the device was locked: nothing to do.</summary>
    Gone,

    /// <summary>The device is revoked or not activated: the row was deleted, nothing assigned.</summary>
    Skipped,

    /// <summary>Renditions are still queued or being made: the row stays <c>preparing</c>.</summary>
    Waiting,

    /// <summary>A rendition failed: the row is <c>failed</c> (<c>rendition_failed</c>).</summary>
    Failed,

    /// <summary>Assigned (a new pending <c>device_deployment</c> or a repoint) and the row deleted.</summary>
    Assigned,

    /// <summary>The manifest is the one the open row already has (a display change that changed nothing): the row was deleted.</summary>
    Unchanged,
}

/// <summary>
/// Resolves pending assignments (D26, infrastructure.md §4.2, database-schema.md §2.6.1). The scan spans
/// organizations, so it lives here; the work on each row runs under that row's <see cref="TenantContext"/>
/// in a context of its own, in one <c>SERIALIZABLE</c> transaction (<see cref="SerializableTransaction"/>,
/// run again whole on a conflict).
/// </summary>
/// <remarks>
/// Lock order is the deploy's (database-schema.md §4.2): the device row first, then its pending row.
/// Everything the decision rests on is read after both locks, so a deploy or display change that
/// replaced the pending row meanwhile makes this attempt fail with a serialization failure and the
/// retry resolves the newer row; the delete names the row that was read (<c>deployment_id</c> and
/// <c>assigned_at</c>).
/// </remarks>
public sealed partial class PendingAssignmentResolver(
    DbContextOptions<SignoraDbContext> options, TimeProvider time, ILogger<PendingAssignmentResolver> logger)
{
    private const string InternalError = "internal_error";
    private const string ManifestKey = "deployment_manifest_deployment_id_content_hash_key";

    /// <summary>
    /// Resolves every pending row (<c>preparing</c> or <c>failed</c>: a failed one whose renditions were
    /// queued again by a new cause goes back to <c>preparing</c>). A row that fails for any reason but
    /// cancellation is logged and left for the next pass, and does not stop the others.
    /// </summary>
    public async Task ResolveAllAsync(CancellationToken ct)
    {
        List<(Guid DeviceId, Guid OrganizationId)> rows;
        try
        {
            await using var scan = new SignoraDbContext(options, new TenantContext());
            rows = [.. (await scan.DevicePendingAssignments.IgnoreQueryFilters().AsNoTracking()
                .OrderBy(p => p.AssignedAt)
                .Select(p => new { p.DeviceId, p.OrganizationId })
                .ToListAsync(ct))
                .Select(p => (p.DeviceId, p.OrganizationId))];
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogScanFailed(logger, e);
            return;
        }

        foreach (var (deviceId, organizationId) in rows)
        {
            try
            {
                await ResolveAsync(organizationId, deviceId, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (IsTransient(e))
                {
                    LogRowTransient(logger, e, deviceId);
                }
                else
                {
                    await MarkBrokenAsync(organizationId, deviceId, e, ct);
                }
            }
        }
    }

    /// <summary>A database or network failure: the next pass tries again. Anything else is a row that cannot be resolved.</summary>
    private static bool IsTransient(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is NpgsqlException or TimeoutException or IOException)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A row that cannot be resolved (an unreadable snapshot, a deployment that is gone) becomes
    /// <c>failed</c> with <c>internal_error</c>, so the dashboard shows it, and is logged as an error once;
    /// later passes find it marked and say nothing.
    /// </summary>
    private async Task MarkBrokenAsync(Guid organizationId, Guid deviceId, Exception exception, CancellationToken ct)
    {
        try
        {
            var tenant = new TenantContext();
            tenant.Set(organizationId);
            await using var db = new SignoraDbContext(options, tenant);
            var changed = await db.DevicePendingAssignments
                .Where(p => p.DeviceId == deviceId && !(p.Status == PendingAssignmentStatus.Failed && p.ErrorCode == InternalError))
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(p => p.Status, PendingAssignmentStatus.Failed)
                        .SetProperty(p => p.ErrorCode, InternalError),
                    ct);
            if (changed > 0)
            {
                LogRowBroken(logger, exception, deviceId);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            LogRowTransient(logger, e, deviceId);
        }
    }

    /// <summary>One device's pending row, under its organization's tenant.</summary>
    public async Task<PendingResolution> ResolveAsync(Guid organizationId, Guid deviceId, CancellationToken ct)
    {
        var tenant = new TenantContext();
        tenant.Set(organizationId);
        await using var db = new SignoraDbContext(options, tenant);
        var outcome = await SerializableTransaction.RunAsync(
            db,
            c => ResolveOnceAsync(db, organizationId, deviceId, c),
            ct,
            alsoRetry: e => SerializableTransaction.IsUniqueViolationOn(e, ManifestKey));
        if (outcome is PendingResolution.Assigned or PendingResolution.Skipped or PendingResolution.Unchanged)
        {
            LogResolved(logger, deviceId, outcome);
        }

        return outcome;
    }

    /// <summary>
    /// One attempt, in the caller's transaction: <see cref="ResolveAsync"/> runs it in its own, and a
    /// display change (api-spec.md §4.2) runs it in the transaction that changed the device, which must be
    /// <c>SERIALIZABLE</c> and have saved its own changes. The caller has not locked the pending row (this does).
    /// </summary>
    public async Task<PendingResolution> ResolveOnceAsync(SignoraDbContext db, Guid organizationId, Guid deviceId, CancellationToken ct)
    {
        // Device first, then its pending row: the deploy's order. The SQL repeats the tenant filter,
        // which EF applies only outside raw SQL.
        var device = await db.Devices
            .FromSql($"""
                SELECT *, xmin FROM device
                WHERE id = {deviceId} AND organization_id = {organizationId}
                FOR UPDATE
                """)
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        var pending = await db.DevicePendingAssignments
            .FromSql($"""
                SELECT * FROM device_pending_assignment
                WHERE device_id = {deviceId} AND organization_id = {organizationId}
                FOR UPDATE
                """)
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (pending is null)
        {
            return PendingResolution.Gone;
        }

        if (device is null || device.RevokedAt is not null || device.ActivatedAt is null)
        {
            await DeleteAsync(db, pending, ct);
            return PendingResolution.Skipped;
        }

        var deployment = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == pending.DeploymentId, ct);
        var snapshot = DeploymentSnapshot.FromJson(deployment.Snapshot);
        var state = await db.DeviceStates.AsNoTracking().SingleOrDefaultAsync(s => s.DeviceId == deviceId, ct);
        var plan = (await DevicePlanner.PlanAsync(db, deployment, snapshot, [(device, state)], ct)).Single();

        if (plan.Manifest is null)
        {
            return await WaitAsync(db, deviceId, pending, device.Rotation, plan.Missing, ct);
        }

        // Delete first: if the row is not the one that was read (it cannot be, under the lock), nothing is assigned.
        if (!await DeleteAsync(db, pending, ct))
        {
            return PendingResolution.Gone;
        }

        // Reuse the manifest row of the same bytes: another device, or the same one before a display change, made it.
        var manifest = await db.DeploymentManifests.AsNoTracking()
            .SingleOrDefaultAsync(m => m.DeploymentId == deployment.Id && m.ContentHash == plan.Manifest.ContentHash, ct);
        if (manifest is null)
        {
            manifest = new DeploymentManifest
            {
                DeploymentId = deployment.Id,
                ContentHash = plan.Manifest.ContentHash,
                ManifestJson = plan.Manifest.Json,
            };
            db.DeploymentManifests.Add(manifest);
        }

        var open = await db.DeviceDeployments.SingleOrDefaultAsync(dd => dd.DeviceId == deviceId && dd.SupersededAt == null, ct);
        var now = time.GetUtcNow().ToUniversalTime();
        if (open is not null && open.DeploymentId == deployment.Id)
        {
            // A display change (D7): the deployment stays, the manifest changes, the device fetches it again.
            if (open.ManifestId == manifest.Id)
            {
                return PendingResolution.Unchanged;
            }

            open.ManifestId = manifest.Id;
            open.Status = DeviceDeploymentStatus.Pending;
            open.StatusAt = now;
            open.BytesTotal = open.BytesDone = null;
            open.FilesTotal = open.FilesDone = null;
            open.ErrorCode = open.ErrorMessage = null;
        }
        else
        {
            if (open is not null)
            {
                await db.DeviceDeployments
                    .Where(dd => dd.Id == open.Id && dd.SupersededAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(dd => dd.SupersededAt, now), ct);
            }

            db.DeviceDeployments.Add(new DeviceDeployment
            {
                DeviceId = deviceId,
                DeploymentId = deployment.Id,
                ManifestId = manifest.Id,
                AssignedBy = pending.AssignedBy,
            });
        }

        await db.SaveChangesAsync(ct);
        return PendingResolution.Assigned;
    }

    /// <summary>
    /// The manifest cannot be built yet. Rows missing altogether (purged) are queued; a failed rendition
    /// fails the row; a failed row none of whose renditions is failed any more (queued again by a new
    /// cause) goes back to <c>preparing</c>.
    /// </summary>
    private async Task<PendingResolution> WaitAsync(
        SignoraDbContext db, Guid deviceId, DevicePendingAssignment pending, short rotation, IReadOnlyList<string> missing, CancellationToken ct)
    {
        var rows = await db.RotatedRenditions.AsNoTracking()
            .Where(r => r.Rotation == rotation && missing.Contains(r.BaseChecksum))
            .Select(r => new { r.BaseChecksum, r.Status })
            .ToListAsync(ct);

        // Nothing else would ever queue a missing row; a base rendition that is gone then fails it (base_missing).
        foreach (var checksum in missing.Where(c => rows.All(r => r.BaseChecksum != c)))
        {
            await RotationQueueing.QueueAsync(db, checksum, [rotation], ct);
        }

        var failed = rows.Any(r => r.Status == RotationStatus.Failed);
        var target = failed ? PendingAssignmentStatus.Failed : PendingAssignmentStatus.Preparing;
        if (pending.Status != target)
        {
            var code = failed ? "rendition_failed" : null;
            await db.DevicePendingAssignments
                .Where(p => p.DeviceId == pending.DeviceId && p.DeploymentId == pending.DeploymentId && p.AssignedAt == pending.AssignedAt)
                .ExecuteUpdateAsync(
                    s => s
                        .SetProperty(p => p.Status, target)
                        .SetProperty(p => p.ErrorCode, code),
                    ct);
            LogStatus(logger, deviceId, target);
        }
        else
        {
            LogStill(logger, deviceId, target);
        }

        return failed ? PendingResolution.Failed : PendingResolution.Waiting;
    }

    /// <summary>Deletes the row that was read: same device, deployment and <c>assigned_at</c>. False if it was another.</summary>
    private static async Task<bool> DeleteAsync(SignoraDbContext db, DevicePendingAssignment pending, CancellationToken ct) =>
        await db.DevicePendingAssignments
            .Where(p => p.DeviceId == pending.DeviceId && p.DeploymentId == pending.DeploymentId && p.AssignedAt == pending.AssignedAt)
            .ExecuteDeleteAsync(ct) == 1;

    [LoggerMessage(LogLevel.Information, "Pending assignment of device {DeviceId} resolved: {Outcome}")]
    private static partial void LogResolved(ILogger logger, Guid deviceId, PendingResolution outcome);

    [LoggerMessage(LogLevel.Information, "Pending assignment of device {DeviceId} is now {Status}")]
    private static partial void LogStatus(ILogger logger, Guid deviceId, PendingAssignmentStatus status);

    [LoggerMessage(LogLevel.Debug, "Pending assignment of device {DeviceId} is still {Status}")]
    private static partial void LogStill(ILogger logger, Guid deviceId, PendingAssignmentStatus status);

    [LoggerMessage(LogLevel.Warning, "Resolving the pending assignment of device {DeviceId} failed; the next pass tries again")]
    private static partial void LogRowTransient(ILogger logger, Exception exception, Guid deviceId);

    [LoggerMessage(LogLevel.Error, "The pending assignment of device {DeviceId} cannot be resolved; marked failed (internal_error)")]
    private static partial void LogRowBroken(ILogger logger, Exception exception, Guid deviceId);

    [LoggerMessage(LogLevel.Error, "Listing pending assignments failed; the next pass tries again")]
    private static partial void LogScanFailed(ILogger logger, Exception exception);
}
