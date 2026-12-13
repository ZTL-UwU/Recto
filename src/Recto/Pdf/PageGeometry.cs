using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace Recto.Pdf;

/// <summary>How a page's size changes as it's turned and rendered, the same everywhere a page is laid out or drawn.</summary>
public static class PageGeometry
{
    /// <summary>Most device pixels a whole page is rendered at in one bitmap; a bigger page is tiled.</summary>
    public const double MaxFullPagePixels = 6_000_000;

    /// <summary>Device pixels the low-resolution bitmap under a tiled page's tiles has.</summary>
    private const double LowResPixels = 1_500_000;

    /// <summary>Longest side, in device pixels, of a bitmap the GPU takes as one texture.</summary>
    private const double MaxBitmapSide = 8192;

    /// <summary>Whether a page turned by <paramref name="rotation"/> degrees (0, 90, 180 or 270) lies on its side.</summary>
    public static bool IsSideways(int rotation) => rotation is 90 or 270;

    /// <summary><paramref name="size"/> turned by <paramref name="rotation"/> degrees: on its side, width and height swap.</summary>
    public static Size Turned(this Size size, int rotation) => IsSideways(rotation) ? new Size(size.Height, size.Width) : size;

    /// <summary>Horizontal scroll offset that centers a page in the viewport, limited to the zoomed content's extent.</summary>
    internal static double CenteredPageOffset(Rect page, double contentWidth, double viewportWidth, double zoom)
    {
        double center = (page.Left + page.Width / 2) * zoom;
        return Math.Clamp(center - viewportWidth / 2, 0, Math.Max(0, contentWidth * zoom - viewportWidth));
    }

    /// <summary>
    /// The region, in device pixels, that a whole page of <paramref name="size"/> points turned by <paramref name="rotation"/>
    /// renders as at <paramref name="scale"/> pixels per point. The view and <see cref="PdfDocument.RenderAhead"/> both use it,
    /// so a render made ahead is the one the view asks for.
    /// </summary>
    public static RectInt32 WholePage(Size size, int rotation, double scale)
    {
        var turned = size.Turned(rotation);
        return new RectInt32(0, 0, Math.Max(1, (int)Math.Round(turned.Width * scale)), Math.Max(1, (int)Math.Round(turned.Height * scale)));
    }

    /// <summary>
    /// Device pixels per point the whole page is rendered at, for a page <paramref name="size"/> layout DIPs at
    /// <paramref name="layoutScale"/> DIPs per point and <paramref name="pixelScale"/> device pixels per DIP: the
    /// full resolution, unless the page is too big for one bitmap and is <paramref name="tiled"/>. Free of XAML, so
    /// <c>StartupRender</c> can work it out before XAML has started.
    /// </summary>
    public static double BaseScaleFor(Size size, double layoutScale, double pixelScale, out bool tiled)
    {
        double pxPerPoint = layoutScale * pixelScale;
        double pw = size.Width * pixelScale, ph = size.Height * pixelScale;
        double area = pw * ph, side = Math.Max(pw, ph);
        // Very long, thin pages stay under the pixel budget but can exceed the GPU's texture size.
        tiled = area > MaxFullPagePixels || side > MaxBitmapSide;
        return tiled ? pxPerPoint * Math.Min(Math.Sqrt(LowResPixels / area), MaxBitmapSide / side) : pxPerPoint;
    }
}

/// <summary>
/// Night mode's colors: what PDFium draws is mapped from white to a dark grey and black to a light grey, which is easier
/// on the eyes than a pure inversion. Anything drawn over a page in night mode has to change the same way to match it.
/// </summary>
public static class NightMode
{
    /// <summary>What white becomes.</summary>
    public const byte Dark = 30;

    /// <summary>What black becomes.</summary>
    public const byte Light = 225;

    /// <summary>The color of a blank page.</summary>
    public static Color Paper => Color.FromArgb(255, Dark, Dark, Dark);

    /// <summary>What one color channel shows as.</summary>
    public static byte Map(byte value) => (byte)(Light - value * (Light - Dark) / 255);

    /// <summary>What <paramref name="color"/> shows as; its alpha stays.</summary>
    public static Color Map(Color color) => Color.FromArgb(color.A, Map(color.R), Map(color.G), Map(color.B));
}
