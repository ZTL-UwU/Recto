using System.Runtime.InteropServices;
using Recto.Pdf;
using Recto.Thumbnails;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace Recto.Tools.Pdfium;

/// <summary>
/// What Recto asks of PDFium for a document, in named steps, through the app's own PDF code (<see cref="PdfDocument"/>)
/// and thumbnail handler (<see cref="PdfThumbnail"/>): the calls and flags they make are the ones that get trained
/// and timed. Runs with whichever pdfium.dll is next to this tool; build it with -p:RectoPdfiumDll to pick one.
/// </summary>
internal static partial class Workload
{
    /// <summary>The steps, in the order they run. <c>open</c> comes first and opens the document the others use.</summary>
    public static readonly (string Name, Func<Session, Task> Run)[] Steps =
    [
        ("open", OpenAsync),
        ("view", ViewAsync),
        ("zoom", ZoomAsync),
        ("thumbnails", ThumbnailsAsync),
        ("rotated", RotatedAsync),
        ("text", TextAsync),
        ("search", SearchAsync),
        ("print", PrintAsync),
        ("edit+save", EditAndSaveAsync),
        ("shell-thumbnail", ShellThumbnailAsync),
    ];

    /// <summary>One document's run through the steps.</summary>
    internal sealed class Session(string path, string tempFolder) : IDisposable
    {
        public string Path { get; } = path;
        public string TempFolder { get; } = tempFolder;
        private PdfDocument? _document;

        public PdfDocument Document
        {
            get => _document ?? throw new InvalidOperationException("The open step hasn't run.");
            set => _document = value;
        }

        public void Dispose()
        {
            _document?.Dispose();
            _document = null;
        }
    }

    /// <summary>Pages the viewer shows first: the start of the document, as it opens there.</summary>
    private static int Shown(Session s, int most) => Math.Min(most, s.Document.PageCount);

    private static async Task OpenAsync(Session s)
    {
        s.Document = await PdfDocument.OpenAsync(s.Path);
        await s.Document.GetOutlineAsync();
    }

    /// <summary>Scrolling through the first pages at 150%: each page's bitmap, then its text, links and annotations.</summary>
    private static async Task ViewAsync(Session s)
    {
        for (int i = 0; i < Shown(s, 8); i++)
        {
            await RenderAsync(s, i, 1.5, 0);
            await s.Document.GetPageTextAsync(i, WorkPriority.Visible);
        }
    }

    /// <summary>Zoomed in to 400% on page 1: the 512-pixel tiles of the middle of the page.</summary>
    private static async Task ZoomAsync(Session s)
    {
        const double Scale = 4;
        var size = s.Document.PageSizes[0];
        int width = (int)Math.Round(size.Width * Scale), height = (int)Math.Round(size.Height * Scale);
        int left = Math.Max(0, width / 2 - 1024), top = Math.Max(0, height / 2 - 1024);
        for (int y = top; y < Math.Min(height, top + 2048); y += 512)
        {
            for (int x = left; x < Math.Min(width, left + 2048); x += 512)
                await RenderAsync(s, 0, Scale, 0, new RectInt32(x, y, Math.Min(512, width - x), Math.Min(512, height - y)));
        }
    }

    /// <summary>The sidebar's page thumbnails, about 150 pixels tall.</summary>
    private static async Task ThumbnailsAsync(Session s)
    {
        for (int i = 0; i < Shown(s, 40); i++)
            await RenderAsync(s, i, 150 / Math.Max(1, s.Document.PageSizes[i].Height), 0, priority: WorkPriority.Background);
    }

    /// <summary>Page 1 turned a quarter, and in dark mode.</summary>
    private static async Task RotatedAsync(Session s)
    {
        await RenderAsync(s, 0, 1.5, 90);
        await RenderAsync(s, 0, 1.5, 0, invert: true);
    }

    /// <summary>Every page's text read ahead of a search, the way Find reads it in the background.</summary>
    private static Task TextAsync(Session s) => s.Document.ReadSearchTextAsync(CancellationToken.None);

    private static async Task SearchAsync(Session s)
    {
        foreach (var query in new[] { "the", "page 1" })
        {
            await foreach (var _ in s.Document.Search(query, SearchOptions.AnyQuote, CancellationToken.None).ReadAllAsync()) { }
        }
    }

    private static Task PrintAsync(Session s) => PrintAsync(s, 300);

    /// <summary>The first pages printed at <paramref name="dpi"/>: as vector output through GDI, and in grey as images.</summary>
    public static async Task PrintAsync(Session s, int dpi)
    {
        for (int i = 0; i < Shown(s, 2); i++)
        {
            int index = i;
            await PdfWorker.Run(() => Gdi.Print(s.Document, index, dpi, asImage: false, grayscale: false));
        }
        await PdfWorker.Run(() => Gdi.Print(s.Document, 0, dpi, asImage: true, grayscale: true));
    }

