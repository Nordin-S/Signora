using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Signora.Api.Hosting;
using Signora.Core.Auth;
using Signora.Core.Data;
using Signora.Core.Devices;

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

    /// <summary>As stored in the <c>jsonb</c> columns: the camelCase shapes the management API reads back (api-spec.md §4.2).</summary>
    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web);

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
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var inventory = Validate(request, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var now = time.GetUtcNow();
        var ip = HttpAuditActorSource.ClientIp(http);

        // A device's very first check-ins may race to insert its state row: the loser updates it.
        for (var attempt = 1; ; attempt++)
        {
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
            if (state is null)
            {
                state = new DeviceState { DeviceId = deviceId };
                db.DeviceStates.Add(state);
            }

            var previousStatus = state.PlayerStatus;
            Apply(state, request, inventory, now, ip);
            if (state.LastHeartbeatAt is not { } last || now - last > HeartbeatSampleInterval || previousStatus != state.PlayerStatus)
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
            }
            catch (DbUpdateException exception) when (attempt == 1
                && exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: StatePrimaryKey })
            {
                db.ChangeTracker.Clear();
                continue;
            }

            var player = settings.Value;
            return TypedResults.Ok(new CheckInResponse(
                now,
                // No deployments before M3: the device shows its idle screen.
                Desired: null,
                // Player releases arrive with M6.
                Release: null,
                // Commands arrive with D17.
                Commands: [],
                new CheckInConfig(
                    player.CheckInIntervalSeconds,
                    player.InventoryIntervalSeconds,
                    player.PlaybackUploadIntervalSeconds,
                    // organization.fallback_asset_id resolves to a rendition once media exists (M2).
                    Fallback: null),
                new CheckInDevice(row.Name, row.Rotation)));
        }
    }

    /// <summary>Overwrites the reported state with this check-in; an absent <c>inventory</c> keeps the last one.</summary>
    private static void Apply(DeviceState s, CheckInRequest r, string? inventory, DateTimeOffset now, System.Net.IPAddress? ip)
    {
        s.LastSeenAt = now;
        s.LastIp = ip;
        s.PlayerVersion = r.PlayerVersion;
        s.BootId = r.BootId;
        s.UptimeSeconds = r.UptimeSeconds;
        s.ClockSynced = r.ClockSynced;
        s.PlayerStatus = r.Status;
        s.ActiveDeploymentId = r.Active?.DeploymentId;
        s.ActiveManifestHash = Hex(r.Active?.ManifestHash);
        s.PreviousManifestHash = Hex(r.Previous?.ManifestHash);
        s.CurrentItemId = r.CurrentItem?.ItemId;
        s.CurrentAdvertisementId = r.CurrentItem?.AdvertisementId;
        s.CurrentItemStartedAt = r.CurrentItem?.StartedAt.ToUniversalTime();
        s.SyncState = r.Sync?.State;
        s.SyncErrorCode = r.Sync?.ErrorCode;
        s.SyncErrorMessage = r.Sync?.ErrorMessage;
        s.LastPlaybackErrorAt = r.LastPlaybackError?.At.ToUniversalTime();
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
    private static string? Hex(string? checksum) => checksum?["sha256:".Length..];

    /// <summary>Checks the limits (security.md DEV-3) and returns the inventory as stored, or null without one.</summary>
    private static string? Validate(CheckInRequest r, Dictionary<string, string[]> errors)
    {
        DeviceInfo.Text(errors, "playerVersion", r.PlayerVersion, MaxTextLength);
        DeviceInfo.Text(errors, "bootId", r.BootId, MaxTextLength);
        Checksum(errors, "active.manifestHash", r.Active, r.Active?.ManifestHash);
        Checksum(errors, "previous.manifestHash", r.Previous, r.Previous?.ManifestHash);
        if (r.Sync is { } sync)
        {
            if (sync.ManifestHash is not null)
            {
                Checksum(errors, "sync.manifestHash", sync, sync.ManifestHash);
            }

            DeviceInfo.Text(errors, "sync.errorCode", sync.ErrorCode, MaxTextLength);
            DeviceInfo.Text(errors, "sync.errorMessage", sync.ErrorMessage, MaxTextLength);
        }

        if (r.LastPlaybackError is { } playbackError)
        {
            Required(errors, "lastPlaybackError.code", playbackError.Code);
            DeviceInfo.Text(errors, "lastPlaybackError.code", playbackError.Code, MaxTextLength);
        }

        if (r.Update is { } update)
        {
            DeviceInfo.Text(errors, "update.pendingVersion", update.PendingVersion, MaxTextLength);
            DeviceInfo.Text(errors, "update.failedVersion", update.FailedVersion, MaxTextLength);
        }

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

    private static void Required(Dictionary<string, string[]> errors, string field, string? value)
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

    [GeneratedRegex(@"^sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumPattern();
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
// fields, §1); commandResults is one of them until commands exist (D17).

internal sealed record CheckInRequest(
    string? PlayerVersion,
    string? BootId,
    long? UptimeSeconds,
    bool? ClockSynced,
    DateTimeOffset? DeviceTime,
    PlayerStatus? Status,
    DeploymentRef? Active,
    DeploymentRef? Previous,
    CurrentItemReport? CurrentItem,
    SyncReport? Sync,
    PlaybackErrorReport? LastPlaybackError,
    HealthReport? Health,
    PlayerUpdateState? Update,
    DeviceInventory? Inventory);

/// <summary>A deployment by id and manifest hash (<c>sha256:&lt;hex&gt;</c>).</summary>
internal sealed record DeploymentRef(Guid DeploymentId, string ManifestHash);

internal sealed record CurrentItemReport(Guid ItemId, Guid AdvertisementId, DateTimeOffset StartedAt);

internal sealed record SyncReport(SyncState State, Guid? DeploymentId, string? ManifestHash, string? ErrorCode, string? ErrorMessage);

internal sealed record PlaybackErrorReport(string Code, DateTimeOffset At, Guid? ItemId);

internal sealed record HealthReport(
    float? CpuPercent,
    float? MemoryPercent,
    float? CpuTempC,
    int? ThrottledFlags,
    long? DiskFreeBytes,
    long? DiskTotalBytes,
    long? DroppedPlaybackEvents,
    DisplayReport? Display);

internal sealed record DisplayReport(bool Connected, int? Width, int? Height, float? RefreshHz);

internal sealed record CheckInResponse(
    DateTimeOffset ServerTime,
    DeploymentRef? Desired,
    PlayerRelease? Release,
    IReadOnlyList<DeviceCommandItem> Commands,
    CheckInConfig Config,
    CheckInDevice Device);

internal sealed record PlayerRelease(string Version);

internal sealed record DeviceCommandItem(Guid Id, string Type, JsonElement Payload);

internal sealed record CheckInConfig(
    int CheckInIntervalSeconds,
    int InventoryIntervalSeconds,
    int PlaybackUploadIntervalSeconds,
    FallbackRef? Fallback);

internal sealed record FallbackRef(string Checksum, string MimeType);

/// <summary>The device's current name and rotation, for the idle screen (sync-protocol.md §3.2).</summary>
internal sealed record CheckInDevice(string Name, int Rotation);
