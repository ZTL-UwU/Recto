using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;

namespace Recto.Pdf;

// FPDF_FORMFIELD_* and FWL_EVENTFLAG from fpdf_formfill.h and fpdf_fwlevent.h.
internal enum FieldKind { CheckBox = 2, RadioButton, ComboBox, ListBox, Text }

[Flags]
internal enum FormFlags { None = 0, Shift = 1, Control = 2, Alt = 4, LeftButton = 64 }

internal readonly record struct FormField(int Page, Rect Bounds, FieldKind Kind, int Flags)
{
    public bool Editable => Kind == FieldKind.Text || Kind == FieldKind.ComboBox && (Flags & (1 << 18)) != 0;
    public bool Multiline => Kind == FieldKind.Text && (Flags & (1 << 12)) != 0;
    public bool Password => Kind == FieldKind.Text && (Flags & (1 << 13)) != 0;
}

internal enum FormInput { Down, DoubleClick, Up, Move, Wheel, KeyDown, KeyUp, Text, Copy, Cut }

internal readonly record struct FormResult(FormField? Focus, int Cursor, string? Clipboard);

public sealed unsafe partial class PdfDocument
{
    private IntPtr _form;
    private FPDF_FORMFILLINFO* _formInfo;
    private FormField? _focusedField;
    private Dictionary<int, Rect>? _formDamage;
    private Dictionary<int, Timer>? _formTimers;
    private static int _nextTimerId;
    internal bool HasForms { get; private set; }

    /// <summary>Raised on the PDF worker after an input or timer tick, once per affected page.</summary>
    internal event Action<int, Rect>? FormInvalidated;

    private void InitializeForms()
    {
        _formInfo = (FPDF_FORMFILLINFO*)NativeMemory.AllocZeroed((nuint)sizeof(FPDF_FORMFILLINFO));
        try
        {
            _formInfo->Version = 1;
            _formInfo->Owner = GCHandle.ToIntPtr(GCHandle.Alloc(this));
            _formInfo->Invalidate = &InvalidateForm;
            _formInfo->GetPage = &GetFormPage;
            _formInfo->OnChange = &OnFormChange;
            _formInfo->SetCursor = &SetFormCursor;
            _formInfo->SetTimer = &SetFormTimer;
            _formInfo->KillTimer = &KillFormTimer;
            _form = Native.FPDFDOC_InitFormFillEnvironment(_handle, _formInfo);
            HasForms = _form != IntPtr.Zero;
        }
        finally
        {
            if (_form == IntPtr.Zero) DisposeForms();
        }
    }

    private void DisposeForms()
    {
        if (_formInfo == null) return;
        _formBackground = null;
        if (_form != IntPtr.Zero) Native.FPDFDOC_ExitFormFillEnvironment(_form);
        _form = IntPtr.Zero;
        if (_formTimers is not null)
        {
            foreach (var timer in _formTimers.Values) timer.Dispose();
            _formTimers.Clear();
        }
        if (_formInfo->Owner != IntPtr.Zero) GCHandle.FromIntPtr(_formInfo->Owner).Free();
        NativeMemory.Free(_formInfo);
        _formInfo = null;
    }

    // No exceptions may unwind through PDFium. Callbacks either just store a value or guard
    // all managed work, including looking up the document. Never run UI code on this stack.
    private static PdfDocument Owner(FPDF_FORMFILLINFO* info) => (PdfDocument)GCHandle.FromIntPtr(info->Owner).Target!;

    [UnmanagedCallersOnly]
    private static void SetFormCursor(FPDF_FORMFILLINFO* info, int cursor) => info->Cursor = cursor;

    [UnmanagedCallersOnly]
    private static void OnFormChange(FPDF_FORMFILLINFO* info) => info->Changed = 1;

    [UnmanagedCallersOnly]
    private static IntPtr GetFormPage(FPDF_FORMFILLINFO* info, IntPtr document, int index)
    {
        // A callback mustn't load or evict a page while PDFium is using it.
        try { return Owner(info).TryGetCachedPage(index); }
        catch { return IntPtr.Zero; }
    }

    [UnmanagedCallersOnly]
    private static void InvalidateForm(FPDF_FORMFILLINFO* info, IntPtr page, double left, double top, double right, double bottom)
    {
        try
        {
            var doc = Owner(info);
            if (doc.FormInvalidated is null || doc._disposed) return;
            foreach (var (index, handle) in doc._pages)
            {
                if (handle != page) continue;
                var rect = doc._transforms.TryGetValue(index, out var transform)
                    ? transform.ApplyRect(left, top, right, bottom)
                    : new Rect(new Point(), doc.PageSizes[index]);
                var damage = doc._formDamage ??= [];
                if (damage.TryGetValue(index, out var previous)) rect.Union(previous);
                damage[index] = rect;
                break;
            }
        }
        catch { }
    }

