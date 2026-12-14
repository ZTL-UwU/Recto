using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Recto.Controls;
using Recto.Services;
using Windows.UI;

namespace Recto;

// The bar of drawing and text tools over the document.
public sealed partial class MainWindow
{
    // Names are keys of Strings: Color<name>.
    private static readonly (string Name, int Rgb)[] InkColors =
    [
        ("Black", 0x000000),
        ("Red", 0xD92D20),
        ("Orange", 0xF27A1A),
        ("Green", 0x1E8E3E),
        ("Blue", 0x1A66D9),
        ("Purple", 0x8E3FD1),
    ];

    /// <summary>The same as highlights of text.</summary>
    private static readonly (string Name, int Rgb)[] HighlighterColors =
    [
        ("Yellow", 0xFFDD33),
        ("Green", 0x7DD673),
        ("Blue", 0x6EB4FF),
        ("Pink", 0xFF80BE),
        ("Purple", 0xBE8CFF),
    ];

    private static readonly double[] PenWidths = [1, 2, 3, 5, 8];
    private static readonly double[] HighlighterWidths = [8, 14, 20, 28];
    private static readonly double[] TextSizes = [8, 9, 10, 11, 12, 14, 16, 18, 24, 36, 48];

    /// <summary>The tool whose color and size the bar shows: the one in use, or the last that had any.</summary>
    private AnnotationTool _styledTool = AnnotationTool.Pen;
    /// <summary>The tool the color swatches were last made for.</summary>
    private AnnotationTool? _swatchesTool;
    private AnnotateBarView? _annotateBar;

    private bool IsAnnotateOpen => _annotateBar is { Visibility: Visibility.Visible };

    private void SetupAnnotateBar()
    {
        Viewer.ToolChanged += (_, _) => UpdateAnnotateBar();
        Viewer.SelectedDrawingChanged += (_, _) => UpdateAnnotateBar();
    }

    private AnnotateBarView EnsureAnnotateBar()
    {
        if (_annotateBar is not null) return _annotateBar;
        _annotateBar = new AnnotateBarView(this) { Visibility = Visibility.Collapsed };
        // The menu takes the focus, which would close a text box being typed before a size could be picked for it.
        _annotateBar.SizeMenu.Opening += (_, _) => Viewer.HoldTextEdit(true);
        _annotateBar.SizeMenu.Closed += (_, _) => Viewer.HoldTextEdit(false);
        DocumentSurface.Children.Insert(DocumentSurface.Children.IndexOf(LoadingRing), _annotateBar);
        return _annotateBar;
    }

    private static int ToRgb(Color color) => color.R << 16 | color.G << 8 | color.B;

    private static (int Rgb, double Size) StyleOf(AnnotationTool tool)
    {
        var prefs = AppState.Preferences.Annotate;
        return tool switch
        {
            AnnotationTool.Highlighter => (prefs.HighlighterColor, Math.Clamp(prefs.HighlighterWidth, 1, 96)),
            AnnotationTool.Text => (prefs.TextColor, Math.Clamp(prefs.TextSize, 4, 144)),
            _ => (prefs.PenColor, Math.Clamp(prefs.PenWidth, 0.25, 96)),
        };
    }

    private void SetAnnotateTool(AnnotationTool tool)
    {
        if (tool is not (AnnotationTool.None or AnnotationTool.Eraser)) _styledTool = tool;
        var (rgb, size) = StyleOf(tool);
        Viewer.SetTool(tool, DocumentView.ColorFromRgb(rgb), size);
        UpdateAnnotateBar();
    }

    private void SetAnnotateOpen(bool open)
    {
        bool isOpen = IsAnnotateOpen;
        AnnotateToggle.IsChecked = open;
        if (open == isOpen) return;
        var bar = open ? EnsureAnnotateBar() : _annotateBar;
        if (bar is not null) bar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SetAnnotateTool(open ? _styledTool : AnnotationTool.None);
    }

    private void OnToggleAnnotate(object sender, RoutedEventArgs e) => SetAnnotateOpen(AnnotateToggle.IsChecked == true);

    internal void HandleAnnotateToolClick(object sender, RoutedEventArgs e)
    {
        if (_annotateBar is not { } bar) return;
        var button = (ToggleButton)sender;
        var tool = button == bar.Pen ? AnnotationTool.Pen : button == bar.Highlighter ? AnnotationTool.Highlighter : button == bar.Eraser ? AnnotationTool.Eraser : AnnotationTool.Text;
        // Off again leaves no tool, for selecting text and moving what's been drawn.
        SetAnnotateTool(Viewer.Tool == tool ? AnnotationTool.None : tool);
    }

    internal void HandleAnnotateUndo(object sender, RoutedEventArgs e) => Viewer.Undo();
    internal void HandleAnnotateRedo(object sender, RoutedEventArgs e) => Viewer.Redo();

