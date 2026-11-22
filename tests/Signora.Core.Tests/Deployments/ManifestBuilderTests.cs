using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Signora.Core.Deployments;
using Signora.Core.Devices;
using Signora.Core.Organizations;

namespace Signora.Core.Tests.Deployments;

/// <summary>sync-protocol.md §6: the bytes of a manifest, and §6.3: how a display resolves into them.</summary>
public sealed class ManifestBuilderTests
{
    private static readonly string Base1 = new('a', 64);
    private static readonly string Base2 = new('b', 64);
    private static readonly string Base3 = new('c', 64);
    private static readonly string Rotated1 = new('1', 64);
    private static readonly string Rotated2 = new('2', 64);
    private static readonly string RotatedFallback = new('3', 64);

    private static readonly Deployment Deployment = new()
    {
        Id = Guid.Parse("0193a1c2-7d00-7e4b-9a51-6b0f3f8c2a10"),
        CampaignId = Guid.Parse("0193a1c2-6a00-7c11-8f2e-1d2a3b4c5d6e"),
        Version = 5,
        PlaylistId = Guid.Parse("0193a1c2-6a00-7c11-8f2e-1d2a3b4c5d6f"),
        Snapshot = "{}",
        TargetDeviceIds = [],
        CreatedAt = new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero),
    };

    /// <summary>The items of sync-protocol.md §6.1: an image that inherits everything, and a video with its own fit and colour.</summary>
    private static readonly DeploymentSnapshot Snapshot = new(
        new SnapshotDefaults(Fit.Contain, "#000000"),
        new SnapshotFallback(Base3, "image/jpeg", 183211),
        [
            new SnapshotItem(
                Guid.Parse("0193a1c2-8100-7000-8000-000000000001"),
                Guid.Parse("0193a1c2-5000-7000-8000-0000000000a1"),
                "image",
                new SnapshotAsset(Base1, "image/jpeg", 1234567, 1920, 1080, null, "image_1080p"),
                15,
                null,
                null),
            new SnapshotItem(
                Guid.Parse("0193a1c2-8100-7000-8000-000000000002"),
                Guid.Parse("0193a1c2-5000-7000-8000-0000000000a2"),
                "video",
                new SnapshotAsset(Base2, "video/mp4", 9876543, 1920, 1080, 20000, "h264_1080p30"),
                null,
                Fit.Cover,
                "#112233"),
        ]);

    private static readonly Dictionary<string, RotatedFile> Ready = new()
    {
        [Base1] = new RotatedFile(Rotated1, 1200000, 1080, 1920),
        [Base2] = new RotatedFile(Rotated2, 9900000, 1080, 1920),
        [Base3] = new RotatedFile(RotatedFallback, 180000, 1080, 1920),
    };

    private static ManifestOutcome Build(DisplayTarget display, DeploymentSnapshot? snapshot = null, Deployment? deployment = null) =>
        ManifestBuilder.Build(deployment ?? Deployment, snapshot ?? Snapshot, display, c => Ready.GetValueOrDefault(c));

    [Fact]
    public void A_manifest_is_exactly_the_golden_bytes()
    {
        var outcome = Build(new DisplayTarget(90, 1920, 1080, null));

        var golden = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Deployments", "Golden", "manifest-rotated-90.json"));
        Assert.Equal(golden, outcome.Manifest!.Json);
        Assert.Empty(outcome.Missing);

        // Compact, in declaration order, nulls included, no trailing newline (sync-protocol.md §6.2).
        Assert.DoesNotContain('\n', golden);
        Assert.DoesNotContain(" ", golden, StringComparison.Ordinal);
    }

    [Fact]
    public void The_hash_is_the_sha256_of_the_bytes()
    {
        var manifest = Build(new DisplayTarget(0, 1920, 1080, null)).Manifest!;

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.Json))), manifest.ContentHash);
        Assert.Matches("^[0-9a-f]{64}$", manifest.ContentHash);
    }

    [Fact]
    public void The_same_input_gives_the_same_bytes_and_other_displays_other_ones()
    {
        var a = Build(new DisplayTarget(0, 1920, 1080, null)).Manifest!;
        var again = Build(new DisplayTarget(0, 1920, 1080, null)).Manifest!;
        var smaller = Build(new DisplayTarget(0, 1280, 720, null)).Manifest!;

        Assert.Equal(a.Json, again.Json);
        Assert.Equal(a.ContentHash, again.ContentHash);
        Assert.NotEqual(a.ContentHash, smaller.ContentHash);
    }

    [Fact]
    public void Rotation_0_names_the_snapshots_files_and_never_asks_for_rotated_ones()
    {
        var outcome = ManifestBuilder.Build(Deployment, Snapshot, new DisplayTarget(0, 1920, 1080, null), _ => throw new InvalidOperationException("no rotated file is needed"));

        using var json = JsonDocument.Parse(outcome.Manifest!.Json);
        Assert.Equal(0, json.RootElement.GetProperty("display").GetProperty("rotation").GetInt32());
        Assert.Equal($"sha256:{Base1}", json.RootElement.GetProperty("items")[0].GetProperty("asset").GetProperty("checksum").GetString());
        Assert.Equal($"sha256:{Base3}", json.RootElement.GetProperty("fallback").GetProperty("checksum").GetString());
        Assert.Equal(1234567 + 9876543 + 183211, outcome.Manifest.TotalBytes);
    }

    [Fact]
    public void A_rotated_display_names_the_rotated_files()
    {
        var outcome = Build(new DisplayTarget(270, 1920, 1080, null));

        using var json = JsonDocument.Parse(outcome.Manifest!.Json);
        var asset = json.RootElement.GetProperty("items")[1].GetProperty("asset");
        Assert.Equal($"sha256:{Rotated2}", asset.GetProperty("checksum").GetString());
        Assert.Equal(9900000, asset.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(1080, asset.GetProperty("width").GetInt32());
        Assert.Equal(1920, asset.GetProperty("height").GetInt32());
        Assert.Equal(20000, asset.GetProperty("durationMs").GetInt32());
        Assert.Equal($"sha256:{RotatedFallback}", json.RootElement.GetProperty("fallback").GetProperty("checksum").GetString());
        Assert.Equal(1200000 + 9900000 + 180000, outcome.Manifest.TotalBytes);
    }

    [Fact]
    public void Missing_rotated_renditions_are_named_and_there_is_no_manifest()
    {
        var outcome = ManifestBuilder.Build(Deployment, Snapshot, new DisplayTarget(90, 1920, 1080, null), c => c == Base1 ? Ready[Base1] : null);

        Assert.Null(outcome.Manifest);
        Assert.Equal([Base3, Base2], outcome.Missing);
    }

    [Fact]
    public void A_missing_fallback_rendition_waits_like_an_item()
    {
        var outcome = ManifestBuilder.Build(Deployment, Snapshot, new DisplayTarget(180, 1920, 1080, null), c => c == Base3 ? null : Ready[c]);

        Assert.Null(outcome.Manifest);
        Assert.Equal([Base3], outcome.Missing);
    }

    [Fact]
    public void Without_a_fallback_the_manifest_has_null_and_needs_none()
    {
        var snapshot = Snapshot with { Fallback = null };

        var outcome = ManifestBuilder.Build(Deployment, snapshot, new DisplayTarget(90, 1920, 1080, null), c => c == Base3 ? null : Ready[c]);

        using var json = JsonDocument.Parse(outcome.Manifest!.Json);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("fallback").ValueKind);
        Assert.Contains("\"fallback\":null", outcome.Manifest.Json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_rotated_file_without_a_recorded_size_takes_the_base_turned_by_the_angle()
    {
        RotatedFile Unsized(string checksum) => new(checksum, 1, null, null);

        var quarter = ManifestBuilder.Build(Deployment, Snapshot, new DisplayTarget(90, 1920, 1080, null), c => Unsized(c));
        var half = ManifestBuilder.Build(Deployment, Snapshot, new DisplayTarget(180, 1920, 1080, null), c => Unsized(c));

        using var q = JsonDocument.Parse(quarter.Manifest!.Json);
        using var h = JsonDocument.Parse(half.Manifest!.Json);
        Assert.Equal(1080, q.RootElement.GetProperty("items")[0].GetProperty("asset").GetProperty("width").GetInt32());
        Assert.Equal(1920, q.RootElement.GetProperty("items")[0].GetProperty("asset").GetProperty("height").GetInt32());
        Assert.Equal(1920, h.RootElement.GetProperty("items")[0].GetProperty("asset").GetProperty("width").GetInt32());
    }

    [Theory]
    [InlineData(null, null, "contain", "#000000")]
    [InlineData("native", null, "native", "#000000")]
    [InlineData(null, "stretch", "stretch", "#000000")]
    public void Fit_is_the_advertisements_then_the_devices_then_the_organizations(string? deviceFit, string? adFit, string expectedFit, string expectedBackground)
    {
        var snapshot = Snapshot with { Items = [Snapshot.Items[0] with { Fit = adFit is null ? null : Enum.Parse<Fit>(adFit, ignoreCase: true) }] };
        var display = new DisplayTarget(0, 1920, 1080, deviceFit is null ? null : Enum.Parse<Fit>(deviceFit, ignoreCase: true));

        using var json = JsonDocument.Parse(Build(display, snapshot).Manifest!.Json);

        var item = json.RootElement.GetProperty("items")[0];
        Assert.Equal(expectedFit, item.GetProperty("fit").GetString());
        Assert.Equal(expectedBackground, item.GetProperty("background").GetString());
    }

    [Fact]
    public void The_advertisements_own_fit_and_colour_beat_the_defaults_and_the_organization_default_is_the_snapshots()
    {
        var snapshot = Snapshot with { Defaults = new SnapshotDefaults(Fit.Native, "#abcdef") };

        using var json = JsonDocument.Parse(Build(new DisplayTarget(0, 1920, 1080, Fit.Stretch), snapshot).Manifest!.Json);

        var items = json.RootElement.GetProperty("items");
        Assert.Equal("stretch", items[0].GetProperty("fit").GetString());
        Assert.Equal("#abcdef", items[0].GetProperty("background").GetString());
        Assert.Equal("cover", items[1].GetProperty("fit").GetString());
        Assert.Equal("#112233", items[1].GetProperty("background").GetString());
    }

    [Fact]
    public void Created_at_is_cut_to_milliseconds_so_a_re_resolution_repeats_it()
    {
        var deployment = new Deployment
        {
            Id = Deployment.Id,
            CampaignId = Deployment.CampaignId,
            Version = Deployment.Version,
            PlaylistId = Deployment.PlaylistId,
            Snapshot = "{}",
            TargetDeviceIds = [],
            CreatedAt = new DateTimeOffset(2026, 11, 15, 10, 0, 0, TimeSpan.Zero).AddTicks(1234567),
        };

        var manifest = Build(new DisplayTarget(0, 1920, 1080, null), deployment: deployment).Manifest!;

        Assert.Contains("\"createdAt\":\"2026-11-15T10:00:00.123Z\"", manifest.Json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_snapshot_survives_its_json_round_trip()
    {
        var back = DeploymentSnapshot.FromJson(Snapshot.ToJson());

        Assert.Equal(Snapshot.Defaults, back.Defaults);
        Assert.Equal(Snapshot.Fallback, back.Fallback);
        Assert.Equal(Snapshot.Items, back.Items);
        Assert.Contains("\"fit\":\"cover\"", Snapshot.ToJson(), StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => DeploymentSnapshot.FromJson("""{"defaults":{"fit":1,"background":"#000000"},"fallback":null,"items":[]}"""));
    }

    [Theory]
    [InlineData(null, null, null, null, 1920, 1080)]
    [InlineData(1280, 720, true, null, 1280, 720)]
    [InlineData(3840, 2160, true, null, 1920, 1080)]
    [InlineData(1920, 1200, true, null, 1920, 1080)]
    [InlineData(2560, 1080, true, null, 1920, 1080)]
    [InlineData(1280, 720, false, null, 1920, 1080)]
    [InlineData(3840, 2160, true, 1024, 1024, 768)]
    public void The_output_mode_is_the_override_else_the_detected_mode_within_1080p_else_1080p(
        int? detectedWidth, int? detectedHeight, bool? connected, int? overrideWidth, int expectedWidth, int expectedHeight)
    {
        var device = new Device { Name = "d" };
        if (overrideWidth is { } width)
        {
            device.ResolutionOverrideWidth = width;
            device.ResolutionOverrideHeight = 768;
        }

        var state = detectedWidth is null ? null : new DeviceState { DisplayConnected = connected, DisplayWidth = detectedWidth, DisplayHeight = detectedHeight };

        var display = DisplayTarget.For(device, state);

        Assert.Equal((expectedWidth, expectedHeight), (display.Width, display.Height));
    }
}
