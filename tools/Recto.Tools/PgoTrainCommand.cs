using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Recto.Tools.Bench;

namespace Recto.Tools;

/// <summary>
/// Exercises an instrumented <c>pdfium.dll</c> across Recto's workload (open, rendering, zoomed tiles, thumbnails,
/// 300 DPI print rasterization, per-character text boxes, 1,000-page search indexing, outline traversal, annotation
/// edits and incremental save) so LLVM can emit a representative PGO profile.
/// </summary>
internal static partial class PgoTrainCommand
{
    public static async Task RunAsync(Options options)
    {
        string dllPath = options.String("dll") ?? throw new ToolException("pgo-train needs --dll <path-to-pdfium.dll>.");
        dllPath = Path.GetFullPath(dllPath);
        if (!File.Exists(dllPath)) throw new ToolException($"Can't find {dllPath}.");

        var docs = await Documents.PrepareAsync();
        string shortPath = docs.First(d => d.Id == "short").Path;
        string heavyPath = docs.First(d => d.Id == "heavy").Path;
        byte[] shortBytes = await File.ReadAllBytesAsync(shortPath);
        byte[] heavyBytes = await File.ReadAllBytesAsync(heavyPath);

        Runner.Execute(dllPath, shortBytes, heavyBytes);
    }

    private static unsafe partial class Runner
    {
    private const string Lib = "pdfium";
    private const int FPDF_ANNOT = 0x01;
    private const int FPDF_PRINTING = 0x800;
    private const int FPDFBitmap_BGRA = 4;
    private const uint FPDF_INCREMENTAL = 1;
    private const int FPDF_ANNOT_TEXT = 1;
    private const int FPDF_ANNOT_FREETEXT = 3;
    private const int FPDF_ANNOT_HIGHLIGHT = 9;
    private const int FPDF_ANNOT_INK = 15;
    private const int FPDFANNOT_COLORTYPE_Color = 0;

