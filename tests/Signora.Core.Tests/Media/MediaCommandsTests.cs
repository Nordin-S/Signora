using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Amazon.S3;
using Npgsql;
using Signora.Core.Media;

namespace Signora.Core.Tests.Media;

/// <summary>The argument lists and decisions of infrastructure.md §4.1, without running anything.</summary>
public sealed class MediaCommandsTests
{
    private static readonly VideoPlan Plan = new(1920, 1080, "30", 60, Hdr: true, Interlaced: true);

    public static TheoryData<string, List<string>> FfmpegRuns => new()
    {
        { "ffprobe", MediaCommands.Ffprobe("in") },
        { "transcode", MediaCommands.Transcode("in", "out.mp4", Plan, 1800) },
        { "frame", MediaCommands.Frame("in", "frame.png", TimeSpan.FromSeconds(1)) },
        { "rotate", MediaCommands.RotateVideo("in", "out.mp4", 90, 50) },
    };

    [Theory]
    [MemberData(nameof(FfmpegRuns))]
    public void Every_ffmpeg_input_follows_the_protocol_and_format_whitelist(string run, List<string> arguments)
    {
        // security.md MEDIA-1: the whitelist must come before the input it applies to.
        var input = arguments.IndexOf("-i");
        Assert.True(input > 0, run);
        Assert.Single(arguments, a => a == "-i");
        var whitelist = arguments.IndexOf("-protocol_whitelist");
        Assert.True(whitelist >= 0 && whitelist < input, run);
        Assert.Equal(["-protocol_whitelist", "file", "-format_whitelist", "mov"], arguments[whitelist..(whitelist + 4)]);
    }

    [Fact]
    public void Transcode_includes_the_hdr_and_deinterlace_filters_only_when_they_apply()
    {
        var all = Filter(MediaCommands.Transcode("in", "out.mp4", Plan, 1800));
        var none = Filter(MediaCommands.Transcode("in", "out.mp4", Plan with { Hdr = false, Interlaced = false }, 1800));

        Assert.StartsWith("zscale=t=linear:npl=100,format=gbrpf32le,zscale=p=bt709,tonemap=hable:desat=0,zscale=t=bt709:m=bt709:r=tv,bwdif,scale=", all);
        Assert.Equal(
            "scale='min(1920,iw)':'min(1080,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,fps=30,format=yuv420p",
            none);
    }

