using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Recto.Pdf;
using Windows.Foundation;
using Windows.System;

namespace Recto.Controls;

public sealed partial class DocumentView
{
    private FormField? _activeField;
    private uint? _formPointer;
    private Rect _comboPopup = Rect.Empty;
    private TextBox? _formBox;
    private bool _composing;
    private bool _formDraft;
    private Task _formCommit = Task.CompletedTask;
    private Action<int, Rect>? _formInvalidated;

    internal bool HasFormDraft => _formDraft || _composing || _formBox?.Text.Length > 0;
    internal event EventHandler? FormEdited;

    private void SwitchFormDocument(PdfDocument? document)
    {
        if (_document is not null) _document.FormInvalidated -= _formInvalidated;
        _ = CommitFormEditAsync();
        _formCommit = Task.CompletedTask;
        _formInvalidated = null;
        if (document is not { HasForms: true }) return;
        var dispatcher = DispatcherQueue;
        _formInvalidated = (page, area) => dispatcher.TryEnqueue(() =>
        {
            if (document == _document) RefreshForm(page, area);
        });
        document.FormInvalidated += _formInvalidated;
    }

    private void RefreshForm(int page, Rect area)
    {
        if (IsHeld(page)) ReleaseHeld();
        if (!_views.TryGetValue(page, out var view)) return;
        if (_activeField is { } field && field.Page == page)
        {
            var bounds = Inflate(field.Bounds, 4);
            // The open list extends beyond the annotation. PDFium invalidates its
            // enlarged window when opening it, including when opened by keyboard.
            if (field.Kind == FieldKind.ComboBox && area.Contains(new Point(field.Bounds.Left, field.Bounds.Top))
                && area.Contains(new Point(field.Bounds.Right, field.Bounds.Bottom)))
                _comboPopup = area.Height > bounds.Height || area.Width > bounds.Width ? area : Rect.Empty;
            if (field.Kind == FieldKind.Text && bounds.Contains(new Point(area.Left, area.Top))
                && bounds.Contains(new Point(area.Right, area.Bottom)) && view.RefreshField(bounds)) return;
        }
        // The page text and widget rectangles haven't changed.
        DiscardLinkTarget();
        view.Invalidate();
        RefreshRendering();
    }

    private FormField? FieldAt(int page, Point display)
    {
        if (_activeField is { Kind: FieldKind.ComboBox } combo && combo.Page == page && _comboPopup.Contains(display)) return combo;
        if (!_texts.TryGetValue(page, out var text)) return null;
        foreach (var field in text.Fields)
            if (field.Bounds.Contains(display)) return field;
        return null;
    }

    private static FormFlags Modifiers(VirtualKeyModifiers keys) =>
        ((keys & VirtualKeyModifiers.Shift) != 0 ? FormFlags.Shift : 0) |
        ((keys & VirtualKeyModifiers.Control) != 0 ? FormFlags.Control : 0) |
        ((keys & VirtualKeyModifiers.Menu) != 0 ? FormFlags.Alt : 0);

    private static FormFlags KeyModifiers() =>
        (IsKeyDown(VirtualKey.Shift) ? FormFlags.Shift : 0) |
        (IsKeyDown(VirtualKey.Control) ? FormFlags.Control : 0) |
        (IsKeyDown(VirtualKey.Menu) ? FormFlags.Alt : 0);

    private bool StartFormPress(PointerRoutedEventArgs e)
    {
        if (_formInvalidated is null || _gesturePointer is not null || _pointerDown) return false;
        if (_formPointer is not null) return true;
        var point = e.GetCurrentPoint(_host);
        if (!point.Properties.IsLeftButtonPressed || point.PointerDeviceType == PointerDeviceType.Touch
            || HitPage(point.Position) is not { } hit || FieldAt(hit.Page, hit.Display) is not { } field) return false;
        bool same = _activeField == field && !_composing;
        if (!same)
        {
            _ = CommitFormEditAsync();
            StartFormEdit(field);
        }
        _formPointer = e.Pointer.PointerId;
        _host.CapturePointer(e.Pointer);
        var input = CountClick(point.Position) == 2 && same && field.Editable ? FormInput.DoubleClick : FormInput.Down;
        SendFormInput(input, hit.Display, Modifiers(e.KeyModifiers) | FormFlags.LeftButton);
        e.Handled = true;
        return true;
    }

    private Point FormPosition(Point content)
    {
        var field = _activeField!.Value;
        var rect = _pageRects[field.Page];
        return _views.TryGetValue(field.Page, out var view)
            ? view.FromView(new Point(content.X - rect.X, content.Y - rect.Y)) : new Point(-1, -1);
    }

    private void MoveFormPress(PointerRoutedEventArgs e, Point content)
    {
        if (_formPointer != e.Pointer.PointerId) return;
        SendFormInput(FormInput.Move, FormPosition(content), Modifiers(e.KeyModifiers) | FormFlags.LeftButton);
        e.Handled = true;
    }