    [StructLayout(LayoutKind.Sequential)] private struct FS_RECTF { public float Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct FS_POINTF { public float X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct FS_SIZEF { public float Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct FS_QUADPOINTSF { public float X1, Y1, X2, Y2, X3, Y3, X4, Y4; }
    [StructLayout(LayoutKind.Sequential)] private struct FPDF_LIBRARY_CONFIG { public int Version; public IntPtr UserFontPaths, Isolate; public uint V8EmbedderSlot; public IntPtr Platform; public int RendererType; }
    [StructLayout(LayoutKind.Sequential)] private struct FPDF_FILEWRITE { public int Version; public delegate* unmanaged<FPDF_FILEWRITE*, void*, uint, int> WriteBlock; }

    [LibraryImport(Lib)] private static partial void FPDF_InitLibraryWithConfig(FPDF_LIBRARY_CONFIG* config);
    [LibraryImport(Lib)] private static partial void FPDF_DestroyLibrary();
    [LibraryImport(Lib)] private static partial IntPtr FPDF_LoadMemDocument64(void* data, nuint size, byte* password);
    [LibraryImport(Lib)] private static partial void FPDF_CloseDocument(IntPtr document);
    [LibraryImport(Lib)] private static partial int FPDF_GetPageCount(IntPtr document);
    [LibraryImport(Lib)] private static partial int FPDF_GetPageSizeByIndexF(IntPtr document, int index, FS_SIZEF* size);
    [LibraryImport(Lib)] private static partial uint FPDF_GetPageLabel(IntPtr document, int index, void* buffer, uint buflen);
    [LibraryImport(Lib)] private static partial IntPtr FPDF_LoadPage(IntPtr document, int index);
    [LibraryImport(Lib)] private static partial void FPDF_ClosePage(IntPtr page);
    [LibraryImport(Lib)] private static partial float FPDF_GetPageWidthF(IntPtr page);
    [LibraryImport(Lib)] private static partial float FPDF_GetPageHeightF(IntPtr page);
    [LibraryImport(Lib)] private static partial IntPtr FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride);
    [LibraryImport(Lib)] private static partial int FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, uint color);
    [LibraryImport(Lib)] private static partial void FPDFBitmap_Destroy(IntPtr bitmap);
    [LibraryImport(Lib)] private static partial void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [LibraryImport(Lib)] private static partial IntPtr FPDFDOC_InitFormFillEnvironment(IntPtr document, void* formInfo);
    [LibraryImport(Lib)] private static partial void FPDFDOC_ExitFormFillEnvironment(IntPtr form);
    [LibraryImport(Lib)] private static partial void FORM_OnAfterLoadPage(IntPtr page, IntPtr form);
    [LibraryImport(Lib)] private static partial void FORM_OnBeforeClosePage(IntPtr page, IntPtr form);
    [LibraryImport(Lib)] private static partial void FPDF_FFLDraw(IntPtr form, IntPtr bitmap, IntPtr page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);
    [LibraryImport(Lib)] private static partial IntPtr FPDFText_LoadPage(IntPtr page);
    [LibraryImport(Lib)] private static partial void FPDFText_ClosePage(IntPtr textPage);
    [LibraryImport(Lib)] private static partial int FPDFText_CountChars(IntPtr textPage);
    [LibraryImport(Lib)] private static partial uint FPDFText_GetUnicode(IntPtr textPage, int index);
    [LibraryImport(Lib)] private static partial int FPDFText_GetLooseCharBox(IntPtr textPage, int index, FS_RECTF* rect);
    [LibraryImport(Lib)] private static partial IntPtr FPDFBookmark_GetFirstChild(IntPtr document, IntPtr bookmark);
    [LibraryImport(Lib)] private static partial IntPtr FPDFBookmark_GetNextSibling(IntPtr document, IntPtr bookmark);
    [LibraryImport(Lib)] private static partial uint FPDFBookmark_GetTitle(IntPtr bookmark, void* buffer, uint buflen);
    [LibraryImport(Lib)] private static partial IntPtr FPDFBookmark_GetDest(IntPtr document, IntPtr bookmark);
    [LibraryImport(Lib)] private static partial int FPDFDest_GetDestPageIndex(IntPtr document, IntPtr dest);
    [LibraryImport(Lib)] private static partial IntPtr FPDFPage_CreateAnnot(IntPtr page, int subtype);
    [LibraryImport(Lib)] private static partial int FPDFPage_GetAnnotCount(IntPtr page);
    [LibraryImport(Lib)] private static partial int FPDFPage_RemoveAnnot(IntPtr page, int index);
    [LibraryImport(Lib)] private static partial void FPDFPage_CloseAnnot(IntPtr annot);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_SetRect(IntPtr annot, FS_RECTF* rect);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_SetColor(IntPtr annot, int type, uint r, uint g, uint b, uint a);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_SetStringValue(IntPtr annot, byte* key, char* value);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_AppendAttachmentPoints(IntPtr annot, FS_QUADPOINTSF* quad);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_SetFlags(IntPtr annot, int flags);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_AddInkStroke(IntPtr annot, FS_POINTF* points, nuint count);
    [LibraryImport(Lib)] private static partial int FPDFAnnot_SetBorder(IntPtr annot, float rx, float ry, float width);
    [LibraryImport(Lib)] private static partial int FPDF_SaveAsCopy(IntPtr document, FPDF_FILEWRITE* fileWrite, uint flags);

    [ThreadStatic] private static Stream? _saveStream;

    [UnmanagedCallersOnly]
    private static int WriteBlock(FPDF_FILEWRITE* self, void* data, uint size)
    {
        try { _saveStream!.Write(new ReadOnlySpan<byte>(data, (int)size)); return 1; }
        catch { return 0; }
    }

    public static void Execute(string dllPath, byte[] shortBytes, byte[] heavyBytes)
    {
        IntPtr libHandle = NativeLibrary.Load(dllPath);
        NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) => name == Lib ? libHandle : IntPtr.Zero);

        var config = new FPDF_LIBRARY_CONFIG { Version = 2 };
        FPDF_InitLibraryWithConfig(&config);

