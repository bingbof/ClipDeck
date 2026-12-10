using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace ClipDeck.UI;

/// <summary>
/// bingbof.lol's background, as a still frame: chrome haze from two noise fields,
/// faint scanlines, and the vignette. The site animates the haze; here it is drawn
/// once and never again, which is the site's own reduced-motion rendering — a screen
/// recorder should spend nothing on its own windows while a game is running.
///
/// The haze follows the site's recipe (js/background.js): two random fields at sizes
/// that don't align (16×9 and 7×4), smoothly upscaled, the darks crushed by a
/// contrast curve, everything at 15 % intensity. Noise rather than gradients,
/// because radial gradients read as visible circles and band on black.
/// </summary>
public sealed class Backdrop : Grid
{
    private const int W = 320, H = 180;          // upscaled again, smoothly, by WPF
    private const double Intensity = 0.15;       // the site's master dimmer
    private const double HazeContrast = 2.2;

    private static BitmapSource? _haze;          // one per process; every window shares it

    public Backdrop()
    {
        IsHitTestVisible = false;
        Background = Brushes.Black;

        var haze = new Image
        {
            Source = _haze ??= MakeHaze(),
            Stretch = Stretch.Fill,
        };
        RenderOptions.SetBitmapScalingMode(haze, BitmapScalingMode.HighQuality);
        Children.Add(haze);

        Children.Add(new Rectangle { Fill = Scanlines() });
        Children.Add(new Rectangle { Fill = Vignette() });
    }

    private static BitmapSource MakeHaze()
    {
        var rng = new Random();
        var a = Field(rng, 16, 9);
        var b = Field(rng, 7, 4);
        var px = new byte[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                double u = (x + 0.5) / W, v = (y + 0.5) / H;
                double n = (0.50 * Sample(a, 16, 9, u, v) + 0.38 * Sample(b, 7, 4, u, v)) / 0.88;
                double lum = Math.Pow(Math.Clamp(n, 0, 1), HazeContrast) * Intensity;
                px[y * W + x] = (byte)Math.Round(lum * 255);
            }
        }
        var bmp = BitmapSource.Create(W, H, 96, 96, PixelFormats.Gray8, null, px, W);
        bmp.Freeze();
        return bmp;
    }

    private static double[] Field(Random rng, int w, int h)
    {
        var f = new double[w * h];
        for (int i = 0; i < f.Length; i++) f[i] = rng.NextDouble();
        return f;
    }

    /// <summary>Smoothstep-interpolated lookup, so the cells never show as a grid.</summary>
    private static double Sample(double[] f, int w, int h, double u, double v)
    {
        double fx = u * (w - 1), fy = v * (h - 1);
        int x0 = (int)fx, y0 = (int)fy;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        double tx = Smooth(fx - x0), ty = Smooth(fy - y0);
        double top = f[y0 * w + x0] * (1 - tx) + f[y0 * w + x1] * tx;
        double bottom = f[y1 * w + x0] * (1 - tx) + f[y1 * w + x1] * tx;
        return top * (1 - ty) + bottom * ty;
    }

    private static double Smooth(double t) => t * t * (3 - 2 * t);

    /// <summary>.bg-scan: a 1 px line of white at 2.2 % every 3 px.</summary>
    private static Brush Scanlines()
    {
        var line = new GeometryDrawing(new SolidColorBrush(Color.FromArgb(6, 255, 255, 255)), null,
                                       new RectangleGeometry(new Rect(0, 0, 1, 1)));
        var gap = new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 1, 3)));
        var brush = new DrawingBrush(new DrawingGroup { Children = { gap, line } })
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 1, 3),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
        };
        brush.Freeze();
        return brush;
    }

    /// <summary>--vignette: clear in the middle, near-black at the corners.</summary>
    private static Brush Vignette()
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            // CSS "ellipse at center" reaches the corners: radius √2/2 of each side,
            // and the site oversizes it by 5 %.
            RadiusX = 0.74,
            RadiusY = 0.74,
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0, 0, 0, 0), 0.30),
                new GradientStop(Color.FromArgb(128, 0, 0, 0), 0.58),
                new GradientStop(Color.FromArgb(217, 0, 0, 0), 0.82),
                new GradientStop(Color.FromArgb(247, 0, 0, 0), 1.00),
            },
        };
        brush.Freeze();
        return brush;
    }
}
