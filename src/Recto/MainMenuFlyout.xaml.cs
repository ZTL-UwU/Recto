using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Recto;

/// <summary>Main menu flyout, built lazily on first open.</summary>
public sealed partial class MainMenuFlyout : MenuFlyout
{
    private readonly MainWindow _window;
    private readonly MenuFlyoutItemBase[] _documentItems;

    public MainMenuFlyout(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        _documentItems =
        [
            DocumentSeparator, SaveCopyItem, PrintItem, ViewSeparator, ContinuousItem, DualItem, OddLeftItem,
            InvertItem, RotateItem, ModeSeparator, FullscreenItem, PresentItem, InfoSeparator, ReloadItem,
            ShowInFolderItem, PropertiesItem, CloseSeparator, CloseItem,
        ];
    }

    internal ToggleMenuFlyoutItem Continuous => ContinuousItem;
    internal ToggleMenuFlyoutItem Dual => DualItem;
    internal ToggleMenuFlyoutItem OddLeft => OddLeftItem;
    internal ToggleMenuFlyoutItem Invert => InvertItem;
    internal MenuFlyoutItem CloseMenuItem => CloseItem;
    internal MenuFlyoutItem FullscreenMenuItem => FullscreenItem;

    internal void SetDocumentItemsVisible(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in _documentItems) item.Visibility = visibility;
    }

    private void OnOpen(object sender, RoutedEventArgs e) => _window.HandleOpen(sender, e);
    private void OnNewWindow(object sender, RoutedEventArgs e) => _window.HandleNewWindow(sender, e);
    private void OnSaveCopy(object sender, RoutedEventArgs e) => _window.HandleSaveCopy(sender, e);
    private void OnPrint(object sender, RoutedEventArgs e) => _window.HandlePrint(sender, e);
    private void OnToggleContinuous(object sender, RoutedEventArgs e) => _window.HandleToggleContinuous(sender, e);
    private void OnToggleDual(object sender, RoutedEventArgs e) => _window.HandleToggleDual(sender, e);
    private void OnToggleOddLeft(object sender, RoutedEventArgs e) => _window.HandleToggleOddLeft(sender, e);
    private void OnToggleInvert(object sender, RoutedEventArgs e) => _window.HandleToggleInvert(sender, e);
    private void OnRotateLeft(object sender, RoutedEventArgs e) => _window.HandleRotateLeft(sender, e);
    private void OnRotateRight(object sender, RoutedEventArgs e) => _window.HandleRotateRight(sender, e);
    private void OnToggleFullscreen(object sender, RoutedEventArgs e) => _window.HandleToggleFullscreen(sender, e);
    private void OnPresent(object sender, RoutedEventArgs e) => _window.HandlePresent(sender, e);
    private void OnReload(object sender, RoutedEventArgs e) => _window.HandleReload(sender, e);
    private void OnShowInFolder(object sender, RoutedEventArgs e) => _window.HandleShowInFolder(sender, e);
    private void OnProperties(object sender, RoutedEventArgs e) => _window.HandleProperties(sender, e);
    private void OnSettings(object sender, RoutedEventArgs e) => _window.HandleSettings(sender, e);
    private void OnShortcuts(object sender, RoutedEventArgs e) => _window.HandleShortcuts(sender, e);
    private void OnAbout(object sender, RoutedEventArgs e) => _window.HandleAbout(sender, e);
    private void OnCloseDocument(object sender, RoutedEventArgs e) => _window.HandleCloseDocument(sender, e);
}
