using System;
using System.IO;
using System.Text;

namespace ClipDeck.Core;

/// <summary>
/// Tiny append-only logger. A tray app has no console, and when capture misbehaves the
/// ffmpeg stderr tail in here is the only way to find out why.
/// </summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string LogPath = Path.Combine(Settings.ConfigDirectory, "clipdeck.log");
    private const long MaxBytes = 2 * 1024 * 1024;

    // ffmpeg stderr is logged line by line, so the write path runs often enough that
    // stat-ing the file every time is wasted work.
    private const int RotationCheckInterval = 250;
    private static int _writesSinceCheck = RotationCheckInterval;
    private static bool _directoryReady;

    public static string Path_ => LogPath;

    /// <summary>
    /// Sends logging elsewhere. For the test suite: without it, every test run appended fake
    /// "device unavailable" warnings to the user's real log, which misleads diagnosis.
    /// </summary>
    internal static void RedirectTo(string path)
    {
        lock (Gate)
        {
            LogPath = path;
            _directoryReady = false;
            _writesSinceCheck = RotationCheckInterval;
        }
    }

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERR ", msg);

    public static void Error(string msg, Exception ex) =>
        Write("ERR ", msg + Environment.NewLine + ex);

    private static void Write(string level, string msg)
    {
        try
        {
            lock (Gate)
            {
                if (!_directoryReady)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                    _directoryReady = true;
                }

                if (++_writesSinceCheck >= RotationCheckInterval)
                {
                    _writesSinceCheck = 0;
                    if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxBytes)
                    {
                        // Keep the newer half, trimmed to a line boundary so the log never
                        // opens on a fragment of a stack trace.
                        var all = File.ReadAllText(LogPath);
                        int cut = all.IndexOf('\n', all.Length / 2);
                        File.WriteAllText(LogPath, cut >= 0 ? all[(cut + 1)..] : all[(all.Length / 2)..]);
                    }
                }
                File.AppendAllText(LogPath,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {msg}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never take the app down.
        }
    }
}