    [Fact]
    public void Transcode_stops_one_second_past_the_limit_and_skips_cover_art()
    {
        var arguments = MediaCommands.Transcode("in", "out.mp4", Plan, 1800);

        // -t after the input is an output option: it bounds what is written, whatever the container claims.
        var limit = arguments.IndexOf("-t");
        Assert.True(limit > arguments.IndexOf("-i"));
        Assert.Equal("1801", arguments[limit + 1]);
        Assert.Equal("out.mp4", arguments[^1]);
        // 0:V excludes attached pictures, as VideoProbe does.
        Assert.Equal("0:V:0", arguments[arguments.IndexOf("-map") + 1]);
        Assert.Contains("0:V:0", MediaCommands.Frame("in", "frame.png", TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData("1e300", "too_long")]
    [InlineData("3000000", "too_long")]
    [InlineData("inf", "corrupt")]
    [InlineData("nan", "corrupt")]
    [InlineData("-1", "corrupt")]
    public void Video_probe_rejects_durations_that_do_not_fit(string duration, string code)
    {
        var json = JsonNode.Parse(FfprobeJson(1920, 1080, "[]"))!;
        json["format"]!["duration"] = duration;

        var e = Assert.Throws<MediaRejectedException>(() => VideoProbe.Parse(json.ToJsonString()));

        Assert.Equal(code, e.Code);
        Assert.NotNull(e.Probe);
    }

    [Fact]
    public void Only_network_side_storage_errors_and_transient_database_errors_are_retried()
    {
        var none = CancellationToken.None;
        Assert.True(MediaJob.IsTransientStorage(new HttpRequestException("refused"), none));
        Assert.True(MediaJob.IsTransientStorage(new IOException("reset", new SocketException()), none));
        Assert.True(MediaJob.IsTransientStorage(new AmazonS3Exception("busy") { StatusCode = HttpStatusCode.ServiceUnavailable }, none));
        Assert.True(MediaJob.IsTransientStorage(new TaskCanceledException("sdk timeout"), none));
        Assert.False(MediaJob.IsTransientStorage(new AmazonS3Exception("denied") { StatusCode = HttpStatusCode.Forbidden }, none));
        // A full scratch volume is not a storage outage.
        Assert.False(MediaJob.IsTransientStorage(new IOException("No space left on device"), none));

        Assert.True(MediaJob.IsTransientDatabase(new InvalidOperationException("wrapped", new NpgsqlException("lost", new SocketException()))));
        Assert.False(MediaJob.IsTransientDatabase(new NpgsqlException("syntax")));
    }

    [Theory]
    [InlineData(25, 1, "25/1", 50)]
    [InlineData(30000, 1001, "30000/1001", 60)]
    [InlineData(24, 1, "24/1", 48)]
    [InlineData(50, 1, "50/2", 50)]
    [InlineData(60, 1, "60/2", 60)]
    [InlineData(60000, 1001, "60000/2002", 60)]
    [InlineData(48, 1, "30", 60)]
    [InlineData(120, 1, "30", 60)]
    [InlineData(0, 0, "30", 60)]
    public void Frame_rate_is_kept_to_30_halved_at_50_or_60_and_capped_otherwise(long num, long den, string rate, int gop)
    {
        var plan = VideoPlan.For(Video(1280, 720) with { FrameRate = (num, den) });

        Assert.Equal(rate, plan.Rate);
        Assert.Equal(gop, plan.Gop);
    }

    [Fact]
    public void Portrait_video_fits_a_portrait_box()
    {
        Assert.Equal((1920, 1080), Box(VideoPlan.For(Video(1280, 720))));
        Assert.Equal((1080, 1920), Box(VideoPlan.For(Video(720, 1280))));
    }

    [Theory]
    [InlineData(90)]
    [InlineData(-90)]
    [InlineData(270)]
    public void Video_probe_applies_a_quarter_turn_rotation(int rotation)
    {
        var probe = VideoProbe.Parse(FfprobeJson(1280, 720, $$"""[{ "side_data_type": "Display Matrix", "rotation": {{rotation}} }]"""));

        Assert.Equal((720, 1280), (probe.Width, probe.Height));
    }

    [Fact]
    public void Video_probe_reads_hdr_interlacing_and_frame_rate()
    {
        var json = JsonNode.Parse(FfprobeJson(1920, 1080, "[]"))!;
        json["streams"]![0]!["color_transfer"] = "smpte2084";
        json["streams"]![0]!["field_order"] = "tt";

        var probe = VideoProbe.Parse(json.ToJsonString());

        Assert.True(probe.Hdr);
        Assert.True(probe.Interlaced);
        Assert.Equal((60000L, 1001L), probe.FrameRate);
        Assert.Equal(TimeSpan.FromSeconds(2.5), probe.Duration);
    }

    [Fact]
    public void Video_probe_without_a_video_stream_is_rejected()
    {
        var e = Assert.Throws<MediaRejectedException>(() => VideoProbe.Parse("""
            { "streams": [{ "codec_type": "audio", "codec_name": "aac" }], "format": { "duration": "2.0" } }
            """));

        Assert.Equal("no_video_stream", e.Code);
    }

    [Theory]
    [InlineData("1", 400, 200)]
    [InlineData("6", 200, 400)]
    [InlineData("8", 200, 400)]
    public void Image_probe_applies_exif_orientation(string orientation, int width, int height)
    {
        var probe = ImageProbe.Parse(Header("jpegload", 3, "srgb", orientation));

        Assert.Equal((width, height), (probe.Width, probe.Height));
        Assert.False(probe.Alpha);
    }

    [Theory]
    [InlineData(4, "srgb", true)]
    [InlineData(2, "b-w", true)]
    [InlineData(4, "cmyk", false)]
    [InlineData(3, "srgb", false)]
    public void Image_probe_detects_alpha(int bands, string interpretation, bool alpha) =>
        Assert.Equal(alpha, ImageProbe.Parse(Header("pngload", bands, interpretation, "1")).Alpha);

    [Theory]
    [InlineData("magickload")]
    [InlineData("svgload")]
    [InlineData("pdfload")]
    public void Image_probe_refuses_other_loaders(string loader)
    {
        var e = Assert.Throws<MediaRejectedException>(() => ImageProbe.Parse(Header(loader, 3, "srgb", "1")));

        Assert.Equal("unsupported_format", e.Code);
    }

    private static string Filter(List<string> arguments) => arguments[arguments.IndexOf("-vf") + 1];

    private static (int, int) Box(VideoPlan plan) => (plan.BoxWidth, plan.BoxHeight);

    private static VideoProbe Video(int width, int height) =>
        new(width, height, TimeSpan.FromSeconds(10), (25, 1), Hdr: false, Interlaced: false, []);

    private static string FfprobeJson(int width, int height, string sideData) => $$"""
        {
          "streams": [{
            "index": 0, "codec_type": "video", "codec_name": "h264", "width": {{width}}, "height": {{height}},
            "avg_frame_rate": "60000/1001", "r_frame_rate": "60000/1001", "field_order": "progressive",
            "disposition": { "attached_pic": 0 }, "side_data_list": {{sideData}}
          }],
          "format": { "format_name": "mov,mp4,m4a,3gp,3g2,mj2", "duration": "2.500000" }
        }
        """;

    private static string Header(string loader, int bands, string interpretation, string orientation) => $"""
        original: 400x200 uchar, {bands} bands, {interpretation}, {loader}
        width: 400
        height: 200
        bands: {bands}
        interpretation: {interpretation}
        orientation: {orientation}
        vips-loader: {loader}
        """;
}
