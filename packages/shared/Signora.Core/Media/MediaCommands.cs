using System.Globalization;

namespace Signora.Core.Media;

/// <summary>
/// The argument lists of every external run (infrastructure.md §4.1). Every <c>ffprobe</c> and
/// <c>ffmpeg</c> input is preceded by <see cref="InputWhitelist"/> (security.md MEDIA-1): only the
/// file protocol and the MP4/MOV demuxer, so a playlist (HLS, concat) cannot pull in other files
/// or URLs. Paths are always ours (the scratch directory), never names from the upload.
/// </summary>
internal static class MediaCommands
{
    public const string FfprobeTool = "ffprobe";
    public const string FfmpegTool = "ffmpeg";
    public const string VipsHeaderTool = "vipsheader";
    public const string VipsTool = "vips";

    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ImageTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Before every <c>-i</c>: the MP4/MOV demuxer (<c>mov</c>) is the only allowed container.</summary>
    public static readonly string[] InputWhitelist = ["-protocol_whitelist", "file", "-format_whitelist", "mov"];

    /// <summary>4× the source duration plus 10 minutes.</summary>
    public static TimeSpan TranscodeTimeout(TimeSpan duration) => (4 * duration) + TimeSpan.FromMinutes(10);

    public static List<string> Ffprobe(string input) =>
        ["-v", "error", .. InputWhitelist, "-show_streams", "-show_format", "-of", "json", "-i", input];

    /// <summary>
    /// The <c>h264_1080p30</c> transcode; <paramref name="plan"/> decides the optional filters. The
    /// output stops one second past <paramref name="maxSeconds"/>, so a container that understates
    /// its duration cannot make it run on: a rendition longer than the limit fails as too long.
    /// </summary>
    public static List<string> Transcode(string input, string output, VideoPlan plan, int maxSeconds)
    {
        var filters = new List<string>();
        if (plan.Hdr)
        {
            filters.Add("zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv");
        }

        if (plan.Interlaced)
        {
            filters.Add("bwdif");
        }

        filters.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"scale='min({plan.BoxWidth},iw)':'min({plan.BoxHeight},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2"));
        filters.Add($"fps={plan.Rate}");
        filters.Add("format=yuv420p");

        return
        [
            "-hide_banner", "-nostdin", "-y", "-v", "error", .. InputWhitelist, "-i", input,
            // V, not v: never an attached picture (cover art), the same stream VideoProbe chose.
            "-map", "0:V:0", "-map", "0:a:0?", "-map_metadata", "-1", "-map_chapters", "-1",
            "-vf", string.Join(',', filters),
            .. H264(plan.Gop),
            "-c:a", "aac", "-b:a", "128k", "-ar", "48000", "-ac", "2",
            "-movflags", "+faststart", "-t", (maxSeconds + 1).ToString(CultureInfo.InvariantCulture), output,
        ];
    }

    /// <summary>
    /// A rotated rendition of an <c>h264_1080p30</c> rendition (infrastructure.md §4.2): turned
    /// clockwise by <paramref name="rotation"/>, with the same encoder settings and the base
    /// rendition's keyframe interval, the audio copied. No scaling, frame-rate or HDR filters.
    /// </summary>
    public static List<string> RotateVideo(string input, string output, short rotation, int gop) =>
    [
        "-hide_banner", "-nostdin", "-y", "-v", "error", .. InputWhitelist, "-i", input,
        "-map", "0:V:0", "-map", "0:a:0?", "-map_metadata", "-1", "-map_chapters", "-1",
        "-vf", rotation switch
        {
            90 => "transpose=clock,format=yuv420p",
            180 => "hflip,vflip,format=yuv420p",
            270 => "transpose=cclock,format=yuv420p",
            _ => throw new ArgumentOutOfRangeException(nameof(rotation), rotation, "Only quarter turns."),
        },
        .. H264(gop),
        "-c:a", "copy",
        "-movflags", "+faststart", output,
    ];

    /// <summary>
    /// A rotated rendition of an <c>image_1080p</c> rendition: <c>vips rot</c> turns clockwise, with
    /// <c>image_1080p</c>'s output options.
    /// </summary>
    public static List<string> RotateImage(string input, string output, bool alpha, short rotation) =>
    [
        "rot", input, ImageOutput(output, alpha),
        rotation switch
        {
            90 => "d90",
            180 => "d180",
            270 => "d270",
            _ => throw new ArgumentOutOfRangeException(nameof(rotation), rotation, "Only quarter turns."),
        },
    ];

    /// <summary>The <c>h264_1080p30</c> encoder settings, with a keyframe every <paramref name="gop"/> frames.</summary>
    private static string[] H264(int gop) =>
    [
        "-c:v", "libx264", "-preset", "medium", "-profile:v", "high", "-level:v", "4.1", "-crf", "20",
        "-maxrate", "12M", "-bufsize", "24M", "-g", gop.ToString(CultureInfo.InvariantCulture),
    ];

    /// <summary><c>image_1080p</c>'s output options: JPEG, or PNG for a source with alpha.</summary>
    private static string ImageOutput(string output, bool alpha) =>
        output + (alpha ? "[compression=6,strip]" : "[Q=88,strip,optimize_coding]");

    /// <summary>One frame of the rendition at <paramref name="at"/>, as PNG, for the thumbnail.</summary>
    public static List<string> Frame(string input, string output, TimeSpan at) =>
    [
        "-hide_banner", "-nostdin", "-y", "-v", "error",
        "-ss", at.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture),
        .. InputWhitelist, "-i", input,
        "-map", "0:V:0", "-frames:v", "1", output,
    ];

    public static List<string> VipsHeader(string input) => ["-a", input];

    /// <summary>
    /// <c>image_1080p</c>: fit into the box, never enlarge; EXIF orientation is applied. JPEG, or
    /// PNG for a source with alpha.
    /// </summary>
    public static List<string> ImageRendition(string input, string output, bool alpha, int boxWidth, int boxHeight) =>
    [
        "thumbnail", input,
        ImageOutput(output, alpha),
        boxWidth.ToString(CultureInfo.InvariantCulture),
        "--height", boxHeight.ToString(CultureInfo.InvariantCulture),
        "--size", "down",
    ];

    /// <summary>480 px wide WebP (never enlarged), made from the rendition.</summary>
    public static List<string> Thumbnail(string input, string output) =>
        ["thumbnail", input, output + "[strip]", "480", "--height", "1920", "--size", "down"];
}

