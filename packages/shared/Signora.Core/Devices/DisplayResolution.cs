namespace Signora.Core.Devices;

/// <summary>
/// The output mode a device's manifests resolve to, in landscape terms (sync-protocol.md §6.3):
/// the override if set, else the detected mode if it fits within 1920×1080, else 1920×1080. The
/// player forces 1920×1080@60 on HDMI at boot (player-spec.md §2.5), so a larger or differently
/// shaped mode (4K, 1920×1200, 2560×1080) falls back to 1920×1080 rather than being scaled.
/// </summary>
public static class DisplayResolution
{
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;

    public static (int Width, int Height) Effective(Device device, DeviceState? state)
    {
        if (device is { ResolutionOverrideWidth: { } width, ResolutionOverrideHeight: { } height })
        {
            return (width, height);
        }

        if (state is { DisplayConnected: true, DisplayWidth: { } detectedWidth, DisplayHeight: { } detectedHeight }
            && detectedWidth > 0 && detectedHeight > 0
            && detectedWidth <= MaxWidth && detectedHeight <= MaxHeight)
        {
            return (detectedWidth, detectedHeight);
        }

        return (MaxWidth, MaxHeight);
    }
}
