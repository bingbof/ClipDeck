using System;
using System.Runtime.InteropServices;
using System.Windows;
using ClipDeck.Core;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace ClipDeck.UI;

/// <summary>
/// The tray menu in the bingbof.lol style: black, white text, rows that invert to
/// black-on-white under the pointer (a boxed control's hover), hairline edges, square.
/// </summary>
internal sealed class TrayMenuRenderer : WinForms.ToolStripProfessionalRenderer
{
    // GDI draws menu text without alpha, so the site's white alphas are pre-mixed over black.
    internal static readonly Drawing.Color Black = Drawing.Color.Black;
    internal static readonly Drawing.Color Fg = Drawing.Color.White;
    internal static readonly Drawing.Color FgSoft = Drawing.Color.FromArgb(217, 217, 217);   // .85
    internal static readonly Drawing.Color FgFaint = Drawing.Color.FromArgb(115, 115, 115);  // dimmed
    internal static readonly Drawing.Color Line = Drawing.Color.FromArgb(140, 140, 140);     // .55
    internal static readonly Drawing.Color LineSoft = Drawing.Color.FromArgb(77, 77, 77);    // .30

    public TrayMenuRenderer() : base(new Colors()) { RoundedEdges = false; }

    protected override void OnRenderItemText(WinForms.ToolStripItemTextRenderEventArgs e)
    {
        bool lit = e.Item!.Selected && e.Item.Enabled;
        e.TextColor = lit ? Black : e.Item.Enabled ? FgSoft : FgFaint;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderMenuItemBackground(WinForms.ToolStripItemRenderEventArgs e)
    {
        var bounds = new Drawing.Rectangle(Drawing.Point.Empty, e.Item.Size);
        bool lit = e.Item.Selected && e.Item.Enabled;
        using var b = new Drawing.SolidBrush(lit ? Fg : Black);
        e.Graphics.FillRectangle(b, bounds);
    }

    protected override void OnRenderSeparator(WinForms.ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var p = new Drawing.Pen(LineSoft);
        e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
    }

    private sealed class Colors : WinForms.ProfessionalColorTable
    {
        public override Drawing.Color ToolStripDropDownBackground => Black;
        public override Drawing.Color MenuItemSelected => Fg;
        public override Drawing.Color MenuItemSelectedGradientBegin => Fg;
        public override Drawing.Color MenuItemSelectedGradientEnd => Fg;
        public override Drawing.Color MenuItemBorder => Fg;
        public override Drawing.Color MenuBorder => Line;
        public override Drawing.Color ImageMarginGradientBegin => Black;
        public override Drawing.Color ImageMarginGradientMiddle => Black;
        public override Drawing.Color ImageMarginGradientEnd => Black;
        public override Drawing.Color SeparatorDark => LineSoft;
        public override Drawing.Color SeparatorLight => LineSoft;
    }
}

/// <summary>
/// ArialTall for WinForms. The tray menu draws its text with GDI, which only sees fonts
/// registered with it, so the embedded file goes to GDI (AddFontMemResourceEx) and to
/// GDI+ (a private collection, for the Font object). Falls back to Segoe UI.
/// </summary>
internal static class TrayFont
{
    [DllImport("gdi32.dll")]
    private static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, ref uint pcFonts);

    private static Drawing.Text.PrivateFontCollection? _fonts;
    private static IntPtr _memory;   // both copies must outlive every Font made from them

    public static Drawing.Font Create(float size)
    {
        try
        {
            if (_fonts is null)
            {
                var info = Application.GetResourceStream(
                    new Uri("pack://application:,,,/Assets/Fonts/ArialTall-Regular.ttf", UriKind.Absolute))!;
                using var s = info.Stream;
                var bytes = new byte[s.Length];
                s.ReadExactly(bytes);

                _memory = Marshal.AllocCoTaskMem(bytes.Length);
                Marshal.Copy(bytes, 0, _memory, bytes.Length);
                uint count = 0;
                AddFontMemResourceEx(_memory, (uint)bytes.Length, IntPtr.Zero, ref count);
                var fonts = new Drawing.Text.PrivateFontCollection();
                fonts.AddMemoryFont(_memory, bytes.Length);
                _fonts = fonts;
            }
            return new Drawing.Font(_fonts.Families[0], size, Drawing.FontStyle.Regular, Drawing.GraphicsUnit.Point);
        }
        catch (Exception ex)
        {
            Log.Warn($"Tray menu font unavailable, using Segoe UI: {ex.Message}");
            return new Drawing.Font("Segoe UI", size);
        }
    }
}