/// <summary>The decisions of infrastructure.md §4.1 step 4 for one video.</summary>
/// <param name="Rate">The <c>fps</c> filter's rate, a rational such as <c>30000/1001</c>.</param>
/// <param name="Gop">Keyframe interval in frames: two seconds at <paramref name="Rate"/>.</param>
internal sealed record VideoPlan(int BoxWidth, int BoxHeight, string Rate, int Gop, bool Hdr, bool Interlaced)
{
    /// <summary>
    /// Landscape sources fit 1920×1080, portrait 1080×1920 (after rotation). The frame rate is kept
    /// up to 30, halved at 50 or 60 (59.94 included), and capped at 30 otherwise.
    /// </summary>
    public static VideoPlan For(VideoProbe probe)
    {
        var (boxWidth, boxHeight) = probe.Width >= probe.Height ? (1920, 1080) : (1080, 1920);
        var (num, den) = probe.FrameRate;
        var fps = den > 0 ? (double)num / den : 0;
        string rate;
        double outputFps;
        if (fps > 0 && fps <= 30.01)
        {
            rate = string.Create(CultureInfo.InvariantCulture, $"{num}/{den}");
            outputFps = fps;
        }
        else if (fps is (>= 49.5 and <= 50.5) or (>= 59 and <= 60.5))
        {
            rate = string.Create(CultureInfo.InvariantCulture, $"{num}/{2L * den}");
            outputFps = fps / 2;
        }
        else
        {
            rate = "30";
            outputFps = 30;
        }

        return new VideoPlan(boxWidth, boxHeight, rate, Math.Max(1, (int)Math.Round(outputFps * 2)), probe.Hdr, probe.Interlaced);
    }
}
