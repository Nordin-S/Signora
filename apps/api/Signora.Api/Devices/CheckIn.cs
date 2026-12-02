using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Signora.Api.Hosting;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Media;
using Signora.Core.Releases;

namespace Signora.Api.Devices;

/// <summary>
/// <c>POST /device/v1/check-in</c> (api-spec.md §8.2, sync-protocol.md §4): the device's heartbeat.
/// It updates <c>device_state</c> in place and samples <c>device_heartbeat</c> in one transaction,
/// and answers with the desired state and the player config. The device is the token's, so a
/// device only ever writes and reads its own state (security.md DEV-1).
/// </summary>
internal static partial class CheckIn
{
    /// <summary>At most one heartbeat sample per device per 5 minutes, unless the status changes (database-schema.md §2.3).</summary>
    public static readonly TimeSpan HeartbeatSampleInterval = TimeSpan.FromMinutes(5);

    /// <summary>Every device-supplied string, in the inventory and outside it (security.md DEV-3).</summary>
    public const int MaxTextLength = 200;
    public const int MaxNetworkInterfaces = 8;
    public const int MaxAddresses = 8;
    public const int MaxModes = 64;
    public const int MaxInventoryBytes = 16 * 1024;

    private const string StatePrimaryKey = "device_state_pkey";

    /// <summary>
    /// As stored in the <c>jsonb</c> columns: the camelCase shapes the management API reads back
    /// (api-spec.md §4.2). Unescaped, so the 16 KB limit counts UTF-8 bytes; the value is stored,
    /// and the dashboard renders it as text, never as HTML.
    /// </summary>
    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Unknown enum values already logged, so each is logged once (bounded: the values come from devices).</summary>
    private static readonly ConcurrentDictionary<string, bool> LoggedUnknownValues = new();
    private const int MaxLoggedUnknownValues = 100;

    public static IServiceCollection AddCheckIn(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PlayerSettings>()
            .Bind(configuration.GetSection(PlayerSettings.Section))
            .Validate(
                s => s.CheckInIntervalSeconds > 0 && s.InventoryIntervalSeconds > 0 && s.PlaybackUploadIntervalSeconds > 0,
                $"{PlayerSettings.Section}: intervals must be positive.")
            .ValidateOnStart();
        return services;
    }

    public static RouteGroupBuilder MapCheckInEndpoint(this RouteGroupBuilder device)
    {
        device.MapPost("/check-in", CheckInAsync);
        return device;
    }

    private static async Task<Results<Ok<CheckInResponse>, ValidationProblem, NotFound>> CheckInAsync(
        CheckInRequest request,
        SignoraDbContext db,
        IOptions<PlayerSettings> settings,
        TimeProvider time,
        HttpContext http,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var inventory = Validate(request, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Tolerant: a newer agent may report a value this server does not know (api-spec.md §8.2).
        var logger = loggers.CreateLogger(typeof(CheckIn));
        var status = ParseEnum<PlayerStatus>(request.Status, "status", logger);
        var syncState = request.Sync is { } sync ? ParseEnum<SyncState>(sync.State, "sync.state", logger) : null;

        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var now = time.GetUtcNow();
        var ip = HttpAuditActorSource.ClientIp(http);

        // A device's very first check-ins may race to insert its state row: the loser updates it.
        for (var attempt = 1; ; attempt++)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            // The device row first, shared (revoke and issue take it FOR UPDATE, other check-ins do not conflict):
            // the one lock order is device, then its rows, then commands by id (database-schema.md §4.2).
            await db.Database.ExecuteSqlAsync(
                $"SELECT 1 FROM device WHERE id = {deviceId} AND organization_id = {db.Tenant.OrganizationId} FOR SHARE", ct);
            var row = await db.Devices
                .Where(d => d.Id == deviceId)
                .LeftJoin(db.DeviceStates, d => d.Id, s => s.DeviceId, (d, s) => new { d.Name, d.Rotation, State = s })
                .SingleOrDefaultAsync(ct);
            if (row is null)
            {
                // Unreachable with a valid token (the credential's device exists), but never a 500.
                return TypedResults.NotFound();
            }

            var state = row.State;
            var isNew = state is null;
            if (state is null)
            {
                state = new DeviceState { DeviceId = deviceId };
                db.DeviceStates.Add(state);
            }

            var previousStatus = state.PlayerStatus;
            var lastSample = state.LastHeartbeatAt;
            Apply(state, request, status, syncState, inventory, now, ip);
            // The desired state and the open row's activation, in this transaction (sync-protocol.md §4).
            var desired = await ResolveDesiredAsync(db, deviceId, Hex(request.Active?.ManifestHash), now, ct);
            if (desired is not null && request.Active?.ManifestHash == desired.ManifestHash)
            {
                // A no-op confirmation: the device plays what it should (database-schema.md §2.3).
                state.LastSyncAt = now;
            }

            // The device's answers first, then the commands it takes now (api-spec.md §8.2, D17): one transaction.
            await DeviceCommands.ApplyResultsAsync(db, deviceId, request.CommandResults, now, ct);
            var commands = await DeviceCommands.DeliverAsync(db, deviceId, now, ct);

            var due = lastSample is not { } last || now - last > HeartbeatSampleInterval || previousStatus != state.PlayerStatus;
            // Concurrent check-ins sample once: only the one that moves last_heartbeat_at from the
            // value it read writes a sample. The row lock makes the others wait, then miss. A new
            // row is guarded by its primary key instead. The rest of the state is last writer wins.
            if (due && !isNew && await db.DeviceStates
                .Where(s => s.DeviceId == deviceId && s.LastHeartbeatAt == lastSample)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastHeartbeatAt, now), ct) == 0)
            {
                due = false;
            }