        var sw = Stopwatch.StartNew();
        IntPtr pixels = Marshal.AllocHGlobal(2600 * 3400 * 4);
        try
        {
            Console.WriteLine($"Training PGO profile with {dllPath}...");

            // 1. Short document: open, render at multiple zooms, text, annotations, incremental save.
            TrainDocument(shortBytes, doc =>
            {
                int count = FPDF_GetPageCount(doc);
                void* fi = NativeMemory.AllocZeroed(512);
                *(int*)fi = 1;
                IntPtr form = FPDFDOC_InitFormFillEnvironment(doc, fi);
                try
                {
                    for (int rep = 0; rep < 6; rep++)
                    {
                        for (int p = 0; p < count; p++)
                        {
                            RenderPage(doc, form, p, 1.0, pixels);
                            RenderPage(doc, form, p, 1.5, pixels);
                            RenderPage(doc, form, p, 2.0, pixels);
                        }
                    }
                    TrainAnnotationsAndSave(doc);
                }
                finally
                {
                    if (form != IntPtr.Zero) FPDFDOC_ExitFormFillEnvironment(form);
                    NativeMemory.Free(fi);
                }
            });

            // 2. Heavy 1,000-page document: sizes/labels, map renders, 400% tiles, scrolling, thumbnails, 300 DPI print, text & search.
            TrainDocument(heavyBytes, doc =>
            {
                int count = FPDF_GetPageCount(doc);
                for (int i = 0; i < count; i++)
                {
                    FS_SIZEF s;
                    FPDF_GetPageSizeByIndexF(doc, i, &s);
                    FPDF_GetPageLabel(doc, i, null, 0);
                }
                WalkOutline(doc, IntPtr.Zero);

                void* fi = NativeMemory.AllocZeroed(512);
                *(int*)fi = 1;
                IntPtr form = FPDFDOC_InitFormFillEnvironment(doc, fi);
                try
                {
                    // Map page: 100%, 200%, 256px thumbnail, and 4x4 400% zoomed tiles.
                    for (int rep = 0; rep < 3; rep++)
                    {
                        RenderPage(doc, form, 0, 1.0, pixels);
                        RenderPage(doc, form, 0, 2.0, pixels);
                        RenderPage(doc, form, 0, 256.0 / 792.0, pixels);
                    }
                    IntPtr mapPage = FPDF_LoadPage(doc, 0);
                    if (form != IntPtr.Zero) FORM_OnAfterLoadPage(mapPage, form);
                    try
                    {
                        for (int r = 0; r < 4; r++)
                        {
                            for (int c = 0; c < 4; c++)
                                RenderTile(mapPage, form, 4.0, 200 + c * 512, 200 + r * 512, 512, 512, pixels);
                        }
                    }
                    finally
                    {
                        if (form != IntPtr.Zero) FORM_OnBeforeClosePage(mapPage, form);
                        FPDF_ClosePage(mapPage);
                    }

                    // Scrolling + thumbnails across 24 photo/chart pages + 300 DPI print rasterization.
                    for (int p = 1; p <= 24 && p < count; p++)
                    {
                        RenderPage(doc, form, p, 1.0, pixels);
                        RenderPage(doc, form, p, 256.0 / 792.0, pixels);
                    }
                    for (int rep = 0; rep < 3; rep++)
                    {
                        RenderPage(doc, form, 2, 300.0 / 72.0, pixels, FPDF_ANNOT | FPDF_PRINTING);
                    }
                }
                finally
                {
                    if (form != IntPtr.Zero) FPDFDOC_ExitFormFillEnvironment(form);
                    NativeMemory.Free(fi);
                }

                // Per-character bounding boxes on 30 pages, then full 1,000-page search text extraction.
                long chars = 0;
                for (int p = 0; p < count; p++)
                {
                    IntPtr pg = FPDF_LoadPage(doc, p);
                    IntPtr tp = FPDFText_LoadPage(pg);
                    int n = Math.Max(0, FPDFText_CountChars(tp));
                    bool readBoxes = p < 30;
                    for (int i = 0; i < n; i++)
                    {
                        uint cp = FPDFText_GetUnicode(tp, i);
                        if (readBoxes)
                        {
                            FS_RECTF r;
                            FPDFText_GetLooseCharBox(tp, i, &r);
                        }
                        if (cp > 0) chars++;
                    }
                    FPDFText_ClosePage(tp);
                    FPDF_ClosePage(pg);
                }
                Console.WriteLine($"PGO training complete in {sw.Elapsed.TotalSeconds:F1}s ({count} pages, {chars:N0} chars).");
            });
        }
        finally
        {
            Marshal.FreeHGlobal(pixels);
            FPDF_DestroyLibrary();
        }
    }

