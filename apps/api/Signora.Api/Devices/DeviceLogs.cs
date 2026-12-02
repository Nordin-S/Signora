using System.Security.Claims;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Npgsql;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Storage;

namespace Signora.Api.Devices;

/// <summary>
/// <c>POST /device/v1/logs?commandId=…</c> (api-spec.md §8.7, security.md DEV-4, DEV-7): a diagnostic bundle, accepted only
/// for an <c>upload_logs</c> command delivered to the calling device and once per command (the unique
/// <c>command_id</c>), so a compromised device cannot fill storage. The body is at most 10 MiB, counted while it
/// streams in: the request is refused at the first byte over the cap, never buffered whole first. It is spooled to
/// a temporary file (the S3 client needs its length up front), uploaded, then recorded. The device and the tenant
/// are the token's.
/// </summary>
internal static partial class DeviceLogs
{
    public const long MaxBytes = 10L * 1024 * 1024;
    public const string ContentType = "application/gzip";

    private const string CommandKey = "device_log_upload_command_key";

    public static RouteGroupBuilder MapDeviceLogsEndpoint(this RouteGroupBuilder device)
    {
        device.MapPost("/logs", UploadAsync)
            .Accepts<Stream>(isOptional: true, ContentType)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
        return device;
    }

    private static async Task<Results<Created<LogUploadResponse>, Ok<LogUploadResponse>, ValidationProblem, ProblemHttpResult>> UploadAsync(
        Guid commandId,
        SignoraDbContext db,
        ObjectStorage storage,
        TimeProvider time,
        HttpContext http,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var command = commandId;
        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var organizationId = db.Tenant.OrganizationId ?? throw new InvalidOperationException("A device request has a tenant.");
        // Before the body is read: a command that is not this device's to answer costs nothing.
        var open = await db.DeviceCommands.AsNoTracking()
            .Where(c => c.Id == command && c.DeviceId == deviceId && c.Type == DeviceCommandType.UploadLogs
                && (c.Status == DeviceCommandStatus.Delivered || c.Status == DeviceCommandStatus.Succeeded))
            .Select(c => new { c.Status, c.ExpiresAt })
            .SingleOrDefaultAsync(ct);
        if (open is null)
        {
            return NotFound();
        }

        if (await ExistingAsync(db, command, ct) is { } existing)
        {
            return TypedResults.Ok(new LogUploadResponse(existing));
        }

        if (open.Status != DeviceCommandStatus.Delivered || open.ExpiresAt <= time.GetUtcNow())
        {
            return NotFound();
        }

        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var mediaType)
            || !mediaType.MediaType.Equals(ContentType, StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType, detail: $"Send {ContentType}.");
        }

        if (http.Request.ContentLength > MaxBytes)
        {
            return TooLarge();
        }

        // The global 1 MB limit is for JSON: raise it for this body, before anything reads it.
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxBytes;
        }

        // One upload per command at a time, held for the request: a transaction-level advisory lock on the command id.
        // A second request does not read its body (409, the agent retries later); once the first has committed, the
        // re-check below answers it with the existing logId.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var locked = await db.Database
            .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtextextended({command.ToString()}, 0)) AS \"Value\"")
            .SingleAsync(ct);
        if (!locked)
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                detail: "Another upload for this command is in progress.",
                extensions: new Dictionary<string, object?> { ["code"] = "upload_in_progress" });
        }

        if (await ExistingAsync(db, command, ct) is { } already)
        {
            return TypedResults.Ok(new LogUploadResponse(already));
        }

        var id = Guid.CreateVersion7();
        var key = DeviceLogUpload.KeyFor(organizationId, deviceId, id);
        // Per request: a unique name that is gone when the stream closes, even after a crash of this request.
        await using var spool = new FileStream(
            Path.Combine(Path.GetTempPath(), $"signora-log-{id:N}.gz"),
            FileMode.CreateNew,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 81920,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        var size = await SpoolAsync(http.Request.Body, spool, ct);
        if (size is null)
        {
            return TooLarge();
        }

        if (!IsGzip(spool, size.Value))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["body"] = ["Not a gzip file."] });
        }

        spool.Position = 0;
        await storage.UploadAsync(key, spool, ContentType, ct);

        db.DeviceLogUploads.Add(new DeviceLogUpload { Id = id, DeviceId = deviceId, CommandId = command, StorageKey = key, SizeBytes = size.Value });
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: CommandKey })
        {
            // Backstop (the advisory lock should make this unreachable): an upload for this command exists, so its
            // logId is the answer and this object is surplus.
            await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            await DeleteSurplusAsync(storage, key, loggers.CreateLogger(typeof(DeviceLogs)));
            return await ExistingAsync(db, command, ct) is { } winner ? TypedResults.Ok(new LogUploadResponse(winner)) : NotFound();
        }

        return TypedResults.Created($"/device/v1/logs/{id}", new LogUploadResponse(id));
    }

    private static Task<Guid?> ExistingAsync(SignoraDbContext db, Guid commandId, CancellationToken ct) =>
        db.DeviceLogUploads.AsNoTracking().Where(u => u.CommandId == commandId).Select(u => (Guid?)u.Id).SingleOrDefaultAsync(ct);

    /// <summary>Copies the body, counting; null as soon as it goes over <see cref="MaxBytes"/>.</summary>
    private static async Task<long?> SpoolAsync(Stream body, Stream spool, CancellationToken ct)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        try
        {
            while ((read = await body.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > MaxBytes)
                {
                    return null;
                }

                await spool.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }

        return total;
    }

    /// <summary>The gzip magic number; an empty or foreign body is refused before it is stored.</summary>
    private static bool IsGzip(FileStream spool, long size)
    {
        if (size < 2)
        {
            return false;
        }

        spool.Position = 0;
        return spool.ReadByte() == 0x1f && spool.ReadByte() == 0x8b;
    }

    private static async Task DeleteSurplusAsync(ObjectStorage storage, string key, ILogger logger)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception exception)
        {
            // The bucket's lifecycle rule removes it within 30 days.
            LogSurplus(logger, exception, key);
        }
    }

    [LoggerMessage(LogLevel.Warning, "Could not delete the surplus log object {Key}")]
    private static partial void LogSurplus(ILogger logger, Exception exception, string key);

    private static ProblemHttpResult NotFound() => TypedResults.Problem(statusCode: StatusCodes.Status404NotFound);

    private static ProblemHttpResult TooLarge() =>
        TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, detail: $"At most {MaxBytes / (1024 * 1024)} MiB.");
}

internal sealed record LogUploadResponse(Guid LogId);
