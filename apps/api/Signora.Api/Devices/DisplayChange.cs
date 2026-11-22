using System.Text.Json;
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

        var pending = await db.DevicePendingAssignments.AsNoTracking().SingleOrDefaultAsync(p => p.DeviceId == device.Id, ct);
        var open = await db.DeviceDeployments.AsNoTracking()
            .Where(dd => dd.DeviceId == device.Id && dd.SupersededAt == null).Select(dd => (Guid?)dd.DeploymentId).SingleOrDefaultAsync(ct);

        // A pending row whose deployment or snapshot cannot be read can never be resolved (the resolver marks
        // such a row failed, internal_error): it must not block the change, so it is dropped, and the open row's
        // deployment is re-resolved instead.
        var loaded = pending is null ? null : await TryLoadAsync(db, pending.DeploymentId, ct);
        if (pending is not null && loaded is null)
        {
            await db.DevicePendingAssignments.Where(p => p.DeviceId == device.Id).ExecuteDeleteAsync(ct);
            pending = null;
        }

        loaded ??= open is { } openId ? await TryLoadAsync(db, openId, ct) : null;
        if (loaded is not var (deployment, snapshot))
        {
            return null;
        }

        var state = await db.DeviceStates.AsNoTracking().SingleOrDefaultAsync(s => s.DeviceId == device.Id, ct);
        var plan = (await DevicePlanner.PlanAsync(db, deployment, snapshot, [(device, state)], ct)).Single();

        // Queueing also puts a failed rendition back to queued: a display change is a new cause for it.
        var queued = 0;
        foreach (var checksum in plan.Missing)
        {
            queued += await RotationQueueing.QueueAsync(db, checksum, [device.Rotation], ct);
        }

        // The row is replaced, but a waiting deploy keeps who assigned it and since when.
        await db.DevicePendingAssignments.Where(p => p.DeviceId == device.Id).ExecuteDeleteAsync(ct);
        var replaced = new DevicePendingAssignment { DeviceId = device.Id, DeploymentId = deployment.Id, AssignedBy = pending is null ? userId : pending.AssignedBy };
        if (pending is not null)
        {
            replaced.AssignedAt = pending.AssignedAt;
        }

        db.DevicePendingAssignments.Add(replaced);
        await db.SaveChangesAsync(ct);

        var outcome = await resolver.ResolveOnceAsync(db, db.Tenant.OrganizationId!.Value, device.Id, ct);
        return new Reresolution(outcome is PendingResolution.Waiting or PendingResolution.Failed, queued);
    }

    /// <summary>The deployment and its snapshot, or null when either cannot be read (a deployment that is gone, a snapshot that does not parse).</summary>
    private static async Task<(Deployment, DeploymentSnapshot)?> TryLoadAsync(SignoraDbContext db, Guid deploymentId, CancellationToken ct)
    {
        var deployment = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == deploymentId, ct);
        if (deployment is null)
        {
            return null;
        }

        try
        {
            return (deployment, DeploymentSnapshot.FromJson(deployment.Snapshot));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or NullReferenceException)
        {
            return null;
        }
    }
}
