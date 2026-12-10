using System;
using System.Collections.Generic;
using WinForms = System.Windows.Forms;

namespace ClipDeck.Core;

/// <summary>
/// A capturable display. <see cref="DdagrabIndex"/> is what ffmpeg's ddagrab output_idx wants.
/// </summary>
public sealed record DisplayInfo(int DdagrabIndex, string DeviceName, int Width, int Height, bool IsPrimary)
{
    public override string ToString() =>
        $"display {DdagrabIndex + 1} — {Width}×{Height}{(IsPrimary ? " (primary)" : "")}";
}

public static class DisplayDevices
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    private const uint MONITOR_DEFAULTTONULL = 0;

    /// <summary>
    /// The HMONITOR for a display, which is how Graphics Capture is told exactly which
    /// screen to take. Its own monitor_idx numbering is not guaranteed to match ours, and
    /// guessing wrong on a multi-monitor desk would record the wrong screen.
    /// Zero if the display has gone.
    /// </summary>
    public static IntPtr MonitorHandle(int displayIndex)
    {
        try
        {
            var screens = WinForms.Screen.AllScreens;
            if (displayIndex < 0 || displayIndex >= screens.Length) return IntPtr.Zero;
            var b = screens[displayIndex].Bounds;
            var centre = new POINT { X = b.Left + b.Width / 2, Y = b.Top + b.Height / 2 };
            return MonitorFromPoint(centre, MONITOR_DEFAULTTONULL);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not resolve monitor {displayIndex}: {ex.Message}");
            return IntPtr.Zero;
        }
    }

    /// <summary>
    /// Enumerates active displays in the same order ddagrab indexes DXGI outputs.
    /// Windows reports adapters/outputs in a stable order and Screen.AllScreens follows it,
    /// so the positional mapping holds for the common single-adapter case. Users with
    /// virtual-display drivers can still override the index in settings.
    /// </summary>
    public static List<DisplayInfo> All()
    {
        var list = new List<DisplayInfo>();
        try
        {
            var screens = WinForms.Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
            {
                var s = screens[i];
                list.Add(new DisplayInfo(i, s.DeviceName, s.Bounds.Width, s.Bounds.Height, s.Primary));
            }
        }
        catch (Exception ex)
        {
            Log.Error("Display enumeration failed", ex);
        }

        if (list.Count == 0)
            list.Add(new DisplayInfo(0, @"\.\DISPLAY1", 1920, 1080, true));

        return list;
    }
}
