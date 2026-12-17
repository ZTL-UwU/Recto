using System.Runtime.InteropServices;

namespace Recto.Pdf;

// Version 1 of fpdf_formfill.h. Leave OutputSelectedRect null so PDFium paints the selection
// itself. No JavaScript, document actions or external navigation from form controls.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FPDF_FORMFILLINFO
{
    public int Version;
    public IntPtr Release;
    public delegate* unmanaged<FPDF_FORMFILLINFO*, IntPtr, double, double, double, double, void> Invalidate;
    public IntPtr OutputSelectedRect;
    public delegate* unmanaged<FPDF_FORMFILLINFO*, int, void> SetCursor;
    public delegate* unmanaged<FPDF_FORMFILLINFO*, int, delegate* unmanaged<int, void>, int> SetTimer;
    public delegate* unmanaged<FPDF_FORMFILLINFO*, int, void> KillTimer;
    public IntPtr GetLocalTime;
    public delegate* unmanaged<FPDF_FORMFILLINFO*, void> OnChange;
    public delegate* unmanaged<FPDF_FORMFILLINFO*, IntPtr, int, IntPtr> GetPage;
    public IntPtr GetCurrentPage, GetRotation, ExecuteNamedAction, SetTextFieldFocus, DoURIAction, DoGoToAction, JsPlatform;

    // Embedder data after the last v1 member. Lives until ExitFormFillEnvironment returns.
    public IntPtr Owner;
    public int Cursor;
    public int Changed;
}

internal static unsafe partial class Native
{
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormFieldType(IntPtr form, IntPtr annot);
    [LibraryImport(Lib)] public static partial int FPDFAnnot_GetFormFieldFlags(IntPtr form, IntPtr annot);
    [LibraryImport(Lib)] public static partial int FORM_OnMouseMove(IntPtr form, IntPtr page, int flags, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnMouseWheel(IntPtr form, IntPtr page, int flags, FS_POINTF* at, int dx, int dy);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonDown(IntPtr form, IntPtr page, int flags, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonDoubleClick(IntPtr form, IntPtr page, int flags, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnLButtonUp(IntPtr form, IntPtr page, int flags, double x, double y);
    [LibraryImport(Lib)] public static partial int FORM_OnKeyDown(IntPtr form, IntPtr page, int key, int flags);
    [LibraryImport(Lib)] public static partial int FORM_OnKeyUp(IntPtr form, IntPtr page, int key, int flags);
    [LibraryImport(Lib)] public static partial int FORM_OnChar(IntPtr form, IntPtr page, int character, int flags);
    [LibraryImport(Lib)] public static partial uint FORM_GetSelectedText(IntPtr form, IntPtr page, void* buffer, uint length);
    [LibraryImport(Lib)] public static partial void FORM_ReplaceSelection(IntPtr form, IntPtr page, char* text);
    [LibraryImport(Lib)] public static partial int FORM_GetFocusedAnnot(IntPtr form, int* pageIndex, IntPtr* annot);
    [LibraryImport(Lib)] public static partial int FORM_ForceToKillFocus(IntPtr form);
}
