using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Recto;

// The page counter in the title bar and the go-to-page input (Ctrl+L), created lazily on first use.
public sealed partial class MainWindow
{
    private StackPanel? _pageEditor;
    private TextBox? _pageBox;
    private TextBlock? _pageTotalText;
    private Border? _floatingGoToHost;
    private bool _pageEditorOpen;
    private bool _pageInputInvalid;
    private string _lastPageCounterText = "";

    private void UpdatePageCounter()
    {
        if (_document is null) return;
        int page = Viewer.CurrentPage;
        int total = _document.PageCount;
        string label = _document.GetPageLabel(page);
        string physical = (page + 1).ToString(CultureInfo.CurrentCulture);
        bool hasLabel = !string.Equals(label, physical, StringComparison.Ordinal);
        string text = hasLabel
            ? Strings.Format("PageCounterLabeled", label, physical, total)
            : Strings.Format("PageCounter", physical, total);
        if (text == _lastPageCounterText) return;
        _lastPageCounterText = text;
        PageCounterText.Text = text;
        AutomationProperties.SetName(PageCounterButton, hasLabel
            ? Strings.Format("PageCounterLabeledName", label, page + 1, total)
            : Strings.Format("PageCounterName", page + 1, total));
    }

    private void OnPageCounterClick(object sender, RoutedEventArgs e) => OpenGoToPage(FocusState.Programmatic);

    private void FocusGoToPage()
    {
        if (_document is null || _settingsOpen) return;
        if (_pageEditorOpen && _pageBox is not null)
        {
            _pageBox.Focus(FocusState.Keyboard);
            _pageBox.SelectAll();
            return;
        }
        OpenGoToPage(FocusState.Keyboard);
    }

    private StackPanel EnsurePageEditor()
    {
        if (_pageEditor is not null) return _pageEditor;
        _pageBox = new TextBox
        {
            Style = (Style)Application.Current.Resources["GoToPageTextBoxStyle"],
        };
        AutomationProperties.SetName(_pageBox, Strings.Get("GoToPageInputName"));
        Typography.SetNumeralAlignment(_pageBox, FontNumeralAlignment.Tabular);
        _pageBox.KeyDown += OnPageBoxKeyDown;
        _pageBox.TextChanged += OnPageBoxTextChanged;
        _pageBox.LostFocus += OnPageBoxLostFocus;

        _pageTotalText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SecondaryTextBlockStyle"],
            Margin = new Thickness(0, 0, 6, 0),
        };
        Typography.SetNumeralAlignment(_pageTotalText, FontNumeralAlignment.Tabular);

        _pageEditor = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        _pageEditor.Children.Add(_pageBox);
        _pageEditor.Children.Add(_pageTotalText);
        return _pageEditor;
    }

    private Border EnsureFloatingGoToHost()
    {
        if (_floatingGoToHost is not null) return _floatingGoToHost;
        _floatingGoToHost = new Border
        {
            Style = (Style)Application.Current.Resources["FloatingBorderStyle"],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 4, 6),
            Margin = new Thickness(0, 16, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
        };
        DocumentSurface.Children.Insert(DocumentSurface.Children.IndexOf(LoadingRing), _floatingGoToHost);
        return _floatingGoToHost;
    }

    private void AttachPageEditor(bool floating)
    {
        var editor = EnsurePageEditor();
        if (floating)
        {
            var host = EnsureFloatingGoToHost();
            if (editor.Parent == host) return;
            PageCounterHost.Children.Remove(editor);
            host.Child = editor;
        }
        else
        {
            if (editor.Parent == PageCounterHost) return;
            if (_floatingGoToHost is not null) _floatingGoToHost.Child = null;
            PageCounterHost.Children.Add(editor);
        }
    }

    private void OpenGoToPage(FocusState focusState)
    {
        if (_document is null || _settingsOpen) return;
        bool floating = _fullscreen;
        AttachPageEditor(floating);
        _pageTotalText!.Text = Strings.Format("PageTotal", _document.PageCount);
        _pageBox!.Text = _document.GetPageLabel(Viewer.CurrentPage);
        SetPageInputInvalid(false);

        if (floating)
        {
            _floatingGoToHost!.Visibility = Visibility.Visible;
            _pageEditor!.Visibility = Visibility.Visible;
        }
        else
        {
            PageCounterButton.Visibility = Visibility.Collapsed;
            _pageEditor!.Visibility = Visibility.Visible;
        }
        _pageEditorOpen = true;
        FrameworkElement host = floating ? _floatingGoToHost! : PageCounterHost;
        host.UpdateLayout();
        _pageBox.Focus(focusState);
        _pageBox.SelectAll();
    }

    private void CloseGoToPage(bool refocusViewer)
    {
        if (!_pageEditorOpen) return;
        _pageEditorOpen = false;
        SetPageInputInvalid(false);
        if (_pageEditor is not null) _pageEditor.Visibility = Visibility.Collapsed;
        if (_floatingGoToHost is not null) _floatingGoToHost.Visibility = Visibility.Collapsed;
        PageCounterButton.Visibility = Visibility.Visible;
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

    private void OnPageBoxTextChanged(object sender, TextChangedEventArgs e) => SetPageInputInvalid(false);

    private void OnPageBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (!_pageEditorOpen || _pageBox is null) return;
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
                    if (_pageEditorOpen && _pageBox is { FocusState: FocusState.Unfocused })
                        CloseGoToPage(refocusViewer: false);
                });
            }
            flyout.Closed += OnClosed;
            return;
        }
        CloseGoToPage(refocusViewer: false);
    }

    private async void CommitGoToPage()
    {
        if (!_pageEditorOpen || _document is null || _pageBox is null) return;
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
        if (!_pageEditorOpen || _document != document || _pageBox.Text.Trim() != text) return;
        if (document.FindPage(text) is { } page)
        {
            CloseGoToPage(refocusViewer: true);
            Viewer.GoToPage(page);
            return;
        }
        SetPageInputInvalid(true);
        _pageBox.SelectAll();
    }
}
