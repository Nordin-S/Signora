using System.Data;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Signora.Api.Campaigns;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Devices;

namespace Signora.Api.Dashboard;

/// <summary>
/// The dashboard (api-spec.md §4.8): counts, recent deployments and derived alerts in a fixed number of
/// queries, whatever the number of devices. Tenant isolation comes from the query filters alone.
/// </summary>
internal static class DashboardEndpoints
{
    public const int RecentDeployments = 5;

    /// <summary>The most devices the alerts name, so the answer stays small when many devices are down.</summary>
    public const int MaxAlertDevices = 100;

    public static RouteGroupBuilder MapDashboardEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/dashboard", GetAsync);
        return api;
    }

    private static async Task<Ok<DashboardResponse>> GetAsync(
        SignoraDbContext db,
        TimeProvider time,
        IOptions<DeviceStatusThresholds> thresholds,
        CancellationToken ct)
    {
        var devices = db.DevicesWithStatus(time.GetUtcNow(), thresholds.Value).AsNoTracking();

        // One read-only snapshot, so the counts, deployments and alerts are one state without the
        // predicate locks (and 40001s for writers) a serializable read would take.
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var byStatus = await devices.Where(r => r.Status != DeviceStatus.Revoked)
            .GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Status, g => g.Count, ct);
        int Count(DeviceStatus status) => byStatus.GetValueOrDefault(status);
        var counts = new DashboardDevices(
            byStatus.Values.Sum(),
            Count(DeviceStatus.Online),
            Count(DeviceStatus.Offline),
            Count(DeviceStatus.Degraded),
            Count(DeviceStatus.Pending));

        var activeCampaigns = await (
            from dd in db.DeviceDeployments.AsNoTracking()
            where dd.SupersededAt == null
            join d in db.Deployments.AsNoTracking() on dd.DeploymentId equals d.Id
            select d.CampaignId)
            .Distinct()
            .CountAsync(ct);
        var mediaAssets = await db.MediaAssets.AsNoTracking().CountAsync(ct);

        var (alerts, alertDevices) = await AlertsAsync(db, devices, ct);
        var body = new DashboardResponse(counts, activeCampaigns, mediaAssets, await RecentAsync(db, ct), alerts, alertDevices);
        await transaction.CommitAsync(ct);
        return TypedResults.Ok(body);
    }

    /// <summary>
    /// The newest deployments with their per-device counts, as the deployment status counts them: a device
    /// waiting for renditions counts as preparing, else its open row, else its latest closed one. Three
    /// queries: the deployments, their device rows, their waiting assignments.
    /// </summary>
    private static async Task<IReadOnlyList<DashboardDeployment>> RecentAsync(SignoraDbContext db, CancellationToken ct)
    {
        var recent = await (
            from d in db.Deployments.AsNoTracking()
            join c in db.Campaigns.AsNoTracking() on d.CampaignId equals c.Id
            orderby d.CreatedAt descending, d.Id descending
            select new { d.Id, d.Version, d.CreatedAt, Campaign = new CampaignRef(c.Id, c.Name) })
            .Take(RecentDeployments)
            .ToListAsync(ct);
        Guid[] ids = [.. recent.Select(d => d.Id)];
        var rows = await db.DeviceDeployments.AsNoTracking()
            .Where(r => ids.Contains(r.DeploymentId))
            .Select(r => new { r.DeploymentId, r.DeviceId, r.Status, r.SupersededAt, r.AssignedAt, r.Id })
            .ToListAsync(ct);
        var waiting = await db.DevicePendingAssignments.AsNoTracking()
            .Where(p => ids.Contains(p.DeploymentId))
            .Select(p => new { p.DeploymentId, p.DeviceId, p.Status })
            .ToListAsync(ct);

        return [.. recent.Select(d =>
        {
            var statuses = new Dictionary<Guid, DeploymentDeviceStatus>();
            foreach (var group in rows.Where(r => r.DeploymentId == d.Id).GroupBy(r => r.DeviceId))
            {
                var row = group
                    .OrderBy(r => r.SupersededAt is null ? 0 : 1).ThenByDescending(r => r.AssignedAt).ThenByDescending(r => r.Id)
                    .First();
                statuses[group.Key] = row.SupersededAt is not null
                    ? DeploymentDeviceStatus.Superseded
                    : DeploymentEndpoints.Open(row.Status);
            }

            foreach (var p in waiting.Where(p => p.DeploymentId == d.Id))
            {
                statuses[p.DeviceId] = p.Status == PendingAssignmentStatus.Failed
                    ? DeploymentDeviceStatus.PreparingFailed
                    : DeploymentDeviceStatus.Preparing;
            }

            int Count(DeploymentDeviceStatus status) => statuses.Values.Count(s => s == status);
            return new DashboardDeployment(
                d.Id,
                d.Campaign,
                d.Version,
                d.CreatedAt,
                new DeploymentDeviceCounts(
                    statuses.Count,
                    Count(DeploymentDeviceStatus.Preparing),
                    Count(DeploymentDeviceStatus.PreparingFailed),
                    Count(DeploymentDeviceStatus.Pending),
                    Count(DeploymentDeviceStatus.Downloading),
                    Count(DeploymentDeviceStatus.Staged),
                    Count(DeploymentDeviceStatus.Active),
                    Count(DeploymentDeviceStatus.Failed),
                    Count(DeploymentDeviceStatus.Superseded)));
        })];
    }

    /// <summary>
    /// One query over the devices that need attention: offline ones, those whose open deployment failed,
    /// and reachable ones that report no display. An offline device reports nothing new, so its display is
    /// not alerted on; a revoked or pending device has no alerts.
    /// </summary>
    private static async Task<(IReadOnlyList<DashboardAlert> Alerts, int Devices)> AlertsAsync(
        SignoraDbContext db, IQueryable<DeviceWithStatus> devices, CancellationToken ct)
    {
        var open = db.DeviceDeployments.AsNoTracking().Where(dd => dd.SupersededAt == null);
        var needing = devices
            .Where(r => r.Status == DeviceStatus.Online || r.Status == DeviceStatus.Degraded || r.Status == DeviceStatus.Offline)
            .LeftJoin(open, r => r.Device.Id, dd => dd.DeviceId, (r, dd) => new { Device = r, Deployment = dd })
            .Where(x => x.Device.Status == DeviceStatus.Offline
                || x.Deployment!.Status == DeviceDeploymentStatus.Failed
                || x.Device.State!.DisplayConnected == false);
        var total = await needing.CountAsync(ct);
        var rows = await needing
            .OrderBy(x => x.Device.Device.Name).ThenBy(x => x.Device.Device.Id)
            .Select(x => new
            {
                x.Device.Device.Id,
                x.Device.Device.Name,
                x.Device.Status,
                x.Device.Device.ActivatedAt,
                LastSeenAt = x.Device.State == null ? (DateTimeOffset?)null : x.Device.State.LastSeenAt,
                DisplayConnected = x.Device.State == null ? null : x.Device.State.DisplayConnected,
                SyncFailed = x.Deployment != null && x.Deployment.Status == DeviceDeploymentStatus.Failed,
                SyncCode = x.Deployment == null ? null : x.Deployment.ErrorCode,
                SyncAt = x.Deployment == null ? (DateTimeOffset?)null : x.Deployment.StatusAt,
            })
            .Take(MaxAlertDevices)
            .ToListAsync(ct);

        var alerts = new List<DashboardAlert>();
        foreach (var r in rows)
        {
            if (r.Status == DeviceStatus.Offline)
            {
                alerts.Add(new(DashboardAlertType.DeviceOffline, r.Id, r.Name, null, r.LastSeenAt ?? r.ActivatedAt));
            }

            if (r.SyncFailed)
            {
                alerts.Add(new(DashboardAlertType.SyncFailed, r.Id, r.Name, r.SyncCode, r.SyncAt));
            }

            if (r.Status != DeviceStatus.Offline && r.DisplayConnected == false)
            {
                alerts.Add(new(DashboardAlertType.DisplayDisconnected, r.Id, r.Name, null, null));
            }
        }

        return (alerts, total);
    }
}
