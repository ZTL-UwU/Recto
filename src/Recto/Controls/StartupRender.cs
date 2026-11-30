using Recto.Pdf;
using Recto.Services;
using Windows.Foundation;

namespace Recto.Controls;

/// <summary>
/// Gets the first page of a document opened at startup ready while the window is still being made: it renders the page
/// at the scale the window's <see cref="DocumentView"/> will most likely want (see <see cref="PdfDocument.RenderAhead"/>),
/// working that out from the size the view had last time (<see cref="Preferences.LastView"/>). Runs before XAML has
/// started, so it touches none of it.
/// </summary>
internal static class StartupRender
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
        if (prefs.LastView is not { Width: > 0, Height: > 0, RasterizationScale: > 0 } last) return null;
        // Spreads aren't worked out here.
        if (entry?.Dual ?? prefs.Dual) return null;
        // The window opens at the size it last closed at, so the view gets the same room, less what the sidebar takes.
        double width = last.Width + last.SidebarWidth - (prefs.SidebarOpen ? SidebarLayout.Width(document.PageSizes, rotation) : 0);
        if (width <= 0) return null;

        // As DocumentView lays the pages out (Relayout), and its zoom modes fit them (FitWidthZoom, FitPageZoom).
        Size Layout(Size s) => rotation is 90 or 270
            ? new Size(s.Height * DocumentView.BaseScale, s.Width * DocumentView.BaseScale)
            : new Size(s.Width * DocumentView.BaseScale, s.Height * DocumentView.BaseScale);
        double content = Math.Ceiling(DocumentView.PageMargin * 2 + document.PageSizes.Max(s => Layout(s).Width));
        double fitWidth = Math.Clamp(width / content, DocumentView.MinZoom, DocumentView.MaxZoom);
        double zoom = (entry?.ZoomMode ?? ZoomMode.FitWidth) switch
        {
            ZoomMode.FitWidth => fitWidth,
            ZoomMode.FitPage => Math.Clamp(Math.Min(fitWidth, last.Height / (Layout(document.PageSizes[page]).Height + DocumentView.PageTopMargin * 2)),
                DocumentView.MinZoom, DocumentView.MaxZoom),
            _ => Math.Clamp(entry!.Zoom, DocumentView.MinZoom, DocumentView.MaxZoom),
        };
        double scale = DocumentView.BaseScale * zoom * last.RasterizationScale;
        // A page this big is tiled, and the view renders a bitmap of it at a lower scale, under the tiles.
        var size = Layout(document.PageSizes[page]);
        double w = size.Width / DocumentView.BaseScale * scale, h = size.Height / DocumentView.BaseScale * scale;
        if (w * h > PageView.MaxFullPagePixels || Math.Max(w, h) > PageView.MaxBitmapSide) return null;
        return scale;
    }
}
