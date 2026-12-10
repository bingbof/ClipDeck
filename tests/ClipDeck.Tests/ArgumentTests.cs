using System;
using ClipDeck.Core;
using ClipDeck.Export;
using Xunit;

namespace ClipDeck.Tests;

/// <summary>
/// The ffmpeg command lines are the parts of ClipDeck most likely to break silently:
/// a wrong map or a missing filter produces a file that looks fine until someone plays it.
/// These pin down the properties that were established empirically.
/// </summary>
public sealed class CaptureArgumentTests
{
    private static string Build(Action<Settings>? tweak = null, int startNumber = 0)
    {
        var s = new Settings();
        tweak?.Invoke(s);
        return CaptureEngine.BuildCaptureArguments(s, @"C:\buf\seg_%06d.ts", startNumber);
    }

    [Fact]
    public void Audio_arrives_as_one_four_channel_stdin_stream()
    {
        var args = Build();
        Assert.Contains("-f s16le -ar 48000 -ac 4 -i pipe:0", args);
    }

    private static string BuildWith(CaptureMethod method, Action<Settings>? tweak = null,
                                    long monitor = 0)
    {
        var s = new Settings();
        tweak?.Invoke(s);
        return CaptureEngine.BuildCaptureArguments(s, @"C:\buf\seg_%06d.ts", 0, method, monitor);
    }

    [Fact]
    public void Segment_timestamps_are_continuous_not_reset_per_file()
    {
        // Reset timestamps are what forced the old joiner to re-time each segment.
        Assert.DoesNotContain("reset_timestamps", Build());
        Assert.Contains("-segment_format mpegts", Build());
    }

    [Fact]
    public void Graphics_capture_is_the_default()
    {
        // It delivered 55 new frames a second under a GPU-bound game where Desktop
        // Duplication managed 41, which is the difference between smooth and choppy.
        Assert.Equal(CaptureMethod.GraphicsCapture, new Settings().CaptureMethod);
        Assert.Contains("gfxcapture=", Build());
        Assert.DoesNotContain("ddagrab", Build());
    }

    [Fact]
    public void Graphics_capture_oversamples_then_thins_to_an_even_rate()
    {
        var args = BuildWith(CaptureMethod.GraphicsCapture, s => s.Fps = 60);
        Assert.Contains("max_framerate=120", args);
        Assert.Contains(",fps=60", args);
    }

    [Fact]
    public void A_resolution_change_scales_the_picture_rather_than_cropping_it()
    {
        // Measured: cropping left a 720p screen in the corner of a frame that was 54% black.
        Assert.Contains("resize_mode=scale_aspect", BuildWith(CaptureMethod.GraphicsCapture));
    }

    [Fact]
    public void Graphics_capture_targets_the_exact_monitor_when_its_handle_is_known()
    {
        // gfxcapture's own monitor numbering is not guaranteed to match ours.
        var args = BuildWith(CaptureMethod.GraphicsCapture, s => s.DisplayIndex = 1, monitor: 65539);
        Assert.Contains("hmonitor=65539", args);
        Assert.DoesNotContain("monitor_idx", args);
    }

    [Fact]
    public void Graphics_capture_falls_back_to_an_index_without_a_handle()
    {
        var args = BuildWith(CaptureMethod.GraphicsCapture, s => s.DisplayIndex = 1, monitor: 0);
        Assert.Contains("monitor_idx=1", args);
    }

    [Fact]
    public void The_cursor_setting_reaches_graphics_capture()
    {
        Assert.Contains("capture_cursor=1", BuildWith(CaptureMethod.GraphicsCapture, s => s.DrawCursor = true));
        Assert.Contains("capture_cursor=0", BuildWith(CaptureMethod.GraphicsCapture, s => s.DrawCursor = false));
    }

    [Theory]
    [InlineData(CaptureMethod.GraphicsCapture)]
    [InlineData(CaptureMethod.DesktopDuplication)]
    public void A_cpu_encoder_gets_the_frames_downloaded_from_the_gpu(CaptureMethod method)
    {
        // Both sources emit d3d11 textures. libx264 cannot read them, and without the
        // download the CPU-encoder setting failed at graph setup every time.
        var args = BuildWith(method, s => s.VideoEncoder = "libx264");
        Assert.Contains(",hwdownload,format=bgra[v]", args);
    }