    /// <summary>Highlights, a note, a drawing and a text box on page 1, then an incremental save.</summary>
    private static async Task EditAndSaveAsync(Session s)
    {
        var d = s.Document;
        var size = d.PageSizes[0];
        var yellow = Color.FromArgb(255, 255, 221, 51);
        for (int i = 0; i < 4; i++)
            await d.AddHighlightAsync(0, [new Rect(size.Width * 0.1, size.Height * (0.2 + i * 0.05), size.Width * 0.5, 12)], yellow);
        await d.AddNoteAsync(0, new Point(size.Width * 0.7, size.Height * 0.2), yellow, "A note");
        var stroke = Enumerable.Range(0, 40).Select(k => new Point(size.Width * 0.2 + k * 6, size.Height * 0.6 + Math.Sin(k / 3.0) * 20)).ToArray();
        await d.AddInkAsync(0, new InkDrawing([stroke], Color.FromArgb(255, 30, 80, 200), 2));
        await d.AddFreeTextAsync(0, new FreeText(new Rect(size.Width * 0.5, size.Height * 0.7, 180, 40), "A text box", Color.FromArgb(255, 200, 30, 30), 12));
        await d.GetAllAnnotationsAsync(CancellationToken.None);
        await d.SaveAsync(System.IO.Path.Combine(s.TempFolder, "saved.pdf"));
        // A page with new annotations, drawn again.
        await RenderAsync(s, 0, 1.5, 0);
    }

    /// <summary>File Explorer's 256-pixel thumbnail, from the handler reading the file in blocks.</summary>
    private static Task ShellThumbnailAsync(Session s)
    {
        byte[] bytes = File.ReadAllBytes(s.Path);
        nint bitmap = PdfThumbnail.Render(new ByteStream(bytes), 256);
        if (bitmap != 0) Win32.DeleteObject(bitmap);
        return Task.CompletedTask;
    }

    /// <summary>Renders a whole page, or <paramref name="region"/> of it, at <paramref name="scale"/> pixels per point.</summary>
    public static async Task RenderAsync(Session s, int index, double scale, int rotation, RectInt32? region = null, bool invert = false,
        WorkPriority priority = WorkPriority.Visible, CancellationToken token = default)
    {
        var size = s.Document.PageSizes[index];
        bool turned = rotation % 180 != 0;
        int width = Math.Max(1, (int)Math.Round((turned ? size.Height : size.Width) * scale));
        int height = Math.Max(1, (int)Math.Round((turned ? size.Width : size.Height) * scale));
        using var pixels = await s.Document.RenderAsync(index, scale, rotation, region ?? new RectInt32(0, 0, width, height), invert, priority, token);
    }

    /// <summary>An in-memory IStream, called directly rather than through COM.</summary>
    private sealed unsafe class ByteStream(byte[] data) : IStream
    {
        private long _position;

        public int Read(byte* buffer, uint count, uint* read)
        {
            int n = (int)Math.Clamp(data.Length - _position, 0, count);
            data.AsSpan((int)_position, n).CopyTo(new Span<byte>(buffer, n));
            _position += n;
            if (read != null) *read = (uint)n;
            return n == count ? HResult.S_OK : HResult.S_FALSE;
        }

        public int Write(byte* buffer, uint count, uint* written) => HResult.E_FAIL;

        public int Seek(long offset, int origin, ulong* position)
        {
            _position = origin == Win32.STREAM_SEEK_END ? data.Length + offset : origin == Win32.STREAM_SEEK_SET ? offset : _position + offset;
            if (position != null) *position = (ulong)_position;
            return HResult.S_OK;
        }
    }

    /// <summary>A page drawn onto a GDI memory bitmap, the way <see cref="PdfDocument.DrawToDevice"/> draws onto a printer.</summary>
    private static unsafe partial class Gdi
    {
        public static void Print(PdfDocument document, int index, int dpi, bool asImage, bool grayscale)
        {
            // Fitted onto a sheet of US Letter, as printing does.
            var size = document.PageSizes[index];
            double fit = Math.Min(8.5 * 72 / size.Width, 11 * 72 / size.Height);
            int width = Math.Max(1, (int)Math.Round(size.Width * fit * dpi / 72)), height = Math.Max(1, (int)Math.Round(size.Height * fit * dpi / 72));
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            var info = new BITMAPINFO { Size = sizeof(BITMAPINFO), Width = width, Height = -height, Planes = 1, BitCount = 32 };
            IntPtr bitmap = CreateDIBSection(dc, &info, 0, out void* bits, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero)
            {
                DeleteDC(dc);
                return;
            }
            IntPtr old = SelectObject(dc, bitmap);
            try
            {
                new Span<uint>(bits, width * height).Fill(0xFFFFFFFF);
                var bounds = new RectInt32(0, 0, width, height);
                document.DrawToDevice(dc, index, bounds, 0, bounds, dpi, annotations: true, grayscale, asImage);
                GdiFlush();
            }
            finally
            {
                SelectObject(dc, old);
                DeleteObject(bitmap);
                DeleteDC(dc);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public int Size;
            public int Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        }

        [LibraryImport("gdi32")] private static partial IntPtr CreateCompatibleDC(IntPtr dc);
        [LibraryImport("gdi32")] private static partial IntPtr CreateDIBSection(IntPtr dc, BITMAPINFO* info, uint usage, out void* bits, IntPtr section, uint offset);
        [LibraryImport("gdi32")] private static partial IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteObject(IntPtr obj);
        [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool DeleteDC(IntPtr dc);
        [LibraryImport("gdi32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GdiFlush();
    }
}
