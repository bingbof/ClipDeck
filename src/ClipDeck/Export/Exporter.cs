using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClipDeck.Core;

namespace ClipDeck.Export;

public enum ExportFormat
{
    Mp4,
    Gif,
}

public enum AudioExportMode
{
    /// <summary>Keep mic and system as separate tracks, as captured.</summary>
    KeepSeparate,
    /// <summary>Fold every track down into one stereo mix — what most sites want.</summary>
    Mixed,
    MicOnly,
    SystemOnly,
    None,
}

/// <summary>A rectangle in source pixels. Null means no crop.</summary>
public sealed record CropRect(int X, int Y, int Width, int Height);

public sealed record ExportRequest(
    string SourcePath,
    string OutputPath,
    ExportFormat Format,
    TimeSpan Start,
    TimeSpan End,
    CropRect? Crop,
    AudioExportMode Audio,
    int Quality = 20,
    int GifFps = 15,
    int MaxWidth = 0,
    /// <summary>How many audio tracks the source actually has; mixing depends on it.</summary>
    int SourceAudioTracks = 2,
    /// <summary>Linear gain on the mic track at export time. 1.0 leaves it alone.</summary>
    float MicVolume = 1f,
    /// <summary>Linear gain on the system-audio track at export time.</summary>
    float SystemVolume = 1f);

public sealed record ExportResult(bool Ok, string? Path, string? Error);

/// <summary>
/// Trims, crops and re-encodes a clip to mp4 or gif.
///
/// Unlike saving from the ring buffer, exporting genuinely re-encodes: the crop changes
/// frame geometry and the trim lands between keyframes, so a stream copy would not be
/// frame-accurate. NVENC keeps it fast anyway.
/// </summary>
public static class Exporter
{
    public static async Task<ExportResult> RunAsync(
        ExportRequest request,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(request.SourcePath))
            return new ExportResult(false, null, "The source clip no longer exists.");