    [UnmanagedCallersOnly]
    private static int SetFormTimer(FPDF_FORMFILLINFO* info, int interval, delegate* unmanaged<int, void> callback)
    {
        // Include allocation of the timer's closure in the exception boundary.
        try { return Owner(info).StartFormTimer(interval, callback); }
        catch { return 0; }
    }

    private int StartFormTimer(int interval, delegate* unmanaged<int, void> callback)
    {
        if (_disposed || callback == null || interval <= 0) return 0;
        // PDFium's timer table is shared across documents. Rearm only after a tick has
        // run on the worker, so a slow page can't build up a queue of obsolete ticks.
        int id = ++_nextTimerId;
        var timers = _formTimers ??= [];
        timers[id] = new Timer(_ => PdfWorker.Run(() =>
        {
            if (_disposed || !timers.TryGetValue(id, out var timer)) return;
            callback(id);
            FlushFormChanges();
            if (timers.ContainsKey(id)) timer.Change(interval, Timeout.Infinite);
        }, postponeTrim: false), null, interval, Timeout.Infinite);
        return id;
    }

    [UnmanagedCallersOnly]
    private static void KillFormTimer(FPDF_FORMFILLINFO* info, int id)
    {
        try
        {
            if (Owner(info)._formTimers?.Remove(id, out var timer) == true) timer.Dispose();
        }
        catch { }
    }

    private void FlushFormChanges()
    {
        if (_formInfo->Changed != 0)
        {
            _formInfo->Changed = 0;
            MarkEdited();
        }
        if (_formDamage is not { Count: > 0 }) return;
        foreach (var (page, rect) in _formDamage) FormInvalidated?.Invoke(page, rect);
        _formDamage.Clear();
    }

    private FormField? ReadField(int index, IntPtr annot, PageTransform transform)
    {
        const int Hidden = 2, NoView = 32, ReadOnly = 1;
        if ((Native.FPDFAnnot_GetFlags(annot) & (Hidden | NoView)) != 0) return null;
        var kind = (FieldKind)Native.FPDFAnnot_GetFormFieldType(_form, annot);
        if (kind is < FieldKind.CheckBox or > FieldKind.Text) return null;
        int flags = Native.FPDFAnnot_GetFormFieldFlags(_form, annot);
        FS_RECTF r;
        if ((flags & ReadOnly) != 0 || Native.FPDFAnnot_GetRect(annot, &r) == 0) return null;
        var bounds = transform.ApplyRect(r.Left, r.Top, r.Right, r.Bottom);
        if (!double.IsFinite(bounds.X + bounds.Y + bounds.Width + bounds.Height) || bounds.Width <= 0 || bounds.Height <= 0) return null;
        return new FormField(index, bounds, kind, flags);
    }

    private FormField? FocusedField()
    {
        int index;
        IntPtr annot;
        if (Native.FORM_GetFocusedAnnot(_form, &index, &annot) == 0 || annot == IntPtr.Zero) return null;
        try
        {
            return (uint)index < (uint)PageCount ? ReadField(index, annot, GetTransform(index)) : null;
        }
        finally
        {
            Native.FPDFPage_CloseAnnot(annot);
        }
    }

