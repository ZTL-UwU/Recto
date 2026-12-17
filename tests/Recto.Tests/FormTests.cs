using Recto.Pdf;
using Windows.Foundation;
using Windows.System;

namespace Recto.Tests;

public sealed class FormTests
{
    private static byte[] Form(int pages = 1, int rotate = 0)
    {
        int first = pages + 4;
        string[] widgets =
        [
            "/FT /Tx /T (Name) /Rect [20 250 180 270]",
            $"/FT /Btn /T (Check) /Rect [20 210 30 220] /V /Off /AS /Off /AP << /N << /Off {first + 5} 0 R /Yes {first - 1} 0 R >> >>",
            "/FT /Ch /Ff 131072 /T (Choice) /Rect [20 160 180 180] /Opt [(One)(Two)(Three)]",
            "/FT /Tx /T (ReadOnly) /Rect [20 120 180 140] /Ff 1",
            "/FT /Tx /T (Hidden) /Rect [20 80 180 100] /F 2",
        ];
        string[] fields = [.. Enumerable.Range(first, widgets.Length).Select(i => $"{i} 0 R")];
        return TestPdf.Create(pages, rotate: rotate, annots: fields,
            catalog: $"/AcroForm << /Fields [{string.Join(' ', fields)}] /DA (/Helv 12 Tf 0 g) /DR << /Font << /Helv {first + 6} 0 R >> >> >>",
            extraObjects: [
                .. widgets.Select(field => $"<< /Type /Annot /Subtype /Widget /P 3 0 R {field} >>"),
                "<< /Type /XObject /Subtype /Form /BBox [0 0 10 10] /Length 0 >>\nstream\n\nendstream",
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            ]);
    }

    private static async Task<FormField?> Click(PdfDocument doc, Point at)
    {
        await doc.FormInputAsync(0, FormInput.Down, at, FormFlags.LeftButton);
        return (await doc.FormInputAsync(0, FormInput.Up, at)).Focus;
    }

    private static async Task<string?> SelectAndCopy(PdfDocument doc)
    {
        await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.A, flags: FormFlags.Control);
        return (await doc.FormInputAsync(0, FormInput.Copy)).Clipboard;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    public async Task SaveCommitsTheFocusedFieldAndPreservesUnicode(int rotation)
    {
        using var folder = new TempFolder();
        byte[] original = Form(rotate: rotation);
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", original));
        var text = await doc.GetPageTextAsync(0);
        Assert.Empty(text.Annotations);
        Assert.Equal([FieldKind.Text, FieldKind.CheckBox, FieldKind.ComboBox], text.Fields.Select(f => f.Kind));
        var at = text.Transform.Apply(40, 260);
        Assert.True(text.Fields[0].Bounds.Contains(at));
        Assert.Equal(text.Fields[0], await Click(doc, at));
        Assert.False(doc.IsModified);
        await doc.FormInputAsync(0, FormInput.Text, text: "a");
        await doc.FormInputAsync(0, FormInput.Text, text: "é中文");
        Assert.Equal("aé中文", await SelectAndCopy(doc));
        string copy = Path.Combine(folder.Path, "filled.pdf");
        await doc.SaveAsync(copy);
        Assert.False(doc.IsModified);
        Assert.True(doc.EditCount > 0);
        Assert.True(File.ReadAllBytes(copy).AsSpan().StartsWith(original));
        using var saved = await PdfDocument.OpenAsync(copy);
        await Click(saved, at);
        Assert.Equal("aé中文", await SelectAndCopy(saved));
        await saved.CommitFormAsync();
        Assert.False(saved.IsModified);
    }

