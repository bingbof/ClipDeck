using System;
using System.Reflection;
using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// Desktop Duplication and the raw PCM input both produce chatter during healthy capture.
/// If that is logged at warning level it buries the lines worth reading.
/// </summary>
public sealed class FfmpegNoticeClassificationTests
{
    private static bool IsRoutine(string line)
    {
        var m = typeof(CaptureEngine).GetMethod(
            "IsRoutineFfmpegNotice",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (bool)m.Invoke(null, new object[] { line })!;
    }

    [Theory]
    [InlineData("[aist#0:0/pcm_s16le @ 000] Guessed Channel Layout: 4.0")]
    [InlineData("[fc#0 @ 000] [vo0->#0:0 @ 000] More than 1000 frames duplicated")]
    [InlineData("[vost#0:0 @ 000] More than 10000 frames duplicated")]
    public void Normal_capture_chatter_is_recognised(string line)
    {
        Assert.True(IsRoutine(line));
    }

    [Theory]
    [InlineData("[h264_nvenc @ 000] OpenEncodeSessionEx failed")]
    [InlineData("Error submitting a packet to the muxer")]
    [InlineData("No space left on device")]
    [InlineData("[ddagrab] Failed to acquire next frame")]
    public void Real_problems_are_not_dismissed_as_routine(string line)
    {
        Assert.False(IsRoutine(line));
    }

    [Theory]
    [InlineData("Error submitting a packet to the muxer: No space left on device")]
    [InlineData("Task finished with error code: -28 (No space left on device)")]
    public void A_full_disk_is_recognised_so_capture_stops_with_the_real_reason(string line)
    {
        // Seen in the field: the buffer drive filled while armed, and five identical
        // restarts ended in "capture stopped repeatedly" with no hint why.
        Assert.True(CaptureEngine.IsDiskFull(line));
    }

    [Fact]
    public void An_ordinary_failure_is_not_mistaken_for_a_full_disk()
    {
        Assert.False(CaptureEngine.IsDiskFull("[h264_nvenc @ 000] OpenEncodeSessionEx failed"));
    }
}
