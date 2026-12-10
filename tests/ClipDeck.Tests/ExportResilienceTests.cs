using System;
using System.Collections.Generic;
using ClipDeck.Export;
using Xunit;

namespace ClipDeck.Tests;

public sealed class EncoderFallbackTests
{
    [Theory]
    [InlineData("[h264_nvenc @ 0000] OpenEncodeSessionEx failed: out of memory (10)")]
    [InlineData("No capable devices found")]
    [InlineData("Cannot load nvcuda.dll")]
    [InlineData("[h264_nvenc @ 0000] InitializeEncoder failed: invalid param")]
    [InlineData("Unknown encoder 'h264_nvenc'")]
    public void Hardware_encoder_failures_are_recognised(string stderr)
    {
        // Capture holds an NVENC session while armed, so an export can legitimately be
        // refused a second one. That must trigger a CPU retry, not a failed export.
        Assert.True(Exporter.IsEncoderUnavailable(stderr));
    }

    [Theory]
    [InlineData("Invalid argument")]
    [InlineData("No such file or directory")]
    [InlineData("Output file is empty, nothing was encoded")]
    public void Ordinary_failures_do_not_trigger_a_pointless_retry(string stderr)
    {
        Assert.False(Exporter.IsEncoderUnavailable(stderr));
    }

    private static ExportRequest Request() =>
        new(@"C:\in.mp4", @"C:\out.mp4", ExportFormat.Mp4,
            TimeSpan.Zero, TimeSpan.FromSeconds(5), null, AudioExportMode.Mixed);

    [Fact]
    public void The_default_export_uses_the_hardware_encoder()
    {
        var args = Exporter.BuildMp4Args(Request());
        Assert.Contains("h264_nvenc", args);
        Assert.DoesNotContain("libx264", args);
    }

    [Fact]
    public void The_fallback_export_uses_the_cpu_encoder_and_keeps_the_quality_setting()
    {
        var args = Exporter.BuildMp4Args(Request() with { Quality = 23 }, forceCpuEncoder: true);
        Assert.Contains("libx264", args);
        Assert.Contains("-crf 23", args);
        Assert.DoesNotContain("h264_nvenc", args);
    }

    [Fact]
    public void The_fallback_keeps_the_same_filter_graph_and_mapping()
    {
        var hw = Exporter.BuildMp4Args(Request());
        var cpu = Exporter.BuildMp4Args(Request(), forceCpuEncoder: true);

        foreach (var fragment in new[] { "amix=inputs=2", "alimiter", "-map \"[v]\"", "-map \"[aout]\"" })
        {
            Assert.Contains(fragment, hw);
            Assert.Contains(fragment, cpu);
        }
    }
}

public sealed class ExportProgressTests
{
    private static double? Parse(string line, double totalSeconds)
    {
        double? seen = null;
        var sink = new Progress<double>(v => seen = v);
        // Progress<T> posts asynchronously; call the parser against a direct implementation.
        var direct = new DirectProgress(v => seen = v);
        Exporter.ReportProgress(line, TimeSpan.FromSeconds(totalSeconds), direct);
        GC.KeepAlive(sink);
        return seen;
    }

    private sealed class DirectProgress : IProgress<double>
    {
        private readonly Action<double> _report;
        public DirectProgress(Action<double> report) => _report = report;
        public void Report(double value) => _report(value);
    }

    [Fact]
    public void Microsecond_records_are_understood()
    {
        // 2.5s of a 10s range.
        Assert.Equal(0.25, Parse("out_time_us=2500000", 10) ?? -1, 3);
    }

    [Fact]
    public void Timestamp_records_are_understood()
    {
        Assert.Equal(0.5, Parse("out_time=00:00:05.000000", 10) ?? -1, 3);
    }

    [Fact]
    public void Progress_is_clamped_to_the_requested_range()
    {
        Assert.Equal(1.0, Parse("out_time_us=99000000", 10) ?? -1, 3);
    }

    [Fact]
    public void Unrelated_lines_report_nothing()
    {
        Assert.Null(Parse("frame=  120 fps=60", 10));
        Assert.Null(Parse("bitrate=N/A", 10));
    }

    [Fact]
    public void A_not_available_value_is_ignored_rather_than_parsed_as_zero()
    {
        Assert.Null(Parse("out_time=N/A", 10));
    }
}

public sealed class AtomicExportTests
{
    private static ExportRequest Req(ExportFormat f) =>
        new(@"C:\in.mp4", @"C:\out\clip.mp4.partial", f, System.TimeSpan.Zero, System.TimeSpan.FromSeconds(3),
            null, AudioExportMode.Mixed);

    [Fact]
    public void An_export_is_written_under_a_working_name_beside_its_destination()
    {
        Assert.Equal(@"D:\Videos\a (edit).mp4.partial", Exporter.WorkingPathFor(@"D:\Videos\a (edit).mp4"));
    }

    [Fact]
    public void The_mp4_container_is_named_because_the_working_name_has_no_extension()
    {
        Assert.Contains(@"-f mp4 ""C:\out\clip.mp4.partial""", Exporter.BuildMp4Args(Req(ExportFormat.Mp4)));
        Assert.Contains("-f mp4 ", Exporter.BuildMp4Args(Req(ExportFormat.Mp4), forceCpuEncoder: true));
    }

    [Fact]
    public void The_gif_container_is_named_too()
    {
        Assert.Contains(@"-f gif ""C:\out\clip.mp4.partial""", Exporter.BuildGifArgs(Req(ExportFormat.Gif)));
    }
}
