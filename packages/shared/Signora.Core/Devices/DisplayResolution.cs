namespace Signora.Core.Devices;

/// <summary>
/// The output mode a device's manifests resolve to, in landscape terms (sync-protocol.md §6.3):
/// the override if set, else the detected mode capped to 1080p (no 4K in the MVP), else 1080p.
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
