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
/// deployment was assigned to this device and its manifest hash, item, advertisement and checksum belong to that
/// deployment (security.md DEV-5); the rest, and any event with a malformed value, is counted as rejected and the
/// batch carries on, so one bad event never blocks a device's upload queue. A device's own plays of its own content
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
        var parsed = Parse(request, errors);
        if (parsed is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var events = parsed.OfType<Event>().ToList();
        var deviceId = Guid.Parse(http.User.FindFirstValue(SignoraClaimTypes.DeviceId)!);
        var organizationId = db.Tenant.OrganizationId ?? throw new InvalidOperationException("A device request has a tenant.");
        var known = await LoadKnownAsync(db, deviceId, [.. events.Select(e => e.DeploymentId).Distinct()], ct);

        var matching = events.Where(e =>
            known.TryGetValue(e.DeploymentId, out var k)
            && k.Hashes.Contains(e.ManifestHash)
            && k.Items.Contains(new KnownItem(e.ItemId, e.AdvertisementId, e.Checksum))).ToList();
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

        return TypedResults.Ok(new PlaybackEventsResponse(accepted, matching.Count - accepted, parsed.Count - matching.Count));
    }

    private readonly record struct KnownItem(Guid ItemId, Guid AdvertisementId, string Checksum);

    /// <summary>What a deployment's events may name: its items and the hashes of its manifests (both with the <c>sha256:</c> prefix).</summary>
    private sealed class Known
    {
        public HashSet<KnownItem> Items { get; } = [];
        public HashSet<string> Hashes { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// What the device may report plays of, per deployment it has a <c>device_deployment</c> row for (open or past):
    /// the items of the snapshot (the rotation-0 files) and of every manifest of that deployment (all the rotations
    /// generated for it, so a play of a manifest a display change has since replaced still counts), with those
    /// manifests' hashes. Three queries whatever the batch size.
    /// </summary>
    private static async Task<Dictionary<Guid, Known>> LoadKnownAsync(
        SignoraDbContext db, Guid deviceId, Guid[] deploymentIds, CancellationToken ct)
    {
        var assignedIds = await db.DeviceDeployments.AsNoTracking()
            .Where(d => d.DeviceId == deviceId && deploymentIds.Contains(d.DeploymentId))
            .Select(d => d.DeploymentId)
            .Distinct()
            .ToListAsync(ct);
        var known = new Dictionary<Guid, Known>();
        if (assignedIds.Count == 0)
        {
            return known;
        }

        foreach (var deployment in await db.Deployments.AsNoTracking()
            .Where(d => assignedIds.Contains(d.Id))
            .Select(d => new { d.Id, d.Snapshot })
            .ToListAsync(ct))
        {
            AddItems(deployment.Snapshot, For(known, deployment.Id).Items);
        }

        foreach (var manifest in await db.DeploymentManifests.AsNoTracking()
            .Where(m => assignedIds.Contains(m.DeploymentId))
            .Select(m => new { m.DeploymentId, m.ContentHash, m.ManifestJson })
            .ToListAsync(ct))
        {
            var entry = For(known, manifest.DeploymentId);
            entry.Hashes.Add("sha256:" + manifest.ContentHash);
            AddItems(manifest.ManifestJson, entry.Items);
        }

        return known;
    }

    private static Known For(Dictionary<Guid, Known> known, Guid deploymentId)
    {
        if (!known.TryGetValue(deploymentId, out var entry))
        {
            known[deploymentId] = entry = new Known();
        }

        return entry;
    }

    /// <summary>Adds the <c>items</c> of a snapshot or a manifest (the same shape; checksums bare or <c>sha256:</c>-prefixed).</summary>
    private static void AddItems(string json, HashSet<KnownItem> set)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return;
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

    /// <summary>
    /// One entry per event of the batch, null for an event with a malformed value (it is rejected). Null itself, with
    /// <paramref name="errors"/> filled, when the batch has no 1 to 1000 events or an event misses a member (a <c>400</c>).
    /// </summary>
    private static List<Event?>? Parse(PlaybackEventsRequest request, Dictionary<string, string[]> errors)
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

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not { } e)
            {
                errors[$"events[{i}]"] = ["Required."];
                continue;
            }

            Missing(errors, i, "id", e.Id);
            Missing(errors, i, "deploymentId", e.DeploymentId);
            Missing(errors, i, "manifestHash", e.ManifestHash);
            Missing(errors, i, "itemId", e.ItemId);
            Missing(errors, i, "advertisementId", e.AdvertisementId);
            Missing(errors, i, "assetChecksum", e.AssetChecksum);
            Missing(errors, i, "startedAt", e.StartedAt);
            Missing(errors, i, "endedAt", e.EndedAt);
            Missing(errors, i, "durationMs", e.DurationMs);
            Missing(errors, i, "status", e.Status);
            Missing(errors, i, "clockSynced", e.ClockSynced);
        }

        return errors.Count > 0 ? null : [.. list.Select(Value)];
    }

    /// <summary>The event, or null when a value is malformed (every member is present here).</summary>
    private static Event? Value(PlaybackEventItem? e)
    {
        var errors = new Dictionary<string, string[]>();
        DeviceInfo.Text(errors, "errorCode", e!.ErrorCode, MaxTextLength);
        if (errors.Count > 0
            || !Guid.TryParse(e.Id, out var id)
            || !Guid.TryParse(e.DeploymentId, out var deploymentId)
            || !Guid.TryParse(e.ItemId, out var itemId)
            || !Guid.TryParse(e.AdvertisementId, out var advertisementId)
            || !CheckIn.ChecksumPattern().IsMatch(e.ManifestHash!)
            || !CheckIn.ChecksumPattern().IsMatch(e.AssetChecksum!)
            || !Statuses.Contains(e.Status!)
            || e.DurationMs < 0
            || e.EndedAt < e.StartedAt)
        {
            return null;
        }

        return new Event(
            id, deploymentId, e.ManifestHash!, itemId, advertisementId, e.AssetChecksum!,
            e.StartedAt!.Value.ToUniversalTime(), e.EndedAt!.Value.ToUniversalTime(), e.DurationMs!.Value, e.Status!, e.ErrorCode, e.ClockSynced!.Value);
    }

    private static void Missing<T>(Dictionary<string, string[]> errors, int index, string name, T? value)
    {
        if (value is null)
        {
            errors[$"events[{index}].{name}"] = ["Required."];
        }
    }
}

/// <summary>
/// api-spec.md §8.6. Members are nullable here and checked in <c>Parse</c>, so a missing one is a 400. The ids are text
/// here: a value that is not a UUID rejects its event instead of failing the whole body.
/// </summary>
internal sealed class PlaybackEventsRequest
{
    public List<PlaybackEventItem?>? Events { get; init; }
}

internal sealed class PlaybackEventItem
{
    public string? Id { get; init; }
    public string? DeploymentId { get; init; }
    public string? ManifestHash { get; init; }
    public string? ItemId { get; init; }
    public string? AdvertisementId { get; init; }
    public string? AssetChecksum { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? EndedAt { get; init; }
    public int? DurationMs { get; init; }
    public string? Status { get; init; }
    public string? ErrorCode { get; init; }
    public bool? ClockSynced { get; init; }
}

internal sealed record PlaybackEventsResponse(int Accepted, int Duplicates, int Rejected);
