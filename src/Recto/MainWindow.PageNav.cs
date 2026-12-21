using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Recto;

// The go-to-page box (Ctrl+L): floats at the top of the document, created on first use.
public sealed partial class MainWindow
{
    private Border? _goToPage;
    private TextBox? _pageBox;
    private TextBlock? _pageTotalText;
    private bool _pageInputInvalid;

    private bool IsGoToPageOpen => _goToPage is { Visibility: Visibility.Visible };

    private void FocusGoToPage()
    {
        if (_document is null || _settingsOpen) return;
        if (!IsGoToPageOpen)
        {
            EnsureGoToPage().Visibility = Visibility.Visible;
            _pageTotalText!.Text = Strings.Format("PageTotal", _document.PageCount);
            _pageBox!.Text = _document.GetPageLabel(Viewer.CurrentPage);
            SetPageInputInvalid(false);
            _goToPage!.UpdateLayout();
        }
        _pageBox!.Focus(FocusState.Keyboard);
        _pageBox.SelectAll();
    }

    private Border EnsureGoToPage()
    {
        if (_goToPage is not null) return _goToPage;
        _pageBox = new TextBox { Style = (Style)Application.Current.Resources["GoToPageTextBoxStyle"] };
        AutomationProperties.SetName(_pageBox, Strings.Get("GoToPageInputName"));
        Typography.SetNumeralAlignment(_pageBox, FontNumeralAlignment.Tabular);
        _pageBox.KeyDown += OnPageBoxKeyDown;
        _pageBox.TextChanged += (_, _) => SetPageInputInvalid(false);
        _pageBox.LostFocus += OnPageBoxLostFocus;

        _pageTotalText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SecondaryTextBlockStyle"],
            Margin = new Thickness(0, 0, 6, 0),
        };
        Typography.SetNumeralAlignment(_pageTotalText, FontNumeralAlignment.Tabular);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(_pageBox);
        row.Children.Add(_pageTotalText);
        _goToPage = new Border
        {
            Style = (Style)Application.Current.Resources["FloatingBorderStyle"],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 4, 6),
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Child = row,
        };
        DocumentSurface.Children.Insert(DocumentSurface.Children.IndexOf(LoadingRing), _goToPage);
        return _goToPage;
    }

    private void CloseGoToPage(bool refocusViewer)
    {
        if (!IsGoToPageOpen) return;
        _goToPage!.Visibility = Visibility.Collapsed;
        SetPageInputInvalid(false);
        if (refocusViewer && _document is not null && !_settingsOpen) Viewer.Focus(FocusState.Programmatic);
    }

    private void SetPageInputInvalid(bool invalid)
    {
        if (_pageInputInvalid == invalid || _pageBox is null) return;
        _pageInputInvalid = invalid;
        VisualStateManager.GoToState(_pageBox, invalid ? "Invalid" : "Valid", false);
    }

    private void OnPageBoxKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            CommitGoToPage();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseGoToPage(refocusViewer: true);
        }
    }

    private void OnPageBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (!IsGoToPageOpen || _pageBox is null) return;
        // Right-clicking for Copy/Paste opens a flyout that temporarily takes focus.
        var flyout = _pageBox.ContextFlyout is { IsOpen: true } context ? context
            : _pageBox.SelectionFlyout is { IsOpen: true } selection ? selection
            : null;
        if (flyout is not null)
        {
            void OnClosed(object? s, object args)
            {
                flyout.Closed -= OnClosed;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (_pageBox is { FocusState: FocusState.Unfocused }) CloseGoToPage(refocusViewer: false);
                });
            }
            flyout.Closed += OnClosed;
            return;
        }
        CloseGoToPage(refocusViewer: false);
    }

    private async void CommitGoToPage()
    {
        if (!IsGoToPageOpen || _document is null || _pageBox is null) return;
        string text = _pageBox.Text.Trim();
        if (text.Length == 0)
        {
            CloseGoToPage(refocusViewer: true);
            return;
        }
        var document = _document;
        // Labels can still be loading in the background; done already, this completes synchronously.
        try
        {
            await document.EnsurePageLabelsAsync();
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!IsGoToPageOpen || _document != document || _pageBox.Text.Trim() != text) return;
        if (document.FindPage(text) is { } page)
        {
            CloseGoToPage(refocusViewer: true);
            Viewer.JumpToPage(page);
            return;
        }
        SetPageInputInvalid(true);
        _pageBox.SelectAll();
    }
}
