using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ClipDeck.Core;

/// <summary>
/// Every video encoder ClipDeck can capture with, and what each one needs. Capture used to
/// assume an NVIDIA card; on AMD or Intel graphics it simply failed to start.
///
/// "auto" (the default) tries them in <see cref="AutoOrder"/>: each GPU vendor's own
/// encoder, then Windows Media Foundation — which drives whatever hardware encoder the
/// machine has, measured here at a full 60 fps with a keyframe every second — and last the
/// CPU. <see cref="EncoderProbe"/> runs a one-second test capture with each and keeps the
/// first that works, so a wrong guess costs a fallback, never a failed start.
/// </summary>
public static class Encoders
{
    public const string Auto = "auto";

    public static readonly IReadOnlyList<string> AutoOrder =
        new[] { "h264_nvenc", "h264_amf", "h264_qsv", "h264_mf", "libx264" };

    /// <summary>Everything the settings may name, in the order the picker lists them.</summary>
    public static readonly IReadOnlyList<(string Id, string Label)> All = new[]
    {
        (Auto,         "auto  ·  best this pc can do (recommended)"),
        ("h264_nvenc", "h.264  ·  nvidia nvenc"),
        ("hevc_nvenc", "hevc  ·  nvidia nvenc (smaller files)"),
        ("h264_amf",   "h.264  ·  amd amf"),
        ("hevc_amf",   "hevc  ·  amd amf (smaller files)"),
        ("h264_qsv",   "h.264  ·  intel quick sync"),
        ("hevc_qsv",   "hevc  ·  intel quick sync (smaller files)"),
        ("h264_mf",    "h.264  ·  windows media foundation (any gpu)"),
        ("libx264",    "h.264  ·  cpu (slow while gaming)"),
    };

    public static bool IsKnown(string? id) =>
        id is not null && All.Any(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));

    public static string Describe(string id) =>
        All.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)).Label ?? id;

    /// <summary>Who does the encoding, in a few words: shown in the settings status line.</summary>
    public static string ShortName(string e) =>
        IsNvenc(e) ? "nvidia nvenc" : IsAmf(e) ? "amd amf" : IsQsv(e) ? "intel quick sync"
        : IsMf(e) ? "media foundation" : "cpu encoder";

    public static bool IsNvenc(string e) => e.Contains("nvenc", StringComparison.OrdinalIgnoreCase);
    public static bool IsAmf(string e) => e.EndsWith("_amf", StringComparison.OrdinalIgnoreCase);
    public static bool IsQsv(string e) => e.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase);
    public static bool IsMf(string e) => e.EndsWith("_mf", StringComparison.OrdinalIgnoreCase);
    public static bool IsCpu(string e) => !(IsNvenc(e) || IsAmf(e) || IsQsv(e) || IsMf(e));

    /// <summary>
    /// What goes after the capture source in the filter graph, so frames arrive in a form
    /// the encoder can take. Both capture sources produce d3d11 textures: NVENC, AMF and
    /// Media Foundation read those directly; Quick Sync needs them mapped onto its own
    /// device; a CPU encoder needs them copied down to system memory.
    /// </summary>
    public static string FrameAdapter(string encoder) =>
        IsQsv(encoder) ? ",hwmap=derive_device=qsv,format=qsv"
        : IsCpu(encoder) ? ",hwdownload,format=bgra"
        : "";

    /// <summary>
    /// Encoder options for capture: constant bitrate, and a keyframe exactly every segment
    /// so each one-second segment decodes on its own (what makes a save a stream copy).
    /// </summary>
    public static string Arguments(string encoder, int bitrateMbps, int gop, string nvencPreset)
    {
        var inv = CultureInfo.InvariantCulture;
        string g = gop.ToString(inv);
        string rate = $"-b:v {bitrateMbps}M -maxrate {bitrateMbps}M -bufsize {bitrateMbps * 2}M ";
        var a = new StringBuilder($"-c:v {encoder} ");

        if (IsNvenc(encoder))
            a.Append($"-preset {nvencPreset} -tune ll -rc cbr ").Append(rate).Append($"-g {g} -forced-idr 1 ");
        else if (IsAmf(encoder))
            a.Append("-usage lowlatency -quality speed -rc cbr ").Append(rate).Append($"-g {g} ");
        else if (IsQsv(encoder))
            a.Append("-preset veryfast ").Append(rate).Append($"-g {g} -idr_interval 0 ");
        else if (IsMf(encoder))
            a.Append("-hw_encoding 1 -rate_control cbr ").Append($"-b:v {bitrateMbps}M -g {g} ");
        else
            a.Append("-preset veryfast -pix_fmt yuv420p ")
             .Append($"-b:v {bitrateMbps}M -g {g} ")
             .Append("-force_key_frames expr:gte(t,n_forced*" + RingBuffer.SegmentSeconds.ToString(inv) + ") ");

        return a.ToString();
    }
}

