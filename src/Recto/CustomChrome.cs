using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Recto;

/// <summary>
/// Experiment (RECTO_EXP=chrome): the window's title bar without <see cref="AppWindowTitleBar"/>. Extending content
/// into it has Windows App SDK build a hidden native title bar with its own caption buttons, which costs 60–80 ms
/// per window at startup. Instead, the caption is taken out of the frame with WM_NCCALCSIZE, the caption buttons are
/// XAML, and <see cref="InputNonClientPointerSource"/> marks where the window can be dragged and resized from, and the
/// maximize button so that it shows Snap Layouts.
/// </summary>
internal sealed unsafe class CustomChrome
{
    public static readonly bool On = Environment.GetEnvironmentVariable("RECTO_EXP") == "chrome";

    private const double ButtonWidth = 46, ButtonHeight = 32;
    private readonly Window _window;
    private readonly IntPtr _hwnd;
    private readonly FrameworkElement _titleBar;
    private readonly FrameworkElement _root;
    private readonly StackPanel _buttons;
    private readonly Button _minimize, _maximize, _close;
    private readonly FontIcon _maximizeGlyph;
    private readonly InputNonClientPointerSource _nonClient;
    private GCHandle _self;
    private bool _hidden;
    private bool _maximizeHover, _maximizePressed, _trackingLeave;
    private RectInt32[] _caption = [], _passthrough = [], _maximizeRect = [], _top = [];

    /// <param name="titleBar">The bar the window is dragged by; anything clickable in it stays clickable.</param>
    /// <param name="host">A grid holding <paramref name="titleBar"/> in its first row, which the caption buttons are added to.</param>
    public CustomChrome(Window window, FrameworkElement titleBar, Grid host)
    {
        _window = window;
        _titleBar = titleBar;
        _root = host;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

        _minimize = CreateButton("", "CaptionMinimize", out _);
        _maximize = CreateButton("", "CaptionMaximize", out _maximizeGlyph);
        _close = CreateButton("", "CaptionClose", out _);
        // Red when the pointer is over it, as Windows' own.
        var red = Windows.UI.Color.FromArgb(0xFF, 0xC4, 0x2B, 0x1C);
        _close.Resources["CaptionButtonBackgroundPointerOver"] = new SolidColorBrush(red);
        _close.Resources["CaptionButtonBackgroundPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(0xE6, 0xC4, 0x2B, 0x1C));
        _close.Resources["CaptionButtonForegroundPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.White);
        _close.Resources["CaptionButtonForegroundPressed"] = new SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF));
        _minimize.Click += (_, _) => (_window.AppWindow.Presenter as OverlappedPresenter)?.Minimize();
        _close.Click += (_, _) => PostMessageW(_hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);

        _buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        _buttons.Children.Add(_minimize);
        _buttons.Children.Add(_maximize);
        _buttons.Children.Add(_close);
        host.Children.Add(_buttons);
        titleBar.Margin = new Thickness(0, 0, 3 * ButtonWidth, 0);

        _self = GCHandle.Alloc(this);
        SetWindowSubclass(_hwnd, &SubclassProc, 1, (nuint)(nint)GCHandle.ToIntPtr(_self));
        // Has the frame measured again, without the caption.
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        _nonClient = InputNonClientPointerSource.GetForWindowId(window.AppWindow.Id);
        _nonClient.PointerExited += (_, e) => { if (e.RegionKind == NonClientRegionKind.Maximize) SetMaximizeState(false, false); };
        window.AppWindow.Changed += (_, e) => { if (e.DidPresenterChange || e.DidSizeChange) UpdateMaximized(); };
        window.Activated += (_, e) => SetActive(e.WindowActivationState != WindowActivationState.Deactivated);
        host.ActualThemeChanged += (_, _) => UpdateTheme();
        // Whatever moves in the title bar (a button shown, the window resized) moves the regions with it.
        host.LayoutUpdated += (_, _) => UpdateRegions();
        // Moving from the maximize button onto the content, which Windows doesn't say is leaving it.
        host.AddHandler(UIElement.PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler((_, _) => SetMaximizeState(false, false)), true);
        UpdateMaximized();
    }

