using System.Linq;
using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// Capture must start on any graphics card, not only NVIDIA's: each encoder gets frames in
/// a form it can read and a keyframe every segment, and "auto" always has the CPU to land on.
/// </summary>
public sealed class EncoderTests
{
    [Theory]
    [InlineData("h264_nvenc", "")]
    [InlineData("hevc_nvenc", "")]
    [InlineData("h264_amf", "")]
    [InlineData("h264_mf", "")]
    [InlineData("h264_qsv", ",hwmap=derive_device=qsv,format=qsv")]
    [InlineData("hevc_qsv", ",hwmap=derive_device=qsv,format=qsv")]
    [InlineData("libx264", ",hwdownload,format=bgra")]
    public void Each_encoder_gets_frames_it_can_read(string encoder, string adapter)
    {
        Assert.Equal(adapter, Encoders.FrameAdapter(encoder));
    }

    [Theory]
    [InlineData("h264_nvenc", "-g 60 -forced-idr 1")]
    [InlineData("h264_amf", "-g 60")]
    [InlineData("h264_qsv", "-g 60 -idr_interval 0")]
    [InlineData("h264_mf", "-g 60")]
    [InlineData("libx264", "-force_key_frames expr:gte(t,n_forced*1)")]
    public void Every_encoder_puts_a_keyframe_in_every_segment(string encoder, string keyframes)
    {
        string args = Encoders.Arguments(encoder, 20, 60, "p5");
        Assert.StartsWith($"-c:v {encoder} ", args);
        Assert.Contains(keyframes, args);
        Assert.Contains("-b:v 20M", args);
    }

    [Fact]
    public void Auto_tries_each_gpu_vendor_then_media_foundation_then_the_cpu()
    {
        Assert.Equal(new[] { "h264_nvenc", "h264_amf", "h264_qsv", "h264_mf", "libx264" }, Encoders.AutoOrder);
        Assert.All(Encoders.AutoOrder, e => Assert.True(Encoders.IsKnown(e)));
    }

    [Fact]
    public void A_new_install_starts_on_auto()
    {
        Assert.Equal(Encoders.Auto, new Settings().VideoEncoder);
        Assert.Equal(Encoders.Auto, Encoders.All.First().Id);
    }

    [Theory]
    [InlineData("h264_vaapi")]
    [InlineData("nonsense")]
    [InlineData("av1_amf")]
    public void An_unknown_encoder_falls_back_to_auto(string encoder)
    {
        var s = new Settings { VideoEncoder = encoder };
        s.Clamp();
        Assert.Equal(Encoders.Auto, s.VideoEncoder);
    }

    [Fact]
    public void A_chosen_encoder_is_kept()
    {
        var s = new Settings { VideoEncoder = "hevc_amf" };
        s.Clamp();
        Assert.Equal("hevc_amf", s.VideoEncoder);
    }

    [Fact]
    public void Capture_arguments_use_the_catalogue()
    {
        var s = new Settings { VideoEncoder = "h264_qsv" };
        string args = CaptureEngine.BuildCaptureArguments(s, @"C:\b\seg_%06d.ts", 0, CaptureMethod.GraphicsCapture, 1);
        Assert.Contains("hwmap=derive_device=qsv,format=qsv[v]", args);
        Assert.Contains("-c:v h264_qsv", args);
    }

    [Fact]
    public void Unresolved_auto_builds_with_the_first_choice()
    {
        var s = new Settings();   // auto
        string args = CaptureEngine.BuildCaptureArguments(s, @"C:\b\seg_%06d.ts", 0, CaptureMethod.GraphicsCapture, 1);
        Assert.Contains("-c:v h264_nvenc", args);
    }
}
