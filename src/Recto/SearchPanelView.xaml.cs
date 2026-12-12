using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Recto.Controls;

namespace Recto;

/// <summary>Sidebar search panel, built lazily on first Ctrl+F.</summary>
public sealed partial class SearchPanelView : UserControl
{
    private readonly MainWindow _window;

    public SearchPanelView(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        ScrollBarHideFix.Attach(SearchResultList);
        SearchBox.AddHandler(KeyDownEvent, new KeyEventHandler(window.HandleSearchKeyDown), true);
        // Once the results list is scrolled, results listed after that leave it where it is.
        SearchResultList.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => window.ClearSearchResultAtTop()), true);
        SearchResultList.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => window.ClearSearchResultAtTop()), true);
        SearchResultList.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => window.ClearSearchResultAtTop()), true);
    }

    internal AutoSuggestBox Box => SearchBox;
    internal TextBlock Status => SearchStatus;
    internal ToggleButton MatchCase => MatchCaseToggle;
    internal ToggleButton WholeWord => WholeWordToggle;
    internal ListView Results => SearchResultList;

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => _window.HandleSearchTextChanged(sender, args);
    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) => _window.HandleSearchSubmitted(sender, args);
    private void OnSearchOptionChanged(object sender, RoutedEventArgs e) => _window.HandleSearchOptionChanged(sender, e);
    private void OnPreviousResult(object sender, RoutedEventArgs e) => _window.HandlePreviousResult(sender, e);
    private void OnNextResult(object sender, RoutedEventArgs e) => _window.HandleNextResult(sender, e);
    private void OnSearchResultClick(object sender, ItemClickEventArgs e) => _window.HandleSearchResultClick(sender, e);
    private void OnSearchContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) => _window.HandleSearchContainerContentChanging(sender, args);
}