    [Fact]
    public async Task ActiveEditorSurvivesPageEvictionAndIdleTrimming()
    {
        using var folder = new TempFolder();
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", Form(pages: 12)));
        await Click(doc, new Point(30, 40));
        await doc.FormInputAsync(0, FormInput.Text, text: "Hello");
        for (int i = 1; i < doc.PageCount; i++) await doc.GetPageTextAsync(i);
        var blink = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        doc.FormInvalidated += (page, rect) => { if (page == 0 && rect.Width > 0) blink.TrySetResult(); };
        void OnIdle() => idle.TrySetResult();
        await PdfWorker.Run(() => PdfWorker.RegisterIdleTrim(OnIdle));
        try
        {
            await Task.WhenAll(blink.Task, idle.Task).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await PdfWorker.Run(() => PdfWorker.UnregisterIdleTrim(OnIdle));
        }
        await doc.FormInputAsync(0, FormInput.Text, text: "!");
        Assert.Equal("Hello!", await SelectAndCopy(doc));
        await doc.FormInputAsync(0, FormInput.Cut, text: "Hello!");
        Assert.Empty((await doc.FormInputAsync(0, FormInput.Copy)).Clipboard!);
        await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.Z, flags: FormFlags.Control);
        Assert.Equal("Hello!", await SelectAndCopy(doc));
        await doc.CommitFormAsync();
        Assert.True(doc.IsModified);
    }

    [Fact]
    public async Task ComboBoxPopupAcceptsClicksOutsideTheAnnotation()
    {
        using var folder = new TempFolder();
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", Form()));
        Rect popup = Rect.Empty;
        doc.FormInvalidated += (_, rect) => popup = rect;
        var field = await Click(doc, new Point(176, 130));
        Assert.Equal(FieldKind.ComboBox, field?.Kind);
        Assert.True(popup.Contains(new Point(40, 158)));
        Assert.Equal(field, await Click(doc, new Point(40, 158)));
        await doc.CommitFormAsync();
        Assert.True(doc.IsModified);
    }

    [Fact]
    public async Task RedrawingTheEditorMatchesAFullRenderAndEndsOnBlur()
    {
        using var folder = new TempFolder();
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", Form()));
        await Click(doc, new Point(30, 40));
        var region = new Windows.Graphics.RectInt32(32, 52, 336, 56);
        using var blank = await doc.RenderFieldAsync(0, 2, 0, region, false, default);
        await doc.FormInputAsync(0, FormInput.Text, text: "Recto");
        await SelectAndCopy(doc);
        using var filled = await doc.RenderFieldAsync(0, 2, 0, region, false, default);
        using var full = await doc.RenderAsync(0, 2, 0, region, false, WorkPriority.Visible, default);
        Assert.NotNull(blank);
        Assert.NotNull(filled);
        Assert.NotNull(full);
        Assert.False(blank.Span.SequenceEqual(filled.Span));
        Assert.True(full.Span.SequenceEqual(filled.Span));
        await doc.CommitFormAsync();
        Assert.Null(await doc.RenderFieldAsync(0, 2, 0, region, false, default));
    }

    [Fact]
    public async Task RadioButtonsAndListSelectionsSurviveReopening()
    {
        using var folder = new TempFolder();
        var pdf = TestPdf.Create(annots: ["6 0 R", "7 0 R", "8 0 R"],
            catalog: "/AcroForm << /Fields [5 0 R 8 0 R] /DA (/Helv 12 Tf 0 g) /DR << /Font << /Helv 10 0 R >> >> >>",
            extraObjects: [
                "<< /FT /Btn /T (Radio) /Ff 32768 /Kids [6 0 R 7 0 R] >>",
                "<< /Subtype /Widget /Parent 5 0 R /Rect [20 210 30 220] /AS /Off /AP << /N << /Off 9 0 R /A 4 0 R >> >> >>",
                "<< /Subtype /Widget /Parent 5 0 R /Rect [40 210 50 220] /AS /Off /AP << /N << /Off 9 0 R /B 4 0 R >> >> >>",
                "<< /Subtype /Widget /FT /Ch /T (List) /Rect [20 100 180 180] /Opt [(One)(Two)(Three)] >>",
                "<< /Type /XObject /Subtype /Form /BBox [0 0 10 10] /Length 0 >>\nstream\n\nendstream",
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            ]);
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", pdf));
        Assert.Equal(FieldKind.RadioButton, (await Click(doc, new Point(25, 85)))?.Kind);
        await Click(doc, new Point(45, 85));
        Assert.Equal(FieldKind.ListBox, (await Click(doc, new Point(30, 128)))?.Kind);
        string copy = Path.Combine(folder.Path, "filled.pdf");
        await doc.SaveAsync(copy);
        using var saved = await PdfDocument.OpenAsync(copy);
        using var rendered = await saved.RenderAsync(0, 1, 0, new Windows.Graphics.RectInt32(0, 0, 200, 300), false, WorkPriority.Visible, default);
        Assert.NotNull(rendered);
        byte Red(int x, int y) => rendered.Span[y * rendered.Stride + x * 4 + 2];
        Assert.Equal(255, Red(25, 85));
        Assert.Equal(0, Red(45, 85));
        Assert.NotEqual(Red(150, 128), Red(150, 140));
    }

    [Fact]
    public async Task TabSkipsHiddenAndReadOnlyFieldsInBothDirections()
    {
        using var folder = new TempFolder();
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", Form()));
        var last = await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.Tab, flags: FormFlags.Shift);
        Assert.Equal(FieldKind.ComboBox, last.Focus?.Kind);
        Assert.Null((await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.Tab)).Focus);
        Assert.Equal(FieldKind.Text, (await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.Tab)).Focus?.Kind);
        Assert.False(doc.IsModified);
    }

    [Fact]
    public async Task FailedSaveKeepsEditsAndRetryWritesBothFields()
    {
        using var folder = new TempFolder();
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", Form()));
        await Click(doc, new Point(25, 85));
        Assert.True(doc.IsModified);
        await Click(doc, new Point(30, 40));
        await doc.FormInputAsync(0, FormInput.Text, text: "XY");
        await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.Left);
        await doc.FormInputAsync(0, FormInput.Text, text: "\b");
        await doc.FormInputAsync(0, FormInput.Text, text: "Z");
        await Assert.ThrowsAnyAsync<IOException>(() => doc.SaveAsync(Path.Combine(folder.Path, "missing", "form.pdf")));
        Assert.True(doc.IsModified);
        await doc.SaveAsync(doc.FilePath);
        Assert.False(doc.IsModified);
        using var saved = await PdfDocument.OpenAsync(doc.FilePath);
        await Click(saved, new Point(30, 40));
        Assert.Equal("ZY", await SelectAndCopy(saved));
        using var rendered = await saved.RenderAsync(0, 1, 0, new Windows.Graphics.RectInt32(20, 80, 10, 10), false, WorkPriority.Visible, default);
        Assert.NotNull(rendered);
        Assert.Equal(0, rendered.Span[5 * rendered.Stride + 5 * 4 + 2]);
    }

    [Fact]
    public async Task KeyboardMovesFocusAndTogglesCheckBox()
    {
        using var folder = new TempFolder();
        using var doc = await PdfDocument.OpenAsync(folder.Write("form.pdf", Form()));
        await Click(doc, new Point(30, 40));
        var result = await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.Tab);
        Assert.Equal(FieldKind.CheckBox, result.Focus?.Kind);
        Assert.False(doc.IsModified);
        await doc.FormInputAsync(0, FormInput.Text, text: " ");
        Assert.True(doc.IsModified);
        Assert.Equal(FieldKind.Text, (await doc.FormInputAsync(0, FormInput.KeyDown, key: VirtualKey.Tab, flags: FormFlags.Shift)).Focus?.Kind);
        string copy = Path.Combine(folder.Path, "check.pdf");
        await doc.SaveAsync(copy);
        using var saved = await PdfDocument.OpenAsync(copy);
        using var rendered = await saved.RenderAsync(0, 1, 0, new Windows.Graphics.RectInt32(20, 80, 10, 10), false, WorkPriority.Visible, default);
        Assert.NotNull(rendered);
        Assert.Equal(0, rendered.Span[5 * rendered.Stride + 5 * 4 + 2]);
    }
}
