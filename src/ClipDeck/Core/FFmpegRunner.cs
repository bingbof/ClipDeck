using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ClipDeck.Core;

public sealed record FFmpegResult(int ExitCode, string StdErr)
{
    public bool Ok => ExitCode == 0;

    /// <summary>Last few stderr lines, which is where ffmpeg puts the actual reason it failed.</summary>
    public string Tail(int lines = 6)
    {
        var all = StdErr.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        int take = Math.Min(lines, all.Length);
        return string.Join(Environment.NewLine, all[^take..]).Trim();
    }
}

/// <summary>Runs one-shot ffmpeg jobs (saving, exporting) and collects stderr for diagnostics.</summary>
public static class FFmpegRunner
{
    public static async Task<FFmpegResult> RunAsync(
        string arguments,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (FFmpegLocator.FfmpegPath is null)
            return new FFmpegResult(-1, "ffmpeg was not found on this system.");

        var psi = new ProcessStartInfo
        {
            FileName = FFmpegLocator.FfmpegPath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
        };

        using var proc = new Process { StartInfo = psi };
        var stderr = new StringBuilder();

        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stderr) stderr.AppendLine(e.Data);
            progress?.Report(e.Data);
        };

        // ffmpeg writes "-progress" records here as newline-terminated key=value pairs.
        // Its ordinary stats line is carriage-return terminated instead, so line-based
        // reading would never deliver it until the process ended.
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not null) progress?.Report(e.Data);
        };

        try
        {
            proc.Start();
            ProcessJob.Shared.Assign(proc);
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Wait for the kill to land: until the process is gone it still holds its output
            // file open, and the caller's clean-up of that file would quietly fail.
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(3000);
                }
            }
            catch { }
            throw;
        }
        catch (Exception ex)
        {
            return new FFmpegResult(-1, ex.ToString());
        }

        string err;
        lock (stderr) err = stderr.ToString();
        return new FFmpegResult(proc.ExitCode, err);
    }

    /// <summary>Quotes a path for an ffmpeg command line.</summary>
    public static string Q(string path) => "\"" + path.Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// Escapes a path for a concat demuxer list line. The demuxer reads
    /// <c>file 'name'</c>, where an embedded quote must be written as <c>'\''</c>.
    /// Backslashes are swapped for forward slashes, which ffmpeg accepts on Windows
    /// and which avoids the list parser treating them as escapes.
    /// </summary>
    public static string ConcatLine(string path) =>
        "file '" + path.Replace('\\', '/').Replace("'", "'\\''") + "'";
}