    private static Button CreateButton(string glyph, string name, out FontIcon icon)
    {
        icon = new FontIcon { Glyph = glyph, FontSize = 10 };
        var button = new Button { Content = icon, Style = (Style)Application.Current.Resources["CaptionButtonStyle"] };
        string text = Strings.Get(name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
        return button;
    }

    /// <summary>Hides the title bar's buttons and regions, in full screen.</summary>
    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        _buttons.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        UpdateRegions();
    }

    /// <summary>Window borders and menus follow the theme of the content.</summary>
    public void UpdateTheme()
    {
        int dark = _root.ActualTheme == ElementTheme.Dark ? 1 : 0;
        DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, &dark, sizeof(int));
    }

    private bool IsMaximized => _window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };

    private void UpdateMaximized()
    {
        bool maximized = IsMaximized;
        _maximizeGlyph.Glyph = maximized ? "" : "";
        string text = Strings.Get(maximized ? "CaptionRestore" : "CaptionMaximize");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_maximize, text);
        UpdateRegions();
    }

    private void SetActive(bool active)
    {
        foreach (var button in new[] { _minimize, _maximize, _close }) VisualStateManager.GoToState(button, active ? "Active" : "Inactive", false);
    }

    private void UpdateRegions()
    {
        if (_titleBar.XamlRoot is not { } xamlRoot) return;
        double scale = xamlRoot.RasterizationScale;
        if (_hidden)
        {
            Set(NonClientRegionKind.Caption, ref _caption, []);
            Set(NonClientRegionKind.Passthrough, ref _passthrough, []);
            Set(NonClientRegionKind.Maximize, ref _maximizeRect, []);
            Set(NonClientRegionKind.TopBorder, ref _top, []);
            return;
        }
        Set(NonClientRegionKind.Caption, ref _caption, [Bounds(_titleBar, scale)]);
        var passthrough = new List<RectInt32>();
        CollectClickable(_titleBar, scale, passthrough);
        Set(NonClientRegionKind.Passthrough, ref _passthrough, [.. passthrough]);
        Set(NonClientRegionKind.Maximize, ref _maximizeRect, [Bounds(_maximize, scale)]);
        // Resizing from the top edge, which is in the content now. Not when maximized, where there's nothing to resize.
        int border = (int)GetSystemMetricsForDpi(SM_CYSIZEFRAME, GetDpiForWindow(_hwnd));
        Set(NonClientRegionKind.TopBorder, ref _top, IsMaximized ? [] : [new RectInt32(0, 0, (int)Math.Ceiling(_root.ActualWidth * scale), border)]);
    }

    private void Set(NonClientRegionKind kind, ref RectInt32[] current, RectInt32[] rects)
    {
        if (current.AsSpan().SequenceEqual(rects)) return;
        current = rects;
        _nonClient.SetRegionRects(kind, rects);
    }

    private static void CollectClickable(DependencyObject parent, double scale, List<RectInt32> rects)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is not FrameworkElement child || child.Visibility != Visibility.Visible) continue;
            if (child is ButtonBase or TextBox or AutoSuggestBox)
            {
                if (child.ActualWidth > 0) rects.Add(Bounds(child, scale));
            }
            else CollectClickable(child, scale, rects);
        }
    }

    private static RectInt32 Bounds(FrameworkElement element, double scale)
    {
        var rect = element.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
        int x = (int)Math.Round(rect.X * scale), y = (int)Math.Round(rect.Y * scale);
        return new RectInt32(x, y, (int)Math.Round(rect.Right * scale) - x, (int)Math.Round(rect.Bottom * scale) - y);
    }

    private void SetMaximizeState(bool hover, bool pressed)
    {
        if (_maximizeHover == hover && _maximizePressed == pressed) return;
        _maximizeHover = hover;
        _maximizePressed = pressed;
        VisualStateManager.GoToState(_maximize, pressed ? "Pressed" : hover ? "PointerOver" : "Normal", false);
    }

    private void ToggleMaximized()
    {
        if (_window.AppWindow.Presenter is not OverlappedPresenter presenter) return;
        if (presenter.State == OverlappedPresenterState.Maximized) presenter.Restore();
        else presenter.Maximize();
    }

    /// <summary>The maximize button is in the non-client area, where Windows sends its pointer input to the window.</summary>
    private bool OnMaximizeMessage(uint msg)
    {
        switch (msg)
        {
            case WM_NCMOUSEMOVE or WM_NCPOINTERUPDATE:
                SetMaximizeState(true, _maximizePressed);
                if (!_trackingLeave)
                {
                    var track = new TRACKMOUSEEVENT { cbSize = (uint)sizeof(TRACKMOUSEEVENT), dwFlags = TME_LEAVE | TME_NONCLIENT, hwndTrack = _hwnd };
                    _trackingLeave = TrackMouseEvent(ref track);
                }
                return false;
            case WM_NCLBUTTONDOWN or WM_NCLBUTTONDBLCLK or WM_NCPOINTERDOWN:
                SetMaximizeState(true, true);
                return true;
            case WM_NCLBUTTONUP or WM_NCPOINTERUP:
                bool click = _maximizePressed;
                SetMaximizeState(true, false);
                if (click) ToggleMaximized();
                return true;
        }
        return false;
    }

    [UnmanagedCallersOnly]
    private static nint SubclassProc(IntPtr hwnd, uint msg, nuint wParam, nint lParam, nuint id, nuint data)
    {
        var chrome = (CustomChrome?)GCHandle.FromIntPtr((nint)data).Target;
        switch (msg)
        {
            case WM_NCCALCSIZE when wParam != 0:
            {
                // The frame Windows would have, without its caption: the content goes up to the top of the window.
                var rect = (RECT*)lParam;
                int top = rect->Top, left = rect->Left;
                nint result = DefSubclassProc(hwnd, msg, wParam, lParam);
                // A maximized window hangs over the screen's edges by its border, which would cut off the content.
                if (result == 0) rect->Top = top + (IsZoomed(hwnd) ? rect->Left - left : 0);
                return result;
            }
            case WM_NCMOUSEMOVE or WM_NCLBUTTONDOWN or WM_NCLBUTTONDBLCLK or WM_NCLBUTTONUP:
                if (chrome is not null && wParam == HTMAXBUTTON) { if (chrome.OnMaximizeMessage(msg)) return 0; }
                else chrome?.SetMaximizeState(false, false);
                break;
            case WM_NCPOINTERUPDATE or WM_NCPOINTERDOWN or WM_NCPOINTERUP:
                if (chrome is not null && (wParam >> 16 & 0xFFFF) == HTMAXBUTTON) { if (chrome.OnMaximizeMessage(msg)) return 0; }
                else chrome?.SetMaximizeState(false, false);
                break;
            case WM_NCMOUSELEAVE:
                if (chrome is not null)
                {
                    chrome._trackingLeave = false;
                    chrome.SetMaximizeState(false, false);
                }
                break;
            case WM_NCDESTROY:
                RemoveWindowSubclass(hwnd, &SubclassProc, id);
                if (chrome is not null) chrome._self.Free();
                break;
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private const uint WM_NCDESTROY = 0x82, WM_NCCALCSIZE = 0x83, WM_NCMOUSEMOVE = 0xA0, WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONUP = 0xA2,
        WM_NCLBUTTONDBLCLK = 0xA3, WM_SYSCOMMAND = 0x112, WM_NCPOINTERUPDATE = 0x241, WM_NCPOINTERDOWN = 0x242, WM_NCPOINTERUP = 0x243,
        WM_NCMOUSELEAVE = 0x2A2;
    private const nuint HTMAXBUTTON = 9, SC_CLOSE = 0xF060;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
    private const uint TME_LEAVE = 0x2, TME_NONCLIENT = 0x10;
    private const int SM_CYSIZEFRAME = 33, DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, delegate* unmanaged<IntPtr, uint, nuint, nint, nuint, nuint, nint> proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, delegate* unmanaged<IntPtr, uint, nuint, nint, nuint, nuint, nint> proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(IntPtr hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT track);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, void* value, int size);
}