    /// <summary>Positions are in display points, as in PageText. All events, including focus
    /// changes, are queued at the same priority as SaveAsync so they arrive in order.</summary>
    internal Task<FormResult> FormInputAsync(int index, FormInput input, Point position = default, FormFlags flags = 0,
        VirtualKey key = 0, string? text = null, int wheel = 0) => PdfWorker.Run(() =>
    {
        if (_disposed || _form == IntPtr.Zero) return default(FormResult);
        IntPtr page = GetPage(index);
        var p = GetTransform(index, page).Invert(position.X, position.Y);
        int modifiers = (int)flags;
        string? clipboard = null;
        _formInfo->Cursor = -1;
        switch (input)
        {
            case FormInput.Down:
                // PDFium creates the widget's editor on mouse enter. A press can arrive
                // without a preceding move, e.g. after the page scrolled under the pointer.
                Native.FORM_OnMouseMove(_form, page, modifiers, p.X, p.Y);
                Native.FORM_OnLButtonDown(_form, page, modifiers, p.X, p.Y);
                break;
            case FormInput.DoubleClick:
                Native.FORM_OnLButtonDoubleClick(_form, page, modifiers, p.X, p.Y);
                break;
            case FormInput.Up:
                Native.FORM_OnLButtonUp(_form, page, modifiers, p.X, p.Y);
                break;
            case FormInput.Move:
                Native.FORM_OnMouseMove(_form, page, modifiers, p.X, p.Y);
                break;
            case FormInput.Wheel:
                var point = new FS_POINTF { X = (float)p.X, Y = (float)p.Y };
                Native.FORM_OnMouseWheel(_form, page, modifiers, &point, 0, wheel);
                break;
            case FormInput.KeyDown when key == VirtualKey.Tab:
                // The PDF's tab order can include hidden, read-only or unsupported widgets.
                // Stop at the end of the page so keyboard focus can leave the viewer.
                _focusedField = null;
                int count = Native.FPDFPage_GetAnnotCount(page);
                for (int i = 0; i < count && Native.FORM_OnKeyDown(_form, page, (int)key, modifiers) != 0; i++)
                {
                    _focusedField = FocusedField();
                    if (_focusedField is not null) break;
                }
                if (_focusedField is null) Native.FORM_ForceToKillFocus(_form);
                break;
            case FormInput.KeyDown:
                Native.FORM_OnKeyDown(_form, page, (int)key, modifiers);
                break;
            case FormInput.KeyUp:
                Native.FORM_OnKeyUp(_form, page, (int)key, modifiers);
                break;
            case FormInput.Text when !string.IsNullOrEmpty(text):
                if (text.Length == 1) Native.FORM_OnChar(_form, page, text[0], modifiers);
                else if (_focusedField is { Editable: true })
                {
                    fixed (char* value = text) Native.FORM_ReplaceSelection(_form, page, value);
                }
                break;
            case FormInput.Copy or FormInput.Cut when _focusedField is { Editable: true, Password: false }:
                string selection = Native.ReadUtf16(_form, page, &Native.FORM_GetSelectedText, exact: true);
                if (input == FormInput.Copy) clipboard = selection;
                else if (selection.Length != 0 && selection == text)
                {
                    fixed (char* empty = "") Native.FORM_ReplaceSelection(_form, page, empty);
                }
                break;
        }
        if (input is FormInput.Down or FormInput.DoubleClick or FormInput.Up)
        {
            _focusedField = FocusedField();
            if (_focusedField is null) Native.FORM_ForceToKillFocus(_form);
        }
        FlushFormChanges();
        return new FormResult(_focusedField, _formInfo->Cursor, clipboard);
    }, WorkPriority.Visible);

    internal Task CommitFormAsync() => PdfWorker.Run(CommitForm, WorkPriority.Visible);

    // Only the widgets change as the user types or the caret blinks. Cache the pixels
    // under the active field so even a page full of vector art is cheap to update.
    internal const int MaxFieldPixels = 1_500_000;
    private readonly record struct BackgroundKey(int Page, int Edits, int Rotation, int Width, int Height, RectInt32 Region);
    private (BackgroundKey Key, byte[] Pixels)? _formBackground;

    internal Task<PixelBuffer?> RenderFieldAsync(int index, double scale, int rotation, RectInt32 region, bool invert, CancellationToken token)
        => PdfWorker.Run<PixelBuffer?>(() =>
    {
        if (_disposed || _focusedField?.Page != index || region.Width <= 0 || region.Height <= 0 ||
            (long)region.Width * region.Height > MaxFieldPixels) return null;
        var page = GetPage(index);
        var size = PageGeometry.WholePage(PageSizes[index], rotation, scale);
        var key = new BackgroundKey(index, EditCount, rotation, size.Width, size.Height, region);
        var result = new PixelBuffer(region.Width, region.Height);
        try
        {
            var bitmap = Native.FPDFBitmap_CreateEx(region.Width, region.Height, Native.FPDFBitmap_BGRA, result.Pointer, result.Stride);
            if (bitmap == IntPtr.Zero)
            {
                result.Dispose();
                return null;
            }
            try
            {
                if (_formBackground is { } cached && cached.Key == key)
                    cached.Pixels.CopyTo(new Span<byte>(result.Pointer, result.Length));
                else
                {
                    Native.FPDFBitmap_FillRect(bitmap, 0, 0, region.Width, region.Height, 0xFFFFFFFF);
                    RenderProgressively(bitmap, page, -region.X, -region.Y, size.Width, size.Height, rotation / 90, Native.FPDF_ANNOT, token);
                    _formBackground = (key, result.Span.ToArray());
                }
                Native.FPDF_FFLDraw(_form, bitmap, page, -region.X, -region.Y, size.Width, size.Height, rotation / 90, Native.FPDF_ANNOT);
                if (invert) Invert(result.Pointer, result.Length);
                return result;
            }
            finally { Native.FPDFBitmap_Destroy(bitmap); }
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }, WorkPriority.Visible, token, postponeTrim: false);

    // PDFium only writes an active editor's value and appearance to the PDF when it loses focus.
    private void CommitForm()
    {
        _formBackground = null;
        if (_form == IntPtr.Zero || _focusedField is null) return;
        Native.FORM_ForceToKillFocus(_form);
        _focusedField = null;
        FlushFormChanges();
    }
}