/// <summary>
/// Resolves "auto" to an encoder that actually works on this machine, by trying each in
/// <see cref="Encoders.AutoOrder"/> on a one-second capture of the real screen through the
/// same filter graph capture uses. The answer is kept for the rest of the session.
/// </summary>
public static class EncoderProbe
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Resolved = new();

    /// <summary>Set CLIPDECK_PROBE_SKIP=h264_nvenc,h264_amf to pretend those are missing (testing).</summary>
    private static readonly string[] Skip =
        (Environment.GetEnvironmentVariable("CLIPDECK_PROBE_SKIP") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string Resolve(Settings s, string videoSource)
    {
        if (!string.Equals(s.VideoEncoder, Encoders.Auto, StringComparison.OrdinalIgnoreCase))
            return s.VideoEncoder;

        // Keyed by the source too: whether an encoder can take Graphics Capture's frames
        // and Desktop Duplication's is checked separately.
        string key = videoSource.Split('=')[0];
        lock (Gate)
        {
            if (Resolved.TryGetValue(key, out var known)) return known;

            foreach (var candidate in Encoders.AutoOrder)
            {
                if (Skip.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                {
                    Log.Info($"Encoder probe: {candidate} skipped (CLIPDECK_PROBE_SKIP)");
                    continue;
                }
                var sw = Stopwatch.StartNew();
                // The CPU encoder is the floor: it needs no hardware, so it isn't tested.
                string why = "";
                bool ok = candidate == "libx264" || Works(candidate, s, videoSource, out why);
                Log.Info($"Encoder probe: {candidate} {(ok ? "works" : "unavailable")} ({sw.ElapsedMilliseconds} ms)" +
                         (ok ? "" : $": {why}"));
                if (ok)
                {
                    Resolved[key] = candidate;
                    return candidate;
                }
            }
            Resolved[key] = "libx264";
            return "libx264";
        }
    }

    private static bool Works(string encoder, Settings s, string videoSource, out string why)
    {
        why = "";
        if (FFmpegLocator.FfmpegPath is null) { why = "no ffmpeg"; return false; }

        int gop = Math.Max(1, (int)Math.Round(s.Fps * RingBuffer.SegmentSeconds));
        string args = "-hide_banner -loglevel error -nostats -init_hw_device d3d11va " +
                      $"-filter_complex \"{videoSource}{Encoders.FrameAdapter(encoder)}[v]\" -map \"[v]\" " +
                      "-t 1 " + Encoders.Arguments(encoder, s.VideoBitrateMbps, gop, s.NvencPreset) +
                      "-f null -";
        try
        {
            using var p = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = FFmpegLocator.FfmpegPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                },
            };
            p.Start();
            ProcessJob.Shared.Assign(p);
            var err = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(10_000))
            {
                try { p.Kill(); } catch { }
                why = "timed out";
                return false;
            }
            if (p.ExitCode == 0) return true;
            string text = err.Wait(1000) ? err.Result : "";
            why = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? $"exit {p.ExitCode}";
            return false;
        }
        catch (Exception ex)
        {
            why = ex.Message;
            return false;
        }
    }
}
