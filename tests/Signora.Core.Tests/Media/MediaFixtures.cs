using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Signora.Core.Media;

namespace Signora.Core.Tests.Media;

/// <summary>
/// Small media files generated with ffmpeg at test time, so no binaries live in the repository.
/// Needs <c>ffmpeg</c> (with libx264, libx265 and zscale) and <c>vips</c> on the PATH, as the worker does.
/// </summary>
internal static class MediaFixtures
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A test pattern with a tone, H.264 in MP4.</summary>
    public static Task VideoAsync(string path, int width, int height, int fps = 25, int seconds = 1) =>
        FfmpegAsync(
            "-f", "lavfi", "-i", $"testsrc2=s={width}x{height}:r={fps}:d={seconds}",
            "-f", "lavfi", "-i", $"sine=d={seconds}",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest",
            path);

    /// <summary>A landscape recording a phone held upright: the display matrix turns it a quarter.</summary>
    public static async Task RotatedVideoAsync(string path, int width, int height)
    {
        var unrotated = path + ".unrotated.mp4";
        await VideoAsync(unrotated, width, height);
        await FfmpegAsync("-display_rotation", "90", "-i", unrotated, "-c", "copy", path);
        File.Delete(unrotated);
    }

    /// <summary>A video with a cover image (an attached picture, which is a video stream too).</summary>
    public static async Task VideoWithCoverArtAsync(string path, int width, int height)
    {
        var video = path + ".video.mp4";
        var cover = path + ".cover.png";
        await VideoAsync(video, width, height);
        await FfmpegAsync("-f", "lavfi", "-i", "color=c=blue:s=1000x1000", "-frames:v", "1", "-update", "1", cover);
        await FfmpegAsync("-i", cover, "-i", video, "-map", "0", "-map", "1", "-c", "copy", "-disposition:v:0", "attached_pic", path);
        File.Delete(video);
        File.Delete(cover);
    }

    /// <summary>10-bit HEVC tagged as BT.2020 PQ (HDR10).</summary>
    public static Task HdrVideoAsync(string path) =>
        FfmpegAsync(
            "-f", "lavfi", "-i", "testsrc2=s=640x360:r=25:d=1",
            "-vf", "setparams=color_trc=smpte2084:color_primaries=bt2020:colorspace=bt2020nc:range=tv,format=yuv420p10le",
            "-c:v", "libx265", "-x265-params", "log-level=error", "-preset", "ultrafast", "-tag:v", "hvc1",
            path);

    /// <summary>An MPEG-TS file, a valid video outside the allowed containers.</summary>
    public static Task TransportStreamAsync(string path) =>
        FfmpegAsync("-f", "lavfi", "-i", "testsrc2=s=320x240:r=25:d=1", "-c:v", "libx264", "-preset", "ultrafast", "-f", "mpegts", path);

    public static Task JpegAsync(string path, int width, int height) =>
        FfmpegAsync("-f", "lavfi", "-i", $"testsrc2=s={width}x{height}", "-frames:v", "1", "-update", "1", path);

    public static Task PngWithAlphaAsync(string path, int width, int height) =>
        FfmpegAsync("-f", "lavfi", "-i", $"color=c=red@0.5:s={width}x{height},format=rgba", "-frames:v", "1", "-update", "1", path);

    /// <summary>A JPEG whose EXIF orientation is 6 (display turned 90° clockwise).</summary>
    public static async Task ExifRotatedJpegAsync(string path, int width, int height)
    {
        await JpegAsync(path, width, height);
        var jpeg = await File.ReadAllBytesAsync(path, Ct);
        // APP1 "Exif": big-endian TIFF header, one IFD with one entry, Orientation (0x0112) SHORT = 6.
        byte[] tiff = [(byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
        var payload = (byte[])[.. "Exif\0\0"u8, .. tiff];
        var segment = new byte[4 + payload.Length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(payload.Length + 2));
        payload.CopyTo(segment, 4);
        await File.WriteAllBytesAsync(path, [.. jpeg[..2], .. segment, .. jpeg[2..]], Ct);
    }

    /// <summary>
    /// A PNG whose header claims <paramref name="width"/>×<paramref name="height"/>, with almost no
    /// pixel data: the pixel limit must stop it before anything decodes it.
    /// </summary>
    public static async Task PngHeaderAsync(string path, int width, int height)
    {
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = 2; // RGB
        using var compressed = new MemoryStream();
        await using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(new byte[16]);
        }

        await using var file = File.Create(path);
        file.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(file, "IHDR", header);
        WriteChunk(file, "IDAT", compressed.ToArray());
        WriteChunk(file, "IEND", []);
    }

    /// <summary>Side of the red square in the top-left corner of the marked fixtures.</summary>
    public const int Mark = 60;

    /// <summary>
    /// A black H.264 video with a tone and a red square in its top-left corner, as a rotation-0
    /// rendition: yuv420p in MP4, AAC audio.
    /// </summary>
    public static Task MarkedVideoAsync(string path, int width, int height, int seconds = 1) =>
        FfmpegAsync(
            "-f", "lavfi", "-i", $"color=c=black:s={width}x{height}:r=25:d={seconds}",
            "-f", "lavfi", "-i", $"sine=d={seconds}",
            "-vf", $"drawbox=x=0:y=0:w={Mark}:h={Mark}:color=red:t=fill,format=yuv420p",
            "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest",
            path);

    /// <summary>A black image (JPEG, or PNG with half-transparent black for <paramref name="alpha"/>) with a red square in its top-left corner.</summary>
    public static Task MarkedImageAsync(string path, int width, int height, bool alpha = false) =>
        FfmpegAsync(
            "-f", "lavfi", "-i", alpha ? $"color=c=black@0.5:s={width}x{height},format=rgba" : $"color=c=black:s={width}x{height}",
            "-vf", $"drawbox=x=0:y=0:w={Mark}:h={Mark}:color=red:t=fill",
            "-frames:v", "1", "-update", "1",
            path);

    /// <summary>The first frame of a video, as PNG.</summary>
    public static Task FirstFrameAsync(string video, string png) =>
        FfmpegAsync("-i", video, "-frames:v", "1", "-update", "1", png);

    /// <summary>The band values of the pixel at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static async Task<double[]> PixelAsync(string path, int x, int y)
    {
        var run = await ExternalTool.RunAsync("vips", ["getpoint", path, $"{x}", $"{y}"], TimeSpan.FromMinutes(1), Ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
        return [.. run.Stdout.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture))];
    }

    /// <summary>The first video stream (and the format) of <paramref name="path"/>, as ffprobe reports them.</summary>
    public static async Task<(JsonObject Video, JsonObject? Audio, JsonObject Format)> ProbeAsync(string path)
    {
        var run = await ExternalTool.RunAsync("ffprobe", ["-v", "error", "-show_streams", "-show_format", "-of", "json", path], TimeSpan.FromMinutes(1), Ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
        var root = JsonNode.Parse(run.Stdout)!.AsObject();
        var streams = root["streams"]!.AsArray().OfType<JsonObject>().ToList();
        return (
            streams.Single(s => (string?)s["codec_type"] == "video"),
            streams.SingleOrDefault(s => (string?)s["codec_type"] == "audio"),
            root["format"]!.AsObject());
    }

    private static async Task FfmpegAsync(params string[] arguments)
    {
        var run = await ExternalTool.RunAsync("ffmpeg", ["-hide_banner", "-nostdin", "-y", "-v", "error", .. arguments], TimeSpan.FromMinutes(2), Ct);
        Assert.True(run.ExitCode == 0, run.Stderr);
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        stream.Write(number);
        stream.Write(typeBytes);
        stream.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc32([.. typeBytes, .. data]));
        stream.Write(number);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