            if (due)
            {
                db.DeviceHeartbeats.Add(new DeviceHeartbeat
                {
                    DeviceId = deviceId,
                    RecordedAt = now,
                    PlayerStatus = state.PlayerStatus,
                    CpuPercent = state.CpuPercent,
                    MemoryPercent = state.MemoryPercent,
                    CpuTempC = state.CpuTempC,
                    DiskFreeBytes = state.DiskFreeBytes,
                    ActiveManifestHash = state.ActiveManifestHash,
                });
                state.LastHeartbeatAt = now;
            }

            try
            {
                // One SaveChanges: the state and the sample commit together.
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
            catch (DbUpdateException exception) when (attempt == 1
                && exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: StatePrimaryKey })
            {
                await transaction.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                continue;
            }

            var player = settings.Value;
            return TypedResults.Ok(new CheckInResponse(
                now,
                // Null shows the idle screen (or keeps what is active).
                desired,
                // The one global current release (sync-protocol.md §12), or null without one.
                await db.PlayerReleases.AsNoTracking()
                    .Where(r => r.Status == PlayerReleaseStatus.Current)
                    .Select(r => new CheckInRelease(r.Version))
                    .SingleOrDefaultAsync(ct),
                commands,
                new CheckInConfig(
                    player.CheckInIntervalSeconds,
                    player.InventoryIntervalSeconds,
                    player.PlaybackUploadIntervalSeconds,
                    await ResolveFallbackAsync(db, row.Rotation, ct)),
                new CheckInDevice(row.Name, row.Rotation)));
        }
    }

    /// <summary>
    /// The device's open <c>device_deployment</c> as <c>desired</c> (null without one), marked
    /// <c>active</c> first when <paramref name="activeHash"/> is its manifest's hash. A device waiting in
    /// <c>device_pending_assignment</c> keeps its open row: nothing here reads the pending row.
    /// </summary>
    /// <remarks>
    /// The update checks the row again while it locks it (not superseded, same manifest, not active yet).
    /// When it changes nothing, a deploy or display change or another check-in got there first, so the
    /// row is read again and the answer follows what is open now. The tenant filter applies to both
    /// statements, and the device is the token's.
    /// </remarks>
    private static async Task<DeploymentRef?> ResolveDesiredAsync(
        SignoraDbContext db, Guid deviceId, string? activeHash, DateTimeOffset now, CancellationToken ct)
    {
        const int MaxReads = 3;
        for (var read = 1; ; read++)
        {
            var open = await db.DeviceDeployments.AsNoTracking()
                .Where(d => d.DeviceId == deviceId && d.SupersededAt == null)
                .Join(db.DeploymentManifests, d => d.ManifestId, m => m.Id,
                    (d, m) => new { d.Id, d.DeploymentId, d.ManifestId, d.Status, m.ContentHash })
                .SingleOrDefaultAsync(ct);
            if (open is null)
            {
                return null;
            }

            var desired = new DeploymentRef(open.DeploymentId, "sha256:" + open.ContentHash);
            if (activeHash != open.ContentHash || open.Status == DeviceDeploymentStatus.Active || read == MaxReads)
            {
                return desired;
            }

            var marked = await db.DeviceDeployments
                .Where(d => d.Id == open.Id && d.SupersededAt == null && d.ManifestId == open.ManifestId && d.Status != DeviceDeploymentStatus.Active)
                .ExecuteUpdateAsync(
                    u => u.SetProperty(d => d.Status, DeviceDeploymentStatus.Active)
                        .SetProperty(d => d.StatusAt, now)
                        .SetProperty(d => d.ActivatedAt, now)
                        .SetProperty(d => d.ErrorCode, (string?)null)
                        .SetProperty(d => d.ErrorMessage, (string?)null),
                    ct);
            if (marked == 1)
            {
                return desired;
            }
        }
    }

    /// <summary>
    /// The organization's fallback image as a rendition for <paramref name="rotation"/> (sync-protocol.md
    /// §4, D26): the <c>image_1080p</c> rendition, or its <c>ready</c> rotated rendition for 90, 180 and
    /// 270. Null (black) without a fallback, or while the rotated rendition is not ready.
    /// </summary>
    internal static async Task<FallbackRef?> ResolveFallbackAsync(SignoraDbContext db, int rotation, CancellationToken ct)
    {
        var assetId = await db.CurrentOrganization.Select(o => o.FallbackAssetId).SingleOrDefaultAsync(ct);
        if (assetId is null)
        {
            return null;
        }

        var rendition = await db.MediaRenditions.AsNoTracking()
            .Where(r => r.MediaAssetId == assetId && r.Profile == RenditionProfile.Image_1080p)
            .Select(r => new { r.ChecksumSha256, r.MimeType })
            .SingleOrDefaultAsync(ct);
        if (rendition is null)
        {
            return null;
        }

        if (rotation == 0)
        {
            return new FallbackRef("sha256:" + rendition.ChecksumSha256, rendition.MimeType);
        }

        var rotated = await db.RotatedRenditions.AsNoTracking()
            .Where(r => r.BaseChecksum == rendition.ChecksumSha256 && r.Rotation == rotation && r.Status == RotationStatus.Ready)
            .Select(r => r.ChecksumSha256)
            .SingleOrDefaultAsync(ct);
        return rotated is null ? null : new FallbackRef("sha256:" + rotated, rendition.MimeType);
    }

    /// <summary>Overwrites the reported state with this check-in; an absent <c>inventory</c> keeps the last one.</summary>
    private static void Apply(
        DeviceState s,
        CheckInRequest r,
        PlayerStatus? status,
        SyncState? syncState,
        string? inventory,
        DateTimeOffset now,
        System.Net.IPAddress? ip)
    {
        s.LastSeenAt = now;
        s.LastIp = ip;
        s.PlayerVersion = r.PlayerVersion;
        s.BootId = r.BootId;
        s.UptimeSeconds = r.UptimeSeconds;
        s.ClockSynced = r.ClockSynced;
        s.PlayerStatus = status;
        s.ActiveDeploymentId = r.Active?.DeploymentId;
        s.ActiveManifestHash = Hex(r.Active?.ManifestHash);
        s.PreviousManifestHash = Hex(r.Previous?.ManifestHash);
        s.CurrentItemId = r.CurrentItem?.ItemId;
        s.CurrentAdvertisementId = r.CurrentItem?.AdvertisementId;
        s.CurrentItemStartedAt = r.CurrentItem?.StartedAt?.ToUniversalTime();
        s.SyncState = syncState;
        s.SyncErrorCode = r.Sync?.ErrorCode;
        s.SyncErrorMessage = r.Sync?.ErrorMessage;
        s.LastPlaybackErrorAt = r.LastPlaybackError?.At?.ToUniversalTime();
        s.LastPlaybackErrorCode = r.LastPlaybackError?.Code;
        s.UpdateState = r.Update is { } update
            ? JsonSerializer.Serialize(update with { FailedAt = update.FailedAt?.ToUniversalTime() }, StoredJson)
            : null;
        var health = r.Health;
        s.CpuPercent = health?.CpuPercent;
        s.MemoryPercent = health?.MemoryPercent;
        s.CpuTempC = health?.CpuTempC;
        s.ThrottledFlags = health?.ThrottledFlags;
        s.DiskFreeBytes = health?.DiskFreeBytes;
        s.DiskTotalBytes = health?.DiskTotalBytes;
        s.DisplayConnected = health?.Display?.Connected;
        s.DisplayWidth = health?.Display?.Width;
        s.DisplayHeight = health?.Display?.Height;
        s.DisplayRefreshHz = health?.Display?.RefreshHz;
        if (inventory is not null)
        {
            s.Inventory = inventory;
            s.InventoryAt = now;
        }
    }

    /// <summary>Stored as bare hex (database-schema.md §1); validated before.</summary>
    internal static string? Hex(string? checksum) => checksum?["sha256:".Length..];

    /// <summary>Checks the limits (security.md DEV-3) and returns the inventory as stored, or null without one.</summary>
    private static string? Validate(CheckInRequest r, Dictionary<string, string[]> errors)
    {
        DeviceInfo.Text(errors, "playerVersion", r.PlayerVersion, MaxTextLength);
        DeviceInfo.Text(errors, "status", r.Status, MaxTextLength);
        if (r.Active is { } active)
        {
            Required(errors, "active.deploymentId", active.DeploymentId);
        }

        if (r.Previous is { } previous)
        {
            Required(errors, "previous.deploymentId", previous.DeploymentId);
        }

        if (r.CurrentItem is { } item)
        {
            Required(errors, "currentItem.itemId", item.ItemId);
            Required(errors, "currentItem.advertisementId", item.AdvertisementId);
            Required(errors, "currentItem.startedAt", item.StartedAt);
        }

        if (r.Health?.Display is { } display)
        {
            Required(errors, "health.display.connected", display.Connected);
        }

        DeviceInfo.Text(errors, "bootId", r.BootId, MaxTextLength);
        Checksum(errors, "active.manifestHash", r.Active, r.Active?.ManifestHash);
        Checksum(errors, "previous.manifestHash", r.Previous, r.Previous?.ManifestHash);
        if (r.Sync is { } sync)
        {
            if (sync.ManifestHash is not null)
            {
                Checksum(errors, "sync.manifestHash", sync, sync.ManifestHash);
            }

            Required(errors, "sync.state", sync.State);
            DeviceInfo.Text(errors, "sync.state", sync.State, MaxTextLength);
            DeviceInfo.Text(errors, "sync.errorCode", sync.ErrorCode, MaxTextLength);
            DeviceInfo.Text(errors, "sync.errorMessage", sync.ErrorMessage, MaxTextLength);
        }

        if (r.LastPlaybackError is { } playbackError)
        {
            Required(errors, "lastPlaybackError.code", playbackError.Code);
            Required(errors, "lastPlaybackError.at", playbackError.At);
            DeviceInfo.Text(errors, "lastPlaybackError.code", playbackError.Code, MaxTextLength);
        }

        if (r.Update is { } update)
        {
            DeviceInfo.Text(errors, "update.pendingVersion", update.PendingVersion, MaxTextLength);
            DeviceInfo.Text(errors, "update.failedVersion", update.FailedVersion, MaxTextLength);
        }

        ValidateResults(errors, r.CommandResults);
        if (r.Inventory is not { } inventory)
        {
            return null;
        }

        var before = errors.Count;
        DeviceInfo.Text(errors, "inventory.model", inventory.Model, MaxTextLength);
        DeviceInfo.Text(errors, "inventory.serial", inventory.Serial, MaxTextLength);
        DeviceInfo.Text(errors, "inventory.os", inventory.Os, MaxTextLength);
        DeviceInfo.Text(errors, "inventory.kernel", inventory.Kernel, MaxTextLength);
        DeviceInfo.Text(errors, "inventory.rendererVersion", inventory.RendererVersion, MaxTextLength);
        DeviceInfo.Text(errors, "inventory.mpvVersion", inventory.MpvVersion, MaxTextLength);
        if (inventory.Edid is { } edid)
        {
            DeviceInfo.Text(errors, "inventory.edid.manufacturer", edid.Manufacturer, MaxTextLength);
            DeviceInfo.Text(errors, "inventory.edid.model", edid.Model, MaxTextLength);
            DeviceInfo.Text(errors, "inventory.edid.serial", edid.Serial, MaxTextLength);
            DeviceInfo.Text(errors, "inventory.edid.preferredMode", edid.PreferredMode, MaxTextLength);
        }

        TextList(errors, "inventory.modes", inventory.Modes, MaxModes);
        if (inventory.Network is { } network)
        {
            if (network.Count > MaxNetworkInterfaces)
            {
                errors["inventory.network"] = [$"At most {MaxNetworkInterfaces} entries."];
            }
            else
            {
                for (var i = 0; i < network.Count; i++)
                {
                    var field = $"inventory.network[{i}]";
                    if (network[i] is not { } nic)
                    {
                        errors[field] = ["Entries are objects."];
                        continue;
                    }

                    DeviceInfo.Text(errors, field + ".name", nic.Name, MaxTextLength);
                    DeviceInfo.Text(errors, field + ".mac", nic.Mac, MaxTextLength);
                    DeviceInfo.Text(errors, field + ".wifiSsid", nic.WifiSsid, MaxTextLength);
                    TextList(errors, field + ".ipv4", nic.Ipv4, MaxAddresses);
                }
            }
        }

        if (errors.Count > before)
        {
            return null;
        }

        // Unknown fields were dropped while reading; what is stored is exactly the documented shape.
        var stored = JsonSerializer.Serialize(inventory, StoredJson);
        if (Encoding.UTF8.GetByteCount(stored) > MaxInventoryBytes)
        {
            errors["inventory"] = [$"At most {MaxInventoryBytes} bytes."];
            return null;
        }

        return stored;
    }

    /// <summary>The device's answers (security.md DEV-3, DEV-7): few, and every string bounded plain text.</summary>
    private static void ValidateResults(Dictionary<string, string[]> errors, IReadOnlyList<CommandResultReport?>? results)
    {
        if (results is null)
        {
            return;
        }

        if (results.Count > DeviceCommands.MaxResultsPerCheckIn)
        {
            errors["commandResults"] = [$"At most {DeviceCommands.MaxResultsPerCheckIn} entries."];
            return;
        }

        for (var i = 0; i < results.Count; i++)
        {
            var field = $"commandResults[{i}]";
            if (results[i] is not { } result)
            {
                errors[field] = ["Entries are objects."];
                continue;
            }

            Required(errors, field + ".commandId", result.CommandId);
            Required(errors, field + ".status", result.Status);
            DeviceInfo.Text(errors, field + ".status", result.Status, MaxTextLength);
            DeviceInfo.Text(errors, field + ".result.error", result.Result?.Error, MaxTextLength);
        }
    }

    private static void TextList(Dictionary<string, string[]> errors, string field, IReadOnlyList<string>? values, int maxCount)
    {
        if (values is null)
        {
            return;
        }

        if (values.Count > maxCount)
        {
            errors[field] = [$"At most {maxCount} entries."];
            return;
        }

        for (var i = 0; i < values.Count; i++)
        {
            Required(errors, $"{field}[{i}]", values[i]);
            DeviceInfo.Text(errors, $"{field}[{i}]", values[i], MaxTextLength);
        }
    }

    private static void Required(Dictionary<string, string[]> errors, string field, object? value)
    {
        if (value is null)
        {
            errors[field] = ["Required."];
        }
    }

    /// <summary>A reported deployment, when present, carries a <c>sha256:&lt;hex&gt;</c> manifest hash.</summary>
    private static void Checksum(Dictionary<string, string[]> errors, string field, object? parent, string? value)
    {
        if (parent is not null && (value is null || !ChecksumPattern().IsMatch(value)))
        {
            errors[field] = ["sha256:<64 lowercase hex>."];
        }
    }

    /// <summary>A snake_case enum value, or null for one this server does not know (logged once at debug).</summary>
    private static T? ParseEnum<T>(string? value, string field, ILogger logger)
        where T : struct, Enum
    {
        if (value is null)
        {
            return null;
        }

        foreach (var candidate in Enum.GetValues<T>())
        {
            if (JsonNamingPolicy.SnakeCaseLower.ConvertName(candidate.ToString()) == value)
            {
                return candidate;
            }
        }

        if (LoggedUnknownValues.Count < MaxLoggedUnknownValues && LoggedUnknownValues.TryAdd(field + "=" + value, true))
        {
            LogUnknownValue(logger, field, value);
        }

        return null;
    }

    [LoggerMessage(LogLevel.Debug, "Check-in reported an unknown {Field} {Value}; stored as null")]
    private static partial void LogUnknownValue(ILogger logger, string field, string value);

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    internal static partial Regex ChecksumPattern();
}

