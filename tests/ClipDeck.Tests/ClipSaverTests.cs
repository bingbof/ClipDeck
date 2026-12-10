using ClipDeck.Core;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// The concat command is the most important one in the app — every saved clip goes through
/// it — and it was the one command with no coverage. A change to the working filename once
/// broke every save, because ffmpeg could no longer infer the container from the extension.
/// </summary>
public sealed class ClipSaverArgumentTests
{
    private static string Build(AudioLayout layout = AudioLayout.SeparateTracks,
                                string output = @"C:\clips\Clip.mp4.partial") =>
        ClipSaver.BuildConcatArguments(@"C:\temp\list.txt", output, layout);

    [Fact]
    public void The_container_is_stated_outright_rather_than_inferred()
    {
        // The working file is deliberately named ".partial", which ffmpeg cannot map to a
        // format. Without an explicit -f every save fails at muxer initialisation.
        Assert.Contains("-f mp4", Build());
    }

    [Fact]
    public void Saving_is_a_stream_copy_not_a_re_encode()
    {
        var args = Build();
        Assert.Contains("-c copy", args);
        Assert.DoesNotContain("libx264", args);
        Assert.DoesNotContain("nvenc", args);
    }

    [Fact]
    public void Every_stream_is_carried_through()
    {
        // -map 0 rather than per-stream maps, so both audio tracks always survive.
        Assert.Contains("-map 0", Build());
    }

    [Fact]
    public void Segments_are_joined_byte_for_byte_as_one_transport_stream()
    {
        // The concat demuxer re-timed every segment by its length, and a segment's length is
        // set by its overhanging last audio packet: a video gap at every one-second boundary
        // (a hitch each second, and 275 ms of A/V drift over a 30 s clip). Joining the bytes
        // keeps the capture's own continuous timestamps.
        var args = Build();
        Assert.Contains("-f mpegts -i \"concatf:C:\\temp\\list.txt\"", args);
        Assert.DoesNotContain("-f concat ", args);
    }

    [Fact]
    public void The_legacy_joiner_still_exists_for_old_ffmpeg_builds()
    {
        var args = ClipSaver.BuildLegacyConcatArguments(@"C:\temp\list.txt", @"C:\clips\a.mp4.partial",
                                                        AudioLayout.SeparateTracks);
        Assert.Contains("-f concat -safe 0", args);
        Assert.Contains("-c copy", args);
        Assert.Contains("-f mp4", args);
    }

    [Fact]
    public void A_concatf_list_line_is_a_bare_forward_slash_path()
    {
        Assert.Equal("D:/My Videos/buf/seg_000042.ts",
                     ClipSaver.ConcatProtocolLine(@"D:\My Videos\buf\seg_000042.ts"));
    }

    [Theory]
    [InlineData("concatf:C:/x.txt: Protocol not found")]
    [InlineData("Error opening input: Protocol not found")]
    public void An_ffmpeg_without_concatf_is_recognised(string stderr)
    {
        Assert.True(ClipSaver.IsMissingProtocol(stderr));
    }

    [Fact]
    public void An_ordinary_save_failure_does_not_trigger_the_fallback()
    {
        Assert.False(ClipSaver.IsMissingProtocol("No space left on device"));
    }

    [Fact]
    public void Separate_tracks_are_labelled_so_an_editor_shows_what_they_are()
    {
        var args = Build(AudioLayout.SeparateTracks);
        Assert.Contains("title=\"Microphone\"", args);
        Assert.Contains("title=\"System audio\"", args);
    }

    [Fact]
    public void A_mixed_clip_gets_a_single_generic_label()
    {
        var args = Build(AudioLayout.SingleMixedTrack);
        Assert.Contains("title=\"Audio\"", args);
        Assert.DoesNotContain("title=\"System audio\"", args);
    }

    [Fact]
    public void Faststart_is_requested_so_clips_stream_without_a_full_download()
    {
        Assert.Contains("-movflags +faststart", Build());
    }

    [Fact]
    public void Paths_are_quoted_so_spaces_survive()
    {
        var args = Build(output: @"D:\My Videos\ClipDeck\Clip 1.mp4.partial");
        Assert.Contains("\"D:\\My Videos\\ClipDeck\\Clip 1.mp4.partial\"", args);
        Assert.Contains("concatf:C:\\temp\\list.txt\"", args);
    }

    [Fact]
    public void A_sync_shift_reads_the_segments_twice_with_the_audio_copy_shifted()
    {
        var args = ClipSaver.BuildConcatArguments(@"C:\temp\list.txt", @"C:\clips\a.mp4.partial",
                                                  AudioLayout.SeparateTracks, audioShiftMs: -220);
        Assert.Contains("-itsoffset -0.220 -f mpegts -i \"concatf:C:\\temp\\list.txt\"", args);
        Assert.Contains("-map 0:v -map 1:a", args);
        Assert.Contains("-c copy", args);
        Assert.DoesNotContain("-map 0 ", args);
    }

    [Fact]
    public void No_shift_keeps_the_single_input_form()
    {
        var args = Build();
        Assert.DoesNotContain("-itsoffset", args);
        Assert.Contains("-map 0 ", args);
    }

    [Fact]
    public void The_shift_is_formatted_invariantly()
    {
        // A comma decimal separator would make ffmpeg reject the whole command.
        var prev = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var args = ClipSaver.BuildConcatArguments(@"C:\l.txt", @"C:\o.partial",
                                                      AudioLayout.SeparateTracks, audioShiftMs: -195);
            Assert.Contains("-itsoffset -0.195 ", args);
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = prev;
        }
    }

    [Fact]
    public void The_legacy_joiner_applies_the_shift_too()
    {
        var args = ClipSaver.BuildLegacyConcatArguments(@"C:\l.txt", @"C:\o.partial",
                                                        AudioLayout.SeparateTracks, audioShiftMs: -190);
        Assert.Contains("-itsoffset -0.190 -f concat", args);
        Assert.Contains("-map 0:v -map 1:a", args);
    }
}
