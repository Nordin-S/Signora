using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Signora.Core.Media;

/// <summary>An upload the pipeline refuses: the asset fails with <see cref="Code"/> and is not retried.</summary>
internal sealed class MediaRejectedException(string code, string message, JsonObject? probe = null) : Exception(message)
{
    public string Code { get; } = code;

    /// <summary>The trimmed probe, when the file got that far; stored with the failure.</summary>
    public JsonObject? Probe { get; } = probe;
}

/// <summary>
/// The parts of <c>ffprobe -show_streams -show_format -of json</c> the pipeline uses. Width and
/// height are as displayed: swapped when the rotation side data turns the picture a quarter.
/// </summary>
internal sealed record VideoProbe(
    int Width,
    int Height,
    TimeSpan Duration,
    (long Num, long Den) FrameRate,
    bool Hdr,
    bool Interlaced,
    JsonObject Trimmed)
{
    private static readonly string[] StreamFields =
    [
        "index", "codec_type", "codec_name", "profile", "width", "height", "pix_fmt", "field_order",
        "avg_frame_rate", "r_frame_rate", "color_transfer", "color_primaries", "color_space",
        "sample_rate", "channels", "duration",
    ];

    /// <summary>About 24 days: the largest duration that fits <c>duration_ms</c>.</summary>
    private const double MaxSeconds = int.MaxValue / 1000.0;

    private static readonly string[] FormatFields = ["format_name", "duration", "size", "bit_rate"];

    /// <summary>Throws <see cref="MediaRejectedException"/> for output that is not a usable video.</summary>
    public static VideoProbe Parse(string json)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json)?.AsObject() ?? throw new JsonException("empty");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new MediaRejectedException(MediaFailures.Corrupt, "The video could not be read.");
        }

        var format = root["format"] as JsonObject;
        var streams = (root["streams"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        // A cover image in an MP4 is a video stream too; it is not the video.
        var video = streams.FirstOrDefault(s =>
            Str(s, "codec_type") == "video" && (s["disposition"]?["attached_pic"]?.GetValue<int>() ?? 0) == 0);

        var trimmed = new JsonObject
        {
            ["format"] = Pick(format, FormatFields),
            ["streams"] = new JsonArray([.. streams.Select(s => Pick(s, StreamFields))]),
        };
        if (video is null)
        {
            throw new MediaRejectedException(MediaFailures.NoVideoStream, "The file has no video stream.", trimmed);
        }

        if (Str(video, "codec_name") is null or "none")
        {
            throw new MediaRejectedException(MediaFailures.UnsupportedCodec, "The video codec is not supported.", trimmed);
        }

        var width = Int(video, "width");
        var height = Int(video, "height");
        if (width <= 0 || height <= 0)
        {
            throw new MediaRejectedException(MediaFailures.Corrupt, "The video has no picture size.", trimmed);
        }

        var rotation = Rotation(video);
        if (Math.Abs(rotation) % 180 == 90)
        {
            (width, height) = (height, width);
        }

        trimmed["rotation"] = rotation;
        var seconds = Seconds(format, "duration") ?? Seconds(video, "duration");
        if (seconds is not > 0 || !double.IsFinite(seconds.Value))
        {
            throw new MediaRejectedException(MediaFailures.Corrupt, "The video has no duration.", trimmed);
        }

        // Far beyond any limit, and it would overflow TimeSpan and the int duration_ms.
        if (seconds.Value > MaxSeconds)
        {
            throw new MediaRejectedException(MediaFailures.TooLong, "The video is far too long.", trimmed);
        }

        var rate = Rational(Str(video, "avg_frame_rate"));
        if (rate.Num <= 0)
        {
            rate = Rational(Str(video, "r_frame_rate"));
        }

        var transfer = Str(video, "color_transfer");
        var fieldOrder = Str(video, "field_order");
        return new VideoProbe(
            width,
            height,
            TimeSpan.FromSeconds(seconds.Value),
            rate,
            Hdr: transfer is "smpte2084" or "arib-std-b67",
            Interlaced: fieldOrder is not (null or "progressive" or "unknown"),
            trimmed);
    }

    private static int Rotation(JsonObject stream)
    {
        foreach (var data in (stream["side_data_list"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (data["rotation"] is JsonValue value && value.TryGetValue<int>(out var degrees))
            {
                return degrees;
            }
        }

        // Older muxers: the rotate tag.
        return int.TryParse(Str(stream["tags"] as JsonObject, "rotate"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tag)
            ? tag
            : 0;
    }

    private static (long Num, long Den) Rational(string? text)
    {
        var parts = text?.Split('/');
        return parts is [var n, var d]
            && long.TryParse(n, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num)
            && long.TryParse(d, NumberStyles.Integer, CultureInfo.InvariantCulture, out var den)
            && num > 0 && den > 0
                ? (num, den)
                : (0, 0);
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int Int(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    private static double? Seconds(JsonObject? o, string key) =>
        double.TryParse(Str(o, key), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : null;

    private static JsonObject Pick(JsonObject? source, string[] fields)
    {
        var picked = new JsonObject();
        foreach (var field in fields)
        {
            if (source?[field] is { } value)
            {
                picked[field] = value.DeepClone();
            }
        }

        return picked;
    }
}

/// <summary>
/// The fields of <c>vipsheader -a</c> the pipeline uses. Width and height are as displayed: EXIF
/// orientations 5–8 turn the picture a quarter.
/// </summary>
internal sealed record ImageProbe(int Width, int Height, bool Alpha, JsonObject Trimmed)
{
    /// <summary>The libvips loaders an original may be opened with (security.md MEDIA-1).</summary>
    private static readonly string[] AllowedLoaders = ["jpegload", "pngload", "webpload"];

    private static readonly string[] Fields = ["width", "height", "bands", "interpretation", "orientation", "n-pages", "vips-loader"];

    public static ImageProbe Parse(string output)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon > 0)
            {
                fields.TryAdd(line[..colon], line[(colon + 2)..].Trim());
            }
        }

        var trimmed = new JsonObject();
        foreach (var field in Fields)
        {
            if (fields.TryGetValue(field, out var value))
            {
                trimmed[field] = value;
            }
        }

        if (!fields.TryGetValue("vips-loader", out var loader) || !AllowedLoaders.Contains(loader))
        {
            throw new MediaRejectedException(MediaFailures.UnsupportedFormat, "The file is not a JPEG, PNG or WebP image.", trimmed);
        }

        var width = Number(fields, "width");
        var height = Number(fields, "height");
        if (width <= 0 || height <= 0)
        {
            throw new MediaRejectedException(MediaFailures.Corrupt, "The image has no size.", trimmed);
        }

        if (Number(fields, "orientation") is >= 5 and <= 8)
        {
            (width, height) = (height, width);
        }

        // Grey + alpha, or RGB + alpha. CMYK JPEGs have four bands and no alpha.
        var bands = Number(fields, "bands");
        var alpha = bands == 2 || (bands == 4 && fields.GetValueOrDefault("interpretation") != "cmyk");
        return new ImageProbe(width, height, alpha, trimmed);
    }

    private static int Number(Dictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
}

/// <summary>
/// Signatures of the allowed image formats. Checked before libvips sees the file, so only the
/// JPEG, PNG and WebP loaders can match it (security.md MEDIA-1).
/// </summary>
internal static class ImageSignature
{
    public static async Task<bool> IsAllowedAsync(string path, CancellationToken cancellationToken)
    {
        var head = new byte[12];
        await using var file = File.OpenRead(path);
        var read = await file.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken);
        var bytes = head.AsSpan(0, read);
        return bytes.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])
            || bytes.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A])
            || (read == 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));
    }
}

/// <summary>The <c>failure_code</c> values the media jobs set (database-schema.md §2.4).</summary>
internal static class MediaFailures
{
    public const string OriginalMissing = "original_missing";
    public const string SizeMismatch = "size_mismatch";
    public const string UnsupportedFormat = "unsupported_format";
    public const string UnsupportedCodec = "unsupported_codec";
    public const string NoVideoStream = "no_video_stream";
    public const string TooLong = "too_long";
    public const string TooLarge = "too_large";
    public const string Corrupt = "corrupt";
    public const string ProcessingTimeout = "processing_timeout";
    public const string StorageError = "storage_error";
    public const string InternalError = "internal_error";

    /// <summary>A rotated rendition's base rendition (row or object) is gone (infrastructure.md §4.2).</summary>
    public const string BaseMissing = "base_missing";

    /// <summary>A rotated rendition was claimed three times without a result.</summary>
    public const string WorkerCrashed = "worker_crashed";
}