    private static void TrainDocument(byte[] bytes, Action<IntPtr> work)
    {
        void* buf = NativeMemory.Alloc((nuint)bytes.Length);
        try
        {
            bytes.CopyTo(new Span<byte>(buf, bytes.Length));
            IntPtr doc = FPDF_LoadMemDocument64(buf, (nuint)bytes.Length, null);
            if (doc == IntPtr.Zero) throw new ToolException("Instrumented pdfium.dll failed to open training document.");
            try { work(doc); }
            finally { FPDF_CloseDocument(doc); }
        }
        finally
        {
            NativeMemory.Free(buf);
        }
    }

    private static void RenderPage(IntPtr doc, IntPtr form, int index, double scale, IntPtr pixels, int flags = FPDF_ANNOT)
    {
        IntPtr page = FPDF_LoadPage(doc, index);
        if (form != IntPtr.Zero) FORM_OnAfterLoadPage(page, form);
        try
        {
            int w = Math.Max(1, (int)Math.Round(FPDF_GetPageWidthF(page) * scale));
            int h = Math.Max(1, (int)Math.Round(FPDF_GetPageHeightF(page) * scale));
            IntPtr bmp = FPDFBitmap_CreateEx(w, h, FPDFBitmap_BGRA, (void*)pixels, w * 4);
            FPDFBitmap_FillRect(bmp, 0, 0, w, h, 0xFFFFFFFF);
            FPDF_RenderPageBitmap(bmp, page, 0, 0, w, h, 0, flags);
            if (form != IntPtr.Zero) FPDF_FFLDraw(form, bmp, page, 0, 0, w, h, 0, flags);
            FPDFBitmap_Destroy(bmp);
        }
        finally
        {
            if (form != IntPtr.Zero) FORM_OnBeforeClosePage(page, form);
            FPDF_ClosePage(page);
        }
    }

    private static void RenderTile(IntPtr page, IntPtr form, double scale, int x, int y, int tw, int th, IntPtr pixels)
    {
        int sizeX = (int)Math.Round(FPDF_GetPageWidthF(page) * scale);
        int sizeY = (int)Math.Round(FPDF_GetPageHeightF(page) * scale);
        IntPtr bmp = FPDFBitmap_CreateEx(tw, th, FPDFBitmap_BGRA, (void*)pixels, tw * 4);
        FPDFBitmap_FillRect(bmp, 0, 0, tw, th, 0xFFFFFFFF);
        FPDF_RenderPageBitmap(bmp, page, -x, -y, sizeX, sizeY, 0, FPDF_ANNOT);
        if (form != IntPtr.Zero) FPDF_FFLDraw(form, bmp, page, -x, -y, sizeX, sizeY, 0, FPDF_ANNOT);
        FPDFBitmap_Destroy(bmp);
    }

    private static void WalkOutline(IntPtr doc, IntPtr parent)
    {
        for (IntPtr bm = FPDFBookmark_GetFirstChild(doc, parent); bm != IntPtr.Zero; bm = FPDFBookmark_GetNextSibling(doc, bm))
        {
            uint len = FPDFBookmark_GetTitle(bm, null, 0);
            if (len > 2 && len < 4096)
            {
                var buf = new byte[len];
                fixed (byte* p = buf) FPDFBookmark_GetTitle(bm, p, len);
            }
            IntPtr dest = FPDFBookmark_GetDest(doc, bm);
            if (dest != IntPtr.Zero) FPDFDest_GetDestPageIndex(doc, dest);
            WalkOutline(doc, bm);
        }
    }

