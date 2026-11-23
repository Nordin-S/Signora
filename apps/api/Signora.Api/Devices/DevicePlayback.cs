using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Signora.Core.Auth;
using Signora.Core.Data;

namespace Signora.Api.Devices;

/// <summary>
/// <c>POST /device/v1/playback-events</c> (api-spec.md §8.6, sync-protocol.md §11, database-schema.md §2.7): the
/// proof-of-play batches. The device and the tenant come from the token only. An event is stored only when its
/// deployment was assigned to this device and its item, advertisement and checksum are one item of that
/// deployment (security.md DEV-5); the rest is counted as rejected. The device's own plays of its own content
/// are self-asserted by design (DEV-6, accepted). A batch costs a constant number of queries and one INSERT.
/// </summary>
internal static class DevicePlayback
{
    public const int MaxEvents = 1000;
    public const int MaxTextLength = DeviceSync.MaxTextLength;

    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal) { "completed", "interrupted", "failed" };

    public static RouteGroupBuilder MapDevicePlaybackEndpoints(this RouteGroupBuilder device)
    {
        device.MapPost("/playback-events", IngestAsync);
        return device;
    }

    private static async Task<Results<Ok<PlaybackEventsResponse>, ValidationProblem>> IngestAsync(
        PlaybackEventsRequest request, SignoraDbContext db, HttpContext http, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var events = Validate(request, errors);
        if (events is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var organizationId = db.Tenant.OrganizationId ?? throw new InvalidOperationException("A device request has a tenant.");
        var known = await LoadKnownItemsAsync(db, deviceId, [.. events.Select(e => e.DeploymentId).Distinct()], ct);

        var matching = events.Where(e =>
            known.TryGetValue(e.DeploymentId, out var items) && items.Contains(new KnownItem(e.ItemId, e.AdvertisementId, e.Checksum))).ToList();
        var accepted = 0;
        if (matching.Count > 0)
        {
            // One statement; a retried event (same id and start) conflicts and is skipped, so the affected rows are the new ones.
            accepted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO playback_event
                  (id, organization_id, device_id, deployment_id, manifest_hash, item_id, advertisement_id, asset_checksum,
                   started_at, ended_at, duration_ms, status, error_code, clock_synced)
                SELECT u.id, {organizationId}, {deviceId}, u.deployment_id, u.manifest_hash, u.item_id, u.advertisement_id, u.asset_checksum,
                       u.started_at, u.ended_at, u.duration_ms, u.status, u.error_code, u.clock_synced
                FROM unnest(
                  {matching.Select(e => e.Id).ToArray()}, {matching.Select(e => e.DeploymentId).ToArray()},
                  {matching.Select(e => e.ManifestHash).ToArray()}, {matching.Select(e => e.ItemId).ToArray()},
                  {matching.Select(e => e.AdvertisementId).ToArray()}, {matching.Select(e => e.Checksum).ToArray()},
                  {matching.Select(e => e.StartedAt).ToArray()}, {matching.Select(e => e.EndedAt).ToArray()},
                  {matching.Select(e => e.DurationMs).ToArray()}, {matching.Select(e => e.Status).ToArray()},
                  {matching.Select(e => e.ErrorCode).ToArray()}, {matching.Select(e => e.ClockSynced).ToArray()})
                  AS u(id, deployment_id, manifest_hash, item_id, advertisement_id, asset_checksum,
                       started_at, ended_at, duration_ms, status, error_code, clock_synced)
                ON CONFLICT (id, started_at) DO NOTHING
                """, ct);
        }

        return TypedResults.Ok(new PlaybackEventsResponse(accepted, matching.Count - accepted, events.Count - matching.Count));
    }

    private readonly record struct KnownItem(Guid ItemId, Guid AdvertisementId, string Checksum);

    /// <summary>
    /// What the device may report plays of, per deployment: the items of the deployments it has a
    /// <c>device_deployment</c> row for (open or past), as the snapshot has them (the rotation-0 files) and as the
    /// device's manifests name them (the rotated files of a rotated display). The manifests are those of its rows
    /// and those it reports by hash (<see cref="DeviceSync.LoadReportedAsync"/>), as the manifest fetch resolves them.
    /// Three queries whatever the batch size.
    /// </summary>
    private static async Task<Dictionary<Guid, HashSet<KnownItem>>> LoadKnownItemsAsync(
        SignoraDbContext db, Guid deviceId, Guid[] deploymentIds, CancellationToken ct)
    {
        var assigned = await db.DeviceDeployments.AsNoTracking()
            .Where(d => d.DeviceId == deviceId && deploymentIds.Contains(d.DeploymentId))
            .Select(d => new { d.DeploymentId, d.ManifestId })
            .ToListAsync(ct);
        var known = new Dictionary<Guid, HashSet<KnownItem>>();
        if (assigned.Count == 0)
        {
            return known;
        }

        var assignedIds = assigned.Select(a => a.DeploymentId).Distinct().ToArray();
        var manifestIds = assigned.Select(a => a.ManifestId).Distinct().ToArray();
        var reportedHashes = (await DeviceSync.LoadReportedAsync(db, deviceId, ct))?.Hashes ?? [];

        foreach (var deployment in await db.Deployments.AsNoTracking()
            .Where(d => assignedIds.Contains(d.Id))
            .Select(d => new { d.Id, d.Snapshot })
            .ToListAsync(ct))
        {
            AddItems(deployment.Snapshot, known, deployment.Id);
        }

        foreach (var manifest in await db.DeploymentManifests.AsNoTracking()
            .Where(m => assignedIds.Contains(m.DeploymentId) && (manifestIds.Contains(m.Id) || reportedHashes.Contains(m.ContentHash)))
            .Select(m => new { m.DeploymentId, m.ManifestJson })
            .ToListAsync(ct))
        {
            AddItems(manifest.ManifestJson, known, manifest.DeploymentId);
        }

        return known;
    }

    /// <summary>Adds the <c>items</c> of a snapshot or a manifest (the same shape; checksums bare or <c>sha256:</c>-prefixed).</summary>
    private static void AddItems(string json, Dictionary<Guid, HashSet<KnownItem>> known, Guid deploymentId)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        if (!known.TryGetValue(deploymentId, out var set))
        {
            known[deploymentId] = set = [];
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object
                && item.TryGetProperty("id", out var id) && id.TryGetGuid(out var itemId)
                && item.TryGetProperty("advertisementId", out var ad) && ad.TryGetGuid(out var advertisementId)
                && item.TryGetProperty("asset", out var asset) && asset.ValueKind == JsonValueKind.Object
                && asset.TryGetProperty("checksum", out var checksum) && checksum.ValueKind == JsonValueKind.String
                && checksum.GetString() is { } value)
            {
                set.Add(new KnownItem(itemId, advertisementId, value.StartsWith("sha256:", StringComparison.Ordinal) ? value : "sha256:" + value));
            }
        }
    }

    private sealed record Event(
        Guid Id,
        Guid DeploymentId,
        string ManifestHash,
        Guid ItemId,
        Guid AdvertisementId,
        string Checksum,
        DateTimeOffset StartedAt,
        DateTimeOffset EndedAt,
        int DurationMs,
        string Status,
        string? ErrorCode,
        bool ClockSynced);

    /// <summary>The events, or null with <paramref name="errors"/> filled (a bad event is a <c>400</c> for the batch).</summary>
    private static List<Event>? Validate(PlaybackEventsRequest request, Dictionary<string, string[]> errors)
    {
        if (request.Events is not { Count: > 0 } list)
        {
            errors["events"] = ["1 to 1000 events."];
            return null;
        }

        if (list.Count > MaxEvents)
        {
            errors["events"] = ["At most 1000 events."];
            return null;
        }

        var events = new List<Event>(list.Count);
        for (var i = 0; i < list.Count; i++)
        {
            var field = $"events[{i}]";
            if (list[i] is not { } e)
            {
                errors[field] = ["Required."];
                continue;
            }

            var before = errors.Count;
            Required(errors, field, "id", e.Id);
            Required(errors, field, "deploymentId", e.DeploymentId);
            Required(errors, field, "itemId", e.ItemId);
            Required(errors, field, "advertisementId", e.AdvertisementId);
            Required(errors, field, "startedAt", e.StartedAt);
            Required(errors, field, "endedAt", e.EndedAt);
            Required(errors, field, "durationMs", e.DurationMs);
            Required(errors, field, "clockSynced", e.ClockSynced);
            Checksum(errors, field, "manifestHash", e.ManifestHash);
            Checksum(errors, field, "assetChecksum", e.AssetChecksum);
            if (e.Status is null || !Statuses.Contains(e.Status))
            {
                errors[$"{field}.status"] = ["One of completed, interrupted, failed."];
            }

            if (e.DurationMs < 0)
            {
                errors[$"{field}.durationMs"] = ["At least 0."];
            }

            if (e.StartedAt is { } started && e.EndedAt is { } ended && ended < started)
            {
                errors[$"{field}.endedAt"] = ["Not before startedAt."];
            }

            var code = new Dictionary<string, string[]>();
            DeviceInfo.Text(code, "errorCode", e.ErrorCode, MaxTextLength);
            foreach (var (_, messages) in code)
            {
                errors[$"{field}.errorCode"] = messages;
            }

            if (errors.Count == before)
            {
                events.Add(new Event(
                    e.Id!.Value, e.DeploymentId!.Value, e.ManifestHash!, e.ItemId!.Value, e.AdvertisementId!.Value, e.AssetChecksum!,
                    e.StartedAt!.Value.ToUniversalTime(), e.EndedAt!.Value.ToUniversalTime(), e.DurationMs!.Value, e.Status!, e.ErrorCode, e.ClockSynced!.Value));
            }
        }

        return errors.Count > 0 ? null : events;
    }

    private static void Required<T>(Dictionary<string, string[]> errors, string field, string name, T? value)
        where T : struct
    {
        if (value is null)
        {
            errors[$"{field}.{name}"] = ["Required."];
        }
    }

    private static void Checksum(Dictionary<string, string[]> errors, string field, string name, string? value)
    {
        if (value is null || !CheckIn.ChecksumPattern().IsMatch(value))
        {
            errors[$"{field}.{name}"] = ["sha256:<64 lowercase hex>."];
        }
    }
}

/// <summary>api-spec.md §8.6. Members are nullable here and checked in <c>Validate</c>, so a missing one is a 400.</summary>
internal sealed class PlaybackEventsRequest
{
    public List<PlaybackEventItem?>? Events { get; init; }
}

internal sealed class PlaybackEventItem
{
    public Guid? Id { get; init; }
    public Guid? DeploymentId { get; init; }
    public string? ManifestHash { get; init; }
    public Guid? ItemId { get; init; }
    public Guid? AdvertisementId { get; init; }
    public string? AssetChecksum { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public int? DurationMs { get; init; }
    public string? Status { get; init; }
    public string? ErrorCode { get; init; }
    public bool? ClockSynced { get; init; }
}

internal sealed record PlaybackEventsResponse(int Accepted, int Duplicates, int Rejected);
