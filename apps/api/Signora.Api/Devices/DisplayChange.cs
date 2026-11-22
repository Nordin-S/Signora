using Microsoft.EntityFrameworkCore;
using Signora.Core.CrossTenant;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Organizations;

namespace Signora.Api.Devices;

/// <summary>What a display change did for one device (<see cref="DisplayChange.ReresolveAsync"/>).</summary>
/// <param name="Preparing">The new rotation's renditions are not all ready: the assignment waits (D26).</param>
/// <param name="Queued">Rotated renditions this change queued; the caller enqueues the job after the commit.</param>
internal sealed record Reresolution(bool Preparing, int Queued);

/// <summary>
/// A display change (rotation, resolution override, default fit) re-resolves the device's desired manifest
/// (D7, database-schema.md §2.6.1). Run inside the caller's <c>SERIALIZABLE</c> transaction, with the device
/// locked (<c>FOR UPDATE</c>) and its change saved, in that order (§4.2).
/// </summary>
internal static class DisplayChange
{
    /// <summary>The fields a display change is made of.</summary>
    public static (short Rotation, int? Width, int? Height, Fit? Fit) Display(Device d) =>
        (d.Rotation, d.ResolutionOverrideWidth, d.ResolutionOverrideHeight, d.DefaultFit);

    /// <summary>
    /// Re-resolves the deployment of the device's pending row if it has one, otherwise that of its open
    /// row, so a waiting deploy is never dropped; null when it has neither. The pending row is replaced
    /// (the latest assignment wins) and the resolver, in this transaction, assigns it at once when the
    /// renditions are ready: it repoints the open row, or supersedes it for a waiting deploy.
    /// </summary>
    public static async Task<Reresolution?> ReresolveAsync(
        SignoraDbContext db, PendingAssignmentResolver resolver, Guid userId, Device device, CancellationToken ct)
    {
        if (device.RevokedAt is not null || device.ActivatedAt is null)
        {
            return null;
        }

        var pending = await db.DevicePendingAssignments.AsNoTracking()
            .Where(p => p.DeviceId == device.Id).Select(p => (Guid?)p.DeploymentId).SingleOrDefaultAsync(ct);
        var open = await db.DeviceDeployments.AsNoTracking()
            .Where(dd => dd.DeviceId == device.Id && dd.SupersededAt == null).Select(dd => (Guid?)dd.DeploymentId).SingleOrDefaultAsync(ct);
        if ((pending ?? open) is not { } deploymentId)
        {
            return null;
        }

        var deployment = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == deploymentId, ct);
        var snapshot = DeploymentSnapshot.FromJson(deployment.Snapshot);
        var state = await db.DeviceStates.AsNoTracking().SingleOrDefaultAsync(s => s.DeviceId == device.Id, ct);
        var plan = (await DevicePlanner.PlanAsync(db, deployment, snapshot, [(device, state)], ct)).Single();

        // Queueing also puts a failed rendition back to queued: a display change is a new cause for it.
        var queued = 0;
        foreach (var checksum in plan.Missing)
        {
            queued += await RotationQueueing.QueueAsync(db, checksum, [device.Rotation], ct);
        }

        await db.DevicePendingAssignments.Where(p => p.DeviceId == device.Id).ExecuteDeleteAsync(ct);
        db.DevicePendingAssignments.Add(new DevicePendingAssignment { DeviceId = device.Id, DeploymentId = deploymentId, AssignedBy = userId });
        await db.SaveChangesAsync(ct);

        var outcome = await resolver.ResolveOnceAsync(db, db.Tenant.OrganizationId!.Value, device.Id, ct);
        return new Reresolution(outcome is PendingResolution.Waiting or PendingResolution.Failed, queued);
    }
}
