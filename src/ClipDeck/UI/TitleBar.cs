using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace ClipDeck.UI;

/// <summary>
/// Makes the Windows title bar match the rest: black, white title, a hairline edge,
/// and square corners (the site's "no rounded corners", which Windows 11 otherwise
/// applies to every window). Each attribute is best-effort: older builds ignore what
/// they don't know and keep their default frame.
/// </summary>
public static class TitleBar
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;
    private const int DWMWCP_DONOTROUND = 1;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(Window window)
    {
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Set(window);
        else window.SourceInitialized += (_, _) => Set(window);
    }

    private static void Set(Window window)
    {
        try
        {
            IntPtr h = new WindowInteropHelper(window).Handle;
            Attr(h, DWMWA_USE_IMMERSIVE_DARK_MODE, 1);
            Attr(h, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_DONOTROUND);
            Attr(h, DWMWA_CAPTION_COLOR, 0x000000);     // COLORREF is 0x00BBGGRR
            Attr(h, DWMWA_TEXT_COLOR, 0xFFFFFF);
            Attr(h, DWMWA_BORDER_COLOR, 0x4D4D4D);      // --line-soft over black
        }
        catch
        {
            // cosmetic only
        }
    }

    private static void Attr(IntPtr h, int attr, int value) =>
        DwmSetWindowAttribute(h, attr, ref value, sizeof(int));
}
