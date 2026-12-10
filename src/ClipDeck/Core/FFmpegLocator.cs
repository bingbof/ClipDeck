using System;
using System.IO;
using System.Linq;

namespace ClipDeck.Core;

/// <summary>Finds ffmpeg/ffprobe without assuming the user put them on PATH.</summary>
public static class FFmpegLocator
{
    public static string? FfmpegPath { get; private set; }
    public static string? FfprobePath { get; private set; }

    public static bool IsAvailable => FfmpegPath is not null;

    private static bool? _hasGraphicsCapture;

    /// <summary>
    /// Whether this ffmpeg has the gfxcapture source (Windows Graphics Capture, added in
    /// FFmpeg 8). Older builds only have ddagrab. Asked once and remembered.
    /// </summary>
    public static bool HasGraphicsCapture
    {
        get
        {
            if (_hasGraphicsCapture is { } known) return known;
            _hasGraphicsCapture = ProbeFilter("gfxcapture");
            Log.Info($"ffmpeg gfxcapture support: {(_hasGraphicsCapture.Value ? "yes" : "no")}");
            return _hasGraphicsCapture.Value;
        }
    }

    private static bool ProbeFilter(string name)
    {
        if (FfmpegPath is null) return false;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = FfmpegPath,
                Arguments = "-hide_banner -h filter=" + name,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p is null) return false;
            string text = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(5000);
            // An unknown filter prints "Unknown filter '<name>'."
            return text.Contains("Filter " + name, StringComparison.Ordinal);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not probe ffmpeg for {name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Resolution order: explicit setting, next to our exe, PATH, then the usual
    /// winget/chocolatey/scoop install roots.
    /// </summary>
    public static bool Resolve(string? explicitPath = null)
    {
        foreach (var candidate in Candidates(explicitPath))
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                if (!File.Exists(candidate)) continue;
                FfmpegPath = candidate;
                var probe = Path.Combine(Path.GetDirectoryName(candidate)!, "ffprobe.exe");
                FfprobePath = File.Exists(probe) ? probe : null;
                Log.Info($"Using ffmpeg at {FfmpegPath}");
                return true;
            }
            catch { /* unreadable candidate, try the next */ }
        }
        Log.Error("ffmpeg.exe could not be located.");
        return false;
    }

    private static System.Collections.Generic.IEnumerable<string> Candidates(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) yield return explicitPath;

        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "ffmpeg.exe");
        yield return Path.Combine(baseDir, "ffmpeg", "ffmpeg.exe");
        yield return Path.Combine(baseDir, "ffmpeg", "bin", "ffmpeg.exe");

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string combined;
            try { combined = Path.Combine(dir.Trim(), "ffmpeg.exe"); }
            catch { continue; }   // PATH entries can contain invalid path chars
            yield return combined;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var root in new[]
        {
            Path.Combine(local, "Microsoft", "WinGet", "Packages"),
            Path.Combine(local, "Microsoft", "WinGet", "Links"),
            @"C:\ProgramData\chocolatey\bin",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims"),
            @"C:\ffmpeg\bin",
        })
        {
            if (!Directory.Exists(root)) continue;

            var direct = Path.Combine(root, "ffmpeg.exe");
            if (File.Exists(direct)) yield return direct;

            // winget nests as Packages\<pkgid>\<build>\bin\ffmpeg.exe
            string[] nested;
            try
            {
                nested = Directory.GetFiles(root, "ffmpeg.exe", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 4,
                    IgnoreInaccessible = true,
                });
            }
            catch { continue; }

            foreach (var f in nested.OrderByDescending(f => f)) yield return f;
        }
    }
}
