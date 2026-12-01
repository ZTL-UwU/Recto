using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Recto;

/// <summary>
/// The window's title bar, drawn without <see cref="AppWindowTitleBar"/>. Extending content into the title bar the usual
/// way has Windows App SDK build a native title bar behind it, with caption buttons of its own, which holds up opening
/// each window by 60–80 ms. Instead, the caption is taken off the window's frame (WM_NCCALCSIZE), the caption buttons
/// are XAML, and <see cref="InputNonClientPointerSource"/> tells Windows where the window is dragged and resized from,
/// and where its maximize button is, so that it shows Snap Layouts.
/// </summary>
internal sealed unsafe class CustomChrome
{
    private readonly Window _window;
    private readonly IntPtr _hwnd;
    private readonly FrameworkElement _titleBar;
    private readonly FrameworkElement _captionButtons;
    private readonly Button _minimize, _maximize, _close;
    private readonly InputNonClientPointerSource _nonClient;
    private readonly HashSet<FrameworkElement> _watched = [];
    private GCHandle _self;
    private bool _hidden, _updateQueued, _detached;
    private bool _maximizeHover, _maximizePressed, _trackingLeave;
    private RectInt32[] _caption = [], _passthrough = [], _maximizeRect = [], _top = [];

    /// <param name="titleBar">The bar the window is dragged by; anything clickable in it stays clickable.</param>
    /// <param name="captionButtons">The panel holding <paramref name="minimize"/>, <paramref name="maximize"/> and <paramref name="close"/>.</param>
    public CustomChrome(Window window, FrameworkElement titleBar, FrameworkElement captionButtons, Button minimize, Button maximize, Button close)
    {
        _window = window;
        _titleBar = titleBar;
        _captionButtons = captionButtons;
        _minimize = minimize;
        _maximize = maximize;
        _close = close;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

        _minimize.Click += OnMinimizeClick;
        // Pointer input on the maximize button goes to the window (see OnMaximizeMessage); this is for UI Automation.
        _maximize.Click += OnMaximizeClick;
        _close.Click += OnCloseClick;

        _self = GCHandle.Alloc(this);
        SetWindowSubclass(_hwnd, &SubclassProc, 1, (nuint)(nint)GCHandle.ToIntPtr(_self));
        // Has the frame measured again, without the caption.
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        _nonClient = InputNonClientPointerSource.GetForWindowId(window.AppWindow.Id);
        _nonClient.PointerExited += OnNonClientPointerExited;
        window.AppWindow.Changed += OnAppWindowChanged;
        window.Activated += OnActivated;
        titleBar.ActualThemeChanged += OnActualThemeChanged;
        titleBar.Loaded += OnTitleBarLoaded;
        // Moving from the maximize button onto the content, which Windows doesn't count as leaving it.
        captionButtons.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnContentPointerMoved), true);
        titleBar.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnContentPointerMoved), true);
        UpdateMaximized();
    }

    /// <summary>Lets go of the window's events, so that they don't keep it alive once closed.</summary>
    public void Detach()
    {
        if (_detached) return;
        _detached = true;
        _nonClient.PointerExited -= OnNonClientPointerExited;
        _window.AppWindow.Changed -= OnAppWindowChanged;
        _window.Activated -= OnActivated;
        if (_titleBar.XamlRoot is { } root) root.Changed -= OnXamlRootChanged;
        foreach (var element in _watched) element.SizeChanged -= OnTitleBarSizeChanged;
        _watched.Clear();
    }

    /// <summary>Hides the caption buttons and lets go of the title bar's regions, in full screen.</summary>
    public void SetHidden(bool hidden)
    {
        _hidden = hidden;
        _captionButtons.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        QueueUpdate();
    }

    /// <summary>The window's border and menu follow the theme of the content, as the caption buttons do.</summary>
    public void UpdateTheme()
    {
        int dark = _titleBar.ActualTheme == ElementTheme.Dark ? 1 : 0;
        DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, &dark, sizeof(int));
    }

    private bool IsMaximized => _window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized };

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => (_window.AppWindow.Presenter as OverlappedPresenter)?.Minimize();

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximized();

    // As Windows' own close button does, so the window can still ask about unsaved changes.
    private void OnCloseClick(object sender, RoutedEventArgs e) => PostMessageW(_hwnd, WM_SYSCOMMAND, SC_CLOSE, 0);

    private void OnNonClientPointerExited(InputNonClientPointerSource sender, NonClientPointerEventArgs e)
    {
        if (e.RegionKind == NonClientRegionKind.Maximize) SetMaximizeState(false, false);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs e)
    {
        if (e.DidPresenterChange || e.DidSizeChange) UpdateMaximized();
    }

    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        string state = e.WindowActivationState == WindowActivationState.Deactivated ? "Inactive" : "Active";
        foreach (var button in new[] { _minimize, _maximize, _close }) VisualStateManager.GoToState(button, state, false);
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args) => UpdateTheme();

    private void OnTitleBarLoaded(object sender, RoutedEventArgs e)
    {
        _titleBar.Loaded -= OnTitleBarLoaded;
        if (!_detached && _titleBar.XamlRoot is { } root) root.Changed += OnXamlRootChanged;
        // Its theme is only settled once it's in the window.
        UpdateTheme();
        QueueUpdate();
    }

    // The scale changed (moved to another screen), and with it the regions' pixels.
    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => QueueUpdate();

    private void OnTitleBarSizeChanged(object sender, SizeChangedEventArgs e) => QueueUpdate();

    private void OnContentPointerMoved(object sender, PointerRoutedEventArgs e) => SetMaximizeState(false, false);

    private void UpdateMaximized()
    {
        bool maximized = IsMaximized;
        ((FontIcon)_maximize.Content).Glyph = maximized ? "" : "";
        AutomationProperties.SetName(_maximize, Strings.Get(maximized ? "CaptionRestore" : "CaptionMaximize"));
        QueueUpdate();
    }

    /// <summary>Updates the regions once the layout that moved the title bar's contents is done.</summary>
    private void QueueUpdate()
    {
        if (_updateQueued || _detached) return;
        _updateQueued = true;
        _window.DispatcherQueue.TryEnqueue(() =>
        {
            _updateQueued = false;
            UpdateRegions();
        });
    }

    private void UpdateRegions()
    {
        if (_detached || _titleBar.XamlRoot is not { } root) return;
        double scale = root.RasterizationScale;
        // Something in the title bar shown or hidden, resized or moved changes the size of something in it, which is
        // watched; anything new in it is watched from now on.
        Watch(_titleBar);
        var passthrough = new List<RectInt32>();
        Walk(_titleBar, !_hidden, scale, passthrough);
        if (_hidden)
        {
            Set(NonClientRegionKind.Caption, ref _caption, []);
            Set(NonClientRegionKind.Passthrough, ref _passthrough, []);
            Set(NonClientRegionKind.Maximize, ref _maximizeRect, []);
            Set(NonClientRegionKind.TopBorder, ref _top, []);
            return;
        }
        Set(NonClientRegionKind.Caption, ref _caption, [Bounds(_titleBar, scale)]);
        Set(NonClientRegionKind.Passthrough, ref _passthrough, [.. passthrough]);
        Set(NonClientRegionKind.Maximize, ref _maximizeRect, [Bounds(_maximize, scale)]);
        // Resizing from the top edge, which is in the content now: not over the caption buttons, which go up to the
        // edge as Windows' own do, nor when maximized, where there's nothing to resize.
        int border = GetSystemMetricsForDpi(SM_CYSIZEFRAME, GetDpiForWindow(_hwnd));
        Set(NonClientRegionKind.TopBorder, ref _top, IsMaximized ? [] : [new RectInt32(0, 0, Bounds(_captionButtons, scale).X, border)]);
    }

    private void Set(NonClientRegionKind kind, ref RectInt32[] current, RectInt32[] rects)
    {
        if (current.AsSpan().SequenceEqual(rects)) return;
        current = rects;
        _nonClient.SetRegionRects(kind, rects);
    }

    private void Watch(FrameworkElement element)
    {
        if (_watched.Add(element)) element.SizeChanged += OnTitleBarSizeChanged;
    }

    /// <summary>Watches what's in <paramref name="parent"/>, and collects where the controls in it that are shown are.</summary>
    private void Walk(DependencyObject parent, bool shown, double scale, List<RectInt32> clickable)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is not FrameworkElement child) continue;
            Watch(child);
            bool visible = shown && child.Visibility == Visibility.Visible;
            if (child is ButtonBase or TextBox or AutoSuggestBox)
            {
                if (visible && child.ActualWidth > 0) clickable.Add(Bounds(child, scale));
            }
            else Walk(child, visible, scale, clickable);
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

    /// <summary>
    /// Pointer input on the maximize button, which Windows sends to the window as it's in the non-client area. Returns
    /// whether it's been handled, which keeps Windows from tracking a click on a maximize button of its own.
    /// </summary>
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
                if (result != 0) return result;
                if (!IsZoomed(hwnd)) rect->Top = top;
                else
                {
                    // A maximized window hangs over the screen's edges by its border, which would cut off the content.
                    rect->Top = top + (rect->Left - left);
                    LeaveRoomForAutoHideTaskbars(hwnd, rect);
                }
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

    /// <summary>
    /// A maximized window covering the whole screen keeps a taskbar that hides itself from showing again, as that
    /// takes the pointer reaching the screen's edge over it. So it leaves a sliver of the screen free on that edge.
    /// </summary>
    private static void LeaveRoomForAutoHideTaskbars(IntPtr hwnd, RECT* rect)
    {
        // Asking for the bar on an edge also finds a taskbar that doesn't hide itself.
        var state = new APPBARDATA { cbSize = (uint)sizeof(APPBARDATA) };
        if ((SHAppBarMessage(ABM_GETSTATE, ref state) & ABS_AUTOHIDE) == 0) return;
        var info = new MONITORINFO { cbSize = (uint)sizeof(MONITORINFO) };
        if (!GetMonitorInfoW(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), ref info)) return;
        for (uint edge = ABE_LEFT; edge <= ABE_BOTTOM; edge++)
        {
            var bar = new APPBARDATA { cbSize = (uint)sizeof(APPBARDATA), uEdge = edge, rc = info.rcMonitor };
            if (SHAppBarMessage(ABM_GETAUTOHIDEBAREX, ref bar) == 0) continue;
            switch (edge)
            {
                case ABE_LEFT: rect->Left += AutoHideSliver; break;
                case ABE_TOP: rect->Top += AutoHideSliver; break;
                case ABE_RIGHT: rect->Right -= AutoHideSliver; break;
                case ABE_BOTTOM: rect->Bottom -= AutoHideSliver; break;
            }
        }
    }

    private const int AutoHideSliver = 2;
    private const uint WM_NCDESTROY = 0x82, WM_NCCALCSIZE = 0x83, WM_NCMOUSEMOVE = 0xA0, WM_NCLBUTTONDOWN = 0xA1, WM_NCLBUTTONUP = 0xA2,
        WM_NCLBUTTONDBLCLK = 0xA3, WM_SYSCOMMAND = 0x112, WM_NCPOINTERUPDATE = 0x241, WM_NCPOINTERDOWN = 0x242, WM_NCPOINTERUP = 0x243,
        WM_NCMOUSELEAVE = 0x2A2;
    private const nuint HTMAXBUTTON = 9, SC_CLOSE = 0xF060;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
    private const uint TME_LEAVE = 0x2, TME_NONCLIENT = 0x10;
    private const nuint ABS_AUTOHIDE = 1;
    private const uint MONITOR_DEFAULTTONEAREST = 2, ABM_GETSTATE = 4, ABM_GETAUTOHIDEBAREX = 0xB, ABE_LEFT = 0, ABE_TOP = 1, ABE_RIGHT = 2, ABE_BOTTOM = 3;
    private const int SM_CYSIZEFRAME = 33, DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public IntPtr hwndTrack; public uint dwHoverTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public uint cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA { public uint cbSize; public IntPtr hWnd; public uint uCallbackMessage, uEdge; public RECT rc; public nint lParam; }

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, delegate* unmanaged<IntPtr, uint, nuint, nint, nuint, nuint, nint> proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, delegate* unmanaged<IntPtr, uint, nuint, nint, nuint, nuint, nint> proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(IntPtr hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT track);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MONITORINFO info);
    [DllImport("shell32.dll")] private static extern nuint SHAppBarMessage(uint message, ref APPBARDATA data);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, void* value, int size);
}
