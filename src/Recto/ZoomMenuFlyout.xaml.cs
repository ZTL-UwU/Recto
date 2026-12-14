using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Recto;

/// <summary>Zoom dropdown flyout, built lazily on first open.</summary>
public sealed partial class ZoomMenuFlyout : MenuFlyout
{
    private readonly MainWindow _window;

    public ZoomMenuFlyout(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        // 50%, 100%… as the language writes percentages ("100 %" in French).
        foreach (var item in Items.OfType<MenuFlyoutItem>())
        {
            if (item.Tag is string zoom) item.Text = Strings.Format("ZoomPercent", double.Parse(zoom, System.Globalization.CultureInfo.InvariantCulture) * 100);
        }
    }

    internal RadioMenuFlyoutItem FitPage => FitPageItem;
    internal RadioMenuFlyoutItem FitWidth => FitWidthItem;

    private void OnFitPage(object sender, RoutedEventArgs e) => _window.HandleFitPage(sender, e);
    private void OnFitWidth(object sender, RoutedEventArgs e) => _window.HandleFitWidth(sender, e);
    private void OnZoomPreset(object sender, RoutedEventArgs e) => _window.HandleZoomPreset(sender, e);
}
