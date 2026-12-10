using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace ClipDeck.Core;

/// <summary>
/// Launch-at-login via the per-user Run key. No admin rights, no scheduled task,
/// and the user can see and remove it from Task Manager's Startup tab.
/// </summary>
public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ClipDeck";

    private static string ExecutablePath
    {
        get
        {
            // Under a single-file publish MainModule is the real exe; the managed
            // assembly location would be empty.
            try
            {
                var path = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path)) return path;
            }
            catch { }
            return Environment.ProcessPath ?? "";
        }
    }

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Contains("ClipDeck", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not read the Run key: {ex.Message}");
            return false;
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null) return;

            if (enabled)
            {
                var exe = ExecutablePath;
                if (string.IsNullOrWhiteSpace(exe))
                {
                    Log.Warn("Cannot enable launch-at-login: executable path is unknown.");
                    return;
                }
                // --tray tells the app to start without showing the settings window.
                key.SetValue(ValueName, $"\"{exe}\" --tray");
                Log.Info("Launch at login enabled");
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                Log.Info("Launch at login disabled");
            }
        }
        catch (Exception ex)
        {
            Log.Error("Could not update launch-at-login", ex);
        }
    }
}