/// <summary>
/// The intervals a check-in hands the player (api-spec.md §8.2 <c>config</c>), from <c>Signora:Player</c>.
/// The defaults are the documented ones.
/// </summary>
internal sealed class PlayerSettings
{
    public const string Section = "Signora:Player";

    public int CheckInIntervalSeconds { get; set; } = 30;
    public int InventoryIntervalSeconds { get; set; } = 900;
    public int PlaybackUploadIntervalSeconds { get; set; } = 300;
}

// Shapes of api-spec.md §8.2. Unknown fields are dropped while reading (Clients ignore unknown
// fields, §1).

internal sealed record CheckInRequest(
    string? PlayerVersion,
    string? BootId,
    long? UptimeSeconds,
    bool? ClockSynced,
    DateTimeOffset? DeviceTime,
    string? Status,
    ReportedDeployment? Active,
    ReportedDeployment? Previous,
    CurrentItemReport? CurrentItem,
    SyncReport? Sync,
    PlaybackErrorReport? LastPlaybackError,
    HealthReport? Health,
    PlayerUpdateState? Update,
    DeviceInventory? Inventory,
    IReadOnlyList<CommandResultReport?>? CommandResults);

/// <summary>
/// One answer to a delivered command (api-spec.md §8.2): <c>succeeded</c> or <c>failed</c>, with the device's
/// <c>result</c>. Only <c>error</c> (a bounded string) and <c>logId</c> are read; anything else is dropped.
/// </summary>
internal sealed record CommandResultReport(Guid? CommandId, string? Status, CommandResultBody? Result);