    private void EndFormPress(PointerRoutedEventArgs e)
    {
        _formPointer = null;
        var at = FormPosition(e.GetCurrentPoint(_host).Position);
        SendFormInput(FormInput.Up, at, Modifiers(e.KeyModifiers));
    }

    private Point? FormWheelTarget(PointerRoutedEventArgs e)
    {
        if (_activeField is not { Kind: FieldKind.ListBox or FieldKind.ComboBox } field ||
            (e.KeyModifiers & VirtualKeyModifiers.Control) != 0) return null;
        var point = e.GetCurrentPoint(_host);
        if (point.Properties.IsHorizontalMouseWheel || HitPage(point.Position) is not { } hit || FieldAt(hit.Page, hit.Display) != field) return null;
        return hit.Display;
    }

    private void OnFormWheel(object sender, PointerRoutedEventArgs e)
    {
        if (FormWheelTarget(e) is not { } at) return;
        SendFormInput(FormInput.Wheel, at, Modifiers(e.KeyModifiers), wheel: e.GetCurrentPoint(_host).Properties.MouseWheelDelta);
        e.Handled = true;
    }

    // PDFium owns the value, caret, selection and undo history. Use a real WinUI text
    // input at the field for the keyboard layout, paste, dead keys and IME candidate UI.
    // Only the composition is visible. Nothing provisional is sent to the PDF.
    private void StartFormEdit(FormField field)
    {
        ClearSelection();
        Deselect();
        StopKeyScroll();
        _activeField = field;
        var box = _formBox = new TextBox
        {
            Style = (Style)Application.Current.Resources["AnnotationTextBoxStyle"],
            IsHitTestVisible = false,
            Opacity = 0,
            Padding = new Thickness(0),
            TextWrapping = TextWrapping.NoWrap,
        };
        AutomationProperties.SetName(box, Strings.Get("FormField"));
        Canvas.SetZIndex(box, 999);
        box.Loaded += (_, _) => { if (_formBox == box) box.Focus(FocusState.Programmatic); };
        box.LostFocus += (_, _) => { if (_formBox == box) _ = CommitFormEditAsync(); };
        box.TextCompositionStarted += (_, _) =>
        {
            if (_formBox != box) return;
            _composing = true;
            if (_activeField is { Password: false }) box.Opacity = 1;
        };
        box.TextCompositionEnded += (_, _) =>
        {
            if (_formBox != box) return;
            _composing = false;
            box.Opacity = 0;
            FlushFormText(box);
        };
        // TextChanged can wait for a layout pass (and an invisible input may not
        // get one). Clear the buffer just after the synchronous TextChanging event.
        box.TextChanging += (_, _) =>
        {
            if (!_composing && box.Text.Length > 0)
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => FlushFormText(box));
        };
        _host.Children.Add(box);
        PlaceFormInput();
    }

    private void PlaceFormInput()
    {
        if (_activeField is not { } field || _formBox is not { } box) return;
        var rect = LayoutRect(field.Page, field.Bounds);
        if (rect.IsEmpty) return;
        Canvas.SetLeft(box, rect.Left);
        Canvas.SetTop(box, rect.Top);
        box.Width = Math.Max(1, rect.Width);
        box.Height = Math.Max(1, rect.Height);
        box.FontSize = Math.Clamp(rect.Height * 0.7, 8, 24);
        box.AcceptsReturn = field.Multiline;
    }

    private void FlushFormText(TextBox box)
    {
        if (_formBox != box || _composing || box.Text.Length == 0) return;
        var text = box.Text;
        box.Text = "";
        SendFormInput(FormInput.Text, text: text);
    }

    private bool HandleFormKey(KeyRoutedEventArgs e)
    {
        if (_formBox is null && e.Key == VirtualKey.Tab && e.OriginalSource is DocumentView &&
            !_presentation && Tool == AnnotationTool.None && _texts.TryGetValue(_currentPage, out var page) && page.Fields.Length > 0 &&
            !IsKeyDown(VirtualKey.Control) && !IsKeyDown(VirtualKey.Menu))
        {
            // The actual first/last field depends on the PDF's /Tabs order.
            StartFormEdit(IsKeyDown(VirtualKey.Shift) ? page.Fields[^1] : page.Fields[0]);
            SendFormInput(FormInput.KeyDown, key: VirtualKey.Tab, flags: KeyModifiers());
            e.Handled = true;
            return true;
        }
        if (_formBox is null || _activeField is not { } field || e.OriginalSource as TextBox != _formBox) return false;
        if (_composing) return true;
        FlushFormText(_formBox);
        var flags = KeyModifiers();
        if ((flags & FormFlags.Alt) != 0) return true;
        bool ctrl = (flags & FormFlags.Control) != 0;
        switch (e.Key)
        {
            case VirtualKey.Escape:
            case VirtualKey.Enter when field.Kind == FieldKind.Text && !field.Multiline:
                _ = CommitFormEditAsync();
                Focus(FocusState.Programmatic);
                break;
            case VirtualKey.C or VirtualKey.X when ctrl:
                SendFormInput(FormInput.Copy, key: e.Key);
                break;
            case VirtualKey.V when ctrl && !field.Editable:
                break;
            case VirtualKey.Back when !ctrl:
            case VirtualKey.Enter when !ctrl:
                SendFormInput(FormInput.Text, flags: flags, text: e.Key == VirtualKey.Back ? "\b" : "\r");
                break;
            case VirtualKey.Tab when !ctrl:
            case VirtualKey.A or VirtualKey.Z or VirtualKey.Y when ctrl:
            case VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down:
            case VirtualKey.Home or VirtualKey.End or VirtualKey.Delete or VirtualKey.PageUp or VirtualKey.PageDown:
                SendFormInput(FormInput.KeyDown, flags: flags, key: e.Key);
                break;
            default:
                // Let the TextBox produce text, and the window handle shortcuts like Ctrl+S.
                return true;
        }
        e.Handled = true;
        return true;
    }

    private async void SendFormInput(FormInput input, Point position = default, FormFlags flags = 0,
        VirtualKey key = 0, string? text = null, int wheel = 0)
    {
        if (_document is not { } doc || _activeField is not { } field || _formBox is not { } box) return;
        // A value can live only in the editor until blur. Count possible edits immediately
        // for close/reload, then let PDFium's change notification decide on commit.
        bool editing = input switch
        {
            FormInput.Text or FormInput.Cut or FormInput.Wheel => true,
            FormInput.Up => field.Kind is FieldKind.CheckBox or FieldKind.RadioButton or FieldKind.ListBox ||
                            field.Kind == FieldKind.ComboBox && !field.Bounds.Contains(position),
            FormInput.KeyDown => key is VirtualKey.Delete or VirtualKey.Z or VirtualKey.Y ||
                                 field.Kind is FieldKind.ComboBox or FieldKind.ListBox && key != VirtualKey.Tab,
            _ => false,
        };
        if (editing)
        {
            DraftVersion++;
            if (!_formDraft)
            {
                _formDraft = true;
                FormEdited?.Invoke(this, EventArgs.Empty);
            }
        }
        int draft = DraftVersion;
        try
        {
            var result = await doc.FormInputAsync(field.Page, input, position, flags, key, text, wheel);
            if (_formBox != box) return;
            // Only remove a cut selection once the clipboard actually accepted it.
            if (result.Clipboard is { Length: > 0 } copied && CopyText(copied) && key == VirtualKey.X &&
                _activeField == field && draft == DraftVersion)
                SendFormInput(FormInput.Cut, text: copied);
            if (input == FormInput.Move && result.Cursor is 3 or 4 or 5)
                SetCursor(result.Cursor == 5 ? InputSystemCursorShape.Hand : InputSystemCursorShape.IBeam);
            bool tab = key == VirtualKey.Tab && input == FormInput.KeyDown;
            if (input == FormInput.Up && !field.Bounds.Contains(position)) _comboPopup = Rect.Empty;
            if (input == FormInput.Up || tab)
            {
                if (result.Focus is not { } next)
                {
                    _ = CommitFormEditAsync();
                    Focus(FocusState.Programmatic);
                    if (tab && XamlRoot is not null)
                    {
                        var direction = (flags & FormFlags.Shift) != 0 ? FocusNavigationDirection.Previous : FocusNavigationDirection.Next;
                        await FocusManager.TryMoveFocusAsync(direction, new FindNextElementOptions { SearchRoot = XamlRoot.Content });
                    }
                }
                else if (tab || next != _activeField)
                {
                    _activeField = next;
                    _comboPopup = Rect.Empty;
                    if (_formDraft && draft == DraftVersion)
                    {
                        _formDraft = false;
                        FormEdited?.Invoke(this, EventArgs.Empty);
                    }
                    EnsurePageVisible(next.Page, next.Bounds);
                    PlaceFormInput();
                }
            }
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            if (_formBox == box) _ = CommitFormEditAsync();
            ReportEditFailure(doc, ex, Strings.Get("FormEditFailed"));
        }
    }

    internal Task CommitFormEditAsync()
    {
        if (_formBox is not { } box || _document is not { } document) return _formCommit;
        FlushFormText(box);
        _formBox = null;
        _activeField = null;
        _comboPopup = Rect.Empty;
        _formDraft = _composing = false;
        if (_formPointer is not null)
        {
            _formPointer = null;
            _host.ReleasePointerCaptures();
        }
        _host.Children.Remove(box);
        return _formCommit = FinishFormAsync(document);
    }

    private async Task FinishFormAsync(PdfDocument document)
    {
        await document.CommitFormAsync();
        if (document == _document) FormEdited?.Invoke(this, EventArgs.Empty);
    }
}
