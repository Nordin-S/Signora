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
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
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
    /// replaced, that of its most recent row when the device reports it as active or previous (re-verification).
    /// Anything else is <c>404 deployment_not_assigned</c>, whoever owns the deployment.
    /// </summary>
    private static async Task<Results<FileContentHttpResult, ProblemHttpResult>> GetManifestAsync(
        Guid deploymentId, SignoraDbContext db, HttpContext http, CancellationToken ct)
    {
        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var row = await db.DeviceDeployments.AsNoTracking()
            .Where(d => d.DeviceId == deviceId && d.DeploymentId == deploymentId)
            .Join(db.DeploymentManifests, d => d.ManifestId, m => m.Id,
                (d, m) => new { Open = d.SupersededAt == null, d.AssignedAt, d.Id, m.ContentHash, m.ManifestJson })
            .OrderByDescending(r => r.Open).ThenByDescending(r => r.AssignedAt).ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);
        if (row is not null && !row.Open)
        {
            var reported = await db.DeviceStates.AsNoTracking()
                .Where(s => s.DeviceId == deviceId)
                .Select(s => new { s.ActiveDeploymentId, s.ActiveManifestHash, s.PreviousManifestHash })
                .SingleOrDefaultAsync(ct);
            if (reported is null
                || (reported.ActiveDeploymentId != deploymentId
                    && reported.ActiveManifestHash != row.ContentHash
                    && reported.PreviousManifestHash != row.ContentHash))
            {
                row = null;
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

    /// <summary>
    /// <c>POST /device/v1/sync-status</c>: progress and outcome of a sync. The device's open row is locked
    /// (<c>FOR UPDATE</c>, with the tenant and the device named in the SQL) before anything is decided, so a
    /// deploy that supersedes it meanwhile is waited for and the report then finds the new row, whose manifest it
    /// does not name: ignored with <c>204</c>, like any report for a manifest that is not the open desired one.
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
        open.BytesDone = request.BytesDone ?? open.BytesDone;
        open.BytesTotal = request.BytesTotal ?? open.BytesTotal;
        open.FilesDone = request.FilesDone ?? open.FilesDone;
        open.FilesTotal = request.FilesTotal ?? open.FilesTotal;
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
    /// sync-protocol.md §9: a report moves the row forward, a retry after <c>failed</c> goes back to
    /// <c>downloading</c>, and <c>active</c> and <c>failed</c> are reachable from every status that has not got
    /// there already (a check-in marks a row <c>active</c> from any status, too). A row that is <c>active</c>
    /// or <c>staged</c> ignores a report that would move it back.
    /// </summary>
    private static bool Allowed(DeviceDeploymentStatus from, DeviceDeploymentStatus to) => to switch
    {
        DeviceDeploymentStatus.Downloading => from is DeviceDeploymentStatus.Pending or DeviceDeploymentStatus.Downloading or DeviceDeploymentStatus.Failed,
        DeviceDeploymentStatus.Staged => from is DeviceDeploymentStatus.Pending or DeviceDeploymentStatus.Downloading or DeviceDeploymentStatus.Staged,
        DeviceDeploymentStatus.Active => true,
        DeviceDeploymentStatus.Failed => from is not DeviceDeploymentStatus.Active,
        _ => false,
    };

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
        DeviceInfo.Text(errors, "errorCode", r.ErrorCode, MaxTextLength);
        DeviceInfo.Text(errors, "errorMessage", r.ErrorMessage, MaxTextLength);
        return state;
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
internal sealed record SyncStatusRequest(
    Guid? DeploymentId,
    string? ManifestHash,
    string? State,
    long? BytesDone,
    long? BytesTotal,
    int? FilesDone,
    int? FilesTotal,
    string? ErrorCode,
    string? ErrorMessage);
