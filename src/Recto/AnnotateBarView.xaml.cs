using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace Recto;

/// <summary>Floating drawing and text toolbar, built lazily when annotation mode first opens.</summary>
public sealed partial class AnnotateBarView : UserControl
{
    private readonly MainWindow _window;

    public AnnotateBarView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
    }

    internal ToggleButton Pen => PenTool;
    internal ToggleButton Highlighter => HighlighterTool;
    internal ToggleButton Eraser => EraserTool;
    internal ToggleButton Text => TextTool;
    internal AppBarSeparator StyleSeparator => AnnotateStyleSeparator;
    internal StackPanel Colors => AnnotateColors;
    internal DropDownButton SizeButton => AnnotateSize;
    internal MenuFlyout SizeMenu => AnnotateSizeMenu;

    private void OnAnnotateToolClick(object sender, RoutedEventArgs e) => _window.HandleAnnotateToolClick(sender, e);
    private void OnAnnotateUndo(object sender, RoutedEventArgs e) => _window.HandleAnnotateUndo(sender, e);
    private void OnAnnotateRedo(object sender, RoutedEventArgs e) => _window.HandleAnnotateRedo(sender, e);
}
