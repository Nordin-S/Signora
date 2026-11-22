using Microsoft.EntityFrameworkCore;
using Signora.Core.Audit;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Media;

namespace Signora.Api.Campaigns;

/// <summary>
/// What an assignment did, for the caller's audit entry and response (<see cref="DeploymentAssignment"/>).
/// </summary>
/// <param name="Manifests">The distinct manifests the assigned devices point at.</param>
/// <param name="NewManifests">Of those, the ones this assignment inserted; a redeploy reuses by hash.</param>
/// <param name="Queued">Rotated renditions queued; the caller enqueues the job after the commit.</param>
/// <param name="Targets">The audience change (D10), or null when there was none.</param>
internal sealed record AssignmentResult(
    IReadOnlyList<Guid> AssignedDeviceIds,
    IReadOnlyList<Guid> PreparingDeviceIds,
    int Manifests,
    int NewManifests,
    int Queued,
    Dictionary<string, object?>? Targets);

/// <summary>
/// Steps 3 to 5 of the deploy transaction (api-spec.md §4.6), shared by a deploy (a deployment just
/// inserted) and a redeploy (an existing one): resolve each device's manifest from the deployment's
/// snapshot, wait for missing rotated renditions, supersede the open rows, insert the pending ones and
/// move the devices into the campaign's audience. Run inside the caller's serializable transaction,
/// with the devices and the campaigns (the deployment's and those a device leaves) already locked, in
/// that order (database-schema.md §4.2). It changes the context and leaves the save to the caller, who
/// adds its audit entry first.
/// </summary>
internal static class DeploymentAssignment
{
    private const string ManifestKey = "deployment_manifest_deployment_id_content_hash_key";
    private const string OpenKey = "device_deployment_open_key";

    /// <summary>
    /// A unique violation PostgreSQL may report instead of a serialization failure when two assignments
    /// insert the same manifest row (a redeploy of one deployment) or an open row: the caller runs again.
    /// </summary>
    public static bool IsKeyRace(Exception exception) =>
        SerializableTransaction.IsUniqueViolationOn(exception, ManifestKey) || SerializableTransaction.IsUniqueViolationOn(exception, OpenKey);

    public static async Task<AssignmentResult> AssignAsync(
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        Guid userId,
        Deployment deployment,
        DeploymentSnapshot snapshot,
        Campaign campaign,
        IReadOnlyList<DeviceWithStatus> deployable,
        CancellationToken ct)
    {
        Guid[] deployableIds = [.. deployable.Select(d => d.Device.Id).Order()];
        var plans = await DevicePlanner.PlanAsync(db, deployment, snapshot, deployable.Select(d => (d.Device, d.State)).ToList(), ct);

        // One manifest row per distinct display (D7); devices with the same bytes share it. A redeploy meets
        // the rows its deployment already has and points at them: the same display makes the same bytes.
        var built = plans.Where(p => !p.Preparing).Select(p => p.Manifest!).DistinctBy(m => m.ContentHash).ToList();
        string[] hashes = [.. built.Select(m => m.ContentHash)];
        var manifestIds = await db.DeploymentManifests.AsNoTracking()
            .Where(m => m.DeploymentId == deployment.Id && hashes.Contains(m.ContentHash))
            .ToDictionaryAsync(m => m.ContentHash, m => m.Id, ct);
        var inserted = 0;
        foreach (var manifest in built.Where(m => !manifestIds.ContainsKey(m.ContentHash)))
        {
            var row = new DeploymentManifest { DeploymentId = deployment.Id, ContentHash = manifest.ContentHash, ManifestJson = manifest.Json };
            db.DeploymentManifests.Add(row);
            manifestIds[manifest.ContentHash] = row.Id;
            inserted++;
        }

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

        // Step 4: the devices that got a manifest replace their open row with a pending one. A device whose
        // open row already is this deployment with this manifest keeps it: the bytes and the ETag do not
        // change, so it would never report again and a new pending row would stay pending.
        var assigned = plans.Where(p => !p.Preparing).ToList();
        Guid[] assignedIds = [.. assigned.Select(p => p.Device.Id).Order()];
        var openHere = await db.DeviceDeployments.AsNoTracking()
            .Where(dd => assignedIds.Contains(dd.DeviceId) && dd.SupersededAt == null && dd.DeploymentId == deployment.Id)
            .ToDictionaryAsync(dd => dd.DeviceId, dd => dd.ManifestId, ct);
        var changed = assigned.Where(p => openHere.GetValueOrDefault(p.Device.Id) != manifestIds[p.Manifest!.ContentHash]).ToList();
        Guid[] changedIds = [.. changed.Select(p => p.Device.Id).Order()];
        await db.DeviceDeployments
            .Where(dd => changedIds.Contains(dd.DeviceId) && dd.SupersededAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(dd => dd.SupersededAt, now), ct);
        foreach (var plan in changed)
        {
            db.DeviceDeployments.Add(new DeviceDeployment
            {
                DeviceId = plan.Device.Id,
                DeploymentId = deployment.Id,
                ManifestId = manifestIds[plan.Manifest!.ContentHash],
                AssignedBy = userId,
            });
        }

        // Step 5 (D10): the devices join this campaign's audience and leave any other's.
        var current = await DeployEndpoints.TargetsAsync(db, campaign.Id, ct);
        var targets = await CampaignEndpoints.SetTargetsAsync(db, audit, campaign, [.. current.Union(deployableIds)], time, ct);
        if (targets is not null)
        {
            // The ETag is the campaign row's version: a change of audience must move it.
            db.Entry(campaign).Property(c => c.UpdatedAt).IsModified = true;
        }

        return new AssignmentResult(
            assignedIds,
            [.. preparing.Select(p => p.Device.Id).Order()],
            built.Count,
            inserted,
            queued,
            targets);
    }
}
