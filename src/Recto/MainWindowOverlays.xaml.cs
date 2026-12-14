using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Recto;

/// <summary>Notifications, dialog-wait bar, and fullscreen hint; built lazily when one is first shown.</summary>
public sealed partial class MainWindowOverlays : UserControl
{
    private readonly MainWindow _window;

    public MainWindowOverlays(MainWindow window)
    {
        _window = window;
        InitializeComponent();
    }

    internal InfoBar DialogWait => DialogWaitBar;
    internal InfoBar MessageBar => Notification;
    internal Border HintBorder => FullscreenHint;
    internal TextBlock HintText => FullscreenHintText;

    private void OnShowWaitingDialog(object sender, RoutedEventArgs e) => _window.HandleShowWaitingDialog(sender, e);
}
