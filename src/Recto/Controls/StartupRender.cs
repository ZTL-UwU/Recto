using System.Runtime.InteropServices;
using Recto.Pdf;
using Recto.Services;
using Windows.Foundation;

namespace Recto.Controls;

/// <summary>
/// Gets the first page of a document opened at startup ready while the window is still being made: it renders the page
/// at the scale the window's <see cref="DocumentView"/> will most likely want (see <see cref="PdfDocument.RenderAhead"/>),
/// working that out from the size the view had last time (<see cref="Preferences.LastView"/>) or the default window size.
/// Runs before XAML has started, so it touches none of it.
/// </summary>
internal static partial class StartupRender
{
    public static void Start(PdfDocument document)
    {
        var prefs = AppState.Preferences;
        var entry = prefs.RememberRecent ? AppState.Find(document.FilePath) : null;
        // As DocumentView.SetDocument picks them.
        int page = Math.Clamp(entry?.Page ?? 0, 0, document.PageCount - 1);
        int rotation = entry?.Rotation ?? 0;
        if (GuessScale(document, page, rotation, entry, prefs) is { } scale) document.RenderAhead(page, scale, rotation, prefs.Inverted);
        // Loading the page is the part that doesn't depend on the scale: for a heavy page, it's a good share of the work.
        else document.PreloadPage(page);
    }

    /// <summary>
    /// The scale, in device pixels per point, the view will render <paramref name="page"/> at, if the window's
    /// layout is as it was last time; null if it can't tell.
    /// </summary>
    private static double? GuessScale(PdfDocument document, int page, int rotation, RecentDocument? entry, Preferences prefs)
    {
        double width, height, raster;
        if (prefs.LastView is { Width: > 0, Height: > 0, RasterizationScale: > 0 } last)
        {
            // The window opens at the size it last closed at, so the view gets the same room, less what the sidebar takes.
            double sidebar = prefs.SidebarOpen ? SidebarLayout.Width(document.PageSizes, rotation) : 0;
            width = last.Width + last.SidebarWidth - sidebar;
            height = last.Height;
            raster = last.RasterizationScale;
        }
        else if (!prefs.WindowMaximized)
        {
            uint dpi = GetDpiForSystem();
            if (dpi == 0) return null;
            raster = dpi / 96.0;
            int frameX = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            int frameY = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi) + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
            double clientW = ((int)(Math.Max(640, prefs.WindowWidth) * raster) - 2 * frameX) / raster;
            double clientH = ((int)(Math.Max(480, prefs.WindowHeight) * raster) - frameY) / raster;
            double sidebar = prefs.SidebarOpen ? SidebarLayout.Width(document.PageSizes, rotation) : 0;
            // DocumentCard has a 1-DIP left border when the sidebar is open, and sits under the 32-DIP title bar + 1-DIP top border.
            width = clientW - sidebar - (prefs.SidebarOpen ? 1 : 0);
            height = clientH - 33;
        }
        else
        {
            return null;
        }
        if (width <= 0 || height <= 0) return null;

        // As DocumentView lays the pages out (Relayout), and its zoom modes fit them (FitWidthZoom, FitPageZoom).
        Size Layout(Size s)
        {
            var turned = s.Turned(rotation);
            return new Size(turned.Width * DocumentView.BaseScale, turned.Height * DocumentView.BaseScale);
        }
        bool dual = entry?.Dual ?? prefs.Dual;
        double content;
        if (!dual)
        {
            double maxSingle = 0;
            for (int i = 0; i < document.PageSizes.Length; i++)
            {
                double w = Layout(document.PageSizes[i]).Width;
                if (w > maxSingle) maxSingle = w;
            }
            content = Math.Ceiling(DocumentView.PageMargin * 2 + maxSingle);
        }
        else
        {
            bool oddLeft = prefs.OddPagesLeft;
            double maxLeft = 0, maxRight = 0;
            for (int i = 0; i < document.PageSizes.Length; i++)
            {
                double w = Layout(document.PageSizes[i]).Width;
                if (oddLeft ? i % 2 == 0 : i % 2 == 1)
                {
                    if (w > maxLeft) maxLeft = w;
                }
                else if (w > maxRight)
                {
                    maxRight = w;
                }
            }
            content = Math.Ceiling(DocumentView.PageMargin * 2 + maxLeft + DocumentView.PageSpacing + maxRight);
        }
        double fitWidth = Math.Clamp(width / content, DocumentView.MinZoom, DocumentView.MaxZoom);
        // FitPage fits the tallest page of the row, which in two-page view takes the facing page too (DocumentView.RowHeight).
        double rowHeight = Layout(document.PageSizes[page]).Height;
        if (dual)
        {
            int partner = prefs.OddPagesLeft ? page ^ 1 : page == 0 ? -1 : page % 2 == 1 ? page + 1 : page - 1;
            if (partner >= 0 && partner < document.PageSizes.Length) rowHeight = Math.Max(rowHeight, Layout(document.PageSizes[partner]).Height);
        }
        double zoom = (entry?.ZoomMode ?? ZoomMode.FitWidth) switch
        {
            ZoomMode.FitWidth => fitWidth,
            ZoomMode.FitPage => Math.Clamp(Math.Min(fitWidth, height / (rowHeight + DocumentView.PageTopMargin * 2)),
                DocumentView.MinZoom, DocumentView.MaxZoom),
            _ => Math.Clamp(entry!.Zoom, DocumentView.MinZoom, DocumentView.MaxZoom),
        };
        // A page this big is tiled, and the view renders a bitmap of it at a lower scale, under the tiles.
        double scale = PageGeometry.BaseScaleFor(Layout(document.PageSizes[page]), DocumentView.BaseScale, zoom * raster, out bool tiled);
        return tiled ? null : scale;
    }

    private const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;

    [LibraryImport("user32.dll")] private static partial uint GetDpiForSystem();
    [LibraryImport("user32.dll")] private static partial int GetSystemMetricsForDpi(int index, uint dpi);
}
