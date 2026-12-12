using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Recto.Controls;

namespace Recto;

/// <summary>Sidebar annotations list, built lazily when the annotations tab is first opened.</summary>
public sealed partial class AnnotationsPanelView : UserControl
{
    private readonly MainWindow _window;

    public AnnotationsPanelView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        ScrollBarHideFix.Attach(AnnotationList);
    }

    internal ListView List => AnnotationList;
    internal StackPanel Empty => AnnotationsEmpty;

    private void OnAnnotationClick(object sender, ItemClickEventArgs e) => _window.HandleAnnotationClick(sender, e);
    private void OnAnnotationRightTapped(object sender, RightTappedRoutedEventArgs e) => _window.HandleAnnotationRightTapped(sender, e);
}
