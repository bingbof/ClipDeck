using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ClipDeck.Core;

namespace ClipDeck.Export;

public sealed record AudioTrackInfo(int Index, string Title, int Channels);

public sealed record MediaInfo(
    TimeSpan Duration,
    int Width,
    int Height,
    double FrameRate,
    AudioTrackInfo[] AudioTracks)
{
    public bool HasSeparateTracks => AudioTracks.Length >= 2;
}

/// <summary>Reads clip dimensions, duration and audio track layout via ffprobe.</summary>
public static class MediaProbe
{
    public static async Task<MediaInfo?> ReadAsync(string path)
    {
        if (FFmpegLocator.FfprobePath is null)
        {
            Log.Warn("ffprobe is not available; the editor cannot read clip metadata.");
            return null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = FFmpegLocator.FfprobePath,
            Arguments = "-v quiet -print_format json -show_format -show_streams " +
                        FFmpegRunner.Q(path),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            string json = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await proc.WaitForExitAsync().ConfigureAwait(false);
            if (json.Length == 0) return null;

            return Parse(json);
        }
        catch (Exception ex)
        {
            Log.Error($"ffprobe failed for {path}", ex);
            return null;
        }
    }

    private static MediaInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        double duration = 0;
        if (root.TryGetProperty("format", out var fmt) &&
            fmt.TryGetProperty("duration", out var durEl) &&
            double.TryParse(durEl.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            duration = d;
        }

        int width = 0, height = 0;
        double fps = 0;
        var tracks = new System.Collections.Generic.List<AudioTrackInfo>();

        if (root.TryGetProperty("streams", out var streams))
        {
            int audioOrdinal = 0;
            foreach (var s in streams.EnumerateArray())
            {
                string type = s.TryGetProperty("codec_type", out var t) ? t.GetString() ?? "" : "";

                if (type == "video" && width == 0)
                {
                    width = s.TryGetProperty("width", out var w) ? w.GetInt32() : 0;
                    height = s.TryGetProperty("height", out var h) ? h.GetInt32() : 0;
                    if (s.TryGetProperty("r_frame_rate", out var rf))
                        fps = ParseRational(rf.GetString());
                }
                else if (type == "audio")
                {
                    int channels = s.TryGetProperty("channels", out var c) ? c.GetInt32() : 2;

                    string title = $"Track {audioOrdinal + 1}";
                    if (s.TryGetProperty("tags", out var tags) &&
                        tags.TryGetProperty("title", out var ti))
                    {
                        title = ti.GetString() ?? title;
                    }

                    tracks.Add(new AudioTrackInfo(audioOrdinal, title, channels));
                    audioOrdinal++;
                }
            }
        }

        if (width == 0 || height == 0) return null;

        return new MediaInfo(TimeSpan.FromSeconds(duration), width, height,
                             fps > 0 ? fps : 60, tracks.ToArray());
    }

    /// <summary>ffprobe reports frame rates as "60000/1001"-style rationals.</summary>
    private static double ParseRational(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return 0;
        var parts = value.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den != 0)
        {
            return n / den;
        }
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f : 0;
    }
}