    private void UpdateAnnotateBar()
    {
        var tool = Viewer.Tool;
        // The bar shows the style of the text box being typed or the selected drawing, and what's picked on it changes that.
        // Kept up to date while the bar isn't made yet, as it opens with that style.
        if (Viewer.TypingStyle is not null)
            _styledTool = AnnotationTool.Text;
        else if (Viewer.SelectedDrawing is { } drawing)
            _styledTool = drawing.FreeText is not null ? AnnotationTool.Text : drawing.Ink is { Opacity: < 255 } ? AnnotationTool.Highlighter : AnnotationTool.Pen;
        else if (tool is not (AnnotationTool.None or AnnotationTool.Eraser)) _styledTool = tool;
        if (_annotateBar is not { } bar) return;
        bar.Pen.IsChecked = tool == AnnotationTool.Pen;
        bar.Highlighter.IsChecked = tool == AnnotationTool.Highlighter;
        bar.Eraser.IsChecked = tool == AnnotationTool.Eraser;
        bar.Text.IsChecked = tool == AnnotationTool.Text;

        bool styled = tool != AnnotationTool.Eraser;
        var visibility = styled ? Visibility.Visible : Visibility.Collapsed;
        bar.StyleSeparator.Visibility = bar.Colors.Visibility = bar.SizeButton.Visibility = visibility;
        if (!styled) return;

        var (rgb, size) = StyleOf(_styledTool);
        if (Viewer.TypingStyle is { } typing)
        {
            rgb = ToRgb(typing.Color);
            size = typing.FontSize;
        }
        else if (Viewer.SelectedDrawing is { } selected)
        {
            rgb = ToRgb(selected.Color);
            size = selected.FreeText?.FontSize ?? selected.Ink?.Width ?? size;
        }
        if (_swatchesTool != _styledTool) BuildColors(bar);
        _swatchesTool = _styledTool;
        foreach (var swatch in bar.Colors.Children.OfType<ToggleButton>()) swatch.IsChecked = (int)swatch.Tag == rgb;
        bar.SizeButton.Content = Strings.Format("PointSize", size);
        BuildSizes(bar, size);
    }

    private void BuildColors(AnnotateBarView bar)
    {
        bar.Colors.Children.Clear();
        foreach (var (name, rgb) in _styledTool == AnnotationTool.Highlighter ? HighlighterColors : InkColors)
        {
            var swatch = new ToggleButton
            {
                Style = (Style)Application.Current.Resources["ToolbarToggleStyle"],
                AllowFocusOnInteraction = false,
                Tag = rgb,
                Content = new Ellipse
                {
                    Width = 16,
                    Height = 16,
                    Fill = new SolidColorBrush(DocumentView.ColorFromRgb(rgb)),
                    // Keeps black and white apart from the bar in either theme.
                    Stroke = new SolidColorBrush(Color.FromArgb(0x66, 128, 128, 128)),
                    StrokeThickness = 1,
                },
            };
            string label = Strings.Get("Color" + name);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(swatch, label);
            ToolTipService.SetToolTip(swatch, label);
            swatch.Click += (_, _) => PickColor(rgb);
            bar.Colors.Children.Add(swatch);
        }
    }

    private void BuildSizes(AnnotateBarView bar, double current)
    {
        bar.SizeMenu.Items.Clear();
        foreach (double size in _styledTool switch
        {
            AnnotationTool.Text => TextSizes,
            AnnotationTool.Highlighter => HighlighterWidths,
            _ => PenWidths,
        })
        {
            var item = new RadioMenuFlyoutItem { Text = Strings.Format("PointSize", size), GroupName = "annotate-size", IsChecked = size == current };
            item.Click += (_, _) => PickSize(size);
            bar.SizeMenu.Items.Add(item);
        }
    }

    private void PickColor(int rgb)
    {
        var prefs = AppState.Preferences.Annotate;
        if (_styledTool == AnnotationTool.Highlighter) prefs.HighlighterColor = rgb;
        else if (_styledTool == AnnotationTool.Text) prefs.TextColor = rgb;
        else prefs.PenColor = rgb;
        AppState.Save();
        Viewer.ApplyStyle(DocumentView.ColorFromRgb(rgb), null);
        UpdateStyle();
    }

    private void PickSize(double size)
    {
        var prefs = AppState.Preferences.Annotate;
        if (_styledTool == AnnotationTool.Highlighter) prefs.HighlighterWidth = size;
        else if (_styledTool == AnnotationTool.Text) prefs.TextSize = size;
        else prefs.PenWidth = size;
        AppState.Save();
        Viewer.ApplyStyle(null, size);
        UpdateStyle();
    }

    /// <summary>Gives the tool in use the style just picked.</summary>
    private void UpdateStyle()
    {
        var (rgb, size) = StyleOf(Viewer.Tool);
        Viewer.SetTool(Viewer.Tool, DocumentView.ColorFromRgb(rgb), size);
        UpdateAnnotateBar();
    }
}