internal sealed record CommandResultBody(Guid? LogId, string? Error);

/// <summary>A deployment by id and manifest hash (<c>sha256:&lt;hex&gt;</c>).</summary>
internal sealed record DeploymentRef(Guid DeploymentId, string ManifestHash);

/// <summary>
/// A deployment the device reports (both fields required). Separate from <see cref="DeploymentRef"/>,
/// whose fields the server always sets.
/// </summary>
internal sealed record ReportedDeployment(Guid? DeploymentId, string? ManifestHash);

// Required fields of the nested reports are nullable here and checked in Validate, so a missing
// one is a 400 rather than a silent default.

internal sealed record CurrentItemReport(Guid? ItemId, Guid? AdvertisementId, DateTimeOffset? StartedAt);

/// <param name="State">idle | downloading | staged | failed; an unknown value is stored as null.</param>
internal sealed record SyncReport(string? State, Guid? DeploymentId, string? ManifestHash, string? ErrorCode, string? ErrorMessage);

internal sealed record PlaybackErrorReport(string? Code, DateTimeOffset? At, Guid? ItemId);

internal sealed record HealthReport(
    float? CpuPercent,
    float? MemoryPercent,
    float? CpuTempC,
    int? ThrottledFlags,
    long? DiskFreeBytes,
    long? DiskTotalBytes,
    long? DroppedPlaybackEvents,
    DisplayReport? Display);

internal sealed record DisplayReport(bool? Connected, int? Width, int? Height, float? RefreshHz);

internal sealed record CheckInResponse(
    DateTimeOffset ServerTime,
    DeploymentRef? Desired,
    CheckInRelease? Release,
    IReadOnlyList<DeviceCommandItem> Commands,
    CheckInConfig Config,
    CheckInDevice Device);

internal sealed record CheckInRelease(string Version);

/// <summary>A command in a check-in's answer (api-spec.md §8.2).</summary>
internal sealed record DeviceCommandItem(Guid Id, DeviceCommandType Type, JsonElement Payload);

internal sealed record CheckInConfig(
    int CheckInIntervalSeconds,
    int InventoryIntervalSeconds,
    int PlaybackUploadIntervalSeconds,
    FallbackRef? Fallback);

internal sealed record FallbackRef(string Checksum, string MimeType);

/// <summary>The device's current name and rotation, for the idle screen (sync-protocol.md §3.2).</summary>
internal sealed record CheckInDevice(string Name, int Rotation);
