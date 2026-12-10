using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace ClipDeck.Core;

public sealed record SaveResult(
    bool Ok,
    string? Path,
    string? Error,
    TimeSpan Elapsed,
    int SegmentsRequested = 0,
    int SegmentsMissing = 0,
    double DurationSeconds = 0)
{
    /// <summary>True when the finished clip is materially shorter than the span asked for.</summary>
    public bool LooksTruncated =>
        Ok && SegmentsRequested > 4 &&
        DurationSeconds > 0 &&
        DurationSeconds < SegmentsRequested * RingBuffer.SegmentSeconds * 0.8;
}

/// <summary>
/// Turns a span of ring-buffer segments into a finished mp4.
///
/// This is a stream copy, never a re-encode: the segments already hold NVENC-encoded
/// H.264 and AAC, so saving is a remux that completes in a fraction of a second no matter
/// how long the clip is.
/// </summary>
public static class ClipSaver
{
    public static async Task<SaveResult> SaveAsync(
        IReadOnlyList<Segment> segments,
        string outputFolder,
        AudioLayout layout,
        string namePrefix = "Clip",
        int audioShiftMs = 0)
    {
        var started = DateTime.UtcNow;

        if (segments.Count == 0)
            return new SaveResult(false, null,
                "The buffer is empty — nothing has been captured yet.", TimeSpan.Zero);

        string listPath = Path.Combine(Path.GetTempPath(),
            $"clipdeck_concat_{Guid.NewGuid():N}.txt");
        string outputPath;
        string workingPath = "";
        int missing = 0;

        try
        {
            Directory.CreateDirectory(outputFolder);
            outputPath = UniquePath(outputFolder, namePrefix);
            // Written under a temporary name and renamed on success, so an interrupted save
            // never leaves something in the clips folder that looks like a finished clip
            // but has no moov atom and will not open.
            workingPath = outputPath + ".partial";

            var sb = new StringBuilder();
            foreach (var seg in segments)
            {
                // A segment can be pruned between listing and saving; skip rather than fail,
                // but count it: quietly dropping segments is how a long recording comes back
                // a fraction of its length with no error anywhere.
                if (!File.Exists(seg.Path)) { missing++; continue; }
                sb.Append(ConcatProtocolLine(seg.Path)).Append('\n');
            }

            if (missing > 0)
                Log.Warn($"{missing} of {segments.Count} segments vanished before they could be " +
                         "saved; the clip will be shorter than expected.");

            if (sb.Length == 0)
                return new SaveResult(false, null,
                    "The buffered segments were recycled before they could be saved.", TimeSpan.Zero);

            await File.WriteAllTextAsync(listPath, sb.ToString()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error("Could not prepare the clip save", ex);
            return new SaveResult(false, null, ex.Message, DateTime.UtcNow - started);
        }

        string args = BuildConcatArguments(listPath, workingPath, layout, audioShiftMs);

        var result = await FFmpegRunner.RunAsync(args).ConfigureAwait(false);

        // concatf arrived in FFmpeg 5.1. An older build gets the previous joiner rather
        // than no clip at all, with the once-a-second hitch that joiner brings.
        if (!result.Ok && IsMissingProtocol(result.StdErr))
        {
            Log.Warn("This ffmpeg has no concatf protocol; joining segments the older way.");
            try
            {
                var legacy = new StringBuilder();
                foreach (var seg in segments)
                    if (File.Exists(seg.Path)) legacy.AppendLine(FFmpegRunner.ConcatLine(seg.Path));
                await File.WriteAllTextAsync(listPath, legacy.ToString()).ConfigureAwait(false);
                result = await FFmpegRunner.RunAsync(
                    BuildLegacyConcatArguments(listPath, workingPath, layout, audioShiftMs)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Error("Fallback join failed", ex);
            }
        }

        try { File.Delete(listPath); } catch { /* temp file, harmless if it lingers */ }

        var elapsed = DateTime.UtcNow - started;

        if (!result.Ok || !File.Exists(workingPath))
        {
            Log.Error($"Clip save failed (exit {result.ExitCode}): {result.Tail()}");
            TryDelete(workingPath);
            return new SaveResult(false, null, result.Tail(), elapsed, segments.Count, missing);
        }

        try
        {
            File.Move(workingPath, outputPath, overwrite: false);
        }
        catch (Exception ex)
        {
            Log.Error($"Could not finalise {outputPath}", ex);
            TryDelete(workingPath);
            return new SaveResult(false, null, ex.Message, elapsed, segments.Count, missing);
        }

        double seconds = await ProbeDurationAsync(outputPath).ConfigureAwait(false);

        var saved = new SaveResult(true, outputPath, null, elapsed, segments.Count, missing, seconds);

        if (saved.LooksTruncated)
        {
            Log.Error($"Saved {outputPath} but it is only {seconds:F1}s from {segments.Count} " +
                      $"segment(s) ({missing} missing) — the clip has been truncated.");
        }
        else
        {
            Log.Info($"Saved {outputPath} — {seconds:F1}s from {segments.Count} segment(s) " +
                     $"in {elapsed.TotalMilliseconds:F0}ms");
        }
        return saved;
    }

    /// <summary>
    /// Removes leftovers from a save that was interrupted. No save survives a restart, so
    /// anything still carrying the working suffix at startup is dead weight.
    /// </summary>
    public static void CleanupPartials(string outputFolder)
    {
        try
        {
            if (!Directory.Exists(outputFolder)) return;
            int removed = 0;
            foreach (var f in Directory.EnumerateFiles(outputFolder, "*.partial"))
            {
                try { File.Delete(f); removed++; } catch { }
            }
            if (removed > 0) Log.Info($"Removed {removed} unfinished clip file(s) from a previous run.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not tidy unfinished clip files: {ex.Message}");
        }
    }

    /// <summary>
    /// The join command. Saving is a stream copy, so nothing here re-encodes.
    ///
    /// The segments are joined byte for byte (the concatf protocol) and read as one
    /// MPEG-TS stream, which is what the format is designed for — it is how HLS players
    /// play a segmented stream. The capture's own continuous timestamps carry through
    /// untouched, so every frame lands exactly where it was captured. The concat
    /// *demuxer* used before re-timed each file by its length and opened a gap at every
    /// boundary.
    ///
    /// Verified on 12 one-second segments: every video and audio packet survives and there
    /// are no timing gaps (the old way: 10 gaps, 91 ms). Across a capture restart, where the
    /// new ffmpeg's clock starts again near zero, ffmpeg's MPEG-TS discontinuity handling
    /// re-bases the jump — tested down to a 3 s backwards jump — with no frames lost.
    /// </summary>
    ///
    /// A/V sync is corrected here too. The same segments are opened twice, video from one
    /// and audio from the other with its timestamps shifted. This is the only place the
    /// shift holds: during capture ffmpeg re-zeroes each encoded stream's start and absorbs
    /// any offset, but a stream copy has no encoder to do that. Measured: a clip whose
    /// audio ran 228 ms late came out at -2 ms with a -230 ms shift, no drift, zero spread.
    /// </summary>
    internal static string BuildConcatArguments(string listPath, string outputPath, AudioLayout layout,
                                                int audioShiftMs = 0)
    {
        string input = "-f mpegts -i " + FFmpegRunner.Q("concatf:" + listPath) + " ";
        return "-hide_banner -loglevel error -y " +
               Inputs(input, audioShiftMs) +
               OutputArguments(outputPath, layout, audioShiftMs);
    }

    /// <summary>The pre-concatf join, kept for ffmpeg builds older than 5.1.</summary>
    internal static string BuildLegacyConcatArguments(string listPath, string outputPath, AudioLayout layout,
                                                      int audioShiftMs = 0)
    {
        string input = "-f concat -safe 0 -i " + FFmpegRunner.Q(listPath) + " ";
        return "-hide_banner -loglevel error -y " +
               Inputs(input, audioShiftMs) +
               OutputArguments(outputPath, layout, audioShiftMs);
    }

    /// <summary>One input, or the same input twice with the audio copy time-shifted.</summary>
    private static string Inputs(string input, int audioShiftMs) =>
        audioShiftMs == 0
            ? input
            : input + "-itsoffset " +
              (audioShiftMs / 1000.0).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) +
              " " + input;

    private static string OutputArguments(string outputPath, AudioLayout layout, int audioShiftMs)
    {
        string maps = audioShiftMs == 0 ? "-map 0 " : "-map 0:v -map 1:a ";

        // Track titles survive into the mp4 so an editor shows "Microphone" and "System audio"
        // instead of two anonymous stereo streams.
        string metadata = layout == AudioLayout.SeparateTracks
            ? "-metadata:s:a:0 title=\"Microphone\" -metadata:s:a:0 handler_name=\"Microphone\" " +
              "-metadata:s:a:1 title=\"System audio\" -metadata:s:a:1 handler_name=\"System audio\" "
            : "-metadata:s:a:0 title=\"Audio\" ";

        return
            maps + "-c copy -ignore_unknown " +
            metadata +
            // The working file deliberately has no recognisable extension, so the container
            // must be named outright: ffmpeg will not guess one from ".partial".
            "-movflags +faststart -f mp4 " +
            FFmpegRunner.Q(outputPath);
    }

    /// <summary>
    /// One line of a concatf list: a bare path. Forward slashes, because each line is read
    /// as a URL, and a drive letter followed by a backslash is safest not left to chance.
    /// </summary>
    internal static string ConcatProtocolLine(string path) => path.Replace('\\', '/');

    internal static bool IsMissingProtocol(string stderr) =>
        stderr.Contains("Protocol not found", StringComparison.OrdinalIgnoreCase) ||
        (stderr.Contains("concatf", StringComparison.OrdinalIgnoreCase) &&
         stderr.Contains("not found", StringComparison.OrdinalIgnoreCase));

    private static void TryDelete(string path)
    {
        try { if (path.Length > 0 && File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>
    /// Reads back the finished duration. Comparing it against the span that was asked for
    /// is the only cheap way to notice that a save came out short.
    /// </summary>
    private static async Task<double> ProbeDurationAsync(string path)
    {
        if (FFmpegLocator.FfprobePath is null) return 0;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = FFmpegLocator.FfprobePath,
                Arguments = "-v error -show_entries format=duration -of default=nw=1:nk=1 " +
                            FFmpegRunner.Q(path),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null) return 0;
            string text = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await proc.WaitForExitAsync().ConfigureAwait(false);
            return double.TryParse(text.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string UniquePath(string folder, string prefix)
    {
        string stamp = DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss");
        string candidate = Path.Combine(folder, $"{prefix} {stamp}.mp4");
        int n = 2;
        while (File.Exists(candidate))
            candidate = Path.Combine(folder, $"{prefix} {stamp} ({n++}).mp4");
        return candidate;
    }
}