    [Theory]
    [InlineData(CaptureMethod.GraphicsCapture)]
    [InlineData(CaptureMethod.DesktopDuplication)]
    public void A_hardware_encoder_takes_the_gpu_frames_directly(CaptureMethod method)
    {
        Assert.DoesNotContain("hwdownload", BuildWith(method, s => s.VideoEncoder = "h264_nvenc"));
    }

    [Fact]
    public void Video_is_captured_with_desktop_duplication_on_a_d3d11_device()
    {
        var args = BuildWith(CaptureMethod.DesktopDuplication);
        Assert.Contains("-init_hw_device d3d11va", args);
        Assert.Contains("ddagrab=output_idx=0", args);
    }

    [Fact]
    public void Separate_tracks_split_the_quad_stream_into_two_stereo_pairs()
    {
        var args = Build(s => s.AudioLayout = AudioLayout.SeparateTracks);

        // Channels 0/1 are the mic, 2/3 the system mix.
        Assert.Contains("pan=stereo|c0=c0|c1=c1[amic]", args);
        Assert.Contains("pan=stereo|c0=c2|c1=c3[asys]", args);
        Assert.Contains("-map \"[amic]\" -map \"[asys]\"", args);
    }

    [Fact]
    public void A_single_mixed_track_folds_both_pairs_together()
    {
        var args = Build(s => s.AudioLayout = AudioLayout.SingleMixedTrack);
        Assert.Contains("[amix]", args);
        Assert.DoesNotContain("[asys]", args);
    }

    [Fact]
    public void Segment_numbering_continues_from_where_the_ring_left_off()
    {
        // Restarting at zero over a populated ring would scramble the ordering.
        Assert.Contains("-segment_start_number 137", Build(startNumber: 137));
    }

    [Fact]
    public void Every_segment_starts_on_a_keyframe_so_saving_can_stream_copy()
    {
        var args = Build(s => s.Fps = 60);
        Assert.Contains("-g 60", args);
        Assert.Contains("-forced-idr 1", args);
    }

    [Fact]
    public void The_keyframe_interval_tracks_the_frame_rate()
    {
        Assert.Contains("-g 30", Build(s => s.Fps = 30));
        Assert.Contains("-g 144", Build(s => s.Fps = 144));
    }

    [Fact]
    public void The_cpu_encoder_forces_keyframes_by_expression_instead_of_idr()
    {
        var args = Build(s => s.VideoEncoder = "libx264");
        Assert.Contains("-force_key_frames", args);
        Assert.DoesNotContain("-forced-idr", args);
        Assert.DoesNotContain("-tune ll", args);
    }

    [Fact]
    public void The_cursor_setting_reaches_ddagrab()
    {
        Assert.Contains("draw_mouse=1", BuildWith(CaptureMethod.DesktopDuplication, s => s.DrawCursor = true));
        Assert.Contains("draw_mouse=0", BuildWith(CaptureMethod.DesktopDuplication, s => s.DrawCursor = false));
    }

    [Fact]
    public void The_display_index_reaches_ddagrab()
    {
        Assert.Contains("ddagrab=output_idx=2",
                        BuildWith(CaptureMethod.DesktopDuplication, s => s.DisplayIndex = 2));
    }

    [Fact]
    public void Bitrate_and_audio_quality_are_honoured()
    {
        var args = Build(s => { s.VideoBitrateMbps = 35; s.AudioBitrateKbps = 192; });
        Assert.Contains("-b:v 35M", args);
        Assert.Contains("-maxrate 35M", args);
        Assert.Contains("-b:a 192k", args);
    }

    [Fact]
    public void Segments_are_written_as_mpegts_at_one_second_each()
    {
        var args = Build();
        Assert.Contains("-f segment", args);
        Assert.Contains("-segment_format mpegts", args);
        Assert.Contains("-segment_time 1", args);
    }

