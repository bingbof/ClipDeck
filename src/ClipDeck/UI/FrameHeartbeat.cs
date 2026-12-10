using System;
using System.Windows.Threading;
using ClipDeck.Core;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace ClipDeck.UI;

/// <summary>
/// Keeps Windows Graphics Capture delivering frames when nothing on screen changes.
///
/// Graphics Capture only produces a frame when the desktop is recomposed. On a still screen
/// — sitting in a Discord call over an idle desktop — that can be once a minute, when the
/// taskbar clock ticks, and ffmpeg can write nothing until the next frame arrives. Measured
/// overnight: segments stalled for up to 46 s, so a save returned footage that ended that
/// long ago, and the audio pipe blocked behind the video and dropped what was said.
///
/// The fix is one pixel in the top-left corner of the captured screen, in a window that is 99.6 %
/// transparent, click-through, never activated and absent from Alt+Tab, whose opacity
/// flips between 1/255 and 2/255 four times a second. That forces a recomposition, so a
/// frame arrives at least every 250 ms. Measured: 13 segments a minute without it (waits of
/// up to 11.6 s), a steady one a second with it.
///
/// It stays hidden while a fullscreen app is in front: a game redraws constantly anyway, and
/// a window over a borderless game can cost it its direct-flip presentation path.
/// </summary>
public sealed class FrameHeartbeat : IDisposable
{
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private sealed class PixelForm : WinForms.Form
    {
        public PixelForm()
        {
            FormBorderStyle = WinForms.FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = WinForms.FormStartPosition.Manual;
            BackColor = Drawing.Color.Black;
            Text = "ClipDeck frame heartbeat";
        }

        protected override bool ShowWithoutActivation => true;

        protected override WinForms.CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW |
                              WS_EX_NOACTIVATE | WS_EX_TOPMOST;
                return cp;
            }
        }
    }

    /// <summary>Set CLIPDECK_NO_HEARTBEAT=1 to turn it off (for testing, or if it ever misbehaves).</summary>
    public static readonly bool Disabled =
        Environment.GetEnvironmentVariable("CLIPDECK_NO_HEARTBEAT") == "1";

    private readonly Func<bool> _wanted;
    private readonly Func<int> _displayIndex;
    private readonly DispatcherTimer _timer;
    private PixelForm? _form;
    private bool _flip;
    private int _ticks;
    private bool _fullscreen;
    private bool _loggedShown;
    private bool _disposed;

    /// <param name="wanted">Whether capture is running, so a heartbeat is needed at all.</param>
    /// <param name="displayIndex">Which display is being captured.</param>
    public FrameHeartbeat(Func<bool> wanted, Func<int> displayIndex)
    {
        _wanted = wanted;
        _displayIndex = displayIndex;
        _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Tick();
        if (Disabled) Log.Info("Frame heartbeat disabled by CLIPDECK_NO_HEARTBEAT.");
        else _timer.Start();
    }

    private void Tick()
    {
        try
        {
            // The fullscreen check walks a few Win32 calls; once a second is plenty.
            if (_ticks++ % 4 == 0) _fullscreen = ForegroundApp.IsFullscreen();

            if (!_wanted() || _fullscreen)
            {
                if (_form is { Visible: true }) _form.Hide();
                return;
            }

            if (_form is null || _form.IsDisposed)
            {
                _form = new PixelForm { Opacity = 1 / 255.0 };
            }

            var corner = Corner();
            if (!_form.Visible)
            {
                _form.Bounds = corner;
                _form.Show();
                _form.Bounds = corner;   // again: a form can be resized while it is first shown
                if (!_loggedShown)
                {
                    _loggedShown = true;
                    Log.Info($"Frame heartbeat on at {corner.X},{corner.Y}.");
                }
            }
            else if (_ticks % 4 == 0)
            {
                if (_form.Location != corner.Location) _form.Bounds = corner;   // display layout changed
                // Stay on top. The taskbar and other always-on-top windows raise themselves
                // over us from time to time, and a covered window's changes recompose
                // nothing — the first version, in the bottom-right corner over the taskbar,
                // stopped working after the first window shuffle.
                SetWindowPos(_form.Handle, HWND_TOPMOST, 0, 0, 0, 0,
                             SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            }

            _flip = !_flip;
            _form.Opacity = (_flip ? 2 : 1) / 255.0;
        }
        catch (Exception ex)
        {
            // Never worth crashing over; capture still works, just in bursts.
            Log.Warn($"Frame heartbeat stopped: {ex.Message}");
            _timer.Stop();
        }
    }

    private Drawing.Rectangle Corner()
    {
        var screens = WinForms.Screen.AllScreens;
        int i = _displayIndex();
        var b = (i >= 0 && i < screens.Length ? screens[i] : WinForms.Screen.PrimaryScreen!).Bounds;
        // Top-left: well away from the taskbar, which sits over the bottom edge.
        return new Drawing.Rectangle(b.Left, b.Top, 1, 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        try { _form?.Close(); _form?.Dispose(); } catch { }
    }
}
