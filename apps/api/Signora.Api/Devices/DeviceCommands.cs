using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Api.Auth;
using Signora.Api.Hosting;
using Signora.Api.Media;
using Signora.Core.Audit;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Organizations;
using Signora.Core.Storage;

namespace Signora.Api.Devices;

/// <summary>
/// Device commands (D17) in the management API (api-spec.md §4.2): issue <c>reboot</c> and <c>upload_logs</c>,
/// list the recent ones, and list and download the uploaded log bundles. The device's half is in the check-in
/// (<see cref="DeliverAsync"/> and <see cref="ApplyResultsAsync"/>) and <see cref="DeviceLogs"/>. Tenant isolation comes
/// from the query filters alone: another organization's device is simply not found.
/// </summary>
internal static class DeviceCommands
{
    public const int DefaultSinceHours = 24;
    public const int MaxSinceHours = 168;

    /// <summary>The list shows this many recent commands (and log uploads).</summary>
    public const int ListSize = 50;

    /// <summary>The check-in carries at most this many results: a device holds few open commands.</summary>
    public const int MaxResultsPerCheckIn = 20;

    /// <summary>A presigned log download lives 5 minutes (api-spec.md §4.2): shorter than media, since logs may hold personal data.</summary>
    public static readonly TimeSpan DownloadUrlLifetime = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapDeviceCommandEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/devices/{id:guid}/commands", IssueAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        api.MapGet("/devices/{id:guid}/commands", ListAsync).ProducesProblem(StatusCodes.Status404NotFound);
        api.MapGet("/devices/{id:guid}/log-uploads", ListLogUploadsAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound);
        api.MapGet("/devices/{id:guid}/log-uploads/{logId:guid}/download", DownloadLogAsync).RequireMinimumRole(Role.Administrator)
            .ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    /// <summary>
    /// Writes the command and the audit entry <c>device.command_issued</c>. The device row is locked until
    /// commit, so a concurrent revoke waits (a revoked device gets no commands) and concurrent commands for one
    /// device are counted one after the other (the open-command limit holds).
    /// </summary>
    private static async Task<Results<Created<DeviceCommandView>, ValidationProblem, ProblemHttpResult>> IssueAsync(
        Guid id,
        CreateCommandRequest request,
        SignoraDbContext db,
        AuditTrail audit,
        TimeProvider time,
        HttpContext http,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.Type is null)
        {
            errors["type"] = ["Required: reboot or upload_logs."];
        }
        else if (request.Type == DeviceCommandType.Reboot && request.Payload?.SinceHours is not null)
        {
            errors["payload.sinceHours"] = ["Only upload_logs takes it."];
        }
        else if (request.Type == DeviceCommandType.UploadLogs && request.Payload?.SinceHours is < 1 or > MaxSinceHours)
        {
            errors["payload.sinceHours"] = [$"Must be between 1 and {MaxSinceHours}."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var type = request.Type!.Value;
        var sinceHours = type == DeviceCommandType.UploadLogs ? request.Payload?.SinceHours ?? DefaultSinceHours : (int?)null;
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The tenant filter still applies on top of the raw SQL. xmin is a system column, so * leaves it out.
        var device = await db.Devices
            .FromSql($"SELECT *, xmin FROM device WHERE id = {id} AND organization_id = {db.Tenant.OrganizationId} FOR UPDATE")
            .AsNoTracking()
            .SingleOrDefaultAsync(ct);
        if (device is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        if (device.RevokedAt is not null)
        {
            return Conflict("device_revoked", "A revoked device takes no commands.");
        }

        if (device.ActivatedAt is null)
        {
            return Conflict("device_not_activated", "The device is not paired yet.");
        }

        var open = await db.DeviceCommands.CountAsync(
            c => c.DeviceId == id && (c.Status == DeviceCommandStatus.Pending || c.Status == DeviceCommandStatus.Delivered) && c.ExpiresAt > now, ct);
        if (open >= DeviceCommand.MaxOpenPerDevice)
        {
            return Conflict("too_many_commands", $"The device already has {DeviceCommand.MaxOpenPerDevice} open commands. Wait for them to finish or expire.");
        }

        var command = new DeviceCommand
        {
            DeviceId = id,
            Type = type,
            Payload = PayloadJson(sinceHours),
            CreatedBy = Guid.Parse(http.User.FindFirst(SignoraClaimTypes.UserId)!.Value),
            ExpiresAt = now + DeviceCommand.Lifetime,
        };
        db.DeviceCommands.Add(command);
        var details = new Dictionary<string, object?> { ["commandId"] = command.Id, ["type"] = type };
        if (sinceHours is not null)
        {
            details["sinceHours"] = sinceHours;
        }

        audit.Record("device.command_issued", "device", id, details);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.Created($"/api/v1/devices/{id}/commands", View(command, now));
    }

    private static async Task<Results<Ok<DeviceCommandList>, ProblemHttpResult>> ListAsync(
        Guid id, SignoraDbContext db, TimeProvider time, CancellationToken ct)
    {
        if (!await db.Devices.AnyAsync(d => d.Id == id, ct))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        var rows = await db.DeviceCommands.AsNoTracking()
            .Where(c => c.DeviceId == id)
            .OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id)
            .Take(ListSize)
            .ToListAsync(ct);
        var now = time.GetUtcNow();
        return TypedResults.Ok(new DeviceCommandList([.. rows.Select(c => View(c, now))]));
    }

    private static async Task<Results<Ok<LogUploadList>, ProblemHttpResult>> ListLogUploadsAsync(
        Guid id, SignoraDbContext db, TimeProvider time, CancellationToken ct)
    {
        if (!await db.Devices.AnyAsync(d => d.Id == id, ct))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        var cutoff = time.GetUtcNow() - DeviceLogUpload.Retention;
        var items = await db.DeviceLogUploads.AsNoTracking()
            .Where(u => u.DeviceId == id && u.CreatedAt > cutoff)
            .OrderByDescending(u => u.CreatedAt).ThenByDescending(u => u.Id)
            .Take(ListSize)
            .Select(u => new LogUploadView(u.Id, u.CommandId, u.SizeBytes, u.CreatedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(new LogUploadList(items));
    }

    /// <summary>
    /// A 302 to a presigned GET of the bundle (5 minutes, never cached: the URL is a credential). Logs can hold
    /// personal data, so the role is Administrator and every download is audited as <c>device.log_downloaded</c>.
    /// </summary>
    private static async Task<Results<PresignedRedirect, ProblemHttpResult>> DownloadLogAsync(
        Guid id, Guid logId, SignoraDbContext db, ObjectStorage storage, AuditTrail audit, TimeProvider time, CancellationToken ct)
    {
        // Past the retention the object is gone or going (bucket lifecycle), so it is not offered.
        var cutoff = time.GetUtcNow() - DeviceLogUpload.Retention;
        var storageKey = await db.DeviceLogUploads.AsNoTracking()
            .Where(u => u.Id == logId && u.DeviceId == id && u.CreatedAt > cutoff)
            .Select(u => u.StorageKey)
            .SingleOrDefaultAsync(ct);
        if (storageKey is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);
        }

        var url = await storage.PresignGetAsync(storageKey, DownloadUrlLifetime);
        audit.Record("device.log_downloaded", "device", id, new Dictionary<string, object?> { ["logId"] = logId });
        await db.SaveChangesAsync(ct);
        return new PresignedRedirect(url, "no-store");
    }

    /// <summary>
    /// The commands a check-in delivers: the device's <c>pending</c> commands that have not expired, oldest
    /// first, marked <c>delivered</c> in the check-in's transaction. <c>FOR UPDATE SKIP LOCKED</c> takes each row
    /// once: a concurrent check-in of the same device skips rows this one holds, and after this one commits a
    /// row is no longer <c>pending</c> (PostgreSQL re-checks the status of a row it had to wait for), so no
    /// command is delivered twice. Rolling the transaction back returns the commands to <c>pending</c>.
    /// </summary>
    public static async Task<IReadOnlyList<DeviceCommandItem>> DeliverAsync(SignoraDbContext db, Guid deviceId, DateTimeOffset now, CancellationToken ct)
    {
        var rows = await db.DeviceCommands
            .FromSql($"""
                SELECT * FROM device_command
                WHERE device_id = {deviceId} AND organization_id = {db.Tenant.OrganizationId}
                  AND status = 'pending' AND expires_at > {now}
                ORDER BY created_at, id
                LIMIT {DeviceCommand.MaxOpenPerDevice}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            row.Status = DeviceCommandStatus.Delivered;
            row.DeliveredAt = now;
        }

        return [.. rows.OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).Select(c => new DeviceCommandItem(c.Id, c.Type, Parse(c.Payload)))];
    }

    /// <summary>
    /// Applies a check-in's <c>commandResults</c> (api-spec.md §8.2). Only a <c>delivered</c> command of the
    /// calling device takes a result; anything else (another device's, unknown, not delivered yet, answered or
    /// expired already, a status other than <c>succeeded</c> or <c>failed</c>) is ignored, saying nothing about
    /// whether it exists. The rows are locked first, so a result and the expiry job cannot both win. What is stored
    /// is the server's own reading: a succeeded <c>upload_logs</c> carries the <c>logId</c> of the upload the server
    /// holds for that command (none: the command failed with <c>upload_missing</c>), never the device's claim.
    /// </summary>
    public static async Task ApplyResultsAsync(
        SignoraDbContext db, Guid deviceId, IReadOnlyList<CommandResultReport?>? reports, DateTimeOffset now, CancellationToken ct)
    {
        var byId = (reports ?? [])
            .OfType<CommandResultReport>()
            .Where(r => r.CommandId is not null && r.Status is "succeeded" or "failed")
            .GroupBy(r => r.CommandId!.Value)
            .ToDictionary(g => g.Key, g => g.First());
        if (byId.Count == 0)
        {
            return;
        }

        Guid[] ids = [.. byId.Keys];
        var rows = await db.DeviceCommands
            .FromSql($"""
                SELECT * FROM device_command
                WHERE id = ANY({ids}) AND device_id = {deviceId} AND organization_id = {db.Tenant.OrganizationId}
                  AND status = 'delivered' AND expires_at > {now}
                ORDER BY id
                FOR UPDATE
                """)
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            var report = byId[row.Id];
            var result = new JsonObject();
            var status = DeviceCommandStatus.Failed;
            if (report.Status == "failed")
            {
                if (report.Result?.Error is { } error)
                {
                    result["error"] = error;
                }
            }
            else if (row.Type == DeviceCommandType.Reboot)
            {
                status = DeviceCommandStatus.Succeeded;
            }
            else if (await db.DeviceLogUploads.Where(u => u.CommandId == row.Id).Select(u => (Guid?)u.Id).SingleOrDefaultAsync(ct) is { } logId)
            {
                status = DeviceCommandStatus.Succeeded;
                result["logId"] = logId;
            }
            else
            {
                result["error"] = "upload_missing";
            }

            row.Status = status;
            row.Result = result.ToJsonString();
            row.CompletedAt = now;
        }
    }

    /// <summary>The payload as stored: <c>{}</c>, or <c>{"sinceHours":n}</c>.</summary>
    private static string PayloadJson(int? sinceHours) =>
        sinceHours is null ? "{}" : JsonSerializer.Serialize(new { sinceHours }, StoredJson);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>An open command past its <c>expires_at</c> reads as <c>expired</c>, before the hourly job has swept it.</summary>
    private static DeviceCommandView View(DeviceCommand c, DateTimeOffset now) => new(
        c.Id,
        c.Type,
        Parse(c.Payload),
        c.Status is DeviceCommandStatus.Pending or DeviceCommandStatus.Delivered && c.ExpiresAt <= now ? DeviceCommandStatus.Expired : c.Status,
        c.Result is null ? null : Parse(c.Result),
        c.CreatedAt,
        c.CreatedBy,
        c.ExpiresAt,
        c.DeliveredAt,
        c.CompletedAt);

    private static ProblemHttpResult Conflict(string code, string detail) => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict,
        detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}

/// <summary>Api-spec.md §4.2: <c>payload.sinceHours</c> (1 to 168, default 24) is for <c>upload_logs</c> only.</summary>
internal sealed record CreateCommandRequest(DeviceCommandType? Type, CommandPayloadRequest? Payload);

internal sealed record CommandPayloadRequest(int? SinceHours);

/// <summary>A command with its result. <c>createdBy</c> is null once the user is gone.</summary>
internal sealed record DeviceCommandView(
    Guid Id,
    DeviceCommandType Type,
    JsonElement Payload,
    DeviceCommandStatus Status,
    JsonElement? Result,
    DateTimeOffset CreatedAt,
    Guid? CreatedBy,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? CompletedAt);

internal sealed record DeviceCommandList(IReadOnlyList<DeviceCommandView> Items);

internal sealed record LogUploadView(Guid Id, Guid? CommandId, long SizeBytes, DateTimeOffset CreatedAt);

internal sealed record LogUploadList(IReadOnlyList<LogUploadView> Items);