    [Fact]
    public void The_output_pattern_is_quoted_so_spaces_in_the_path_survive()
    {
        var args = CaptureEngine.BuildCaptureArguments(
            new Settings(), @"C:\Users\someone\My Buffer\seg_%06d.ts", 0);
        Assert.Contains("\"C:\\Users\\someone\\My Buffer\\seg_%06d.ts\"", args);
    }

    [Fact]
    public void Arguments_do_not_vary_with_the_machine_locale()
    {
        // A comma decimal separator would produce "-segment_time 1,0" and ffmpeg would reject it.
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture =
                new System.Globalization.CultureInfo("de-DE");
            Assert.Contains("-segment_time 1", Build());
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }
    }
}

public sealed class ExportArgumentTests
{
    private static ExportRequest Request(
        AudioExportMode audio = AudioExportMode.Mixed,
        CropRect? crop = null,
        int tracks = 2,
        float micVol = 1f,
        float sysVol = 1f,
        int maxWidth = 0,
        ExportFormat format = ExportFormat.Mp4) =>
        new(@"C:\in.mp4", @"C:\out.mp4", format,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4),
            crop, audio, Quality: 20, GifFps: 15, MaxWidth: maxWidth,
            SourceAudioTracks: tracks, MicVolume: micVol, SystemVolume: sysVol);

    [Fact]
    public void Mixing_two_tracks_names_both_streams_explicitly()
    {
        // A bare [0:a] silently resolves to the first track only, dropping system audio.
        var args = Exporter.BuildMp4Args(Request(AudioExportMode.Mixed, tracks: 2));
        Assert.Contains("[0:a:0]", args);
        Assert.Contains("[0:a:1]", args);
        Assert.Contains("amix=inputs=2", args);
    }

    [Fact]
    public void Mixing_applies_each_track_gain_before_the_sum()
    {
        var args = Exporter.BuildMp4Args(Request(micVol: 0.25f, sysVol: 1.5f));
        Assert.Contains("[0:a:0]volume=0.250", args);
        Assert.Contains("[0:a:1]volume=1.500", args);
    }

    [Fact]
    public void Mixing_limits_the_sum_so_two_loud_sources_cannot_clip()
    {
        Assert.Contains("alimiter", Exporter.BuildMp4Args(Request(AudioExportMode.Mixed)));
    }

    [Fact]
    public void A_single_track_source_is_not_run_through_the_mixer()
    {
        var args = Exporter.BuildMp4Args(Request(AudioExportMode.Mixed, tracks: 1));
        Assert.DoesNotContain("amix", args);
        Assert.Contains("-map 0:a:0?", args);
    }

    [Fact]
    public void System_only_selects_the_second_track_when_one_exists()
    {
        Assert.Contains("-map 0:a:1", Exporter.BuildMp4Args(Request(AudioExportMode.SystemOnly, tracks: 2)));
    }

    [Fact]
    public void System_only_falls_back_to_the_lone_track_on_a_mixed_clip()
    {
        var args = Exporter.BuildMp4Args(Request(AudioExportMode.SystemOnly, tracks: 1));
        Assert.Contains("-map 0:a:0?", args);
    }

    [Fact]
    public void No_audio_disables_the_audio_stream_entirely()
    {
        var args = Exporter.BuildMp4Args(Request(AudioExportMode.None));
        Assert.Contains("-an", args);
        Assert.DoesNotContain("-c:a aac", args);
    }

    [Fact]
    public void Keep_separate_carries_both_tracks_with_their_own_gains()
    {
        // The faders used to be dropped in this mode, so a balance set in the editor
        // vanished by switching the audio mode — and the preview then disagreed with the
        // file. Both tracks keep their gain and their label.
        var args = Exporter.BuildMp4Args(
            Request(AudioExportMode.KeepSeparate, tracks: 2, micVol: 2.5f, sysVol: 0.4f));

        Assert.Contains("[0:a:0]volume=2.500[m]", args);
        Assert.Contains("[0:a:1]volume=0.400[s]", args);
        Assert.Contains("-map \"[m]\" -map \"[s]\"", args);
        Assert.Contains("title=\"Microphone\"", args);
        Assert.Contains("title=\"System audio\"", args);
    }

    [Fact]
    public void Keep_separate_from_a_single_track_source_still_passes_it_through()
    {
        // Nothing to split apart, so it degrades to "whatever is there" rather than
        // demanding a second stream that does not exist.
        var args = Exporter.BuildMp4Args(Request(AudioExportMode.KeepSeparate, tracks: 1));
        Assert.Contains("-map 0:a?", args);
        Assert.DoesNotContain("0:a:1", args);
    }

    [Fact]
    public void Video_and_audio_share_one_filter_graph()
    {
        // -vf alongside -filter_complex is not dependable, so video goes through the graph too.
        var args = Exporter.BuildMp4Args(Request(crop: new CropRect(10, 20, 640, 360)));
        Assert.Contains("[0:v]crop=640:360:10:20[v]", args);
        Assert.DoesNotContain("-vf ", args);
    }

    [Fact]
    public void Video_passes_through_unfiltered_when_nothing_is_cropped_or_scaled()
    {
        Assert.Contains("[0:v]null[v]", Exporter.BuildMp4Args(Request()));
    }

    [Fact]
    public void Trim_bounds_are_emitted_with_an_invariant_decimal_point()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture =
                new System.Globalization.CultureInfo("de-DE");
            var args = Exporter.BuildMp4Args(Request());
            Assert.Contains("-ss 1.000", args);
            Assert.Contains("-to 4.000", args);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Downscaling_keeps_the_height_even_for_h264()
    {
        var args = Exporter.BuildMp4Args(Request(maxWidth: 1280));
        Assert.Contains("scale='min(1280,iw)':-2", args);
    }

    [Fact]
    public void Gif_export_builds_its_own_palette_and_carries_no_audio()
    {
        var args = Exporter.BuildGifArgs(Request(format: ExportFormat.Gif));
        Assert.Contains("palettegen", args);
        Assert.Contains("paletteuse", args);
        Assert.Contains("-an", args);
        Assert.Contains("-loop 0", args);
    }

    [Fact]
    public void Gif_export_honours_the_crop_and_frame_rate()
    {
        var r = Request(crop: new CropRect(5, 5, 320, 240), format: ExportFormat.Gif) with { GifFps = 24 };
        var args = Exporter.BuildGifArgs(r);
        Assert.Contains("crop=320:240:5:5", args);
        Assert.Contains("fps=24", args);
    }

    [Fact]
    public void Suggested_paths_sit_beside_the_source_and_match_the_format()
    {
        var mp4 = Exporter.SuggestPath(@"C:\clips\Clip 1.mp4", ExportFormat.Mp4);
        var gif = Exporter.SuggestPath(@"C:\clips\Clip 1.mp4", ExportFormat.Gif);

        Assert.StartsWith(@"C:\clips\", mp4);
        Assert.EndsWith(".mp4", mp4);
        Assert.EndsWith(".gif", gif);
    }
}

public sealed class ConcatEscapingTests
{
    [Fact]
    public void Backslashes_become_forward_slashes_for_the_concat_demuxer()
    {
        Assert.Equal("file 'C:/buf/seg_000001.ts'",
                     FFmpegRunner.ConcatLine(@"C:\buf\seg_000001.ts"));
    }

    [Fact]
    public void A_quote_in_the_path_is_escaped_rather_than_ending_the_argument()
    {
        var line = FFmpegRunner.ConcatLine(@"C:\it's here\seg.ts");
        Assert.Equal(@"file 'C:/it'\''s here/seg.ts'", line);
    }

    [Fact]
    public void Spaces_need_no_special_handling_inside_the_quotes()
    {
        Assert.Equal("file 'C:/My Videos/seg.ts'", FFmpegRunner.ConcatLine(@"C:\My Videos\seg.ts"));
    }

    [Fact]
    public void Quoting_an_argument_escapes_embedded_quotes()
    {
        Assert.Equal("\"C:\\plain\\path.mp4\"", FFmpegRunner.Q(@"C:\plain\path.mp4"));
    }
}
