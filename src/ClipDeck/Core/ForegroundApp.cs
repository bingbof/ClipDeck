using System;
using System.Runtime.InteropServices;
using System.Text;

namespace ClipDeck.Core;

/// <summary>Questions about whatever window the user is currently in.</summary>
public static class ForegroundApp
{
    /// <summary>
    /// True when the foreground window covers its whole monitor — a game in fullscreen or
    /// borderless mode, a video player, a presentation. Opening a window over that steals
    /// focus mid-match, and an exclusive-fullscreen game minimises when it loses focus.
    /// The desktop and shell windows also span the monitor, so they are excluded.
    /// </summary>
    public static bool IsFullscreen()
    {
        try
        {
            IntPtr h = GetForegroundWindow();
            if (h == IntPtr.Zero || h == GetShellWindow() || h == GetDesktopWindow()) return false;

            var cls = new StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            string name = cls.ToString();
            if (name is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;

            if (!GetWindowRect(h, out RECT w)) return false;

            IntPtr mon = MonitorFromWindow(h, MONITOR_DEFAULTTONEAREST);
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref info)) return false;

            var m = info.rcMonitor;
            return w.Left <= m.Left && w.Top <= m.Top && w.Right >= m.Right && w.Bottom >= m.Bottom;
        }
        catch
        {
            return false;
        }
    }

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr h, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr m, ref MONITORINFO info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr h, StringBuilder name, int max);
}