    private static void TrainAnnotationsAndSave(IntPtr doc)
    {
        byte[] keyContents = "Contents\0"u8.ToArray();
        byte[] keyName = "NM\0"u8.ToArray();
        byte[] keyDa = "DA\0"u8.ToArray();
        void SetStr(IntPtr annot, byte[] key, string value)
        {
            fixed (byte* k = key) fixed (char* v = value + "\0") FPDFAnnot_SetStringValue(annot, k, v);
        }

        IntPtr page = FPDF_LoadPage(doc, 0);
        try
        {
            for (int i = 0; i < 8; i++)
            {
                IntPtr a = FPDFPage_CreateAnnot(page, FPDF_ANNOT_HIGHLIGHT);
                FPDFAnnot_SetColor(a, FPDFANNOT_COLORTYPE_Color, 255, 220, 40, 255);
                float y = 200 + i * 20;
                var q = new FS_QUADPOINTSF { X1 = 54, Y1 = y + 12, X2 = 220, Y2 = y + 12, X3 = 54, Y3 = y, X4 = 220, Y4 = y };
                FPDFAnnot_AppendAttachmentPoints(a, &q);
                var r = new FS_RECTF { Left = 54, Bottom = y, Right = 220, Top = y + 12 };
                FPDFAnnot_SetRect(a, &r);
                FPDFAnnot_SetFlags(a, 4);
                SetStr(a, keyName, $"pgo-hl-{i}");
                FPDFPage_CloseAnnot(a);
            }
            for (int i = 0; i < 6; i++)
            {
                IntPtr a = FPDFPage_CreateAnnot(page, FPDF_ANNOT_TEXT);
                var r = new FS_RECTF { Left = 300, Bottom = 200 + i * 24, Right = 320, Top = 220 + i * 24 };
                FPDFAnnot_SetRect(a, &r);
                SetStr(a, keyContents, $"Training note #{i}");
                FPDFPage_CloseAnnot(a);
            }
            var pts = new FS_POINTF[20];
            for (int k = 0; k < 20; k++) pts[k] = new FS_POINTF { X = 100 + k * 8, Y = 400 + MathF.Sin(k) * 10 };
            IntPtr ink = FPDFPage_CreateAnnot(page, FPDF_ANNOT_INK);
            fixed (FS_POINTF* p = pts) FPDFAnnot_AddInkStroke(ink, p, 20);
            var inkRect = new FS_RECTF { Left = 95, Bottom = 385, Right = 265, Top = 415 };
            FPDFAnnot_SetRect(ink, &inkRect);
            FPDFAnnot_SetBorder(ink, 0, 0, 2f);
            FPDFPage_CloseAnnot(ink);

            IntPtr ft = FPDFPage_CreateAnnot(page, FPDF_ANNOT_FREETEXT);
            var ftRect = new FS_RECTF { Left = 350, Bottom = 200, Right = 520, Top = 230 };
            FPDFAnnot_SetRect(ft, &ftRect);
            SetStr(ft, keyDa, "/Helv 11 Tf 0.1 0.1 0.7 rg");
            SetStr(ft, keyContents, "Training text box");
            FPDFPage_CloseAnnot(ft);

            if (FPDFPage_GetAnnotCount(page) > 0) FPDFPage_RemoveAnnot(page, FPDFPage_GetAnnotCount(page) - 1);
        }
        finally
        {
            FPDF_ClosePage(page);
        }

        using var ms = new MemoryStream();
        _saveStream = ms;
        try
        {
            var writer = new FPDF_FILEWRITE { Version = 1, WriteBlock = &WriteBlock };
            if (FPDF_SaveAsCopy(doc, &writer, FPDF_INCREMENTAL) == 0)
                throw new ToolException("Incremental save failed during PGO training.");
        }
        finally
        {
            _saveStream = null;
        }
    }
    }
}
