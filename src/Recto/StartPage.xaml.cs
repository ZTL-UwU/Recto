using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Recto.Services;
using Windows.System;

namespace Recto;

/// <summary>The start page shown when no document is open, built lazily so file opens skip its XAML tree.</summary>
public sealed partial class StartPage : UserControl
{
    /// <summary>Smallest card slot, margin included; spare row width is shared out between the columns.</summary>
    private const double RecentCardMinWidth = 176;

    private readonly MainWindow _window;
    private List<RecentItem> _recentItems = [];
    private readonly ObservableCollection<RecentItem> _recentMatches = [];
    private readonly HashSet<RecentItem> _thumbnailsLoaded = [];

    public StartPage(MainWindow window)
    {
        _window = window;
        InitializeComponent();
        RecentGrid.ItemsSource = _recentMatches;
        RecentSearchBox.AddHandler(KeyDownEvent, new KeyEventHandler(OnRecentSearchKeyDown), true);
    }

    public void Refresh()
    {
        var recent = AppState.Preferences.RememberRecent ? AppState.Recent : [];
        _recentItems = recent.Select(r => new RecentItem(r)).ToList();
        _thumbnailsLoaded.Clear();
        bool any = _recentItems.Count > 0;
        EmptyState.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
        RecentHeader.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        FilterRecent();
    }

    public void FocusSearch()
    {
        if (RecentHeader.Visibility != Visibility.Visible) return;
        RecentSearchBox.Focus(FocusState.Keyboard);
        if (RecentSearchBox.FindDescendant<TextBox>() is { } recentBox) recentBox.SelectAll();
    }

    /// <summary>Shows the recent documents whose name or path contains every word typed in the search box.</summary>
    private void FilterRecent()
    {
        var terms = RecentSearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = terms.Length == 0
            ? _recentItems
            : _recentItems.Where(item => terms.All(t =>
                item.Name.Contains(t, StringComparison.CurrentCultureIgnoreCase) || item.Path.Contains(t, StringComparison.CurrentCultureIgnoreCase))).ToList();
        // Sync in place so only cards entering or leaving the filter animate; replacing ItemsSource replays every card's entrance on each keystroke.
        for (int i = _recentMatches.Count - 1; i >= 0; i--)
            if (!matches.Contains(_recentMatches[i])) _recentMatches.RemoveAt(i);
        for (int i = 0; i < matches.Count; i++)
            if (i == _recentMatches.Count || _recentMatches[i] != matches[i]) _recentMatches.Insert(i, matches[i]);
        RecentGrid.Visibility = matches.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentNoMatches.Visibility = _recentItems.Count > 0 && matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRecentContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not RecentItem item) return;
        if (_thumbnailsLoaded.Add(item)) LoadRecentThumbnail(item);
    }

    private void OnRecentGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (RecentGrid.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        double available = e.NewSize.Width - RecentGrid.Padding.Left - RecentGrid.Padding.Right;
        if (available <= 0) return;
        int columns = Math.Max(1, (int)(available / RecentCardMinWidth));
        // Rounded down so sub-pixel layout rounding can't push the last column onto the next row.
        panel.ItemWidth = Math.Floor(available / columns);
    }

    private void OnRecentSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => FilterRecent();

    // Enter opens the first match.
    private async void OnRecentSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (_recentMatches.Count > 0) await _window.OpenAsync(_recentMatches[0].Path);
    }

    private void OnRecentSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape || string.IsNullOrEmpty(RecentSearchBox.Text)) return;
        RecentSearchBox.Text = "";
        e.Handled = true;
    }

    private static async void LoadRecentThumbnail(RecentItem item)
    {
        try
        {
            string path = item.Entry.ThumbnailPath;
            if (!File.Exists(path)) return;
            var bytes = await File.ReadAllBytesAsync(path);
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(stream);
            item.Thumbnail = bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or COMException)
        {
        }
    }

    private void OnOpen(object sender, RoutedEventArgs e) => _window.HandleOpen(sender, e);

    private async void OnRecentClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is RecentItem item) await _window.OpenAsync(item.Path);
    }

    private void OnRecentRightTapped(object sender, RightTappedRoutedEventArgs e) => _window.HandleRecentRightTapped(sender, e);

    private void OnClearRecent(object sender, RoutedEventArgs e) => _window.HandleClearRecent(sender, e);
}
