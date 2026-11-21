using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Signora.Core.Media;

/// <summary>
/// The worker's media settings (infrastructure.md §7): <c>Media:MaxVideoSeconds</c> (default
/// 1800) and <c>Media:ScratchPath</c> (default <c>/scratch</c>), where each job gets a directory.
/// </summary>
public sealed class MediaProcessingSettings
{
    public int MaxVideoSeconds { get; init; } = 1800;
    public string ScratchPath { get; init; } = "/scratch";

    public static MediaProcessingSettings From(IConfiguration configuration)
    {
        var settings = new MediaProcessingSettings();
        var maxVideoSeconds = configuration["Media:MaxVideoSeconds"];
        var scratchPath = configuration["Media:ScratchPath"];
        return new MediaProcessingSettings
        {
            MaxVideoSeconds = string.IsNullOrEmpty(maxVideoSeconds)
                ? settings.MaxVideoSeconds
                : int.TryParse(maxVideoSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds > 0
                    ? seconds
                    : throw new InvalidOperationException("Media:MaxVideoSeconds must be a positive whole number."),
            ScratchPath = string.IsNullOrEmpty(scratchPath) ? settings.ScratchPath : scratchPath,
        };
    }
}