        var duration = request.End - request.Start;
        if (duration <= TimeSpan.FromMilliseconds(100))
            return new ExportResult(false, null, "The selected range is too short.");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(request.OutputPath)!);
        }
        catch (Exception ex)
        {
            return new ExportResult(false, null, ex.Message);
        }

        bool gif = request.Format == ExportFormat.Gif;

        // Written under a working name and moved into place only once ffmpeg succeeds. A
        // cancelled or failed export used to leave a broken file that looked finished, and
        // choosing to overwrite an existing file destroyed it before the new one existed.
        string finalPath = request.OutputPath;
        string workingPath = WorkingPathFor(finalPath);
        var working = request with { OutputPath = workingPath };

        string args = gif ? BuildGifArgs(working) : BuildMp4Args(working);
        Log.Info($"Export: ffmpeg {args}");

        var reporter = new Progress<string>(line => ReportProgress(line, duration, progress));
        FFmpegResult result;
        try
        {
            result = await FFmpegRunner.RunAsync(args, reporter, ct).ConfigureAwait(false);

            // Capture already holds an NVENC session while armed. If the encoder refuses a
            // second one, finishing the export on the CPU is far better than handing back a
            // failure for a clip the user has already trimmed.
            if (!gif && !result.Ok && IsEncoderUnavailable(result.StdErr))
            {
                Log.Warn("NVENC was unavailable for this export; retrying with the CPU encoder.");
                string cpuArgs = BuildMp4Args(working, forceCpuEncoder: true);
                Log.Info($"Export retry: ffmpeg {cpuArgs}");
                result = await FFmpegRunner.RunAsync(cpuArgs, reporter, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            TryDelete(workingPath);
            throw;
        }

        if (ct.IsCancellationRequested)
        {
            TryDelete(workingPath);
            throw new OperationCanceledException(ct);
        }

        if (!result.Ok || !File.Exists(workingPath))
        {
            TryDelete(workingPath);
            Log.Error($"Export failed (exit {result.ExitCode}): {result.Tail()}");
            return new ExportResult(false, null, result.Tail());
        }

        try
        {
            File.Move(workingPath, finalPath, overwrite: true);
        }
        catch (Exception ex)
        {
            TryDelete(workingPath);
            Log.Error($"Could not move the export into place at {finalPath}", ex);
            return new ExportResult(false, null, ex.Message);
        }

        progress?.Report(1.0);
        Log.Info($"Exported {finalPath}");
        return new ExportResult(true, finalPath, null);
    }

    /// <summary>The temporary name an export is written under, beside its destination.</summary>
    internal static string WorkingPathFor(string finalPath) => finalPath + ".partial";

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    // --------------------------------------------------------------- mp4

    /// <summary>Recognises the ways ffmpeg reports that a hardware encoder cannot be used.</summary>
    internal static bool IsEncoderUnavailable(string stderr) =>
        stderr.Contains("OpenEncodeSessionEx failed", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("No capable devices found", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("Cannot load nvcuda", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("InitializeEncoder failed", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("out of memory", StringComparison.OrdinalIgnoreCase) ||
        stderr.Contains("Unknown encoder", StringComparison.OrdinalIgnoreCase);

    internal static string BuildMp4Args(ExportRequest r, bool forceCpuEncoder = false)
    {
        var inv = CultureInfo.InvariantCulture;
        var a = new StringBuilder();

        a.Append("-hide_banner -y -nostats -progress pipe:1 ");
        // -ss ahead of -i seeks fast, and stays frame-accurate because we re-encode.
        a.Append($"-ss {r.Start.TotalSeconds.ToString("F3", inv)} ");
        a.Append($"-to {r.End.TotalSeconds.ToString("F3", inv)} ");
        a.Append("-i ").Append(FFmpegRunner.Q(r.SourcePath)).Append(' ');

        // Video and audio share one filter graph. Mixing requires filter_complex, and
        // combining -vf with filter_complex in the same command is not dependable.
        var vf = VideoFilters(r);
        var graph = new StringBuilder();
        graph.Append("[0:v]").Append(vf.Length > 0 ? vf : "null").Append("[v]");

        string audioMap;
        string audioMeta = "";
        var inv2 = CultureInfo.InvariantCulture;

        if (r.Audio == AudioExportMode.KeepSeparate && r.SourceAudioTracks >= 2)
        {
            // The gains apply here as well. Otherwise a balance set up in the editor would
            // be silently dropped by switching the mode, and the preview would be lying.
            graph.Append(';')
                 .Append($"[0:a:0]volume={r.MicVolume.ToString("F3", inv2)}[m];")
                 .Append($"[0:a:1]volume={r.SystemVolume.ToString("F3", inv2)}[s]");
            audioMap = "-map \"[m]\" -map \"[s]\" ";
            audioMeta = "-metadata:s:a:0 title=\"Microphone\" " +
                        "-metadata:s:a:0 handler_name=\"Microphone\" " +
                        "-metadata:s:a:1 title=\"System audio\" " +
                        "-metadata:s:a:1 handler_name=\"System audio\" ";
        }
        else if (r.Audio == AudioExportMode.Mixed && r.SourceAudioTracks >= 2)
        {
            // The streams must be numbered explicitly: a bare [0:a] resolves to only the
            // first track, which would silently drop system audio from the mix. Each track
            // gets its own gain first — this is the whole point of capturing them apart.
            // The limiter catches clipping from summing two loud sources.
            graph.Append(';')
                 .Append($"[0:a:0]volume={r.MicVolume.ToString("F3", inv2)}[m];")
                 .Append($"[0:a:1]volume={r.SystemVolume.ToString("F3", inv2)}[s];")
                 .Append("[m][s]amix=inputs=2:normalize=0,alimiter=limit=0.97[aout]");
            audioMap = "-map \"[aout]\" ";
        }
        else if (r.Audio is AudioExportMode.MicOnly or AudioExportMode.SystemOnly
                 && SingleTrackVolume(r) is { } vol && Math.Abs(vol - 1f) > 0.001f)
        {
            int idx = r.Audio == AudioExportMode.SystemOnly && r.SourceAudioTracks >= 2 ? 1 : 0;
            graph.Append($";[0:a:{idx}]volume={vol.ToString("F3", inv2)}[aout]");
            audioMap = "-map \"[aout]\" ";
        }
        else
        {
            audioMap = AudioMapping(r);
        }

        a.Append("-filter_complex \"").Append(graph).Append("\" ");
        a.Append("-map \"[v]\" ").Append(audioMap);

        if (forceCpuEncoder)
        {
            // x264's CRF scale is close enough to NVENC's CQ that the slider still means
            // roughly the same thing to the user.
            a.Append("-c:v libx264 -preset veryfast ")
             .Append($"-crf {r.Quality} ")
             .Append("-pix_fmt yuv420p ");
        }
        else
        {
            a.Append("-c:v h264_nvenc -preset p5 -rc vbr ")
             .Append($"-cq {r.Quality} -b:v 0 ")
             .Append("-pix_fmt yuv420p ");
        }

        if (r.Audio != AudioExportMode.None) a.Append("-c:a aac -b:a 256k ").Append(audioMeta);

        a.Append("-movflags +faststart -f mp4 ").Append(FFmpegRunner.Q(r.OutputPath));
        return a.ToString();
    }

    private static string VideoFilters(ExportRequest r)
    {
        var parts = new List<string>(3);

        if (r.Crop is { } c)
            parts.Add($"crop={c.Width}:{c.Height}:{c.X}:{c.Y}");

        if (r.MaxWidth > 0)
            // -2 keeps the height even, which h264 requires.
            parts.Add($"scale='min({r.MaxWidth},iw)':-2:flags=lanczos");

        return string.Join(",", parts);
    }

    /// <summary>The relevant gain when only one track is being exported.</summary>
    private static float? SingleTrackVolume(ExportRequest r) => r.Audio switch
    {
        AudioExportMode.MicOnly => r.MicVolume,
        AudioExportMode.SystemOnly => r.SystemVolume,
        _ => null,
    };

    /// <summary>
    /// Audio mapping for every case except the two-track mix, which is handled inside the
    /// filter graph. Clips captured with separate tracks have mic at a:0 and system at a:1;
    /// a clip saved as one mixed track only has a:0, so each mode degrades to "whatever is
    /// actually there" rather than failing the export.
    /// </summary>
    private static string AudioMapping(ExportRequest r)
    {
        return r.Audio switch
        {
            AudioExportMode.None => "-an ",

            AudioExportMode.MicOnly => "-map 0:a:0? ",

            AudioExportMode.SystemOnly =>
                r.SourceAudioTracks >= 2 ? "-map 0:a:1 " : "-map 0:a:0? ",

            AudioExportMode.KeepSeparate => "-map 0:a? ",

            // Single-track source: there is nothing to mix, so just take what exists.
            AudioExportMode.Mixed => "-map 0:a:0? ",

            _ => "-map 0:a? ",
        };
    }

    // --------------------------------------------------------------- gif

    internal static string BuildGifArgs(ExportRequest r)
    {
        var inv = CultureInfo.InvariantCulture;
        var a = new StringBuilder();

        a.Append("-hide_banner -y -nostats -progress pipe:1 ");
        a.Append($"-ss {r.Start.TotalSeconds.ToString("F3", inv)} ");
        a.Append($"-to {r.End.TotalSeconds.ToString("F3", inv)} ");
        a.Append("-i ").Append(FFmpegRunner.Q(r.SourcePath)).Append(' ');

        var pre = new List<string>(4);
        if (r.Crop is { } c) pre.Add($"crop={c.Width}:{c.Height}:{c.X}:{c.Y}");
        pre.Add($"fps={r.GifFps}");
        pre.Add($"scale='min({(r.MaxWidth > 0 ? r.MaxWidth : 640)},iw)':-2:flags=lanczos");

        // Generate a palette from this clip's own colours and apply it in one pass.
        // A shared 256-colour palette is what keeps gradients from banding badly.
        string chain = string.Join(",", pre) +
                       ",split[a][b];[a]palettegen=max_colors=256:stats_mode=diff[p];" +
                       "[b][p]paletteuse=dither=sierra2_4a:diff_mode=rectangle";

        a.Append("-filter_complex \"").Append(chain).Append("\" ");
        a.Append("-an -loop 0 -f gif ").Append(FFmpegRunner.Q(r.OutputPath));
        return a.ToString();
    }

    // ---------------------------------------------------------- progress

    /// <summary>
    /// Turns an ffmpeg "-progress" record into a fraction. The records are key=value lines;
    /// out_time_us is microseconds despite how some builds spell it, and out_time is the
    /// same position as a timestamp, so both are accepted.
    /// </summary>
    internal static void ReportProgress(string line, TimeSpan total, IProgress<double>? progress)
    {
        if (progress is null || total.TotalSeconds <= 0) return;

        double seconds = -1;

        if (TryValue(line, "out_time_us=", out var us) &&
            double.TryParse(us, NumberStyles.Float, CultureInfo.InvariantCulture, out var micro))
        {
            seconds = micro / 1_000_000.0;
        }
        else if (TryValue(line, "out_time_ms=", out var ms) &&
                 double.TryParse(ms, NumberStyles.Float, CultureInfo.InvariantCulture, out var milli))
        {
            // Historically this field is also microseconds; scale accordingly.
            seconds = milli / 1_000_000.0;
        }
        else if (TryValue(line, "out_time=", out var stamp) &&
                 TimeSpan.TryParse(stamp, CultureInfo.InvariantCulture, out var t))
        {
            seconds = t.TotalSeconds;
        }

        if (seconds >= 0)
            progress.Report(Math.Clamp(seconds / total.TotalSeconds, 0, 1));
    }

    private static bool TryValue(string line, string key, out string value)
    {
        value = "";
        if (!line.StartsWith(key, StringComparison.Ordinal)) return false;
        value = line[key.Length..].Trim();
        return value.Length > 0 && value != "N/A";
    }

    /// <summary>Suggests an output path next to the source, never overwriting.</summary>
    public static string SuggestPath(string sourcePath, ExportFormat format, string suffix = "edit")
    {
        string dir = Path.GetDirectoryName(sourcePath) ?? Environment.CurrentDirectory;
        string stem = Path.GetFileNameWithoutExtension(sourcePath);
        string ext = format == ExportFormat.Gif ? ".gif" : ".mp4";

        string candidate = Path.Combine(dir, $"{stem} ({suffix}){ext}");
        int n = 2;
        while (File.Exists(candidate))
            candidate = Path.Combine(dir, $"{stem} ({suffix} {n++}){ext}");
        return candidate;
    }
}
