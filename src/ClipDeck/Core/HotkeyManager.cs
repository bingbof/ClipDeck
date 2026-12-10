using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace ClipDeck.Core;

/// <summary>
/// Registers system-wide hotkeys against a message-only window, so they fire while any
/// other application has focus — which is the whole point, given the app lives in the tray.
/// Must be constructed on the UI thread.
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    private const int WmHotkey = 0x0312;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>Parenting to HWND_MESSAGE makes the sink message-only.</summary>
    private static readonly IntPtr HwndMessage = new(-3);

    private readonly HwndSource _source;
    private readonly Dictionary<int, Action> _handlers = new();
    private int _nextId = 0xC10D;   // arbitrary base, just needs to be per-window unique
    private bool _disposed;

    public HotkeyManager()
    {
        _source = new HwndSource(new HwndSourceParameters("ClipDeckHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            // Without HWND_MESSAGE this is a real 0x0 top-level window: it shows up in
            // window enumeration and gets mistaken for the app's main window.
            ParentWindow = HwndMessage,
        });
        _source.AddHook(WndProc);
    }

    /// <summary>
    /// Registers one hotkey. Returns false if another process already owns the combination,
    /// which the settings UI surfaces rather than failing silently.
    /// </summary>
    public bool Register(HotkeySpec spec, Action handler)
    {
        if (_disposed || !spec.IsAssigned) return false;

        int id = _nextId++;
        // NoRepeat stops a held key from firing a burst of saves.
        uint mods = (uint)spec.Mods | (uint)HotkeyMods.NoRepeat;

        if (!RegisterHotKey(_source.Handle, id, mods, spec.Key))
        {
            int err = Marshal.GetLastWin32Error();
            Log.Warn($"Could not register hotkey {spec} (win32 error {err}); " +
                     "another application probably owns it.");
            return false;
        }

        _handlers[id] = handler;
        Log.Info($"Registered hotkey {spec}");
        return true;
    }

    public void UnregisterAll()
    {
        foreach (var id in _handlers.Keys)
        {
            try { UnregisterHotKey(_source.Handle, id); } catch { }
        }
        _handlers.Clear();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;
        if (!_handlers.TryGetValue(wParam.ToInt32(), out var action)) return IntPtr.Zero;

        handled = true;
        try { action(); }
        catch (Exception ex) { Log.Error("A hotkey handler threw", ex); }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        try
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
        }
        catch { }
    }
}
