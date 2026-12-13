using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using Recto.Pdf;
using Recto.Services;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Imaging;

namespace Recto.Controls;

/// <summary>
/// Gets the first page of a document opened at startup ready while the window is still being made: it renders the page
/// at the scale the window's <see cref="DocumentView"/> will most likely want (see <see cref="PdfDocument.RenderAhead"/>),
/// working that out from the size the view had last time (<see cref="Preferences.LastView"/>) or the default window size.
/// Runs before XAML has started, so it touches none of it; once the window draws its first frame,
/// <see cref="PrepareUpload"/> overlaps copying and uploading the bitmap with document layout.
/// </summary>
internal static partial class StartupRender
{
    internal sealed class ReadyPage(PdfDocument document, int index, double scale, int rotation, bool invert, RectInt32 region,
        Task<(SoftwareBitmapSource Source, SoftwareBitmap Bitmap)?> upload, CancellationTokenSource cts, DispatcherQueue dispatcher)
    {
        public PdfDocument Document { get; } = document;
        public int Index { get; } = index;
        public double Scale { get; } = scale;
        public int Rotation { get; } = rotation;
        public bool Invert { get; } = invert;
        public RectInt32 Region { get; } = region;
        public Task<(SoftwareBitmapSource Source, SoftwareBitmap Bitmap)?> Upload { get; } = upload;
        public CancellationTokenSource Cts { get; } = cts;
        /// <summary>The UI thread <see cref="Upload"/>'s source was made on, which is the only one it can be closed on.</summary>
        public DispatcherQueue Dispatcher { get; } = dispatcher;
    }

    private static readonly Lock Gate = new();
    private static (PdfDocument Document, int Index, int Rotation, bool Invert)? _pending;
    private static ReadyPage? _ready;

    public static void Start(PdfDocument document)
    {
        var prefs = AppState.Preferences;
        var entry = prefs.RememberRecent ? AppState.Find(document.FilePath) : null;
        // As DocumentView.SetDocument picks them.
        int page = Math.Clamp(entry?.Page ?? 0, 0, document.PageCount - 1);
        int rotation = entry?.Rotation ?? 0;
        if (GuessScale(document, page, rotation, entry, prefs) is { } scale)
        {
            document.RenderAhead(page, scale, rotation, prefs.Inverted);
            lock (Gate) _pending = (document, page, rotation, prefs.Inverted);
        }
        // Loading the page is the part that doesn't depend on the scale: for a heavy page, it's a good share of the work.
        else document.PreloadPage(page);
    }

    /// <summary>
    /// Starts copying and uploading the pre-rendered startup page on <paramref name="dispatcher"/> once the window is up,
    /// so <see cref="SoftwareBitmapSource.SetBitmapAsync"/> overlaps with document layout instead of running after it.
    /// </summary>
    public static void PrepareUpload(DispatcherQueue dispatcher)
    {
        (PdfDocument Document, int Index, int Rotation, bool Invert) pending;
        lock (Gate)
        {
            if (_pending is not { } p) return;
            _pending = null;
            pending = p;
        }
        var ahead = pending.Document.TakeRenderAhead(pending.Index, pending.Rotation, pending.Invert);
        if (ahead is null) return;
        var upload = UploadAsync(ahead, dispatcher);
        var ready = new ReadyPage(pending.Document, ahead.Index, ahead.Scale, ahead.Rotation, ahead.Invert, ahead.Region, upload, ahead.Cts, dispatcher);
        ReadyPage? old;
        lock (Gate)
        {
            old = _ready;
            _ready = ready;
        }
        Release(old);
    }

    /// <summary>Takes the pre-uploaded startup page if it matches, for the caller to own.</summary>
    public static ReadyPage? Take(PdfDocument document, int index, int rotation, bool invert)
    {
        lock (Gate)
        {
            if (_ready is not { } ready || ready.Document != document || ready.Index != index || ready.Rotation != rotation || ready.Invert != invert)
                return null;
            _ready = null;
            return ready;
        }
    }

    /// <summary>Cancels and releases any unused startup upload for <paramref name="document"/>.</summary>
    public static void Discard(PdfDocument document)
    {
        ReadyPage? ready = null;
        lock (Gate)
        {
            if (_pending is { } p && p.Document == document) _pending = null;
            if (_ready is { } r && r.Document == document)
            {
                ready = r;
                _ready = null;
            }
        }
        Release(ready);
    }

    private static void Release(ReadyPage? ready)
    {
        if (ready is null) return;
        ready.Cts.Cancel();
        ready.Upload.ContinueWith(t =>
        {
            try
            {
                // A XAML object, so it's closed on its own thread; it closes the bitmap (see PageView.ToSourceAsync).
                if (t.IsCompletedSuccessfully && t.Result is { } pair) ready.Dispatcher.TryEnqueue(() => pair.Source.Dispose());
            }
            finally
            {
                ready.Cts.Dispose();
            }
        }, TaskScheduler.Default);
    }

    private static async Task<(SoftwareBitmapSource Source, SoftwareBitmap Bitmap)?> UploadAsync(PdfDocument.RenderedAhead ahead, DispatcherQueue dispatcher)
    {
        SoftwareBitmap? bitmap = null;
        try
        {
            using var buffer = await ahead.Render.ConfigureAwait(false);
            if (buffer is null || ahead.Cts.IsCancellationRequested) return null;
            bitmap = await PageView.ToSoftwareBitmapAsync(buffer, 0, 0, buffer.Width, buffer.Height, halve: false).ConfigureAwait(false);
            if (ahead.Cts.IsCancellationRequested)
            {
                bitmap.Dispose();
                return null;
            }
            var tcs = new TaskCompletionSource<(SoftwareBitmapSource, SoftwareBitmap)?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var captured = bitmap;
            bitmap = null;
            if (!dispatcher.TryEnqueue(async () =>
            {
                if (ahead.Cts.IsCancellationRequested)
                {
                    captured.Dispose();
                    tcs.TrySetResult(null);
                    return;
                }
                try
                {
                    var source = await PageView.ToSourceAsync(captured);
                    if (ahead.Cts.IsCancellationRequested)
                    {
                        source.Dispose();
                        tcs.TrySetResult(null);
                        return;
                    }
                    tcs.TrySetResult((source, captured));
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or COMException)
                {
                    tcs.TrySetResult(null);
                }
            }))
            {
                captured.Dispose();
                return null;
            }
            return await tcs.Task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidDataException or COMException)
        {
            bitmap?.Dispose();
            return null;
        }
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
