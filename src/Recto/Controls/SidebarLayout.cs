using Recto.Pdf;
using Windows.Foundation;

namespace Recto.Controls;

/// <summary>
/// The sizes of the sidebar's page thumbnails, and the width of the sidebar that fits them. Touches no XAML, so
/// <see cref="StartupRender"/> can work out the sidebar's width before XAML starts.
/// </summary>
internal static class SidebarLayout
{
    public const double ThumbnailWidth = 128;

    /// <summary>
    /// One scale for every page, so mixed page sizes keep their proportions: portrait pages would
    /// be <see cref="ThumbnailWidth"/> * 0.82 wide and landscape ones <see cref="ThumbnailWidth"/>,
    /// and whichever page needs the smallest scale for that sets it for all.
    /// </summary>
    public static (double Width, double Height)[] ThumbnailSizes(IReadOnlyList<Size> sizes, int rotation)
    {
        if (sizes.Count == 0) return [];
        var pages = sizes.Select(s => s.Turned(rotation)).Select(s => (W: s.Width, H: s.Height)).ToArray();
        double scale = pages.Min(p => (p.W >= p.H ? ThumbnailWidth : ThumbnailWidth * 0.82) / p.W);
        return pages.Select(p =>
        {
            // One giant page shouldn't shrink the rest to specks.
            double k = Math.Max(scale, ThumbnailWidth * 0.25 / Math.Max(p.W, p.H));
            // Extremely long or thin pages get a cropped thumbnail rather than a giant bitmap.
            return (Math.Max(4, Math.Round(p.W * k)), Math.Clamp(Math.Round(p.H * k), 4, ThumbnailWidth * 3));
        }).ToArray();
    }

    /// <summary>
    /// The width chosen by dragging the sidebar's edge, or by default just wide enough for the thumbnails of pages
    /// <paramref name="sizes"/> (none: on the start page) turned by <paramref name="rotation"/>.
    /// </summary>
    public static double Width(IReadOnlyList<Size>? sizes, int rotation)
    {
        if (Services.AppState.Preferences.SidebarWidthOverride is { } width) return Math.Clamp(width, 150, 520);
        double thumbnail;
        if (sizes is { Count: > 0 })
        {
            double scale = double.MaxValue;
            for (int i = 0; i < sizes.Count; i++)
            {
                var s = sizes[i].Turned(rotation);
                double sScale = (s.Width >= s.Height ? ThumbnailWidth : ThumbnailWidth * 0.82) / s.Width;
                if (sScale < scale) scale = sScale;
            }
            thumbnail = 4;
            for (int i = 0; i < sizes.Count; i++)
            {
                var s = sizes[i].Turned(rotation);
                double k = Math.Max(scale, ThumbnailWidth * 0.25 / Math.Max(s.Width, s.Height));
                double w = Math.Max(4, Math.Round(s.Width * k));
                if (w > thumbnail) thumbnail = w;
            }
        }
        else
        {
            thumbnail = ThumbnailWidth * 0.82;
        }
        // Item padding (10 on each side) plus a roomy gutter on each side of the list.
        return Math.Clamp(thumbnail + 20 + 2 * 28, 150, 520);
    }
}
