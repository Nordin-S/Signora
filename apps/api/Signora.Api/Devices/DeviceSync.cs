using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Deployments;

namespace Signora.Api.Devices;

/// <summary>
/// The device side of a deployment (api-spec.md §8.3 and §8.5, sync-protocol.md §6.2 and §9): the manifest
/// fetch and the sync status. Both resolve through the calling device's own <c>device_deployment</c> rows;
/// the device and the tenant come from the token only (security.md DEV-1).
/// </summary>
internal static class DeviceSync
{
    /// <summary>Every device-supplied string is at most this long (security.md DEV-3).</summary>
    public const int MaxTextLength = CheckIn.MaxTextLength;

    private static readonly Dictionary<string, DeviceDeploymentStatus> ReportableStates = new()
    {
        ["downloading"] = DeviceDeploymentStatus.Downloading,
        ["staged"] = DeviceDeploymentStatus.Staged,
        ["active"] = DeviceDeploymentStatus.Active,
        ["failed"] = DeviceDeploymentStatus.Failed,
    };

    public static RouteGroupBuilder MapDeviceSyncEndpoints(this RouteGroupBuilder device)
    {
        device.MapGet("/deployments/{deploymentId:guid}", GetManifestAsync)
            .Produces<System.Text.Json.JsonElement>(StatusCodes.Status200OK, "application/json")
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status412PreconditionFailed);
        device.MapPost("/sync-status", SyncStatusAsync);
        return device;
    }

    /// <summary>
    /// <c>GET /device/v1/deployments/{id}</c>: the exact stored bytes of the manifest, the <c>ETag</c> its hash.
    /// The framework answers <c>If-None-Match</c> with <c>304</c> and an <c>If-Match</c> mismatch with <c>412</c>.
    /// The device gets the manifest of its own open row for that deployment, or, for a deployment it has
    /// replaced, the manifest of that deployment whose hash the device reports as active or previous, else (it
    /// reports the deployment ID as active) that of its most recent row (re-verification).
    /// Anything else is <c>404 deployment_not_assigned</c>, whoever owns the deployment.
    /// </summary>
    private static async Task<Results<FileContentHttpResult, ProblemHttpResult>> GetManifestAsync(
        Guid deploymentId, SignoraDbContext db, HttpContext http, CancellationToken ct)
    {
        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var rows = await db.DeviceDeployments.AsNoTracking()
            .Where(d => d.DeviceId == deviceId && d.DeploymentId == deploymentId)
            .Select(d => new { Open = d.SupersededAt == null, d.AssignedAt, d.Id, d.ManifestId })
            .ToListAsync(ct);
        var latest = rows.OrderByDescending(r => r.Open).ThenByDescending(r => r.AssignedAt).ThenByDescending(r => r.Id).FirstOrDefault();
        ManifestBytes? row = null;
        if (latest is { Open: true })
        {
            row = await ManifestByIdAsync(db, latest.ManifestId, ct);
        }
        else if (latest is not null)
        {
            var reported = await LoadReportedAsync(db, deviceId, ct);
            if (reported is not null)
            {
                // The manifest the device reports by hash: a display change may have repointed its row since, so
                // the hash picks among this deployment's manifests (the device has a row for the deployment).
                var hashes = reported.Hashes;
                row = await db.DeploymentManifests.AsNoTracking()
                    .Where(m => m.DeploymentId == deploymentId && hashes.Contains(m.ContentHash))
                    .OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                    .Select(m => new ManifestBytes(m.ContentHash, m.ManifestJson))
                    .FirstOrDefaultAsync(ct);
                if (row is null && reported.ActiveDeploymentId == deploymentId)
                {
                    row = await ManifestByIdAsync(db, latest.ManifestId, ct);
                }
            }
        }

        if (row is null)
        {
            return Problem(StatusCodes.Status404NotFound, "deployment_not_assigned", "This is not a deployment of this device.");
        }

        return TypedResults.Bytes(
            Encoding.UTF8.GetBytes(row.ManifestJson),
            "application/json",
            entityTag: new EntityTagHeaderValue($"\"{row.ContentHash}\""));
    }

    /// <summary>What the device last reported (<c>device_state</c>): its active deployment and the hashes of its active and previous manifests.</summary>
    internal sealed record ReportedManifests(Guid? ActiveDeploymentId, string[] Hashes);

    internal static async Task<ReportedManifests?> LoadReportedAsync(SignoraDbContext db, Guid deviceId, CancellationToken ct)
    {
        var state = await db.DeviceStates.AsNoTracking()
            .Where(s => s.DeviceId == deviceId)
            .Select(s => new { s.ActiveDeploymentId, s.ActiveManifestHash, s.PreviousManifestHash })
            .SingleOrDefaultAsync(ct);
        return state is null
            ? null
            : new ReportedManifests(state.ActiveDeploymentId, [.. new[] { state.ActiveManifestHash, state.PreviousManifestHash }.OfType<string>()]);
    }

    /// <summary>
    /// The stored text of every manifest the device may read, in a constant number of queries (api-spec.md
    /// §8.3 and §8.4): the manifest of its open row, those of its own deployments whose hash it reports as
    /// active or previous, and, when it reports a deployment ID as active without a hash match, the manifest
    /// of its most recent row for that deployment. A superset of what <see cref="GetManifestAsync"/> serves: that returns one
    /// manifest per deployment, this every reported-hash one (a manifest the device still reports stays readable).
    /// </summary>
    internal static async Task<List<string>> ReadableManifestsAsync(SignoraDbContext db, Guid deviceId, CancellationToken ct)
    {
        var manifests = await db.DeviceDeployments.AsNoTracking()
            .Where(d => d.DeviceId == deviceId && d.SupersededAt == null)
            .Join(db.DeploymentManifests, d => d.ManifestId, m => m.Id, (d, m) => new { m.Id, m.DeploymentId, m.ManifestJson })
            .ToListAsync(ct);
        var reported = await LoadReportedAsync(db, deviceId, ct);
        if (reported is null)
        {
            return [.. manifests.Select(m => m.ManifestJson)];
        }

        var hashes = reported.Hashes;
        var reportedManifests = await db.DeploymentManifests.AsNoTracking()
            .Where(m => hashes.Contains(m.ContentHash)
                && db.DeviceDeployments.Any(d => d.DeviceId == deviceId && d.DeploymentId == m.DeploymentId))
            .Select(m => new { m.Id, m.DeploymentId, m.ManifestJson })
            .ToListAsync(ct);
        manifests = [.. manifests.UnionBy(reportedManifests, m => m.Id)];
        if (reported.ActiveDeploymentId is { } active && manifests.All(m => m.DeploymentId != active))
        {
            var latest = await db.DeviceDeployments.AsNoTracking()
                .Where(d => d.DeviceId == deviceId && d.DeploymentId == active)
                .OrderByDescending(d => d.AssignedAt).ThenByDescending(d => d.Id)
                .Join(db.DeploymentManifests, d => d.ManifestId, m => m.Id, (d, m) => m.ManifestJson)
                .FirstOrDefaultAsync(ct);
            return latest is null ? [.. manifests.Select(m => m.ManifestJson)] : [.. manifests.Select(m => m.ManifestJson), latest];
        }

        return [.. manifests.Select(m => m.ManifestJson)];
    }

    private sealed record ManifestBytes(string ContentHash, string ManifestJson);

    private static Task<ManifestBytes?> ManifestByIdAsync(SignoraDbContext db, Guid id, CancellationToken ct) =>
        db.DeploymentManifests.AsNoTracking().Where(m => m.Id == id)
            .Select(m => new ManifestBytes(m.ContentHash, m.ManifestJson)).SingleOrDefaultAsync(ct);

    /// <summary>
    /// <c>POST /device/v1/sync-status</c>: progress and outcome of a sync. The device's open row is locked
    /// (<c>FOR UPDATE</c>, with the tenant and the device named in the SQL) before anything is decided, so a
    /// deploy that supersedes it meanwhile is waited for. Under READ COMMITTED the locked statement then finds no
    /// row (the old one fails <c>superseded_at IS NULL</c>, the new one is not visible to this statement): the
    /// report is ignored with <c>204</c>, like any report for a manifest that is not the open desired one.
    /// A transition the state machine (sync-protocol.md §9) does not have is ignored the same way.
    /// </summary>
    private static async Task<Results<NoContent, ValidationProblem>> SyncStatusAsync(
        SyncStatusRequest request, SignoraDbContext db, TimeProvider time, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var state = Validate(request, errors);
        if (errors.Count > 0 || state is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var organizationId = db.Tenant.OrganizationId;
        var now = time.GetUtcNow().ToUniversalTime();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var open = await db.DeviceDeployments
            .FromSql($"""
                SELECT * FROM device_deployment
                WHERE device_id = {deviceId} AND organization_id = {organizationId} AND superseded_at IS NULL
                FOR UPDATE
                """)
            .SingleOrDefaultAsync(ct);
        if (open is null || open.DeploymentId != request.DeploymentId)
        {
            return TypedResults.NoContent();
        }

        var hash = await db.DeploymentManifests.AsNoTracking()
            .Where(m => m.Id == open.ManifestId)
            .Select(m => m.ContentHash)
            .SingleAsync(ct);
        if (CheckIn.Hex(request.ManifestHash) != hash || !Allowed(open.Status, state.Value))
        {
            return TypedResults.NoContent();
        }

        var activating = state.Value == DeviceDeploymentStatus.Active;
        if (activating && open.Status == DeviceDeploymentStatus.Active)
        {
            return TypedResults.NoContent();
        }

        open.Status = state.Value;
        open.StatusAt = now;
        // A null keeps the stored value; done never exceeds total after the merge.
        open.BytesTotal = request.BytesTotal ?? open.BytesTotal;
        open.BytesDone = Clamp(request.BytesDone ?? open.BytesDone, open.BytesTotal);
        open.FilesTotal = request.FilesTotal ?? open.FilesTotal;
        open.FilesDone = (int?)Clamp(request.FilesDone ?? open.FilesDone, open.FilesTotal);
        var failed = state.Value == DeviceDeploymentStatus.Failed;
        open.ErrorCode = failed ? request.ErrorCode : null;
        open.ErrorMessage = failed ? request.ErrorMessage : null;
        if (activating)
        {
            open.ActivatedAt = now;
        }

        await db.SaveChangesAsync(ct);
        if (activating)
        {
            // The device's own state row, after the deployment row: the order a check-in takes them in.
            await db.DeviceStates.Where(s => s.DeviceId == deviceId).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastSyncAt, now), ct);
        }

        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// sync-protocol.md §9: every report is accepted from every status except <c>active</c>, which ignores
    /// <c>downloading</c>, <c>staged</c> and <c>failed</c> (a display change sets it back to <c>pending</c>).
    /// A check-in marks a row <c>active</c> from any status, too. That covers the retries (<c>failed</c> to
    /// <c>downloading</c>, <c>staged</c> or <c>active</c>) and a re-download after a failed check
    /// (<c>staged</c> to <c>downloading</c>).
    /// </summary>
    private static bool Allowed(DeviceDeploymentStatus from, DeviceDeploymentStatus to) =>
        to == DeviceDeploymentStatus.Active || from != DeviceDeploymentStatus.Active;

    private static long? Clamp(long? done, long? total) => done is { } d && total is { } t ? Math.Min(d, t) : done;

    /// <summary>The reported state, or null with <paramref name="errors"/> filled (api-spec.md §8.5).</summary>
    private static DeviceDeploymentStatus? Validate(SyncStatusRequest r, Dictionary<string, string[]> errors)
    {
        if (r.DeploymentId is null)
        {
            errors["deploymentId"] = ["Required."];
        }

        if (r.ManifestHash is null || !CheckIn.ChecksumPattern().IsMatch(r.ManifestHash))
        {
            errors["manifestHash"] = ["sha256:<64 lowercase hex>."];
        }

        DeviceDeploymentStatus? state = null;
        if (r.State is null || !ReportableStates.TryGetValue(r.State, out var parsed))
        {
            errors["state"] = ["One of downloading, staged, active, failed."];
        }
        else
        {
            state = parsed;
        }

        NonNegative(errors, "bytesDone", r.BytesDone);
        NonNegative(errors, "bytesTotal", r.BytesTotal);
        NonNegative(errors, "filesDone", r.FilesDone);
        NonNegative(errors, "filesTotal", r.FilesTotal);
        NotAbove(errors, "bytesDone", r.BytesDone, r.BytesTotal);
        NotAbove(errors, "filesDone", r.FilesDone, r.FilesTotal);
        DeviceInfo.Text(errors, "errorCode", r.ErrorCode, MaxTextLength);
        DeviceInfo.Text(errors, "errorMessage", r.ErrorMessage, MaxTextLength);
        return state;
    }

    private static void NotAbove(Dictionary<string, string[]> errors, string field, long? done, long? total)
    {
        if (done > total && !errors.ContainsKey(field))
        {
            errors[field] = ["At most the total."];
        }
    }

    private static void NonNegative(Dictionary<string, string[]> errors, string field, long? value)
    {
        if (value < 0)
        {
            errors[field] = ["At least 0."];
        }
    }

    private static ProblemHttpResult Problem(int status, string code, string detail) =>
        TypedResults.Problem(statusCode: status, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });
}

/// <summary>api-spec.md §8.5. Required members are nullable here and checked in <c>Validate</c>, so a missing one is a 400.</summary>
internal sealed class SyncStatusRequest
{
    public Guid? DeploymentId { get; init; }
    public string? ManifestHash { get; init; }
    public string? State { get; init; }
    public long? BytesDone { get; init; }
    public long? BytesTotal { get; init; }
    public int? FilesDone { get; init; }
    public int? FilesTotal { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}
