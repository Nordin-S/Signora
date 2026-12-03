using Microsoft.EntityFrameworkCore;
using Signora.Core.Data;
using Signora.Core.Devices;
using Signora.Core.Media;

namespace Signora.Core.Deployments;

/// <summary>
/// What an assignment does for one device: a manifest to serve, or (<see cref="Missing"/>) rotated
/// renditions to wait for (database-schema.md §2.6.1).
/// </summary>
/// <param name="Missing">The rotation-0 checksums (bare hex) whose rotated rendition for the device's rotation is not ready.</param>
public sealed record DevicePlan(Device Device, DisplayTarget Display, BuiltManifest? Manifest, IReadOnlyList<string> Missing)
{
    public bool Preparing => Manifest is null;
}

public static class DevicePlanner
{
    /// <summary>
    /// Resolves each device's display (sync-protocol.md §6.3) and builds its manifest for
    /// <paramref name="deployment"/>. Reads the ready rotated renditions the devices' rotations need
    /// with one query, through the tenant filter.
    /// </summary>
    public static async Task<List<DevicePlan>> PlanAsync(
        SignoraDbContext db,
        Deployment deployment,
        DeploymentSnapshot snapshot,
        IReadOnlyCollection<(Device Device, DeviceState? State)> devices,
        CancellationToken ct)
    {
        short[] rotations = [.. devices.Select(d => d.Device.Rotation).Where(r => r != 0).Distinct()];
        string[] checksums = [.. snapshot.Checksums()];
        var ready = rotations.Length == 0
            ? []
            : (await db.RotatedRenditions.AsNoTracking()
                .Where(r => r.Status == RotationStatus.Ready && rotations.Contains(r.Rotation) && checksums.Contains(r.BaseChecksum))
                .ToListAsync(ct))
                .ToDictionary(r => (r.Rotation, r.BaseChecksum), r => new RotatedFile(r.ChecksumSha256!, r.SizeBytes!.Value, r.Width, r.Height));

        var plans = new List<DevicePlan>(devices.Count);
        foreach (var (device, state) in devices)
        {
            var display = DisplayTarget.For(device, state);
            var outcome = ManifestBuilder.Build(
                deployment,
                snapshot,
                display,
                checksum => ready.GetValueOrDefault((device.Rotation, checksum)));
            plans.Add(new DevicePlan(device, display, outcome.Manifest, outcome.Missing));
        }

        return plans;
    }
}
