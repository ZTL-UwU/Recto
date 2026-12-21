using Recto.Pdf;
using Recto.Services;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using ZoomMode = Recto.Services.ZoomMode;

namespace Recto.Controls;

/// <summary>
/// The scrolling, zoomable document surface. Pages are laid out at 100% (1pt = 96/72 DIP) and
/// the ScrollViewer's zoom factor is the user-visible zoom level; pages are re-rendered at the
/// effective resolution whenever zooming settles.
/// </summary>
public sealed partial class DocumentView : UserControl
{
    public const double BaseScale = 96.0 / 72.0;
    public const double MinZoom = 0.1;
    public const double MaxZoom = 10;

    private readonly record struct Row(int FirstPage, int PageCount, double Top, double Bottom);

    private readonly record struct TextPosition(int Page, int Caret) : IComparable<TextPosition>
    {
        public int CompareTo(TextPosition other) => Page != other.Page ? Page.CompareTo(other.Page) : Caret.CompareTo(other.Caret);
    }

    private readonly Grid _root = new();
    private readonly ScrollViewer _scroller;
    private readonly Canvas _host = new() { Background = new SolidColorBrush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top };
    private Border? _statusPill;
    private TextBlock? _statusText;
    private readonly Dictionary<int, PageView> _views = [];
    private readonly Dictionary<int, PageText> _texts = [];
    /// <summary>Text loads in progress, cancelled when their page leaves the view.</summary>
    private readonly Dictionary<int, (CancellationTokenSource Cts, WorkPriority Priority)> _textLoading = [];
    private readonly Dictionary<int, List<SearchHit>> _searchHits = [];
    private List<Row> _rows = [];
    private readonly HashSet<int> _wantedScratch = [];
    private readonly HashSet<int> _keepScratch = [];
    private readonly List<int> _removeScratch = [];
    private Rect[] _pageRects = [];
    private PdfDocument? _document;

    private int _rotation;
    private bool _continuous = true;
    private bool _dual;
    private bool _oddPagesLeft;
    private bool _inverted;
    private bool _presentation;
    /// <summary>
    /// Scroll bars stay hidden until the first page has been shown: realizing their WinUI templates on the
    /// initial document frame pulls in their hover acrylic brush and delays DWM composition by ~35–45 ms.
    /// </summary>
    private bool _scrollBarsDeferred = true;
    private (bool Continuous, bool Dual, ZoomMode Mode, double Zoom) _beforePresentation;
    /// <summary>
    /// Target view of a <see cref="SetPresentation"/> transition while the window finishes switching
    /// between FullScreen and Overlapped: the async resize can drop an in-flight ChangeView.
    /// </summary>
    private (int Page, double? CustomZoom)? _presentationTarget;
    private int _presentationSyncRemaining;
    private bool _switchingPresentation;
    private bool _syncPendingView;
    private ZoomMode _zoomMode = ZoomMode.FitWidth;
    private int _currentPage;
    private int _currentRow;
    private double _lastZoom = 1;
    /// <summary>The zoom pages were last rendered for.</summary>
    private double _renderedZoom;
    private float? _pendingZoom;
    /// <summary>Position (in unzoomed content coordinates) of a scroll request that hasn't been applied yet.</summary>
    private double? _pendingContentX, _pendingContentY;
    /// <summary>The zoom of the last view the scroller settled on.</summary>
    private double _settledZoom = 1;
    /// <summary>While the scroller zooms by a gesture, the content in view, which its offsets can't tell.</summary>
    private Rect? _zoomingView;
    private SearchHit? _currentHit;
    /// <summary>
    /// A place in the document: the top left of the view, from the top left of page <see cref="Page"/> (laid out at
    /// 100% and turned by <see cref="Rotation"/>), so it stays put however the view is zoomed or the pages are laid out.
    /// </summary>
    private readonly record struct ViewPlace(int Page, Point Offset, int Rotation);
    /// <summary>Where deliberate jumps (links, the outline, search hits) came from, for Back and Forward.</summary>
    private readonly NavigationHistory<ViewPlace> _history = new();
    /// <summary>The content in view when pages were last realized, to tell a scroll from a jump.</summary>
    private Rect _lastVisible = Rect.Empty;
    /// <summary>Realizes the pages around the view once it has stopped jumping.</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _prefetchTimer;
    /// <summary>Renders the pages in view at the zoom a pinch has stopped at, while the fingers are still down.</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _zoomRenderTimer;

    /// <summary>A page kept on screen at <see cref="Rect"/>, where it showed before the view jumped, until the pages it jumped to show.</summary>
    private readonly record struct HeldPage(PageView View, Rect Rect);
    /// <summary>The longest pages are held, in milliseconds: a page that takes longer to render shows blank meanwhile, as without holding.</summary>
    private const int HoldLimit = 100;
    /// <summary>Pages held on screen over the view a jump went to, whose own pages are hidden until they've all shown.</summary>
    private List<HeldPage> _held = [];
    /// <summary>The pages in view, taken out of <see cref="_views"/> while a jump is made, to be held if it moves them all out of view.</summary>
    private List<HeldPage>? _leaving;
    /// <summary>Jumps in progress: one can make another (a search hit turns to its page).</summary>
    private int _jumpDepth;
    /// <summary>The content in view, the zoom and the centring gap when the outermost jump in progress started.</summary>
    private Rect _jumpFrom;
    private double _jumpZoom;
    private Point _jumpGap;
    /// <summary>The view the held pages wait for, at <see cref="_holdZoom"/>, and the pages in it.</summary>
    private Rect _holdView;
    private double _holdZoom;
    private int[] _holdPages = [];
    /// <summary>The scroll the jump made hasn't landed yet: any other change of view moves the view from under the held pages.</summary>
    private bool _holdLanding;
    /// <summary>Shows the pages a jump went to after <see cref="HoldLimit"/>, ready or not.</summary>
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _holdTimer;
    /// <summary>A link target is rendered ahead, see <see cref="RenderLinkTarget"/>.</summary>
    private bool _linkAhead;
    /// <summary>The link was followed: what the pages realized next don't take of it is dropped then.</summary>
    private bool _discardLinkAhead;

    private TextPosition? _selectionAnchor;
    private TextPosition? _selectionFocus;
    private bool _pointerDown;
    private bool _dragging;
    private Point _pressPoint;
    private PdfLink? _pressedLink;
    /// <summary>Where a selection starts if the press on <see cref="_pressedLink"/> turns into a drag.</summary>
    private TextPosition? _linkDragAnchor;
    private InputSystemCursorShape _cursor = InputSystemCursorShape.Arrow;

    // Middle-click scrolling: the view scrolls towards the pointer, faster the further it is from
    // where the button was pressed. A click leaves it on until the next click or key press;
    // holding the button and moving scrolls until it's released. With MiddleButtonBehavior.Drag,
    // the button drags the view instead, like grabbing the page, until it's released.
    private const double MiddleScrollDeadZone = 12;
    private const double MiddleScrollMarkerSize = 32;
    private readonly Canvas _middleScrollMarker = new() { Width = MiddleScrollMarkerSize, Height = MiddleScrollMarkerSize, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private bool _middleScroll;
    private bool _middleScrollHeld;
    /// <summary>Middle-click scrolling is a drag: the content follows the pointer.</summary>
    private bool _middleDrag;
    /// <summary>A key may have scrolled the view during a drag: the next move starts the drag again from there.</summary>
    private bool _middleDragRebase;
    private bool _swallowRightTap;
    private Point _middleScrollOrigin, _middleScrollPointer;
    private double _middleScrollX, _middleScrollY;
    private long _middleScrollTime;

    private readonly Brush _selectionBrush;
    private readonly Brush _searchBrush = new SolidColorBrush(Color.FromArgb(0x60, 0xFF, 0xD0, 0x00));
    /// <summary>Drawn over the current hit's search highlight; the two together come to #90FF8000 on any page.</summary>
    private readonly Brush _currentSearchBrush = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0x3A, 0x00));

    public DocumentView()
    {
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        _ctrlKeyHandler = (_, _) => UpdateScrollerZoomMode();
        var accent = Application.Current.Resources.TryGetValue("SystemAccentColor", out var a) && a is Color c ? c : Color.FromArgb(255, 0, 103, 192);
        _selectionBrush = new SolidColorBrush(Color.FromArgb(0x55, accent.R, accent.G, accent.B));
        _frame = new SelectionFrame(accent);

        _scroller = new ScrollViewer
        {
            ZoomMode = Microsoft.UI.Xaml.Controls.ZoomMode.Enabled,
            MinZoomFactor = (float)MinZoom,
            MaxZoomFactor = (float)MaxZoom,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            IsTabStop = false,
            Content = _host,
        };
        _scroller.ViewChanged += OnViewChanged;
        _prefetchTimer = DispatcherQueue.CreateTimer();
        _prefetchTimer.Interval = TimeSpan.FromMilliseconds(100);
        _prefetchTimer.IsRepeating = false;
        _zoomRenderTimer = DispatcherQueue.CreateTimer();
        _zoomRenderTimer.Interval = TimeSpan.FromMilliseconds(ZoomRenderInterval);
        _zoomRenderTimer.IsRepeating = false;
        _holdTimer = DispatcherQueue.CreateTimer();
        _holdTimer.Interval = TimeSpan.FromMilliseconds(HoldLimit);
        _holdTimer.IsRepeating = false;
        _scroller.SizeChanged += (_, _) => OnViewportSizeChanged();
        // Ctrl can change while another window has the keys, so it's checked again when the pointer comes back.
        _scroller.AddHandler(PointerEnteredEvent, new PointerEventHandler((_, _) => UpdateScrollerZoomMode()), true);
        _scroller.AddHandler(PointerMovedEvent, new PointerEventHandler((_, _) => UpdateScrollerZoomMode()), true);
        _root.Children.Add(_scroller);
        _root.Children.Add(_middleScrollMarker);
        Content = _root;

        _host.PointerPressed += OnPointerPressed;
        _host.PointerMoved += OnPointerMoved;
        _host.PointerReleased += OnPointerReleased;
        _host.PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer.PointerId == _formPointer) EndFormPress(e);
            if (e.Pointer.PointerId == _gesturePointer) FinishToolGesture();
            // Lost before it was released (a release lets go first, then follows the link), so it won't be followed.
            if (_pointerDown) DiscardLinkTarget();
            _pointerDown = false;
            _dragging = false;
            StopAutoScroll();
        };
        _host.PointerExited += (_, _) => { if (!_pointerDown && !_middleScroll) { SetStatus(null); SetCursor(InputSystemCursorShape.Arrow); } };
        _host.RightTapped += OnRightTapped;
        _host.PointerWheelChanged += OnFormWheel;
        AddHandler(PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
        AddHandler(KeyUpEvent, new KeyEventHandler(OnKeyUp), true);
        AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnPointerWheelChanged), true);
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnMiddleScrollPointerPressed), true);
        AddHandler(PointerMovedEvent, new PointerEventHandler(OnMiddleScrollPointerMoved), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler(OnMiddleScrollPointerReleased), true);
        PointerCaptureLost += (_, _) => { if (_middleScrollHeld) StopMiddleScroll(); };
        LostFocus += (_, _) => { StopMiddleScroll(); StopAutoScroll(); StopKeyScroll(); };
        // Neither XamlRoot nor the timer is a XAML element, so the garbage collector can't trace a cycle
        // through their handlers. Detach so they can't keep the view, and the window it was in, alive after closing.
        Loaded += (_, _) =>
        {
            if (_xamlRoot is not null || XamlRoot is null) return;
            _xamlRoot = XamlRoot;
            _xamlRoot.Changed += OnXamlRootChanged;
            _prefetchTimer.Tick += OnPrefetchTimerTick;
            _zoomRenderTimer.Tick += OnZoomRenderTimerTick;
            _holdTimer.Tick += OnHoldTimerTick;
            // Ctrl is watched across the whole window, as the keys may be going to anything in it.
            if (_xamlRoot.Content is UIElement content)
            {
                _keyRoot = content;
                content.AddHandler(PreviewKeyDownEvent, _ctrlKeyHandler, true);
                content.AddHandler(PreviewKeyUpEvent, _ctrlKeyHandler, true);
            }
        };
        Unloaded += (_, _) =>
        {
            StopMiddleScroll();
            StopAutoScroll();
            StopKeyScroll();
            Detach();
        };
    }

    private XamlRoot? _xamlRoot;

    /// <summary>Stops listening to the window's XamlRoot and timers. Closing a window doesn't unload its content, so it calls this.</summary>
    public void Detach()
    {
        if (_xamlRoot is null) return;
        _xamlRoot.Changed -= OnXamlRootChanged;
        _xamlRoot = null;
        _prefetchTimer.Stop();
        _prefetchTimer.Tick -= OnPrefetchTimerTick;
        _zoomRenderTimer.Stop();
        _zoomRenderTimer.Tick -= OnZoomRenderTimerTick;
        ReleaseHeld();
        _holdTimer.Tick -= OnHoldTimerTick;
        StopWheelZoom();
        _presentationTarget = null;
        _syncPendingView = false;
        _keyRoot?.RemoveHandler(PreviewKeyDownEvent, _ctrlKeyHandler);
        _keyRoot?.RemoveHandler(PreviewKeyUpEvent, _ctrlKeyHandler);
        _keyRoot = null;
    }

    private void OnPrefetchTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => UpdateRealization(true);

    private void OnHoldTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => ReleaseHeld();

    private void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => RefreshRendering();

    // ---------------------------------------------------------------- public surface

    public event EventHandler? CurrentPageChanged;
    /// <summary>Raised once a page in view has shown after <see cref="SetDocument"/>, for work that can wait for it.</summary>
    public event EventHandler? FirstPageShown;
    public event EventHandler? ZoomChanged;
    public event EventHandler? ViewSettingsChanged;
    public event EventHandler? SelectionChanged;
    /// <summary>Raised when the user edited annotations.</summary>
    public event EventHandler<int>? AnnotationsChanged;
    /// <summary>Raised when the user asked to search for the selected text.</summary>
    public event EventHandler? SearchRequested;
    /// <summary>Raised with a message when an annotation edit couldn't be made.</summary>
    public event EventHandler<string>? EditFailed;

    public PdfDocument? Document => _document;
    public int CurrentPage => _currentPage;
    public double Zoom => _pendingZoom ?? _scroller.ZoomFactor;
    /// <summary>The size of the view in DIPs, not counting its scroll bars.</summary>
    public Size ViewportSize => new(_scroller.ViewportWidth, _scroller.ViewportHeight);
    /// <summary>No page in view has shown since <see cref="SetDocument"/>.</summary>
    private bool _awaitingFirstPage;
    public ZoomMode ZoomMode => _zoomMode;
    public int PageRotation => _rotation;
    public bool IsContinuous => _continuous;
    public bool IsDual => _dual;
    public bool OddPagesLeft => _oddPagesLeft;
    public bool IsInverted => _inverted;
    public bool IsPresenting => _presentation;
    public bool HasSelection => GetSelection() is { } s && s.Start.CompareTo(s.End) < 0;
    /// <summary>Whether an open note or text box has text that isn't in the document yet.</summary>
    public bool HasDrafts => _noteEdits.Any(e => e.IsChanged) || _textEdit is { IsChanged: true };
    /// <summary>Whether a draft, or a drawing still being written, isn't in the document yet.</summary>
    public bool HasPendingEdits => HasDrafts || !_drawingEdits.IsCompleted || HasFormDraft || !_formCommit.IsCompleted;
    /// <summary>Changes whenever an open note's or text box's text does or a drawing edit starts, to tell whether anything was done since it was last read.</summary>
    public int DraftVersion { get; private set; }

    /// <param name="keepHistory">Back and Forward still go where they did: the same document was reloaded.</param>
    public void SetDocument(PdfDocument? document, RecentDocument? restore = null, bool keepHistory = false)
    {
        SwitchFormDocument(document);
        StopMiddleScroll();
        StopAutoScroll();
        StopKeyScroll();
        ResetDrawing();
        _noteEdits.Clear();
        _undo.Clear();
        _redo.Clear();
        ReleaseHeld();
        _linkAhead = _discardLinkAhead = false;
        foreach (var view in _views.Values) view.Release();
        _views.Clear();
        _host.Children.Clear();
        _texts.Clear();
        foreach (var loading in _textLoading.Values) loading.Cts.Cancel();
        _textLoading.Clear();
        _lastVisible = Rect.Empty;
        _zoomingView = null;
        StopWheelZoom();
        _presentationTarget = null;
        _searchHits.Clear();
        _currentHit = null;
        if (keepHistory && document is not null) _history.Reload(place => place.Page >= document.PageCount);
        else _history.Clear();
        ClearSelection();
        _document = document;
        _awaitingFirstPage = document is not null;
        _currentPage = 0;
        _currentRow = 0;
        _rotation = 0;
        UpdateAutomationName();
        if (document is null)
        {
            Relayout();
            return;
        }

        var prefs = AppState.Preferences;
        _continuous = restore?.Continuous ?? prefs.Continuous;
        _dual = restore?.Dual ?? prefs.Dual;
        _oddPagesLeft = prefs.OddPagesLeft;
        _inverted = prefs.Inverted;
        _zoomMode = restore?.ZoomMode ?? ZoomMode.FitWidth;
        _rotation = restore?.Rotation ?? 0;
        UpdateHostAlignment();
        int page = Math.Clamp(restore?.Page ?? 0, 0, Math.Max(0, document.PageCount - 1));
        _currentPage = page;
        _currentRow = RowIndexOf(page);
        UpdateAutomationName();
        // Pages are realized once the zoom mode has set the zoom: at the zoom the last document had, the first page
        // would be rendered for nothing, holding up the one that's shown.
        Relayout(realize: false);
        UpdateLayout();
        double targetZoom = _zoomMode == ZoomMode.Custom
            ? Math.Clamp(restore?.Zoom ?? 1, MinZoom, MaxZoom)
            : _scroller.ViewportWidth > 0
                ? (_zoomMode == ZoomMode.FitWidth ? FitWidthZoom() : FitPageZoom())
                : Zoom;
        bool zoomChanged = Math.Abs(targetZoom - Zoom) >= 0.0005;
        if (zoomChanged) _pendingZoom = (float)targetZoom;
        // At a custom zoom the restored page can be entirely to the right of the viewport, e.g. a cover on its own.
        double h = _zoomMode == ZoomMode.Custom
            ? PageGeometry.CenteredPageOffset(_pageRects[page], _host.Width, _scroller.ViewportWidth, targetZoom)
            : 0;
        ScrollTo(h, PageTopOffset(page, targetZoom), zoomChanged ? (float)targetZoom : null, true);
        if (zoomChanged) ZoomChanged?.Invoke(this, EventArgs.Empty);
        SetCurrentPage(page);
        UpdateRealization(true);
        // Rendered ahead for a page that isn't in view after all.
        document.DiscardRenderAhead();
        StartupRender.Discard(document);
    }

    /// <summary>
    /// Enables scroll bars once the first page has had a chance to reach the screen (see <see cref="_scrollBarsDeferred"/>).
    /// </summary>
    internal void EnableScrollBars()
    {
        if (!_scrollBarsDeferred) return;
        _scrollBarsDeferred = false;
        if (!_presentation)
        {
            _scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        }
        ScrollBarHideFix.Attach(_scroller);
    }

    public void SetContinuous(bool value)
    {
        if (_continuous == value) return;
        _presentationTarget = null;
        _continuous = value;
        UpdateHostAlignment();
        int page = _currentPage;
        _currentRow = RowIndexOf(page);
        Relayout();
        ShowPage(page);
        ViewSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetDual(bool value)
    {
        if (_dual == value) return;
        _dual = value;
        RelayoutKeepingPage();
    }

    public void SetOddPagesLeft(bool value)
    {
        if (_oddPagesLeft == value) return;
        _oddPagesLeft = value;
        RelayoutKeepingPage();
    }

    public void SetInverted(bool value)
    {
        if (_inverted == value) return;
        _inverted = value;
        ReleaseHeld();
        foreach (var view in _views.Values) view.SetPaperColor(value ? NightMode.Paper : Colors.White);
        RestyleDrafts();
        RefreshRendering();
        ViewSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies the page corner preference to the pages on screen.</summary>
    public void RefreshPageFrames()
    {
        foreach (var view in _views.Values) view.RefreshFrame();
        foreach (var page in _held) page.View.RefreshFrame();
    }

    /// <summary>Downsamples an already-rendered full-page bitmap if <paramref name="pageIndex"/> is realized and matches.</summary>
    internal Task<Windows.Graphics.Imaging.SoftwareBitmap?> TryDownsamplePageAsync(int pageIndex, int rotation, bool inverted, int width, int height) =>
        _views.TryGetValue(pageIndex, out var view)
            ? view.TryDownsampleBaseAsync(rotation, inverted, width, height)
            : Task.FromResult<Windows.Graphics.Imaging.SoftwareBitmap?>(null);

    public void Rotate(int delta)
    {
        _rotation = ((_rotation + delta) % 360 + 360) % 360;
        RelayoutKeepingPage();
    }

    private void RelayoutKeepingPage()
    {
        _presentationTarget = null;
        AbandonGestures();
        int page = _currentPage;
        Relayout();
        UpdateLayout();
        ApplyZoomMode();
        ShowPage(page);
        ViewSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetZoomMode(ZoomMode mode)
    {
        _presentationTarget = null;
        StopWheelZoom();
        _zoomMode = mode;
        ApplyZoomMode();
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ZoomIn() => SetZoom(NextZoomStep(Zoom, +1));
    public void ZoomOut() => SetZoom(NextZoomStep(Zoom, -1));

    private static readonly double[] ZoomSteps = [0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5, 6, 8, 10];

    private static double NextZoomStep(double current, int direction)
    {
        if (direction > 0) return ZoomSteps.FirstOrDefault(s => s > current * 1.01, MaxZoom);
        return ZoomSteps.LastOrDefault(s => s < current * 0.99, MinZoom);
    }

    // ---------------------------------------------------------------- Ctrl+wheel zoom

    // The scroller zooms with Ctrl+wheel itself, but with momentum: turned the other way, it went on zooming the old
    // way for several notches, as each notch only slowed it down. This zoom heads for where the notches add up to, so it
    // turns as soon as the wheel does, and eases there. Each notch goes to the next of the zoom steps Ctrl+= and Ctrl+-
    // use, so it lands on round numbers.
    /// <summary>In milliseconds: after this long, the zoom has gone about two thirds of the way to the target.</summary>
    private const double WheelZoomEasing = 40;
    /// <summary>The zoom the wheel is heading for, or null when it isn't zooming.</summary>
    private double? _wheelTarget;
    /// <summary>The zoom it has got to, and the scroll offsets that go with it, which the scroller's lag behind.</summary>
    private double _wheelZoom;
    private Point _wheelOffset;
    /// <summary>The pointer, in the viewport, and the point of the content kept under it.</summary>
    private Point _wheelAnchor, _wheelContent;
    private TimeSpan? _wheelFrameTime;
    /// <summary>Wheel turned short of a notch, as a touchpad sends it: the step is taken once it comes to one.</summary>
    private int _wheelRemainder;
    private UIElement? _keyRoot;
    private readonly KeyEventHandler _ctrlKeyHandler;

    /// <summary>
    /// Turns the scroller's own zoom off while Ctrl is held, so Ctrl+wheel comes here instead. Pinching still zooms
    /// the scroller's way, as it doesn't hold Ctrl. Turned off, the scroller still zooms when asked to.
    /// </summary>
    private void UpdateScrollerZoomMode()
    {
        var mode = IsKeyDown(VirtualKey.Control) ? Microsoft.UI.Xaml.Controls.ZoomMode.Disabled : Microsoft.UI.Xaml.Controls.ZoomMode.Enabled;
        if (_scroller.ZoomMode == mode) return;
        _scroller.ZoomMode = mode;
    }

    private void ZoomByWheel(Point anchor, int delta)
    {
        if (_document is null || delta == 0) return;
        _presentationTarget = null;
        if (_wheelTarget is null)
        {
            double z = Zoom;
            _wheelZoom = z;
            _wheelOffset = new Point(_pendingContentX is { } x ? x * z : _scroller.HorizontalOffset, _pendingContentY is { } y ? y * z : _scroller.VerticalOffset);
            _wheelFrameTime = null;
            CompositionTarget.Rendering += OnWheelZoomFrame;
        }
        // Taken again on every notch, in case the pointer moved.
        var gap = CenteringGap(_wheelZoom);
        _wheelAnchor = anchor;
        _wheelContent = new Point((_wheelOffset.X + anchor.X - gap.X) / _wheelZoom, (_wheelOffset.Y + anchor.Y - gap.Y) / _wheelZoom);
        // Turned the other way, what was left over doesn't hold back the new direction.
        _wheelRemainder = Math.Sign(_wheelRemainder) == -Math.Sign(delta) ? delta : _wheelRemainder + delta;
        double target = _wheelTarget ?? _wheelZoom;
        for (; _wheelRemainder >= 120; _wheelRemainder -= 120) target = NextZoomStep(target, 1);
        for (; _wheelRemainder <= -120; _wheelRemainder += 120) target = NextZoomStep(target, -1);
        bool retargeted = _wheelTarget != target;
        _wheelTarget = target;
        _zoomMode = ZoomMode.Custom;
        // Rendering for where the zoom is heading takes about as long as easing there, so the pages are sharp by the
        // time it lands rather than only starting to render then.
        if (retargeted) UpdateRealization(true);
    }

    /// <summary>The scroll offsets that keep the point under the pointer where it is at <paramref name="zoom"/>.</summary>
    private Point WheelOffsetAt(double zoom)
    {
        var gap = CenteringGap(zoom);
        // Clamped as the scroller would, or the offsets kept here would drift from its own.
        double w = double.IsNaN(_host.Width) ? 0 : _host.Width, h = double.IsNaN(_host.Height) ? 0 : _host.Height;
        return new Point(
            Math.Clamp(_wheelContent.X * zoom - _wheelAnchor.X + gap.X, 0, Math.Max(0, w * zoom - _scroller.ViewportWidth)),
            Math.Clamp(_wheelContent.Y * zoom - _wheelAnchor.Y + gap.Y, 0, Math.Max(0, h * zoom - _scroller.ViewportHeight)));
    }

    private void OnWheelZoomFrame(object? sender, object e)
    {
        if (_wheelTarget is not { } target)
        {
            StopWheelZoom();
            return;
        }
        var time = ((RenderingEventArgs)e).RenderingTime;
        double dt = _wheelFrameTime is { } last ? (time - last).TotalMilliseconds : 16;
        // Rendering can be raised more than once a frame.
        if (dt <= 0) return;
        _wheelFrameTime = time;
        // Eased in log space, so zooming in and out by the same factor take as long.
        double z = Math.Exp(Math.Log(_wheelZoom) + Math.Log(target / _wheelZoom) * (1 - Math.Exp(-dt / WheelZoomEasing)));
        bool done = Math.Abs(Math.Log(target / z)) < 0.002;
        if (done) z = target;
        _wheelZoom = z;
        _wheelOffset = WheelOffsetAt(z);
        _pendingZoom = (float)z;
        ScrollTo(_wheelOffset.X, _wheelOffset.Y, (float)z, true);
        ZoomChanged?.Invoke(this, EventArgs.Empty);
        if (done)
        {
            StopWheelZoom();
            // The last step may change too little for the scroller to report it.
            RefreshRendering();
        }
    }

    private bool StopWheelZoom()
    {
        if (_wheelTarget is null) return false;
        _wheelTarget = null;
        CompositionTarget.Rendering -= OnWheelZoomFrame;
        return true;
    }

    public void SetZoom(double zoom, Point? anchor = null, bool keepMode = false)
    {
        _presentationTarget = null;
        StopWheelZoom();
        if (!keepMode) _zoomMode = ZoomMode.Custom;
        zoom = Math.Clamp(zoom, MinZoom, MaxZoom);
        double vw = _scroller.ViewportWidth, vh = _scroller.ViewportHeight;
        var a = anchor ?? new Point(vw / 2, vh / 2);
        double z = _scroller.ZoomFactor;
        // Keep the content under the anchor in place, allowing for the gap around content that's
        // centred because it's smaller than the view, before and after.
        var gap = CenteringGap(z);
        double cx = (_scroller.HorizontalOffset + a.X - gap.X) / z;
        double cy = (_scroller.VerticalOffset + a.Y - gap.Y) / z;
        var newGap = CenteringGap(zoom);
        _pendingZoom = (float)zoom;
        ScrollTo(Math.Max(0, cx * zoom - a.X + newGap.X), Math.Max(0, cy * zoom - a.Y + newGap.Y), (float)zoom, true);
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Where the content starts in the view at a zoom when it's smaller than the view and centred.</summary>
    private Point CenteringGap(double zoom)
    {
        // The host has no size until the first layout.
        double w = double.IsNaN(_host.Width) ? 0 : _host.Width, h = double.IsNaN(_host.Height) ? 0 : _host.Height;
        return new(Math.Max(0, (_scroller.ViewportWidth - w * zoom) / 2),
            _host.VerticalAlignment == VerticalAlignment.Center ? Math.Max(0, (_scroller.ViewportHeight - h * zoom) / 2) : 0);
    }

    /// <summary>Turns to page <paramref name="index"/> as a jump Back returns from.</summary>
    public void JumpToPage(int index)
    {
        var from = CurrentPlace();
        GoToPage(index);
        RecordJump(from);
    }

    /// <summary>Turns to page <paramref name="index"/>, holding the pages in view on screen until the ones it turns to show.</summary>
    private void GoToPage(int index, Point? location = null)
    {
        _presentationTarget = null;
        BeginJump();
        try
        {
            ShowPage(index, location);
        }
        finally
        {
            EndJump();
        }
    }

    private void ShowPage(int index, Point? location = null)
    {
        if (_document is null) return;
        index = Math.Clamp(index, 0, _document.PageCount - 1);
        LayOutRowOf(index);
        var rect = _pageRects[index];
        if (rect.IsEmpty) return;
        double z = Zoom;
        double? h = null;
        double v;
        if (location is { } loc)
        {
            var p = RotatedLayoutPoint(index, loc);
            v = (rect.Top + p.Y) * z - 12;
            if (rect.Width * z > _scroller.ViewportWidth)
                h = Math.Max(0, (rect.Left + p.X) * z - 24);
        }
        else
        {
            // First row: scroll to the very top so the full top margin shows.
            v = (rect.Top <= TopMargin + 1 ? 0 : rect.Top - (_presentation ? 0 : Spacing)) * z;
        }
        ScrollTo(h, Math.Max(0, v), null, true);
        SetCurrentPage(index);
    }

    /// <summary>Shows the row page <paramref name="index"/> is in, when pages are shown a row at a time.</summary>
    private void LayOutRowOf(int index)
    {
        if (_continuous && !_presentation) return;
        int row = RowIndexOf(index);
        if (row == _currentRow && !_pageRects[index].IsEmpty) return;
        _currentRow = row;
        Relayout();
        UpdateLayout();
        if (_zoomMode != ZoomMode.Custom) ApplyZoomMode();
    }

    // ---------------------------------------------------------------- back and forward

    /// <summary>Goes back to where the last jump came from.</summary>
    public void GoBack()
    {
        if (CurrentPlace() is { } here && _history.TryGoBack(here, out var place)) ShowPlace(place);
    }

    /// <summary>Goes forward again to where <see cref="GoBack"/> left.</summary>
    public void GoForward()
    {
        if (CurrentPlace() is { } here && _history.TryGoForward(here, out var place)) ShowPlace(place);
    }

    /// <summary>Where the view is, or will be once a scroll made lands; null without a page to tell it from.</summary>
    private ViewPlace? CurrentPlace()
    {
        if (_document is null || _currentPage >= _pageRects.Length) return null;
        var rect = _pageRects[_currentPage];
        if (rect.IsEmpty) return null;
        var view = VisibleContentRect();
        return new ViewPlace(_currentPage, new Point(view.X - rect.X, view.Y - rect.Y), _rotation);
    }

    /// <summary>Where <paramref name="place"/> is in the content as laid out now, or null if its page isn't, or is turned another way.</summary>
    private Point? ContentPoint(ViewPlace place)
    {
        if (place.Rotation != _rotation || place.Page >= _pageRects.Length) return null;
        var rect = _pageRects[place.Page];
        return rect.IsEmpty ? null : new Point(rect.X + place.Offset.X, rect.Y + place.Offset.Y);
    }

    /// <summary>Whether two places show the same view. Far into a long document, the scroller's offsets are only so precise.</summary>
    private bool SamePlace(ViewPlace a, ViewPlace b) =>
        ContentPoint(a) is { } p && ContentPoint(b) is { } q && Math.Abs(p.X - q.X) < 2 && Math.Abs(p.Y - q.Y) < 2;

    /// <summary>Records a jump from <paramref name="from"/> for Back, if the view left it.</summary>
    private void RecordJump(ViewPlace? from)
    {
        if (from is { } place && CurrentPlace() is { } to && !SamePlace(place, to)) _history.Record(place);
    }

    private void ShowPlace(ViewPlace place)
    {
        if (_document is null || place.Page >= _document.PageCount) return;
        _presentationTarget = null;
        BeginJump();
        try
        {
            LayOutRowOf(place.Page);
            if (ContentPoint(place) is not { } p)
            {
                // The pages were turned since: their top is the nearest place there is.
                ShowPage(place.Page);
                return;
            }
            double z = Zoom;
            ScrollTo(Math.Max(0, p.X * z), Math.Max(0, p.Y * z), null, true);
            SetCurrentPage(place.Page);
        }
        finally
        {
            EndJump();
        }
    }

    // ---------------------------------------------------------------- holding pages across jumps

    // A jump to pages that aren't drawn yet would show them blank until they are: on dark pages, a white flash. So
    // the pages in view stay up where they were, over the view it jumped to, until its own pages show (or the
    // user moves the view, or HoldLimit passes). That takes as long as showing them without holding would, so
    // nothing shows any later; only the blank pages don't show at all. Pages that are drawn already (the ones
    // around the view) show at once.

    /// <summary>Starts a jump. The pages in view leave <see cref="_views"/>, so nothing the jump realizes or lays out releases them.</summary>
    private void BeginJump()
    {
        if (_jumpDepth++ > 0 || _document is null) return;
        _jumpFrom = VisibleContentRect();
        _jumpZoom = Zoom;
        _jumpGap = CenteringGap(_jumpZoom);
        // Pages held already stay up; the ones under them were never seen.
        if (_held.Count > 0) return;
        List<HeldPage>? leaving = null;
        foreach (var (index, view) in _views)
        {
            if (!Overlaps(_pageRects[index], _jumpFrom) || !HasBitmap(view)) continue;
            (leaving ??= []).Add(new HeldPage(view, _pageRects[index]));
        }
        if (leaving is null) return;
        foreach (var page in leaving) _views.Remove(page.View.PageIndex);
        _leaving = leaving;
    }

    /// <summary>
    /// Ends a jump. If it moved every page that was in view out of view, without zooming, they're held where they
    /// showed until the pages now in view have; otherwise they go back to being pages like the others.
    /// </summary>
    private void EndJump()
    {
        if (--_jumpDepth > 0) return;
        var leaving = _leaving;
        _leaving = null;
        // A link target rendered ahead is taken by the pages the jump realizes, now or once the view moves there.
        if (_linkAhead) _discardLinkAhead = true;
        if (_document is null || (_held.Count == 0 && leaving is null)) return;
        var to = VisibleContentRect();
        double zoom = Zoom;
        // Held pages are in the content, so a zoom would scale them.
        bool hold = Math.Abs(zoom - _jumpZoom) < 1e-4;
        if (hold && leaving is not null)
        {
            foreach (var page in leaving)
            {
                if (Overlaps(_pageRects[page.View.PageIndex], to)) hold = false;
            }
        }
        _holdView = to;
        _holdZoom = zoom;
        _holdPages = hold ? PagesOver(to) : [];
        _holdLanding = false;
        if (!hold || HoldPagesShown())
        {
            ReleaseHeld();
            if (leaving is not null) Restore(leaving);
            return;
        }
        // Moved with the view, so they stay where they were on screen.
        var gap = CenteringGap(zoom);
        double dx = to.X - _jumpFrom.X + (_jumpGap.X - gap.X) / zoom, dy = to.Y - _jumpFrom.Y + (_jumpGap.Y - gap.Y) / zoom;
        var held = new List<HeldPage>(_held.Count + (leaving?.Count ?? 0));
        foreach (var page in _held.Concat(leaving ?? []))
        {
            var rect = new Rect(page.Rect.X + dx, page.Rect.Y + dy, page.Rect.Width, page.Rect.Height);
            page.View.Arrange(rect, BaseScale, _rotation);
            held.Add(new HeldPage(page.View, rect));
        }
        _held = held;
        _holdLanding = _pendingContentX is not null || _pendingContentY is not null || _pendingZoom is not null;
        if (leaving is not null)
        {
            foreach (var page in leaving)
            {
                LeaveView(page.View.PageIndex);
                // Their renders would only hold up the pages the jump went to.
                page.View.StopRendering();
            }
            _holdTimer.Start();
        }
        foreach (var view in _views.Values) view.Opacity = 0;
    }

    /// <summary>The pages that show in <paramref name="area"/>; unlike <see cref="PagesIn"/>, not the ones that only touch its edge.</summary>
    private int[] PagesOver(Rect area) => [.. PagesIn(area).Where(p => Overlaps(_pageRects[p], area))];

    /// <summary>The content around <paramref name="visible"/> whose pages stay realized.</summary>
    private static Rect KeepRect(Rect visible) =>
        new(visible.X - visible.Width, visible.Y - visible.Height * 1.5, visible.Width * 3, visible.Height * 4);

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> share some area or an edge, as <see cref="PagesIn"/> counts pages.</summary>
    private static bool Touches(Rect a, Rect b) =>
        !a.IsEmpty && !b.IsEmpty && a.Left <= b.Right && b.Left <= a.Right && a.Top <= b.Bottom && b.Top <= a.Bottom;

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> share some area.</summary>
    private static bool Overlaps(Rect a, Rect b) =>
        !a.IsEmpty && !b.IsEmpty && a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;

    /// <summary>
    /// Moves the held pages by however far the jump's scroll landed from where it was asked to go, so they stay put on
    /// screen: far into a long document, the scroller's offsets are only so precise.
    /// </summary>
    private void OnHoldLanded()
    {
        _holdLanding = false;
        var now = VisibleContentRect();
        double dx = now.X - _holdView.X, dy = now.Y - _holdView.Y;
        _holdView = now;
        if (dx == 0 && dy == 0) return;
        _holdPages = PagesOver(now);
        for (int i = 0; i < _held.Count; i++)
        {
            var r = _held[i].Rect;
            var rect = new Rect(r.X + dx, r.Y + dy, r.Width, r.Height);
            _held[i].View.Arrange(rect, BaseScale, _rotation);
            _held[i] = _held[i] with { Rect = rect };
        }
    }

    /// <summary>
    /// Puts pages taken out for a jump back where they belong, as pages like the others, which the next realization
    /// keeps if they're still around the view, as it would have without the jump taking them out.
    /// </summary>
    private void Restore(List<HeldPage> pages)
    {
        var keep = pages.Count > 0 ? KeepRect(VisibleContentRect()) : Rect.Empty;
        foreach (var page in pages)
        {
            int index = page.View.PageIndex;
            var rect = index < _pageRects.Length ? _pageRects[index] : Rect.Empty;
            if (rect.IsEmpty || _views.ContainsKey(index) || !Touches(rect, keep))
            {
                // Laid out no more (another row in a paged view), drawn again meanwhile, or so far from the view
                // that the next realization would drop it, which may not come until the view moves.
                LeaveView(index);
                Discard(page.View);
                continue;
            }
            _views[index] = page.View;
            if (rect != page.Rect) page.View.Arrange(rect, BaseScale, _rotation);
            // What changed while it was held (search hits, the selection) didn't reach it.
            UpdateOverlay(index);
        }
        // Made hidden while they might have been held.
        foreach (var view in _views.Values) view.Opacity = 1;
    }

    /// <summary>
    /// Whether every page in the view the held pages wait for shows a bitmap, and the view is there: until the jump's
    /// scroll lands, the scroller still shows where it was, where the held pages no longer are.
    /// </summary>
    private bool HoldPagesShown()
    {
        if (_holdLanding) return false;
        foreach (int index in _holdPages)
        {
            if (!_views.TryGetValue(index, out var view) || !HasBitmap(view)) return false;
        }
        return true;
    }

    /// <summary>Takes the held pages down, if any, and shows the pages under them.</summary>
    private void ReleaseHeld()
    {
        if (_held.Count == 0) return;
        _holdTimer.Stop();
        var held = _held;
        _held = [];
        _holdPages = [];
        _holdLanding = false;
        Restore(held);
    }

    /// <summary>
    /// Takes page <paramref name="index"/> out of the held pages, or the ones leaving in the jump being made, if it's
    /// back where it's laid out (a jump went back to it), to show what it shows rather than blank until drawn again.
    /// </summary>
    private PageView? TakeBack(int index)
    {
        var rect = _pageRects[index];
        bool At(HeldPage page) => page.View.PageIndex == index && Math.Abs(page.Rect.X - rect.X) < 0.5 &&
            Math.Abs(page.Rect.Y - rect.Y) < 0.5 && page.Rect.Width == rect.Width && page.Rect.Height == rect.Height;
        if (_leaving is not null && _leaving.FindIndex(At) is >= 0 and var leaving)
        {
            var view = _leaving[leaving].View;
            _leaving.RemoveAt(leaving);
            if (_leaving.Count == 0)
            {
                _leaving = null;
                if (_held.Count == 0) Restore([]);
            }
            return view;
        }
        int held = _held.FindIndex(At);
        if (held < 0) return null;
        var back = _held[held].View;
        _held.RemoveAt(held);
        if (_held.Count == 0)
        {
            // The last one: nothing is held over the pages now.
            _holdTimer.Stop();
            _holdPages = [];
            _holdLanding = false;
            if (_leaving is null) Restore([]);
        }
        return back;
    }

    private bool IsHeld(int index) => _held.Exists(p => p.View.PageIndex == index);

    /// <summary>What <see cref="RemoveView"/> does for a page leaving the view, for one that's no longer in <see cref="_views"/>.</summary>
    private void LeaveView(int index)
    {
        if (_activeField?.Page == index && !_views.ContainsKey(index)) _ = CommitFormEditAsync();
        if (_stroke?.Page == index || _move?.Annotation.PageIndex == index) AbandonGestures();
        if (!_views.ContainsKey(index) && _textLoading.Remove(index, out var loading)) loading.Cts.Cancel();
    }

    private void Discard(PageView view)
    {
        view.Release();
        _host.Children.Remove(view);
    }

    public async void GoToDestination(PdfDestination destination)
    {
        if (_document is null) return;
        if (!destination.IsInternal)
        {
            if (destination.Uri is { } uri) await LaunchUriAsync(uri);
            return;
        }
        // Where the link was followed from, even if the view moves while its target is found.
        var from = CurrentPlace();
        if (destination.UserY is null && destination.UserX is null)
        {
            GoToPage(destination.PageIndex);
            RecordJump(from);
            return;
        }
        var document = _document;
        try
        {
            var t = await document.GetTransformAsync(destination.PageIndex);
            if (document != _document)
            {
                DiscardLinkTarget();
                return;
            }
            var p = t.Apply(destination.UserX ?? 0, destination.UserY ?? 0);
            var size = document.PageSizes[destination.PageIndex];
            GoToPage(destination.PageIndex, new Point(
                destination.UserX is null ? 0 : Math.Clamp(p.X, 0, size.Width),
                destination.UserY is null ? 0 : Math.Clamp(p.Y, 0, size.Height)));
            RecordJump(from);
        }
        // Closed meanwhile, or the target page couldn't be loaded.
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidDataException)
        {
            // Not followed, so nothing takes the target page rendered ahead, which could be taken later once it's stale.
            DiscardLinkTarget();
        }
    }

    public void NextPage()
    {
        if (_document is null) return;
        if (_dual && (!_continuous || _presentation))
        {
            if (_currentRow + 1 < _rows.Count) GoToPage(_rows[_currentRow + 1].FirstPage);
            return;
        }
        int next = _dual ? _rows[Math.Min(_rows.Count - 1, RowIndexOf(_currentPage) + 1)].FirstPage : _currentPage + 1;
        if (next < _document.PageCount) GoToPage(next);
    }

    public void PreviousPage()
    {
        if (_document is null) return;
        if (_dual)
        {
            int row = RowIndexOf(_currentPage);
            if (row > 0) GoToPage(_rows[row - 1].FirstPage);
            else GoToPage(0);
            return;
        }
        if (_currentPage > 0) GoToPage(_currentPage - 1);
        else GoToPage(0);
    }

    public void SetPresentation(bool value)
    {
        if (_presentation == value || _document is null) return;
        StopWheelZoom();
        StopMiddleScroll();
        StopAutoScroll();
        StopKeyScroll();
        int page = _currentPage;
        double restoreZoom = 1;
        _switchingPresentation = true;
        try
        {
            if (value)
            {
                SetTool(AnnotationTool.None, _toolColor, _toolSize);
                _ = CommitFormEditAsync();
                _ = CommitTextEditAsync();
                Deselect();
                HideFrame();
                _beforePresentation = (_continuous, _dual, _zoomMode, Zoom);
                _presentation = true;
                _zoomMode = ZoomMode.FitPage;
                _dual = false;
                _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
                _scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden;
                _root.Background = new SolidColorBrush(Colors.Black);
                ClearSelection();
            }
            else
            {
                _presentation = false;
                (_continuous, _dual, _zoomMode, restoreZoom) = _beforePresentation;
                if (_scrollBarsDeferred)
                {
                    EnableScrollBars();
                }
                else
                {
                    _scroller.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                    _scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
                }
                _root.Background = null;
            }
            UpdateHostAlignment();
            ReleaseHeld();
            foreach (var view in _views.Values) view.Release();
            _views.Clear();
            _host.Children.Clear();
            // A text box that couldn't be saved stays open until it can be.
            if (_textEdit is { } edit) _host.Children.Add(edit.Box);
            _currentRow = RowIndexOf(page);
            Relayout(realize: false);
            UpdateLayout();
        }
        finally
        {
            _switchingPresentation = false;
        }
        _presentationTarget = (page, _zoomMode == ZoomMode.Custom ? Math.Clamp(restoreZoom, MinZoom, MaxZoom) : null);
        _presentationSyncRemaining = 3;
        ApplyPresentationTarget();
        QueuePendingViewSync();
        Focus(FocusState.Programmatic);
    }

    private double PageTopOffset(int page, double zoom)
    {
        if (_pageRects.Length == 0) return 0;
        var rect = _pageRects[Math.Clamp(page, 0, _pageRects.Length - 1)];
        if (rect.IsEmpty) return 0;
        return Math.Max(0, (rect.Top <= TopMargin + 1 ? 0 : rect.Top - (_presentation ? 0 : Spacing)) * zoom);
    }

    private (double Zoom, double VerticalOffset) ResolvePresentationTarget((int Page, double? CustomZoom) target)
    {
        double zoom = target.CustomZoom ?? (_zoomMode == ZoomMode.FitWidth ? FitWidthZoom() : FitPageZoom());
        return (zoom, PageTopOffset(target.Page, zoom));
    }

    private bool IsAtView(double h, double v, double zoom)
    {
        double maxH = Math.Max(0, _host.Width * zoom - _scroller.ViewportWidth);
        double maxV = Math.Max(0, _host.Height * zoom - _scroller.ViewportHeight);
        return Math.Abs(_scroller.ZoomFactor - zoom) < 0.001
            && Math.Abs(_scroller.HorizontalOffset - Math.Clamp(h, 0, maxH)) < 1.5
            && Math.Abs(_scroller.VerticalOffset - Math.Clamp(v, 0, maxV)) < 1.5;
    }

    private void ApplyPresentationTarget()
    {
        if (_document is null || _presentationTarget is not { } target) return;
        var (zoom, v) = ResolvePresentationTarget(target);
        _pendingZoom = (float)zoom;
        ScrollTo(0, v, (float)zoom, true);
        ZoomChanged?.Invoke(this, EventArgs.Empty);
        SetCurrentPage(target.Page);
        UpdateRealization(true);
    }

    private void QueuePendingViewSync()
    {
        if (_syncPendingView) return;
        _syncPendingView = true;
        if (!DispatcherQueue.TryEnqueue(SyncPendingView)) _syncPendingView = false;
    }

    /// <summary>
    /// Reapplies a pending zoom or scroll after layout settles: resizing the ScrollViewer (such as switching
    /// between FullScreen and Overlapped) can silently drop an in-flight ChangeView or ignore its zoom change,
    /// leaving the viewport scrolled to 0 while pages are realized at the pending offset.
    /// </summary>
    private void SyncPendingView()
    {
        _syncPendingView = false;
        if (_document is null || XamlRoot is null || _scroller.ViewportWidth <= 0) return;
        if (_presentationTarget is { } target)
        {
            var (zoom, v) = ResolvePresentationTarget(target);
            if (IsAtView(0, v, zoom))
            {
                _presentationTarget = null;
                return;
            }
            if (_presentationSyncRemaining-- <= 0)
            {
                _presentationTarget = null;
                return;
            }
            ApplyPresentationTarget();
            return;
        }
        if (_wheelTarget is not null) return;
        if (_zoomMode != ZoomMode.Custom)
        {
            double targetZoom = _zoomMode == ZoomMode.FitWidth ? FitWidthZoom() : FitPageZoom();
            if (Math.Abs(targetZoom - _scroller.ZoomFactor) >= 0.0005) ApplyZoomMode(force: true);
            return;
        }
        if (_pendingZoom is not null || _pendingContentX is not null || _pendingContentY is not null)
        {
            double z = _pendingZoom ?? _scroller.ZoomFactor;
            double h = _pendingContentX is { } px ? px * z : _scroller.HorizontalOffset;
            double v = _pendingContentY is { } py ? py * z : _scroller.VerticalOffset;
            if (!IsAtView(h, v, z))
            {
                ScrollTo(_pendingContentX is not null ? h : null, _pendingContentY is not null ? v : null, _pendingZoom, true);
                UpdateRealization(true);
            }
        }
    }

    /// <summary>Called after the document was saved/reloaded or annotations changed on a page.</summary>
    public void InvalidatePage(int index)
    {
        // A held page isn't in _views, so it would come back as it was.
        if (IsHeld(index)) ReleaseHeld();
        // A link's target rendered ahead may be from before the change.
        DiscardLinkTarget();
        _texts.Remove(index);
        if (_views.TryGetValue(index, out var view))
        {
            view.Invalidate();
            EnsureText(index);
        }
        RefreshRendering();
    }

    // ---------------------------------------------------------------- search

    public void AddSearchResults(IEnumerable<SearchHit> hits)
    {
        var touched = new HashSet<int>();
        foreach (var hit in hits)
        {
            if (!_searchHits.TryGetValue(hit.PageIndex, out var list)) _searchHits[hit.PageIndex] = list = [];
            list.Add(hit);
            touched.Add(hit.PageIndex);
        }
        foreach (var page in touched) UpdateOverlay(page, Overlays.Search);
    }

    public void ClearSearch(bool endSearch)
    {
        if (endSearch) _history.EndSearch();
        _searchHits.Clear();
        _currentHit = null;
        UpdateAllOverlays(Overlays.Search | Overlays.CurrentHit);
    }

    public async void ShowSearchHit(SearchHit hit)
    {
        var previous = _currentHit;
        _currentHit = hit;
        if (previous is not null && previous.PageIndex != hit.PageIndex) UpdateOverlay(previous.PageIndex, Overlays.CurrentHit);
        var from = CurrentPlace();
        var text = await GetTextAsync(hit.PageIndex);
        if (text is null || _currentHit != hit) return;
        var bounds = Union(text.Layout.SourceRangeRects(hit.CharIndex, hit.CharIndex + hit.Length));
        _history.JumpToSearchHit(from, () =>
        {
            EnsurePageVisible(hit.PageIndex, bounds);
            return CurrentPlace();
        }, SamePlace);
        UpdateOverlay(hit.PageIndex, Overlays.CurrentHit);
    }

    private void EnsurePageVisible(int index, Rect displayBounds)
    {
        _presentationTarget = null;
        BeginJump();
        try
        {
            RevealPageArea(index, displayBounds);
        }
        finally
        {
            EndJump();
        }
    }

    private void RevealPageArea(int index, Rect displayBounds)
    {
        if (!_continuous || _presentation) GoToPage(index);
        var target = LayoutRect(index, displayBounds);
        if (target.IsEmpty) { GoToPage(index); return; }
        double z = Zoom;
        // Where the view will be: a scroll GoToPage made hasn't landed yet.
        var view = VisibleContentRect();
        double vw = view.Width, vh = view.Height, left = view.X, top = view.Y;
        double? h = null, v = null;
        if (target.Top < top + 20 || target.Bottom > top + vh - 20) v = (target.Top - vh / 3) * z;
        if (target.Left < left || target.Right > left + vw) h = (target.Left - vw / 3) * z;
        if (h is not null || v is not null) ScrollTo(h is null ? null : Math.Max(0, h.Value), v is null ? null : Math.Max(0, v.Value), null, true);
        SetCurrentPage(index);
    }

    /// <summary>Where <paramref name="displayBounds"/> on page <paramref name="index"/> is laid out, or empty if the page isn't.</summary>
    private Rect LayoutRect(int index, Rect displayBounds)
    {
        var rect = _pageRects[index];
        if (rect.IsEmpty || displayBounds.IsEmpty) return Rect.Empty;
        var tl = RotatedLayoutPoint(index, new Point(displayBounds.Left, displayBounds.Top));
        var br = RotatedLayoutPoint(index, new Point(displayBounds.Right, displayBounds.Bottom));
        return new Rect(new Point(rect.Left + tl.X, rect.Top + tl.Y), new Point(rect.Left + br.X, rect.Top + br.Y));
    }

    // ---------------------------------------------------------------- layout

    // Space around the pages (in 100% layout DIPs, so it scales with zoom).
    public const double PageMargin = 48, PageTopMargin = 28, PageSpacing = 14;
    private double SideMargin => _presentation ? 0 : PageMargin;
    private double TopMargin => _presentation ? 0 : PageTopMargin;
    private double Spacing => _presentation ? 0 : PageSpacing;

    /// <summary>A page shown on its own sits in the middle of the view when it's smaller than it.</summary>
    private void UpdateHostAlignment() =>
        _host.VerticalAlignment = !_continuous || _presentation ? VerticalAlignment.Center : VerticalAlignment.Top;

    private Size LayoutSize(int index)
    {
        var s = _document!.PageSizes[index].Turned(_rotation);
        return new Size(s.Width * BaseScale, s.Height * BaseScale);
    }

    private Point RotatedLayoutPoint(int index, Point display)
    {
        var s = _document!.PageSizes[index];
        var q = _rotation switch
        {
            90 => new Point(s.Height - display.Y, display.X),
            180 => new Point(s.Width - display.X, s.Height - display.Y),
            270 => new Point(display.Y, s.Width - display.X),
            _ => display,
        };
        return new Point(q.X * BaseScale, q.Y * BaseScale);
    }

    private int RowCount(int pageCount)
    {
        if (pageCount <= 0) return 0;
        if (!_dual) return pageCount;
        return _oddPagesLeft ? (pageCount + 1) / 2 : 1 + pageCount / 2;
    }

    private (int First, int Count) RowRange(int row, int pageCount)
    {
        if (!_dual) return (row, 1);
        if (_oddPagesLeft)
        {
            int first = row * 2;
            return (first, first + 1 < pageCount ? 2 : 1);
        }
        if (row == 0) return (0, 1);
        int start = row * 2 - 1;
        return (start, start + 1 < pageCount ? 2 : 1);
    }

    private bool IsLeftPage(int index) => _oddPagesLeft ? index % 2 == 0 : index % 2 == 1;

    private int RowIndexOf(int page)
    {
        if (!_dual) return page;
        if (_oddPagesLeft) return page / 2;
        return page == 0 ? 0 : (page + 1) / 2;
    }

    private void Relayout(bool realize = true)
    {
        if (_jumpDepth == 0) ReleaseHeld();
        if (_document is null)
        {
            _rows = [];
            _pageRects = [];
            _host.Width = 0;
            _host.Height = 0;
            return;
        }
        int n = _document.PageCount;
        int rowCount = RowCount(n);
        _pageRects = new Rect[n];
        for (int i = 0; i < n; i++) _pageRects[i] = Rect.Empty;

        // Widths of the left and right columns so that spreads share a common spine.
        double maxLeft = 0, maxRight = 0, maxSingle = 0;
        for (int p = 0; p < n; p++)
        {
            var s = LayoutSize(p);
            if (!_dual) maxSingle = Math.Max(maxSingle, s.Width);
            else if (IsLeftPage(p)) maxLeft = Math.Max(maxLeft, s.Width);
            else maxRight = Math.Max(maxRight, s.Width);
        }
        double contentWidth = _dual ? SideMargin * 2 + maxLeft + Spacing + maxRight : SideMargin * 2 + maxSingle;
        double spine = SideMargin + maxLeft + Spacing / 2;

        _currentRow = Math.Clamp(_currentRow, 0, Math.Max(0, rowCount - 1));
        var rows = new List<Row>(rowCount);
        double y = TopMargin;
        for (int r = 0; r < rowCount; r++)
        {
            var (first, count) = RowRange(r, n);
            bool laidOut = (_continuous && !_presentation) || r == _currentRow;
            double height = LayoutSize(first).Height;
            if (count == 2) height = Math.Max(height, LayoutSize(first + 1).Height);
            if (!laidOut)
            {
                rows.Add(new Row(first, count, double.NaN, double.NaN));
                continue;
            }
            for (int k = 0; k < count; k++)
            {
                int p = first + k;
                var s = LayoutSize(p);
                double x = !_dual ? (contentWidth - s.Width) / 2 : IsLeftPage(p) ? spine - Spacing / 2 - s.Width : spine + Spacing / 2;
                _pageRects[p] = new Rect(Math.Round(x), Math.Round(y + (height - s.Height) / 2), s.Width, s.Height);
            }
            rows.Add(new Row(first, count, y, y + height));
            y += height + Spacing;
        }
        _rows = rows;
        _host.Width = Math.Ceiling(contentWidth);
        _host.Height = Math.Ceiling(y - Spacing + TopMargin);

        foreach (var (index, view) in _views.ToList())
        {
            if (_pageRects[index].IsEmpty)
            {
                RemoveView(index);
                continue;
            }
            view.Arrange(_pageRects[index], BaseScale, _rotation);
            UpdateOverlay(index);
        }
        // In paged modes the scroll offset often stays the same, so no ViewChanged will follow.
        if (realize) UpdateRealization(true);
        PlaceOverlays();
        PlaceFormInput();
    }

    private double FitWidthZoom()
    {
        if (_document is null || _host.Width <= 0) return 1;
        double vw = _scroller.ViewportWidth > 0 ? _scroller.ViewportWidth : ActualWidth;
        return Math.Clamp(vw / _host.Width, MinZoom, MaxZoom);
    }

    private double FitPageZoom()
    {
        if (_document is null || _rows.Count == 0) return 1;
        double vh = _scroller.ViewportHeight > 0 ? _scroller.ViewportHeight : ActualHeight;
        double height = RowHeight(Math.Clamp(RowIndexOf(_currentPage), 0, _rows.Count - 1)) + TopMargin * 2;
        return Math.Clamp(Math.Min(FitWidthZoom(), vh / height), MinZoom, MaxZoom);
    }

    /// <summary>The height of the tallest page in row <paramref name="row"/>, in layout DIPs.</summary>
    private double RowHeight(int row)
    {
        var r = _rows[row];
        double h = LayoutSize(r.FirstPage).Height;
        return r.PageCount == 2 ? Math.Max(h, LayoutSize(r.FirstPage + 1).Height) : h;
    }

    private void ApplyZoomMode(bool force = false)
    {
        if (_document is null || _zoomMode == ZoomMode.Custom || _scroller.ViewportWidth <= 0) return;
        double target = _zoomMode == ZoomMode.FitWidth ? FitWidthZoom() : FitPageZoom();
        double current = force ? _scroller.ZoomFactor : Zoom;
        if (Math.Abs(target - current) < 0.0005) return;
        // Keep the top of the current viewport stable.
        double cy = _pendingContentY ?? _scroller.VerticalOffset / _scroller.ZoomFactor;
        _pendingZoom = (float)target;
        ScrollTo(0, cy * target, (float)target, true);
        ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnViewportSizeChanged()
    {
        if (_switchingPresentation) return;
        ReleaseHeld();
        StopMiddleScroll();
        StopAutoScroll();
        StopKeyScroll();
        if (_presentationTarget is not null)
        {
            _presentationSyncRemaining = 3;
            QueuePendingViewSync();
            return;
        }
        if (_zoomMode != ZoomMode.Custom)
        {
            ApplyZoomMode();
            QueuePendingViewSync();
        }
        else if (_pendingZoom is not null || _pendingContentX is not null || _pendingContentY is not null)
        {
            QueuePendingViewSync();
        }
        UpdateRealization(true);
    }

    // ---------------------------------------------------------------- realization

    private void ScrollTo(double? h, double? v, float? zoom, bool disableAnimation)
    {
        // A later ChangeView without a zoom factor would cancel a pending zoom change.
        zoom ??= _pendingZoom;
        // Whatever scrolls the view during a middle-button drag, the drag's next move goes on from there.
        if (_middleDrag) _middleDragRebase = true;
        float factor = _scroller.ZoomFactor;
        double targetZoom = zoom ?? factor;
        bool sameZoom = Math.Abs(targetZoom - factor) < 1e-4;
        bool sameH = h is null || Math.Abs(Math.Clamp(h.Value, 0, _scroller.ScrollableWidth) - _scroller.HorizontalOffset) < 0.5;
        bool sameV = v is null || Math.Abs(Math.Clamp(v.Value, 0, _scroller.ScrollableHeight) - _scroller.VerticalOffset) < 0.5;
        bool hadPending = _pendingZoom is not null || _pendingContentX is not null || _pendingContentY is not null;
        if (sameZoom && sameH && sameV)
        {
            // Nothing changes, so no ViewChanged would arrive to clear the pending view.
            _pendingZoom = null;
            _pendingContentX = _pendingContentY = null;
            if (!hadPending) return;
        }
        else
        {
            if (zoom is not null) _pendingZoom = zoom;
            if (h is { } x) _pendingContentX = x / targetZoom;
            if (v is { } y) _pendingContentY = y / targetZoom;
        }
        bool ok = _scroller.ChangeView(h, v, zoom, disableAnimation);
        if (!ok && !hadPending)
        {
            _pendingZoom = null;
            _pendingContentX = _pendingContentY = null;
        }
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        float zoom = _scroller.ZoomFactor;
        // Mid pinch, the scroller's offsets lag behind its zoom, by more the faster it goes. Far into a long document a
        // 1% gap puts them pages from the view, which dropped the pages in it and drew them again from blank on every
        // step. Where it has put the content is right, so that's used instead, and a step without it is left alone.
        bool trusted = true;
        _zoomingView = null;
        if (!e.IsIntermediate) _settledZoom = zoom;
        else if (_pendingZoom is null && _wheelTarget is null && Math.Abs(zoom - _settledZoom) > 1e-4)
        {
            _zoomingView = ViewFromTransform(zoom);
            trusted = _zoomingView is not null;
        }
        // The user zoomed with a gesture or Ctrl+wheel. Both animate, so check every step: by the
        // final view, _lastZoom has caught up.
        if (_pendingZoom is null && _presentationTarget is null && Math.Abs(zoom - _lastZoom) > 0.0001) _zoomMode = ZoomMode.Custom;
        if (!e.IsIntermediate)
        {
            _pendingContentX = _pendingContentY = null;
            _pendingZoom = null;
            if (_presentationTarget is { } target)
            {
                var (targetZoom, targetV) = ResolvePresentationTarget(target);
                if (IsAtView(0, targetV, targetZoom)) _presentationTarget = null;
            }
        }
        // Held pages wait where the jump went. Its scroll landing there is the one change of view they stay for.
        if (_held.Count > 0 && _jumpDepth == 0)
        {
            if (!_holdLanding) ReleaseHeld();
            else if (!e.IsIntermediate) OnHoldLanded();
        }
        if (Math.Abs(zoom - _lastZoom) > 0.0001)
        {
            // All three track scroll offsets in pixels of the old zoom. A selection drag goes on; its next
            // move starts auto-scrolling again from the new offsets.
            StopMiddleScroll(deferRelease: true);
            StopAutoScroll();
            StopKeyScroll();
            _lastZoom = zoom;
            PlaceOverlays();
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }
        // The wheel zoom changes the view every frame, and renders the pages once it gets where it's going. A scroll at the
        // zoom the pages were drawn for draws what it brings into view as it goes, or that would stay blurry until it stops.
        bool scrolling = e.IsIntermediate && _pendingZoom is null && Math.Abs(zoom - _renderedZoom) <= 0.0001;
        if (!trusted) return;
        bool rescale = _zoomingView is not null ? ZoomRenderDue(zoom) : _wheelTarget is null && !e.IsIntermediate;
        UpdateRealization(rescale, scrolling && _wheelTarget is null);
        if (_presentationTarget is null) UpdateCurrentPage();
    }

    // A pinch has no target to render for ahead, as the wheel zoom has, so the pages in view are rendered at the zoom it
    // has got to whenever that's moved on far enough to look blurry, and once it stops, so they don't stay blurry until
    // the fingers come off. Each render replaces the last; they're kept apart so PDFium isn't kept busy with them.
    /// <summary>In milliseconds: the least time between renders during a pinch, and how long it stays put before it's rendered.</summary>
    private const int ZoomRenderInterval = 50;
    /// <summary>How far a pinch zooms from what the pages show, as a factor, before they're rendered again on the way.</summary>
    private const double ZoomRenderStep = 1.1;
    private long _lastZoomRender;

    /// <summary>Whether to render the pages in view at <paramref name="zoom"/>, which a pinch has got to.</summary>
    private bool ZoomRenderDue(double zoom)
    {
        double change = Math.Abs(Math.Log(zoom / _renderedZoom));
        if (!(change > 0.02)) return false;
        _zoomRenderTimer.Stop();
        _zoomRenderTimer.Start();
        long now = Environment.TickCount64;
        if (change < Math.Log(ZoomRenderStep) || now - _lastZoomRender < ZoomRenderInterval) return false;
        _lastZoomRender = now;
        return true;
    }

    private void OnZoomRenderTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        // Ended meanwhile, the pinch has rendered the pages where it ended.
        if (_zoomingView is null) return;
        _lastZoomRender = Environment.TickCount64;
        UpdateRealization(true);
    }

    /// <summary>The content in view by where the scroller has put it, or null if that doesn't look right for <paramref name="zoom"/>.</summary>
    private Rect? ViewFromTransform(double zoom)
    {
        Point origin, far;
        try
        {
            var transform = _host.TransformToVisual(_scroller);
            origin = transform.TransformPoint(new Point(0, 0));
            far = transform.TransformPoint(new Point(1000, 1000));
        }
        catch (ArgumentException)
        {
            return null;
        }
        // Read mid update, the scale can come out wrong, even negative.
        double scale = (far.X - origin.X) / 1000;
        if (!(scale > 0) || Math.Abs(scale / zoom - 1) > 0.1 || Math.Abs((far.Y - origin.Y) / 1000 / scale - 1) > 0.01) return null;
        double x = -origin.X / scale, y = -origin.Y / scale;
        // The offsets are off by a fraction of where they are; much further, and it's the transform that's wrong.
        double offsetY = _scroller.VerticalOffset / zoom;
        if (Math.Abs(y - offsetY) > Math.Max(2 * _scroller.ViewportHeight / zoom, 0.25 * offsetY)) return null;
        return ContentRectAt(scale, x, y);
    }

    private void RefreshRendering() => UpdateRealization(true);

    /// <summary>
    /// The part of the content in view, or that will be once a pending scroll or zoom lands, so
    /// pages aren't rendered for a view that's about to be replaced (such as the first one on open).
    /// </summary>
    private Rect VisibleContentRect()
    {
        if (_zoomingView is { } zooming && _pendingZoom is null && _pendingContentX is null && _pendingContentY is null) return zooming;
        double factor = Math.Max(0.01, _scroller.ZoomFactor);
        return ContentRectAt(Zoom, _pendingContentX ?? _scroller.HorizontalOffset / factor, _pendingContentY ?? _scroller.VerticalOffset / factor);
    }

    /// <summary>The part of the content in view at <paramref name="zoom"/> with its top left at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    private Rect ContentRectAt(double zoom, double x, double y)
    {
        double z = Math.Max(0.01, zoom);
        double vw = (_scroller.ViewportWidth > 0 ? _scroller.ViewportWidth : ActualWidth) / z;
        double vh = (_scroller.ViewportHeight > 0 ? _scroller.ViewportHeight : ActualHeight) / z;
        // When the content is narrower than the viewport it's centred, offsets are 0 then.
        return new Rect(Math.Clamp(x, 0, Math.Max(0, _host.Width - vw)), Math.Clamp(y, 0, Math.Max(0, _host.Height - vh)), vw, vh);
    }

    private IEnumerable<int> PagesIn(Rect area)
    {
        if (_document is null) yield break;
        // Rows are sorted by Top; binary search the first candidate.
        int lo = 0, hi = _rows.Count - 1, first = _rows.Count;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            var row = _rows[mid];
            if (double.IsNaN(row.Bottom) || row.Bottom >= area.Top) { first = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        if (!_continuous || _presentation) first = 0;
        for (int r = first; r < _rows.Count; r++)
        {
            var row = _rows[r];
            if (double.IsNaN(row.Top)) continue;
            if (row.Top > area.Bottom) break;
            for (int k = 0; k < row.PageCount; k++)
            {
                int p = row.FirstPage + k;
                var rect = _pageRects[p];
                if (!rect.IsEmpty && rect.Right >= area.Left && rect.Left <= area.Right) yield return p;
            }
        }
    }

    private void UpdateRealization(bool allowRescale, bool scrolling = false)
    {
        if (_document is null || XamlRoot is null) return;
        double zoom = Zoom;
        var visible = VisibleContentRect();
        if (_wheelTarget is { } target)
        {
            // The wheel zoom renders for the view it's heading to, once per notch: a frame on the way would replace that
            // with pages for a zoom only passed through. What comes into view on the way is in view at one end or the other.
            if (!allowRescale) return;
            zoom = target;
            var offset = WheelOffsetAt(target);
            visible = ContentRectAt(target, offset.X / target, offset.Y / target);
        }
        // A view that jumped past the last one (dragging the scroll bar of a long document moves a
        // screenful or more a frame) will likely jump again before neighbouring pages could be used,
        // so it gets only the pages in view, and the neighbours once it has stayed put for a moment.
        // Zoomed (even by a wheel zoom still heading there), held pages would be out of place.
        if (_held.Count > 0 && _jumpDepth == 0 && Math.Abs(zoom - _holdZoom) > 1e-4) ReleaseHeld();
        bool jumped = !_lastVisible.IsEmpty && (visible.Top >= _lastVisible.Bottom || visible.Bottom <= _lastVisible.Top);
        _lastVisible = visible;
        if (jumped)
        {
            _prefetchTimer.Stop();
            _prefetchTimer.Start();
        }
        // On the initial open of a document, realize only pages actually in view so off-screen neighbors don't
        // contend with page 1 on PDFium or the GPU upload queue; prefetch starts right after FirstPageShown.
        var prefetch = (jumped || _awaitingFirstPage) ? visible : new Rect(visible.X, visible.Y - visible.Height * 0.75, visible.Width, visible.Height * 2.5);
        var keep = KeepRect(visible);
        _wantedScratch.Clear();
        foreach (int p in PagesIn(prefetch))
        {
            _wantedScratch.Add(p);
            if (_wantedScratch.Count >= 80) break;
        }
        _keepScratch.Clear();
        foreach (int p in PagesIn(keep)) _keepScratch.Add(p);

        if (_views.Count > 0)
        {
            _removeScratch.Clear();
            foreach (var index in _views.Keys)
            {
                if (!_keepScratch.Contains(index)) _removeScratch.Add(index);
            }
            for (int i = 0; i < _removeScratch.Count; i++) RemoveView(_removeScratch[i]);
        }

        double pixelScale = zoom * XamlRoot.RasterizationScale;
        if (allowRescale) _renderedZoom = zoom;
        // Tiles just past the view are drawn too, so scrolling a little shows them sharp from the start.
        double margin = Math.Min(PageView.TileSize / pixelScale, 128 / Math.Max(0.01, zoom));
        var ahead = new Rect(visible.X - margin, visible.Y - margin, visible.Width + 2 * margin, visible.Height + 2 * margin);
        foreach (var index in _wantedScratch)
        {
            if (!_views.TryGetValue(index, out var view))
            {
                // A held page a jump went back to shows what it showed, rather than blank until drawn again.
                view = TakeBack(index);
                if (view is not null)
                {
                    view.Arrange(_pageRects[index], BaseScale, _rotation);
                    _views[index] = view;
                }
                else
                {
                    view = new PageView(_document, index, framed: !_presentation);
                    if (_inverted) view.SetPaperColor(NightMode.Paper);
                    // Under held pages, a page shows once it's drawn: before, it would show blank through them.
                    if (_held.Count > 0 || _leaving is not null) view.Opacity = 0;
                    view.Arrange(_pageRects[index], BaseScale, _rotation);
                    _views[index] = view;
                    _host.Children.Add(view);
                    // Text comes after the bitmap: while the scroll bar is dragged, most pages are gone
                    // before PDFium gets to them, and their text would only hold up the pages that stay.
                    int page = index;
                    view.Rendered += (_, _) => EnsureText(page);
                    view.Shown += (_, _) =>
                    {
                        if (_held.Count > 0 && _jumpDepth == 0 && HoldPagesShown()) ReleaseHeld();
                        if (!_awaitingFirstPage || !IsInView(page)) return;
                        _awaitingFirstPage = false;
                        _prefetchTimer.Stop();
                        _prefetchTimer.Start();
                        FirstPageShown?.Invoke(this, EventArgs.Empty);
                    };
                }
                UpdateOverlay(index);
            }
            var rect = _pageRects[index];
            var inter = RectHelper.Intersect(rect, visible);
            bool isVisible = !inter.IsEmpty && inter.Width > 0 && inter.Height > 0;
            var local = isVisible ? new Rect(inter.X - rect.X, inter.Y - rect.Y, inter.Width, inter.Height) : Rect.Empty;
            var near = RectHelper.Intersect(rect, ahead);
            var localAhead = !near.IsEmpty && near.Width > 0 && near.Height > 0 ? new Rect(near.X - rect.X, near.Y - rect.Y, near.Width, near.Height) : Rect.Empty;
            // Mid pinch, the pages around the view would be rendered again for every step; they wait for the end.
            bool rescale = allowRescale && (_zoomingView is null || isVisible);
            if (rescale || !HasBitmap(view) || (scrolling && view.NeedsScrollRender(pixelScale, _inverted))) view.Render(pixelScale, local, localAhead, _inverted, isVisible);
            // A page drawn while off screen queued its text behind the pages around it; now it's in view, that can't wait.
            if (isVisible && !_texts.ContainsKey(index) && HasBitmap(view)) EnsureText(index);
        }
        // Mid zoom the scroller isn't where the pages were rendered for; they're snapped once it gets there.
        if (allowRescale && _wheelTarget is null && _zoomingView is null) SnapPages();
        if (_jumpDepth > 0) return;
        if (_held.Count > 0 && HoldPagesShown()) ReleaseHeld();
        if (_discardLinkAhead)
        {
            // The view is where the link went: its pages have taken what they could.
            _discardLinkAhead = _linkAhead = false;
            _document.DiscardRenderAhead();
        }
    }

    private void SnapPages()
    {
        if (XamlRoot is null || _views.Count == 0) return;
        double raster = XamlRoot.RasterizationScale;
        double pixelScale = _scroller.ZoomFactor * raster;
        try
        {
            // TransformToVisual on the content ignores the scroller's zoom and offsets, so place the
            // pages by hand. The compositor rounds both the centring of content smaller than the
            // viewport and the scroll offsets to whole pixels.
            var origin = _scroller.TransformToVisual(null).TransformPoint(new Point(0, 0));
            // The centring comes from the size Relayout set, not ActualHeight: turning to a page of
            // another height snaps before the next layout pass, and often nothing snaps after it.
            double z = _scroller.ZoomFactor;
            var gap = CenteringGap(z);
            double ox = Math.Floor(gap.X * raster + 0.5) - Math.Round(_scroller.HorizontalOffset * raster);
            double oy = Math.Floor(gap.Y * raster + 0.5) - Math.Round(_scroller.VerticalOffset * raster);
            void Snap(PageView view, Rect r) =>
                view.SnapToPixels(new Point((origin.X + r.X * z) * raster + ox, (origin.Y + r.Y * z) * raster + oy), pixelScale);
            foreach (var (index, view) in _views) Snap(view, _pageRects[index]);
            foreach (var page in _held) Snap(page.View, page.Rect);
        }
        catch (ArgumentException)
        {
        }
    }

    private static bool HasBitmap(PageView view) => view.HasBitmap;

    private void RemoveView(int index)
    {
        if (!_views.Remove(index, out var view)) return;
        if (_activeField?.Page == index) _ = CommitFormEditAsync();
        if (_stroke?.Page == index || _move?.Annotation.PageIndex == index) AbandonGestures();
        view.Release();
        if (_textLoading.Remove(index, out var loading)) loading.Cts.Cancel();
        _host.Children.Remove(view);
    }

    private void UpdateCurrentPage()
    {
        if (_document is null) return;
        var visible = VisibleContentRect();
        int best = -1;
        double bestArea = 0;
        foreach (var p in PagesIn(visible))
        {
            var inter = RectHelper.Intersect(_pageRects[p], visible);
            if (inter.IsEmpty) continue;
            // Prefer the page that fills most of the viewport height; ties go to the earlier page.
            double score = inter.Height * Math.Min(1, inter.Width / Math.Max(1, _pageRects[p].Width));
            if (score > bestArea + 1) { bestArea = score; best = p; }
        }
        if (best >= 0) SetCurrentPage(best);
    }

    private void SetCurrentPage(int index)
    {
        if (_currentPage == index) return;
        _currentPage = index;
        UpdateAutomationName();
        CurrentPageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Names the page by its label again, once the document's labels have loaded.</summary>
    public void RefreshPageLabels() => UpdateAutomationName();

    /// <summary>Gives screen readers at least the position in the document. Page text isn't exposed yet.</summary>
    private void UpdateAutomationName()
    {
        AutomationProperties.SetName(this, _document is null
            ? Strings.Get("DocumentName")
            : Strings.Format("DocumentPageName", _document.GetPageLabel(_currentPage), _currentPage + 1, _document.PageCount));
    }

    // ---------------------------------------------------------------- text data

    /// <summary>
    /// Loads a page's text. A page in view goes ahead of the bitmaps of the pages around it, as
    /// presses on it (selecting, following links) need its text.
    /// </summary>
    private async void EnsureText(int index)
    {
        if (_document is null || _texts.ContainsKey(index)) return;
        var priority = IsInView(index) ? WorkPriority.Visible : WorkPriority.Normal;
        if (_textLoading.TryGetValue(index, out var loading))
        {
            if (loading.Priority <= priority) return;
            loading.Cts.Cancel();
        }
        var document = _document;
        var cts = new CancellationTokenSource();
        _textLoading[index] = (cts, priority);
        try
        {
            var text = await document.GetPageTextAsync(index, priority, cts.Token);
            if (document != _document) return;
            _texts[index] = text;
            if (_texts.Count > 64)
            {
                foreach (var key in _texts.Keys.Where(k => !_views.ContainsKey(k)).Take(_texts.Count - 48).ToList()) _texts.Remove(key);
            }
            UpdateOverlay(index);
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or InvalidDataException)
        {
        }
        finally
        {
            if (_textLoading.TryGetValue(index, out var current) && current.Cts == cts) _textLoading.Remove(index);
        }
    }

    private bool IsInView(int index)
    {
        if (index >= _pageRects.Length || _pageRects[index].IsEmpty) return false;
        var inter = RectHelper.Intersect(_pageRects[index], VisibleContentRect());
        return !inter.IsEmpty && inter.Width > 0 && inter.Height > 0;
    }

    private async Task<PageText?> GetTextAsync(int index)
    {
        if (_document is null) return null;
        if (_texts.TryGetValue(index, out var text)) return text;
        var document = _document;
        try
        {
            text = await document.GetPageTextAsync(index, WorkPriority.Visible);
            if (document != _document) return null;
            _texts[index] = text;
            return text;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidDataException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- overlays

    [Flags]
    private enum Overlays
    {
        Search = 1,
        CurrentHit = 2,
        Selection = 4,
        All = Search | CurrentHit | Selection,
    }

    private void UpdateAllOverlays(Overlays layers = Overlays.All)
    {
        foreach (var index in _views.Keys) UpdateOverlay(index, layers);
    }

    /// <summary>
    /// Redraws a page's highlights in <paramref name="layers"/>. Each layer is its own, so moving the current hit
    /// or the selection doesn't redraw the page's other hits, which can be hundreds.
    /// </summary>
    private void UpdateOverlay(int index, Overlays layers = Overlays.All)
    {
        if (!_views.TryGetValue(index, out var view)) return;
        _texts.TryGetValue(index, out var text);
        if (layers.HasFlag(Overlays.Search))
        {
            var shapes = new List<(Rect, Brush)>();
            if (text is not null && _searchHits.TryGetValue(index, out var hits))
            {
                foreach (var hit in hits)
                    foreach (var r in text.Layout.SourceRangeRects(hit.CharIndex, hit.CharIndex + hit.Length)) shapes.Add((Inflate(r, 1), _searchBrush));
            }
            view.SetOverlay(OverlayLayer.Search, shapes);
        }
        if (layers.HasFlag(Overlays.CurrentHit))
        {
            var shapes = new List<(Rect, Brush)>();
            if (text is not null && _currentHit is { } hit && hit.PageIndex == index)
            {
                foreach (var r in text.Layout.SourceRangeRects(hit.CharIndex, hit.CharIndex + hit.Length)) shapes.Add((Inflate(r, 1), _currentSearchBrush));
            }
            view.SetOverlay(OverlayLayer.CurrentHit, shapes);
        }
        if (layers.HasFlag(Overlays.Selection))
        {
            var shapes = new List<(Rect, Brush)>();
            if (text is not null && GetSelection() is { } sel && index >= sel.Start.Page && index <= sel.End.Page)
            {
                int start = index == sel.Start.Page ? sel.Start.Caret : 0;
                int end = index == sel.End.Page ? sel.End.Caret : text.Count;
                foreach (var r in HitRects(text, start, end)) shapes.Add((r, _selectionBrush));
            }
            view.SetOverlay(OverlayLayer.Selection, shapes);
        }
    }

    private static Rect Inflate(Rect r, double d) => new(r.X - d, r.Y - d, r.Width + 2 * d, r.Height + 2 * d);

    private static Rect Union(IEnumerable<Rect> rects)
    {
        var result = Rect.Empty;
        foreach (var r in rects) result = result.IsEmpty ? r : RectHelper.Union(result, r);
        return result;
    }

    /// <summary>Merges character boxes in [start, end) into one rectangle per line.</summary>
    private static List<Rect> HitRects(PageText text, int start, int end) => text.Layout.RangeRects(start, end);

    // ---------------------------------------------------------------- selection & pointer

    private (TextPosition Start, TextPosition End)? GetSelection()
    {
        if (_selectionAnchor is not { } a || _selectionFocus is not { } f) return null;
        return a.CompareTo(f) <= 0 ? (a, f) : (f, a);
    }

    public void ClearSelection()
    {
        _selectionFlyout?.Hide();
        _selectionFlyout = null;
        bool had = _selectionAnchor is not null;
        var old = GetSelection();
        _selectionAnchor = null;
        _selectionFocus = null;
        if (old is { } s)
        {
            for (int p = s.Start.Page; p <= s.End.Page; p++) UpdateOverlay(p, Overlays.Selection);
        }
        if (had) SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SelectAll()
    {
        if (_document is null) return;
        _selectionAnchor = new TextPosition(0, 0);
        _selectionFocus = new TextPosition(_document.PageCount - 1, int.MaxValue);
        UpdateAllOverlays(Overlays.Selection);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<string> GetSelectedTextAsync()
    {
        if (GetSelection() is not { } sel) return "";
        var sb = new System.Text.StringBuilder();
        for (int p = sel.Start.Page; p <= sel.End.Page; p++)
        {
            var text = await GetTextAsync(p);
            if (text is null) continue;
            int start = p == sel.Start.Page ? sel.Start.Caret : 0;
            int end = p == sel.End.Page ? sel.End.Caret : text.Count;
            sb.Append(text.GetText(start, end));
            if (p != sel.End.Page && sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// The selected text as a query, see <see cref="TextSearch.QueryFor"/>. Search finds text within a page, so this is
    /// the text on the selection's first page, or on the next when the selection starts at the end of a page.
    /// Empty if the document changes meanwhile.
    /// </summary>
    public async Task<string> GetSelectedQueryAsync(SearchOptions options)
    {
        if (GetSelection() is not { } sel) return "";
        var document = _document;
        for (int p = sel.Start.Page; p <= Math.Min(sel.End.Page, sel.Start.Page + 1); p++)
        {
            var text = await GetTextAsync(p);
            if (document != _document) return "";
            if (text is null) continue;
            int start = p == sel.Start.Page ? sel.Start.Caret : 0;
            int end = p == sel.End.Page ? sel.End.Caret : text.Count;
            var query = TextSearch.QueryFor(text.GetSearchText(start, end), options);
            if (query.Length > 0) return query;
        }
        return "";
    }

    public async void CopySelection()
    {
        string text = await GetSelectedTextAsync();
        if (!string.IsNullOrEmpty(text)) CopyText(text);
    }

    private static bool CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);
            return true;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // Another app has the clipboard open (CLIPBRD_E_CANT_OPEN). Nothing is copied, and copying again works once it's done.
            return false;
        }
    }

    private (int Page, Point Display)? HitPage(Point content)
    {
        foreach (var (index, view) in _views)
        {
            var rect = _pageRects[index];
            if (!rect.IsEmpty && rect.Contains(content))
                return (index, view.FromView(new Point(content.X - rect.X, content.Y - rect.Y)));
        }
        return null;
    }

    /// <summary>Finds the page nearest to a point, clamping the point into the page.</summary>
    private (int Page, Point Display)? HitPageNearest(Point content)
    {
        if (HitPage(content) is { } hit) return hit;
        int best = -1;
        double bestDistance = double.MaxValue;
        foreach (var (index, _) in _views)
        {
            var r = _pageRects[index];
            double dx = Math.Max(0, Math.Max(r.Left - content.X, content.X - r.Right));
            double dy = Math.Max(0, Math.Max(r.Top - content.Y, content.Y - r.Bottom));
            double d = dx * dx + dy * dy;
            if (d < bestDistance) { bestDistance = d; best = index; }
        }
        if (best < 0) return null;
        var rect = _pageRects[best];
        var clamped = new Point(Math.Clamp(content.X, rect.Left, rect.Right), Math.Clamp(content.Y, rect.Top, rect.Bottom));
        return (best, _views[best].FromView(new Point(clamped.X - rect.X, clamped.Y - rect.Y)));
    }

    /// <summary>
    /// Where a selection drag at a content point ends. Past the top or bottom of a page that's the
    /// start or end of the page, so dragging into the gap between pages takes the rest of the page.
    /// <c>Display</c> is null then.
    /// </summary>
    private (TextPosition Position, PageText Text, Point? Display)? DragTarget(Point content)
    {
        if (HitPageNearest(content) is not { } hit || !_texts.TryGetValue(hit.Page, out var text)) return null;
        var rect = _pageRects[hit.Page];
        if (content.Y < rect.Top) return (new TextPosition(hit.Page, 0), text, null);
        if (content.Y > rect.Bottom) return (new TextPosition(hit.Page, text.Count), text, null);
        return (new TextPosition(hit.Page, text.Layout.CaretAt(hit.Display)), text, hit.Display);
    }

    /// <summary>
    /// Whether a press at <paramref name="display"/> can start a selection: one on text always can
    /// (wherever the I-beam shows, even on a line cut off by the edge of the view); one in empty
    /// space only when the caret it places is in view with at least half its line showing, so it
    /// doesn't start selecting text off screen.
    /// </summary>
    private bool CanStartSelection(int page, PageText text, Point display)
    {
        if (text.Layout.CharAt(display, 1) >= 0) return true;
        if (text.Layout.CaretPoint(display) is not { } caret) return false;
        var rect = _pageRects[page];
        var view = _views[page].ToView(caret);
        return VisibleContentRect().Contains(new Point(rect.X + view.X, rect.Y + view.Y));
    }

    /// <summary>The link a click follows. A drawing or text box over one takes the click, to be selected.</summary>
    private PdfLink? ClickableLinkAt(int page, Point display) => ClickableLinkAt(page, display, AnnotationAt(page, display));

    /// <summary>The link a click follows, given the annotation <see cref="AnnotationAt"/> found there.</summary>
    private PdfLink? ClickableLinkAt(int page, Point display, PdfAnnotation? under) =>
        under is { Ink: not null } or { FreeText: not null } ? null : LinkAt(page, display);

    private PdfLink? LinkAt(int page, Point display)
    {
        if (!_texts.TryGetValue(page, out var text)) return null;
        foreach (var link in text.Links)
        {
            if (link.Bounds.Contains(display)) return link;
        }
        return null;
    }

    private PdfAnnotation? AnnotationAt(int page, Point display)
    {
        if (!_texts.TryGetValue(page, out var text)) return null;
        // Topmost first.
        for (int i = text.Annotations.Length - 1; i >= 0; i--)
        {
            var a = text.Annotations[i];
            // A drawing is only where its lines are: the rest of its bounds are for the text under it.
            if (a.Ink is { } ink)
            {
                double reach = 4 / Zoom;
                double pad = ink.Width / 2 + reach;
                if (display.X >= a.Bounds.Left - pad && display.X <= a.Bounds.Right + pad
                    && display.Y >= a.Bounds.Top - pad && display.Y <= a.Bounds.Bottom + pad
                    && ink.HasStrokeAt(display, reach))
                    return a;
            }
            if (a.Kind is AnnotationKind.Note or AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.StrikeOut or AnnotationKind.Squiggly or AnnotationKind.FreeText
                && a.Bounds.Contains(display)) return a;
        }
        return null;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _presentationTarget = null;
        // Presses hit the pages under held ones, so those show first.
        ReleaseHeld();
        bool typing = _textEdit is not null;
        if (!typing && !_middleScroll && !_presentation && Tool == AnnotationTool.None && StartFormPress(e)) return;
        _ = CommitFormEditAsync();
        Focus(FocusState.Pointer);
        // OnMiddleScrollPointerPressed ends middle-click scrolling instead.
        if (_middleScroll) return;
        var point = e.GetCurrentPoint(_host);
        if (point.PointerDeviceType == PointerDeviceType.Touch) return;
        if (_presentation)
        {
            if (point.Properties.IsLeftButtonPressed) NextPage();
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed && !point.Properties.IsEraser) return;
        if (_gesturePointer is { } gesture)
        {
            if (gesture != e.Pointer.PointerId)
            {
                e.Handled = true;
                return;
            }
            // The same pointer can only press again if its release was never seen.
            FinishToolGesture();
        }
        // Pressing away from a text box being typed only closes it.
        if (typing)
        {
            _ = CommitTextEditAsync();
            e.Handled = true;
            return;
        }
        _selectUnit = 0;
        int clicks = CountClick(point.Position);
        if (StartToolGesture(point, e.Pointer))
        {
            e.Handled = true;
            return;
        }
        if (HitPage(point.Position) is { } onDrawing)
        {
            if (clicks >= 2 && AnnotationAt(onDrawing.Page, onDrawing.Display) is { FreeText: not null } box)
            {
                BeginTextEdit(box);
                e.Handled = true;
                return;
            }
            if (StartMove(onDrawing.Page, onDrawing.Display, point.Position, e.Pointer))
            {
                e.Handled = true;
                return;
            }
        }
        Deselect();
        if (clicks >= 2 && (e.KeyModifiers & VirtualKeyModifiers.Shift) == 0 && HitPage(point.Position) is { } unit
            && LinkAt(unit.Page, unit.Display) is null && SelectUnit(unit.Page, unit.Display, clicks))
        {
            // Double click selects a word, triple click a line; dragging then extends by that unit.
            _pressPoint = point.Position;
            _pointerDown = true;
            _dragging = false;
            _pressedLink = null;
            _host.CapturePointer(e.Pointer);
            e.Handled = true;
            return;
        }
        _pressPoint = point.Position;
        _pointerDown = true;
        _dragging = false;
        _pressedLink = null;
        _linkDragAnchor = null;
        // A press starts a new selection (or extends the current one with Shift), so a drag never
        // carries on from an old selection; one in empty space whose nearest text is out of view
        // only clears it. On a link that waits until the press turns into a drag, which selects the
        // text under it; a click follows the link and leaves the selection alone.
        bool extend = (e.KeyModifiers & VirtualKeyModifiers.Shift) != 0 && _selectionAnchor is not null;
        var hit = HitPage(point.Position);
        if (hit is { } h) _pressedLink = ClickableLinkAt(h.Page, h.Display);
        if (_pressedLink is { } pressed) RenderLinkTarget(pressed.Destination);
        var target = hit is null ? null : DragTarget(point.Position);
        if (extend)
        {
            if (target is { } t && _pressedLink is null) SetSelectionFocus(t.Position);
        }
        else if (_pressedLink is not null)
        {
            _linkDragAnchor = target?.Position;
        }
        else
        {
            ClearSelection();
            if (target is { } t && t.Display is { } d && CanStartSelection(t.Position.Page, t.Text, d)) _selectionAnchor = t.Position;
        }
        _host.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_middleScroll) return;
        var point = e.GetCurrentPoint(_host);
        if (_formPointer is not null)
        {
            MoveFormPress(e, point.Position);
            return;
        }
        if (point.PointerDeviceType == PointerDeviceType.Touch || _presentation) return;
        if (ContinueToolGesture(e, point.Position)) return;
        if (Tool != AnnotationTool.None)
        {
            UpdateToolCursor();
            SetStatus(null);
            return;
        }

        if (_pointerDown)
        {
            var delta = new Point(point.Position.X - _pressPoint.X, point.Position.Y - _pressPoint.Y);
            if (!_dragging && Math.Abs(delta.X) + Math.Abs(delta.Y) > 4 / Zoom)
            {
                _dragging = true;
                if (_linkDragAnchor is { } anchor)
                {
                    ClearSelection();
                    _selectionAnchor = anchor;
                    _linkDragAnchor = null;
                }
                // The I-beam's hot spot is in its middle, which makes it clear which line is aimed at.
                if (_selectionAnchor is not null) SetCursor(InputSystemCursorShape.IBeam);
            }
            if (_dragging && _selectionAnchor is not null)
            {
                _dragContentPoint = point.Position;
                _dragViewportPoint = e.GetCurrentPoint(_scroller).Position;
                _dragOffsetX = _scroller.HorizontalOffset;
                _dragOffsetY = _scroller.VerticalOffset;
                UpdateDragSelection(point.Position);
                UpdateAutoScroll();
            }
            return;
        }

        var cursor = InputSystemCursorShape.Arrow;
        string? status = null;
        if (HitPage(point.Position) is { } h)
        {
            var under = AnnotationAt(h.Page, h.Display);
            if (_formInvalidated is not null && FieldAt(h.Page, h.Display) is { } field)
            {
                cursor = field.Editable ? InputSystemCursorShape.IBeam : InputSystemCursorShape.Hand;
                if (_activeField == field && field.Kind is FieldKind.ComboBox or FieldKind.ListBox)
                    SendFormInput(FormInput.Move, h.Display, Modifiers(e.KeyModifiers));
            }
            else if (ClickableLinkAt(h.Page, h.Display, under) is { } link)
            {
                cursor = InputSystemCursorShape.Hand;
                status = link.Destination.Uri is { } uri
                    ? LaunchPolicy.ParseExternalLink(uri) is { } parsed ? LaunchPolicy.DescribeLink(parsed) : Strings.Get("LinkCantOpen")
                    : Strings.Format("GoToPage", _document!.GetPageLabel(link.Destination.PageIndex));
            }
            else if (_selected is { } selected && selected.PageIndex == h.Page && Inflate(selected.Bounds, SelectionFrame.Gap / Zoom).Contains(h.Display))
            {
                cursor = selected.FreeText is not null && IsOnGrip(h.Page, selected.Bounds, point.Position)
                    ? InputSystemCursorShape.SizeNorthwestSoutheast : InputSystemCursorShape.SizeAll;
            }
            else if (under is { } annotation)
            {
                cursor = InputSystemCursorShape.Hand;
                status = string.IsNullOrWhiteSpace(annotation.Contents) ? null : annotation.Contents.ReplaceLineEndings(" ");
            }
            else if (_texts.TryGetValue(h.Page, out var text) && text.Layout.CharAt(h.Display, 1) >= 0)
            {
                cursor = InputSystemCursorShape.IBeam;
            }
        }
        SetCursor(cursor);
        SetStatus(status);
    }

    private void UpdateDragSelection(Point content)
    {
        if (DragTarget(content) is not { } target) return;
        if (_selectUnit > 0) ExtendUnitSelection(target.Position, target.Text, target.Display);
        else SetSelectionFocus(target.Position);
    }

    // While a selection drag is past the edge of the view, the view keeps scrolling that way, faster
    // the further out the pointer is, and the selection follows the content passing under it.
    private const double AutoScrollMargin = 16;
    private Point _dragContentPoint, _dragViewportPoint;
    private double _dragOffsetX, _dragOffsetY;
    private double _autoScrollX, _autoScrollY;
    private long _autoScrollTime;
    private bool _autoScrolling;

    /// <summary>How far (DIP) past the edge of the view, with a small margin inside it, the pointer is on each axis.</summary>
    private (double X, double Y) AutoScrollExcess()
    {
        static double Excess(double v, double size) =>
            v < AutoScrollMargin ? v - AutoScrollMargin : v > size - AutoScrollMargin ? v - (size - AutoScrollMargin) : 0;
        var p = _dragViewportPoint;
        return (Excess(p.X, _scroller.ViewportWidth), Excess(p.Y, _scroller.ViewportHeight));
    }

    private void UpdateAutoScroll()
    {
        var (x, y) = AutoScrollExcess();
        bool wanted = _dragging && (x != 0 || y != 0);
        if (wanted == _autoScrolling) return;
        _autoScrolling = wanted;
        if (wanted)
        {
            _autoScrollX = _scroller.HorizontalOffset;
            _autoScrollY = _scroller.VerticalOffset;
            _autoScrollTime = System.Diagnostics.Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnAutoScrollFrame;
        }
        else
        {
            CompositionTarget.Rendering -= OnAutoScrollFrame;
        }
    }

    private void StopAutoScroll()
    {
        if (!_autoScrolling) return;
        _autoScrolling = false;
        CompositionTarget.Rendering -= OnAutoScrollFrame;
    }

    private void OnAutoScrollFrame(object? sender, object e)
    {
        if (!_dragging || _selectionAnchor is null)
        {
            StopAutoScroll();
            return;
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double seconds = Math.Min(0.1, (now - _autoScrollTime) / (double)System.Diagnostics.Stopwatch.Frequency);
        _autoScrollTime = now;
        var (ex, ey) = AutoScrollExcess();
        static double Speed(double excess) => Math.Sign(excess) * Math.Min(3000, 60 + Math.Pow(Math.Abs(excess), 1.3) * 5);
        double x = ex == 0 ? _autoScrollX : Math.Clamp(_autoScrollX + Speed(ex) * seconds, 0, _scroller.ScrollableWidth);
        double y = ey == 0 ? _autoScrollY : Math.Clamp(_autoScrollY + Speed(ey) * seconds, 0, _scroller.ScrollableHeight);
        if (x == _autoScrollX && y == _autoScrollY) return;
        // Offsets are tracked here, since the scroller's lag behind ChangeView.
        _autoScrollX = x;
        _autoScrollY = y;
        ScrollTo(x, y, null, true);
        double z = _scroller.ZoomFactor;
        UpdateDragSelection(new Point(_dragContentPoint.X + (x - _dragOffsetX) / z, _dragContentPoint.Y + (y - _dragOffsetY) / z));
    }

    // ---------------------------------------------------------------- middle-click scrolling

    private void OnMiddleScrollPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(_root);
        _swallowRightTap = false;
        if (_middleScroll)
        {
            // Any click ends middle-click scrolling and does nothing else.
            _swallowRightTap = point.Properties.IsRightButtonPressed;
            StopMiddleScroll();
            e.Handled = true;
            return;
        }
        // A press inside a text box being typed is for its text.
        if (e.Pointer.PointerId == _formPointer) return;
        if (_textEdit is { } edit && IsInside(e.OriginalSource as DependencyObject, edit.Box)) return;
        // Presses on the pages focus the view already; the margins and scroll bars around them do too, so keys scroll it.
        if (_document is not null) Focus(FocusState.Pointer);
        if (point.PointerDeviceType != PointerDeviceType.Mouse || !point.Properties.IsMiddleButtonPressed || _document is null || _presentation) return;
        if (!StartMiddleScroll(point.Position, AppState.Preferences.MiddleButton == MiddleButtonBehavior.Drag)) return;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnMiddleScrollPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_middleScroll) return;
        var point = e.GetCurrentPoint(_root);
        var previous = _middleScrollPointer;
        _middleScrollPointer = point.Position;
        if (_middleDrag)
        {
            if (_middleDragRebase)
            {
                // Something else scrolled the view: carry on from there, with this move on top.
                _middleScrollOrigin = previous;
                (_middleScrollX, _middleScrollY) = ScrollTarget();
            }
            // Offsets from the press, so the spot grabbed stays under the pointer.
            double x = Math.Clamp(_middleScrollX - (point.Position.X - _middleScrollOrigin.X), 0, _scroller.ScrollableWidth);
            double y = Math.Clamp(_middleScrollY - (point.Position.Y - _middleScrollOrigin.Y), 0, _scroller.ScrollableHeight);
            ScrollTo(x, y, null, true);
            _middleDragRebase = false;
            // A held arrow key goes on scrolling from here, rather than undoing the drag on its next frame.
            if (_keyScrollKey is not null) (_keyScrollX, _keyScrollY) = (x, y);
            return;
        }
        double distance = Math.Max(Math.Abs(point.Position.X - _middleScrollOrigin.X), Math.Abs(point.Position.Y - _middleScrollOrigin.Y));
        if (point.Properties.IsMiddleButtonPressed && distance > MiddleScrollDeadZone) _middleScrollHeld = true;
    }

    private void OnMiddleScrollPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        // A plain click leaves scrolling on; releasing after scrolling with the button held ends it.
        if (_middleScroll && _middleScrollHeld && e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.MiddleButtonReleased)
            StopMiddleScroll();
    }

    private bool StartMiddleScroll(Point origin, bool drag)
    {
        _presentationTarget = null;
        bool vertical = _scroller.ScrollableHeight > 0, horizontal = _scroller.ScrollableWidth > 0;
        if (!vertical && !horizontal) return false;
        _middleScroll = true;
        _middleDrag = drag;
        // A drag lasts only while the button is held.
        _middleScrollHeld = drag;
        _middleDragRebase = false;
        _middleScrollOrigin = _middleScrollPointer = origin;
        (_middleScrollX, _middleScrollY) = ScrollTarget();
        SetStatus(null);
        if (drag)
        {
            SetCursor(InputSystemCursorShape.SizeAll);
            return true;
        }
        _middleScrollTime = System.Diagnostics.Stopwatch.GetTimestamp();
        DrawMiddleScrollMarker(vertical, horizontal);
        _middleScrollMarker.Margin = new Thickness(origin.X - MiddleScrollMarkerSize / 2, origin.Y - MiddleScrollMarkerSize / 2, 0, 0);
        _middleScrollMarker.Visibility = Visibility.Visible;
        SetCursor(vertical && horizontal ? InputSystemCursorShape.SizeAll : vertical ? InputSystemCursorShape.SizeNorthSouth : InputSystemCursorShape.SizeWestEast);
        CompositionTarget.Rendering += OnMiddleScrollFrame;
        return true;
    }

    /// <summary>Ends middle-click scrolling, if it's on.</summary>
    /// <param name="deferRelease">
    /// Lets go of the pointer once the current frame is done. The scroller raises ViewChanged for a pinch from inside
    /// XAML's frame tick, where releasing capture (which raises PointerCaptureLost) is reentrancy XAML fails fast on.
    /// </param>
    public void StopMiddleScroll(bool deferRelease = false)
    {
        if (!_middleScroll) return;
        _middleScroll = false;
        _middleScrollHeld = false;
        _middleDrag = false;
        CompositionTarget.Rendering -= OnMiddleScrollFrame;
        _middleScrollMarker.Visibility = Visibility.Collapsed;
        // A middle-click scroll or drag started meanwhile holds the pointer again, for itself.
        if (deferRelease) DispatcherQueue.TryEnqueue(() => { if (!_middleScroll) ReleasePointerCaptures(); });
        else ReleasePointerCaptures();
        UpdateToolCursor();
    }

    private void OnMiddleScrollFrame(object? sender, object e)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double seconds = Math.Min(0.1, (now - _middleScrollTime) / (double)System.Diagnostics.Stopwatch.Frequency);
        _middleScrollTime = now;
        double x = Math.Clamp(_middleScrollX + MiddleScrollSpeed(_middleScrollPointer.X - _middleScrollOrigin.X) * seconds, 0, _scroller.ScrollableWidth);
        double y = Math.Clamp(_middleScrollY + MiddleScrollSpeed(_middleScrollPointer.Y - _middleScrollOrigin.Y) * seconds, 0, _scroller.ScrollableHeight);
        if (x == _middleScrollX && y == _middleScrollY) return;
        // Offsets are tracked here, since the scroller's lag behind ChangeView.
        _middleScrollX = x;
        _middleScrollY = y;
        ScrollTo(x, y, null, true);
    }

    /// <summary>Scroll speed (DIP per second) for a pointer <paramref name="distance"/> DIP from the origin.</summary>
    private static double MiddleScrollSpeed(double distance)
    {
        double excess = Math.Abs(distance) - MiddleScrollDeadZone;
        return excess <= 0 ? 0 : Math.Sign(distance) * Math.Pow(excess, 1.5) * 1.2;
    }

    /// <summary>Draws the origin marker, with arrows for the directions that can scroll.</summary>
    private void DrawMiddleScrollMarker(bool vertical, bool horizontal)
    {
        var resources = Application.Current.Resources;
        var glyphStyle = (Style)resources["MiddleScrollGlyphStyle"];
        const double s = MiddleScrollMarkerSize, c = s / 2;
        _middleScrollMarker.Children.Clear();
        _middleScrollMarker.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = s,
            Height = s,
            Style = (Style)resources["MiddleScrollMarkerStyle"],
        });
        var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 4, Height = 4, Style = glyphStyle };
        Canvas.SetLeft(dot, c - 2);
        Canvas.SetTop(dot, c - 2);
        _middleScrollMarker.Children.Add(dot);

        // (dx, dy) is the unit direction the arrow points in.
        void Arrow(double tipX, double tipY, double dx, double dy)
        {
            var arrow = new Microsoft.UI.Xaml.Shapes.Polygon { Style = glyphStyle };
            arrow.Points.Add(new Point(tipX, tipY));
            arrow.Points.Add(new Point(tipX - dx * 4 - dy * 4, tipY - dy * 4 - dx * 4));
            arrow.Points.Add(new Point(tipX - dx * 4 + dy * 4, tipY - dy * 4 + dx * 4));
            _middleScrollMarker.Children.Add(arrow);
        }
        if (vertical)
        {
            Arrow(c, 5, 0, -1);
            Arrow(c, s - 5, 0, 1);
        }
        if (horizontal)
        {
            Arrow(5, c, -1, 0);
            Arrow(s - 5, c, 1, 0);
        }
    }

    private static bool IsInside(DependencyObject? element, DependencyObject ancestor)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element == ancestor) return true;
        }
        return false;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_formPointer == e.Pointer.PointerId)
        {
            EndFormPress(e);
            _host.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            return;
        }
        if (_gesturePointer is { } gesture && gesture != e.Pointer.PointerId) return;
        if (FinishToolGesture())
        {
            _host.ReleasePointerCaptures();
            e.Handled = true;
            return;
        }
        if (!_pointerDown) return;
        // Releasing capture raises PointerCaptureLost synchronously, which resets the drag state.
        bool dragging = _dragging;
        _pointerDown = false;
        _dragging = false;
        StopAutoScroll();
        _host.ReleasePointerCaptures();
        if (_selectUnit > 0)
        {
            // Keep the word/line selection made by the double/triple click.
            _selectUnit = 0;
            e.Handled = true;
            return;
        }
        var point = e.GetCurrentPoint(_host);
        _linkDragAnchor = null;
        if (!dragging)
        {
            if (_pressedLink is { } link)
            {
                // A click on a link leaves the selection as it was; one released off the link is cancelled.
                if (HitPage(point.Position) is { } h && LinkAt(h.Page, h.Display) == link)
                {
                    GoToDestination(link.Destination);
                    _dragging = false;
                    e.Handled = true;
                    return;
                }
            }
            else if (HitPage(point.Position) is { } hit && AnnotationAt(hit.Page, hit.Display) is { } annotation && (e.KeyModifiers & VirtualKeyModifiers.Shift) == 0)
            {
                ClearSelection();
                if (annotation.Ink is not null || annotation.FreeText is not null) Select(annotation);
                else ShowAnnotationFlyout(annotation, point.Position);
            }
            else if ((e.KeyModifiers & VirtualKeyModifiers.Shift) == 0)
            {
                ClearSelection();
            }
        }
        // Not followed: the press was a drag, or released off the link.
        DiscardLinkTarget();
        _dragging = false;
        e.Handled = true;
    }

    /// <summary>
    /// Starts rendering the page a link goes to when it's pressed, in case it's followed when released: that's
    /// about a tenth of a second the page would otherwise only start being drawn after. The page view made for it
    /// takes the render if it's at the scale the view wants, see <see cref="PageGeometry.BaseScaleFor"/>. Nothing
    /// else is rendered ahead of time, as PDFium can't stop a render once started, so a page rendered for a link
    /// that isn't followed would hold up the pages that are in view.
    /// </summary>
    private void RenderLinkTarget(PdfDestination destination)
    {
        if (_document is null || XamlRoot is null || !destination.IsInternal) return;
        int index = destination.PageIndex;
        // One being drawn or drawn already, around the view, is used as it is.
        if (index < 0 || index >= _document.PageCount || _views.ContainsKey(index)) return;
        // Fitting a page of another height zooms; a render at this zoom would only do until the right one was drawn.
        if ((!_continuous || _presentation) && _zoomMode == ZoomMode.FitPage && Math.Abs(RowHeight(RowIndexOf(index)) - RowHeight(_currentRow)) > 0.5) return;
        double scale = PageGeometry.BaseScaleFor(LayoutSize(index), BaseScale, Zoom * XamlRoot.RasterizationScale, out _);
        _document.RenderAhead(index, scale, _rotation, _inverted);
        _linkAhead = true;
        _discardLinkAhead = false;
    }

    private void DiscardLinkTarget()
    {
        if (!_linkAhead) return;
        _linkAhead = _discardLinkAhead = false;
        _document?.DiscardRenderAhead();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private static void ShowArrowWhenOpened(FlyoutBase flyout) => flyout.Opened += (_, _) => ArrowCursor.Show();

    private long _lastClickTime;
    private Point _lastClickPoint;
    private int _clickCount;

    /// <summary>Counts consecutive clicks at roughly the same spot (1 = single, 2 = double, 3 = triple).</summary>
    private int CountClick(Point position)
    {
        long now = Environment.TickCount64;
        double distance = Math.Abs(position.X - _lastClickPoint.X) + Math.Abs(position.Y - _lastClickPoint.Y);
        bool continues = now - _lastClickTime <= GetDoubleClickTime() && distance * Zoom <= 6;
        _clickCount = continues ? Math.Min(_clickCount + 1, 3) : 1;
        _lastClickTime = now;
        _lastClickPoint = position;
        return _clickCount;
    }

    // After a double/triple click, dragging extends the selection by whole words/lines
    // around the unit that was clicked first.
    private int _selectUnit;
    private TextPosition _unitStart;
    private TextPosition _unitEnd;

    /// <summary>Bounds [start, end) of the word (unit 2) or line (unit 3) containing character <paramref name="i"/>.</summary>
    private static (int Start, int End) UnitBounds(PageText text, int i, int unit)
    {
        i = Math.Clamp(i, 0, Math.Max(0, text.Count - 1));
        int start = i, end = Math.Min(i + 1, text.Count);
        if (unit >= 3)
        {
            int line = text.Layout.LineOf(i);
            if (line >= 0) (start, end) = (text.Layout.Lines[line].Start, text.Layout.Lines[line].End);
        }
        else if (text.IsWordChar(i))
        {
            while (start > 0 && text.IsWordChar(start - 1)) start--;
            while (end < text.Count && text.IsWordChar(end)) end++;
        }
        return (start, end);
    }

    /// <summary>Selects the word (clicks == 2) or line (clicks == 3) under a point.</summary>
    private bool SelectUnit(int page, Point display, int clicks)
    {
        if (!_texts.TryGetValue(page, out var text)) return false;
        int i = text.Layout.CharAt(display, 1);
        if (i < 0) return false;
        var (start, end) = UnitBounds(text, i, clicks);
        ClearSelection();
        _selectUnit = clicks;
        _unitStart = new TextPosition(page, start);
        _unitEnd = new TextPosition(page, end);
        _selectionAnchor = _unitStart;
        SetSelectionFocus(_unitEnd);
        return true;
    }

    /// <summary>
    /// Extends a unit-wise selection to the word/line at a caret position. <paramref name="display"/>
    /// is the point it was found at, or null past the end of the page, where no unit is extended to.
    /// </summary>
    private void ExtendUnitSelection(TextPosition position, PageText text, Point? display)
    {
        bool forward = position.CompareTo(_unitStart) > 0;
        int start = position.Caret, end = position.Caret;
        if (display is { } p && text.Layout.Lines.Count > 0)
        {
            // A line is taken whole wherever on it the pointer is; a word when the caret is inside
            // it, not when it's just past the end of the one before.
            if (_selectUnit >= 3)
            {
                var line = text.Layout.Lines[text.Layout.LineAt(p)];
                (start, end) = (line.Start, line.End);
            }
            else
            {
                (start, end) = UnitBounds(text, forward ? position.Caret - 1 : position.Caret, _selectUnit);
            }
        }
        if (forward)
        {
            _selectionAnchor = _unitStart;
            var focus = position with { Caret = end };
            SetSelectionFocus(focus.CompareTo(_unitEnd) < 0 ? _unitEnd : focus);
        }
        else
        {
            _selectionAnchor = _unitEnd;
            SetSelectionFocus(position with { Caret = start });
        }
    }

    private void SetSelectionFocus(TextPosition focus)
    {
        var old = GetSelection();
        _selectionFocus = focus;
        var now = GetSelection();
        int from = Math.Min(old?.Start.Page ?? focus.Page, now?.Start.Page ?? focus.Page);
        int to = Math.Max(old?.End.Page ?? focus.Page, now?.End.Page ?? focus.Page);
        for (int p = from; p <= to; p++) UpdateOverlay(p, Overlays.Selection);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetCursor(InputSystemCursorShape shape)
    {
        if (_cursor == shape) return;
        _cursor = shape;
        ProtectedCursor = InputSystemCursor.Create(shape);
    }

    private void SetStatus(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            if (_statusPill is not null) _statusPill.Visibility = Visibility.Collapsed;
            return;
        }
        // Created on first hover so its acrylic brush isn't instantiated during document startup.
        if (_statusPill is null)
        {
            _statusText = new TextBlock
            {
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 520,
                Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            };
            _statusPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(12),
                Padding = new Thickness(10, 5, 10, 6),
                CornerRadius = new CornerRadius(6),
                IsHitTestVisible = false,
                Child = _statusText,
                Style = (Style)Application.Current.Resources["FloatingBorderStyle"],
            };
            _root.Children.Add(_statusPill);
        }
        _statusText!.Text = text.Length > 300 ? text[..300] + "…" : text;
        _statusPill.Visibility = Visibility.Visible;
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (e.Handled && FormWheelTarget(e) is not null) return;
        if (_scrollBarsDeferred && _document is not null) EnableScrollBars();
        _presentationTarget = null;
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) == 0)
        {
            if (StopWheelZoom()) RefreshRendering();
        }
        else
        {
            // Handled means the scroller zoomed: Ctrl went down while the window wasn't taking keys.
            UpdateScrollerZoomMode();
            if (!e.Handled && _document is not null)
            {
                var point = e.GetCurrentPoint(_scroller);
                if (!point.Properties.IsHorizontalMouseWheel) ZoomByWheel(point.Position, point.Properties.MouseWheelDelta);
                e.Handled = true;
            }
        }
        if (_middleDrag && (e.KeyModifiers & VirtualKeyModifiers.Control) == 0)
        {
            // The wheel is the middle button on most mice, so a notch is easily turned while dragging
            // with it. That doesn't end the drag; if the scroller scrolled, the drag goes on from there.
            _middleDragRebase = true;
            return;
        }
        StopMiddleScroll();
        // Otherwise their next frame would scroll back to the offset they track.
        StopAutoScroll();
        StopKeyScroll();
        if (_document is null || (_continuous && !_presentation)) return;
        if ((e.KeyModifiers & VirtualKeyModifiers.Control) != 0) return;
        // Single page mode: flip pages when scrolling past the edges.
        int delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        bool atBottom = _scroller.VerticalOffset >= _scroller.ScrollableHeight - 1;
        bool atTop = _scroller.VerticalOffset <= 1;
        if (delta < 0 && atBottom) NextPage();
        else if (delta > 0 && atTop && _currentPage > 0)
        {
            PreviousPage();
            ScrollTo(null, BottomOffset(), null, true);
        }
    }

    // Keys scroll by the same steps as Edge: a line is 40 DIP, a screen is 7/8 of the view so a
    // little of the last one stays in sight.
    private const double LineStep = 40;
    private const double ScreenStep = 0.875;

    private static bool IsKeyDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>Where the view is headed: a scroll that's still animating counts as done, so repeated keys add up.</summary>
    private (double X, double Y) ScrollTarget()
    {
        double z = Zoom;
        return (_pendingContentX is { } x ? Math.Clamp(x * z, 0, _scroller.ScrollableWidth) : _scroller.HorizontalOffset,
            _pendingContentY is { } y ? Math.Clamp(y * z, 0, _scroller.ScrollableHeight) : _scroller.VerticalOffset);
    }

    private void ScrollBy(double dx, double dy)
    {
        _presentationTarget = null;
        // Both axes, so a scroll still under way on the other one keeps its target instead of
        // stopping where it has got to.
        var (x, y) = ScrollTarget();
        ScrollTo(Math.Clamp(x + dx, 0, _scroller.ScrollableWidth), Math.Clamp(y + dy, 0, _scroller.ScrollableHeight), null, false);
    }

    /// <summary>The offset that shows the bottom of the content, at the zoom it's headed to.</summary>
    /// <remarks>Turning a page can change the fit zoom, which the scroller's extent doesn't reflect yet.</remarks>
    private double BottomOffset() => Math.Max(0, _host.Height * Zoom - _scroller.ViewportHeight);

    /// <summary>Scrolls a line; in single page mode, scrolling past the edge of the page turns it, as the wheel does.</summary>
    private void ScrollLine(int direction)
    {
        if (_continuous)
        {
            ScrollBy(0, direction * LineStep);
            return;
        }
        double y = ScrollTarget().Y;
        if (direction > 0 && y >= _scroller.ScrollableHeight - 1) NextPage();
        else if (direction < 0 && y <= 1 && _currentPage > 0)
        {
            PreviousPage();
            ScrollTo(null, BottomOffset(), null, true);
        }
        else ScrollBy(0, direction * LineStep);
    }

    // Holding an arrow key scrolls at a steady speed, like Firefox, rather than a line per key
    // repeat. The first press still scrolls a line.
    private const double KeyScrollSpeed = 1800;
    private const double KeyScrollRampSeconds = 0.15;
    private VirtualKey? _keyScrollKey;
    private int _keyScrollDX, _keyScrollDY;
    private double _keyScrollX, _keyScrollY;
    private long _keyScrollStart, _keyScrollTime;

    /// <summary>Whether the view can scroll further in a direction (-1, 0 or 1 on each axis).</summary>
    private bool CanScroll(int dx, int dy)
    {
        var (x, y) = ScrollTarget();
        return dx < 0 && x > 1 || dx > 0 && x < _scroller.ScrollableWidth - 1 || dy < 0 && y > 1 || dy > 0 && y < _scroller.ScrollableHeight - 1;
    }

    /// <summary>Scrolls for an arrow key; once the key repeats, scrolls continuously until it's released.</summary>
    private void OnScrollKey(KeyRoutedEventArgs e, int dx, int dy)
    {
        _presentationTarget = null;
        // At an edge a repeat steps instead, which turns the page in single page mode.
        if (!e.KeyStatus.WasKeyDown || !CanScroll(dx, dy))
        {
            StopKeyScroll();
            if (dy != 0) ScrollLine(dy);
            else ScrollBy(dx * LineStep, 0);
            return;
        }
        if (_keyScrollKey == e.Key) return;
        StopKeyScroll();
        _keyScrollKey = e.Key;
        (_keyScrollDX, _keyScrollDY) = (dx, dy);
        // Carry on from wherever the first press's step has got to.
        _keyScrollX = _scroller.HorizontalOffset;
        _keyScrollY = _scroller.VerticalOffset;
        _keyScrollStart = _keyScrollTime = System.Diagnostics.Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnKeyScrollFrame;
    }

    /// <summary>Ends scrolling with a held arrow key, if it's on.</summary>
    public void StopKeyScroll()
    {
        if (_keyScrollKey is null) return;
        _keyScrollKey = null;
        CompositionTarget.Rendering -= OnKeyScrollFrame;
    }

    private void OnKeyScrollFrame(object? sender, object e)
    {
        // The key could have been released while another window had focus.
        if (_keyScrollKey is not { } key || !IsKeyDown(key))
        {
            StopKeyScroll();
            return;
        }
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double frequency = System.Diagnostics.Stopwatch.Frequency;
        double seconds = Math.Min(0.1, (now - _keyScrollTime) / frequency);
        _keyScrollTime = now;
        // Ease in, as the first press's step eased out to a stop.
        double speed = KeyScrollSpeed * Math.Min(1, (now - _keyScrollStart) / frequency / KeyScrollRampSeconds);
        double x = Math.Clamp(_keyScrollX + _keyScrollDX * speed * seconds, 0, _scroller.ScrollableWidth);
        double y = Math.Clamp(_keyScrollY + _keyScrollDY * speed * seconds, 0, _scroller.ScrollableHeight);
        if (x != _keyScrollX || y != _keyScrollY)
        {
            // Offsets are tracked here, since the scroller's lag behind ChangeView.
            _keyScrollX = x;
            _keyScrollY = y;
            ScrollTo(_keyScrollDX == 0 ? null : x, _keyScrollDY == 0 ? null : y, null, true);
        }
        bool atEdge = _keyScrollDX < 0 && x <= 0 || _keyScrollDX > 0 && x >= _scroller.ScrollableWidth
            || _keyScrollDY < 0 && y <= 0 || _keyScrollDY > 0 && y >= _scroller.ScrollableHeight;
        if (atEdge) StopKeyScroll();
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (_formBox is not null && e.OriginalSource as TextBox == _formBox && !_composing)
            SendFormInput(FormInput.KeyUp, key: e.Key, flags: KeyModifiers());
        if (e.Key == _keyScrollKey) StopKeyScroll();
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Keys can scroll the view, which auto-scrolling would undo on its next frame.
        if (e.Key is not (VirtualKey.Shift or VirtualKey.Control or VirtualKey.Menu or VirtualKey.LeftWindows or VirtualKey.RightWindows))
        {
            StopAutoScroll();
            if (e.Key != _keyScrollKey) StopKeyScroll();
        }
        // Only Escape ends a drag. Other keys may scroll the view, and the drag goes on from there (see ScrollTo).
        if (_middleScroll && !(_middleDrag && e.Key != VirtualKey.Escape))
        {
            StopMiddleScroll();
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                return;
            }
        }
        if (_document is null || HandleFormKey(e) || e.OriginalSource is TextBox) return;
        bool ctrl = IsKeyDown(VirtualKey.Control);
        bool shift = IsKeyDown(VirtualKey.Shift);
        bool alt = IsKeyDown(VirtualKey.Menu);
        bool paged = !_continuous || _presentation;
        // Like Edge, page keys turn pages when a whole page fits in the view.
        bool pageKeysTurn = paged || _zoomMode == ZoomMode.FitPage;
        bool fitsWidth = _scroller.ScrollableWidth <= 1;
        bool plain = !ctrl && !alt;
        switch (e.Key)
        {
            case VirtualKey.C when ctrl:
                CopySelection();
                e.Handled = true;
                break;
            case VirtualKey.A when ctrl:
                SelectAll();
                e.Handled = true;
                break;
            case VirtualKey.Escape when HasSelection:
                ClearSelection();
                e.Handled = true;
                break;
            case VirtualKey.Escape when _stroke is not null || _erase is not null || _move is not null:
                AbandonGestures();
                e.Handled = true;
                break;
            case VirtualKey.Escape when _selected is not null:
                Deselect();
                e.Handled = true;
                break;
            case VirtualKey.Escape when Tool != AnnotationTool.None:
                SetTool(AnnotationTool.None, _toolColor, _toolSize);
                e.Handled = true;
                break;
            case VirtualKey.Delete when _selected is { } selected:
                DeleteAnnotation(selected);
                e.Handled = true;
                break;
            case VirtualKey.PageDown when plain && pageKeysTurn:
            case VirtualKey.Space when plain && !shift && pageKeysTurn:
            case VirtualKey.Enter when plain && paged:
            case VirtualKey.Right or VirtualKey.Down when _presentation && !alt:
            case VirtualKey.Right when plain && fitsWidth:
                NextPage();
                e.Handled = true;
                break;
            case VirtualKey.PageUp when plain && pageKeysTurn:
            case VirtualKey.Space when plain && shift && pageKeysTurn:
            case VirtualKey.Back when plain && paged:
            case VirtualKey.Left or VirtualKey.Up when _presentation && !alt:
            case VirtualKey.Left when plain && fitsWidth:
                PreviousPage();
                e.Handled = true;
                break;
            case VirtualKey.PageDown or VirtualKey.PageUp or VirtualKey.Space when plain:
                ScrollBy(0, (e.Key == VirtualKey.PageUp || e.Key == VirtualKey.Space && shift ? -1 : 1) * _scroller.ViewportHeight * ScreenStep);
                e.Handled = true;
                break;
            case VirtualKey.Down or VirtualKey.Up when plain:
                OnScrollKey(e, 0, e.Key == VirtualKey.Down ? 1 : -1);
                e.Handled = true;
                break;
            case VirtualKey.Right or VirtualKey.Left when plain:
                OnScrollKey(e, e.Key == VirtualKey.Right ? 1 : -1, 0);
                e.Handled = true;
                break;
            case VirtualKey.Home when !alt && paged:
                GoToPage(0);
                e.Handled = true;
                break;
            case VirtualKey.End when !alt && paged:
                GoToPage(_document.PageCount - 1);
                e.Handled = true;
                break;
            case VirtualKey.Home or VirtualKey.End when !alt:
                _presentationTarget = null;
                BeginJump();
                try
                {
                    ScrollTo(null, e.Key == VirtualKey.Home ? 0 : BottomOffset(), null, true);
                }
                finally
                {
                    EndJump();
                }
                e.Handled = true;
                break;
        }
    }

    // ---------------------------------------------------------------- flyouts & annotations

    // Names are keys of Strings: Highlight<name>.
    private static readonly (string Name, Color Color)[] HighlightColors =
    [
        ("Yellow", Color.FromArgb(255, 255, 221, 51)),
        ("Green", Color.FromArgb(255, 125, 214, 115)),
        ("Blue", Color.FromArgb(255, 110, 180, 255)),
        ("Pink", Color.FromArgb(255, 255, 128, 190)),
        ("Purple", Color.FromArgb(255, 190, 140, 255)),
    ];

    private CommandBarFlyout? _selectionFlyout;

    /// <summary>Whether a point (display points on <paramref name="page"/>) lies on the selected text.</summary>
    private bool IsInSelection(int page, Point display)
    {
        if (GetSelection() is not { } sel || page < sel.Start.Page || page > sel.End.Page || !_texts.TryGetValue(page, out var text)) return false;
        int start = page == sel.Start.Page ? sel.Start.Caret : 0;
        int end = page == sel.End.Page ? sel.End.Caret : text.Count;
        return HitRects(text, start, end).Any(r => Inflate(r, 2).Contains(display));
    }

    private void ShowSelectionFlyout(Point at)
    {
        _selectionFlyout?.Hide();
        var flyout = _selectionFlyout = new CommandBarFlyout { AlwaysExpanded = true };
        var copy = new AppBarButton { Label = Strings.Get("Copy"), Icon = new SymbolIcon(Symbol.Copy) };
        ToolTipService.SetToolTip(copy, Strings.Get("CopyTooltip"));
        copy.Click += (_, _) => { CopySelection(); flyout.Hide(); };
        var highlight = new AppBarButton { Label = Strings.Get("Highlight"), Icon = new FontIcon { Glyph = "\uE7E6" } };
        ToolTipService.SetToolTip(highlight, Strings.Get("HighlightTooltip"));
        highlight.Click += (_, _) => { HighlightSelection(HighlightColors[0].Color); flyout.Hide(); };
        var note = new AppBarButton { Label = Strings.Get("AddNote"), Icon = new FontIcon { Glyph = "\uE70B" } };
        ToolTipService.SetToolTip(note, Strings.Get("AddNoteTooltip"));
        note.Click += (_, _) => { HighlightSelection(HighlightColors[0].Color, openNote: true); flyout.Hide(); };
        flyout.PrimaryCommands.Add(copy);
        flyout.PrimaryCommands.Add(highlight);
        flyout.PrimaryCommands.Add(note);

        foreach (var (name, color) in HighlightColors)
        {
            var item = new AppBarButton
            {
                Label = Strings.Get("Highlight" + name),
                Icon = new FontIcon { Glyph = "\uE91F", Foreground = new SolidColorBrush(color) },
            };
            item.Click += (_, _) => { HighlightSelection(color); flyout.Hide(); };
            flyout.SecondaryCommands.Add(item);
        }
        flyout.SecondaryCommands.Add(new AppBarSeparator());
        var search = new AppBarButton { Label = Strings.Get("SearchForSelection"), Icon = new SymbolIcon(Symbol.Find) };
        search.Click += (_, _) =>
        {
            flyout.Hide();
            SearchRequested?.Invoke(this, EventArgs.Empty);
        };
        flyout.SecondaryCommands.Add(search);
        ShowArrowWhenOpened(flyout);
        // Shown as the context menu for selected text, like Papers.
        flyout.ShowAt(_host, new FlyoutShowOptions
        {
            Position = at,
            ShowMode = FlyoutShowMode.Standard,
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        });
    }

    private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (_swallowRightTap)
        {
            // The right click ended middle-click scrolling.
            _swallowRightTap = false;
            e.Handled = true;
            return;
        }
        if (_document is null) return;
        if (_presentation)
        {
            PreviousPage();
            e.Handled = true;
            return;
        }
        var position = e.GetPosition(_host);
        var hit = HitPage(position);
        if (hit is { } onText && IsInSelection(onText.Page, onText.Display))
        {
            ShowSelectionFlyout(position);
            e.Handled = true;
            return;
        }
        var menu = new MenuFlyout();
        if (hit is { } h)
        {
            if (LinkAt(h.Page, h.Display) is { Destination.Uri: { } uri })
            {
                if (LaunchPolicy.ParseExternalLink(uri) is not null) AddItem(menu, Strings.Get("OpenLink"), "\uE8A7", () => _ = LaunchUriAsync(uri));
                AddItem(menu, Strings.Get("CopyLinkAddress"), "\uE71B", () => CopyText(uri));
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            if (AnnotationAt(h.Page, h.Display) is { } annotation)
            {
                if (annotation.FreeText is not null) AddItem(menu, Strings.Get("EditText"), "\uE70F", () => BeginTextEdit(annotation));
                else if (!IsForeignText(annotation)) AddItem(menu, Strings.Get("EditNote"), "\uE70F", () => ShowAnnotationFlyout(annotation, position));
                AddItem(menu, Strings.Get("DeleteAnnotation"), "\uE74D", () => DeleteAnnotation(annotation));
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            AddItem(menu, Strings.Get("AddNoteHere"), "\uE70B", () => AddNote(h.Page, h.Display, position));
            AddItem(menu, Strings.Get("AddTextHere"), "\uE8D2", () => BeginTextEdit(h.Page, h.Display));
        }
        AddItem(menu, Strings.Get("SelectAll"), "\uE8B3", SelectAll, VirtualKey.A);
        menu.Items.Add(new MenuFlyoutSeparator());
        AddItem(menu, Strings.Get("RotateLeft"), "\uE7AD", () => Rotate(-90));
        ((MenuFlyoutItem)menu.Items[^1]).Icon = new FontIcon { Glyph = "\uE7AD", RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new ScaleTransform { ScaleX = -1 } };
        AddItem(menu, Strings.Get("RotateRight"), "\uE7AD", () => Rotate(90));
        ShowArrowWhenOpened(menu);
        menu.ShowAt(_host, position);
        e.Handled = true;
    }

    private static void AddItem(MenuFlyout menu, string text, string glyph, Action action, VirtualKey? key = null)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        if (key is { } k)
        {
            item.KeyboardAcceleratorTextOverride = Strings.Format("CtrlShortcut", k);
        }
        item.Click += (_, _) => action();
        menu.Items.Add(item);
    }

    public async void HighlightSelection(Color? color = null, bool openNote = false)
    {
        if (_document is null || GetSelection() is not { } sel) return;
        var document = _document;
        var pages = new List<int>();
        var changes = new List<AnnotationChange>();
        try
        {
            for (int p = sel.Start.Page; p <= sel.End.Page; p++)
            {
                var text = await GetTextAsync(p);
                if (document != _document) return;
                if (text is null) continue;
                int start = p == sel.Start.Page ? sel.Start.Caret : 0;
                int end = p == sel.End.Page ? sel.End.Caret : text.Count;
                var rects = HitRects(text, start, end);
                if (rects.Count == 0) continue;
                changes.Add(new PresenceChange(await document.AddHighlightAsync(p, rects, color ?? HighlightColors[0].Color), added: true));
                pages.Add(p);
            }
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            // Pages highlighted before the failure still get refreshed below.
            ReportEditFailure(document, ex, Strings.Get("HighlightFailed"));
        }
        if (document != _document) return;
        Record([.. changes]);
        ClearSelection();
        foreach (var p in pages)
        {
            InvalidatePage(p);
            AnnotationsChanged?.Invoke(this, p);
        }
        if (!openNote) return;
        // The note goes on the first highlight in view: a selection can start pages earlier (Ctrl+A), on pages that
        // aren't laid out in single-page view.
        var visible = VisibleContentRect();
        int page = pages.FirstOrDefault(p =>
        {
            var area = _pageRects[p];
            area.Intersect(visible);
            return !area.IsEmpty;
        }, -1);
        if (page >= 0)
        {
            var text = await GetTextAsync(page);
            // Closed or replaced meanwhile: the page may not exist any more.
            if (document != _document) return;
            var annotation = text?.Annotations.LastOrDefault(a => a.Kind == AnnotationKind.Highlight);
            var r = _pageRects[page];
            // Visible part of the page: the highlight's corner can be out of view, below the screen for a whole page's.
            var area = r;
            area.Intersect(VisibleContentRect());
            if (annotation is not null && !area.IsEmpty)
            {
                var p = RotatedLayoutPoint(page, new Point(annotation.Bounds.Left, annotation.Bounds.Bottom));
                var at = new Point(Math.Clamp(r.X + p.X, area.Left, area.Right), Math.Clamp(r.Y + p.Y, area.Top, area.Bottom));
                ShowAnnotationFlyout(annotation, at);
            }
        }
    }

    private async void AddNote(int page, Point display, Point hostPosition)
    {
        if (_document is null) return;
        var document = _document;
        PdfAnnotation created;
        try
        {
            created = await document.AddNoteAsync(page, display, HighlightColors[0].Color, "");
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            ReportEditFailure(document, ex, Strings.Get("NoteAddFailed"));
            return;
        }
        if (document != _document) return;
        Record(new PresenceChange(created, added: true));
        InvalidatePage(page);
        AnnotationsChanged?.Invoke(this, page);
        var text = await GetTextAsync(page);
        var note = text?.Annotations.LastOrDefault(a => a.Kind == AnnotationKind.Note);
        if (note is not null) ShowAnnotationFlyout(note, hostPosition);
    }

    public void DeleteAnnotation(PdfAnnotation annotation)
    {
        // Right away, so that a key held down doesn't delete it again.
        if (_selected?.Name == annotation.Name && annotation.Name.Length > 0) Deselect();
        _ = QueueDrawingEdit(document => DeleteAnnotationAsync(document, annotation));
    }

    private async Task DeleteAnnotationAsync(PdfDocument document, PdfAnnotation annotation)
    {
        _lastInk = null;
        bool deleted;
        AnnotationSnapshot? removed;
        try
        {
            (deleted, removed) = await document.TryRemoveAnnotationAsync(annotation);
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            ReportEditFailure(document, ex, Strings.Get("AnnotationDeleteFailed"));
            return;
        }
        if (document != _document) return;
        if (removed is not null) Record(new PresenceChange(annotation, added: false, removed));
        else if (deleted)
        {
            // A kind that can't be put back, such as a stamp: its deletion can't be undone, so Ctrl+Z doesn't take
            // back an older change instead, as if it were this one.
            _undo.Clear();
            _redo.Clear();
            _historyVersion++;
        }
        InvalidatePage(annotation.PageIndex);
        AnnotationsChanged?.Invoke(this, annotation.PageIndex);
    }

    /// <summary>What a PDFium edit throws when the document closed meanwhile or the page couldn't be changed.</summary>
    private static bool IsEditFailure(Exception ex) => ex is ObjectDisposedException or InvalidOperationException or InvalidDataException;

    private void ReportEditFailure(PdfDocument document, Exception ex, string message)
    {
        // A document that was closed or replaced meanwhile has nobody left to tell.
        if (ex is ObjectDisposedException || document != _document) return;
        EditFailed?.Invoke(this, message);
    }

    public async void RevealAnnotation(PdfAnnotation annotation)
    {
        var from = CurrentPlace();
        var text = await GetTextAsync(annotation.PageIndex);
        EnsurePageVisible(annotation.PageIndex, annotation.Bounds);
        RecordJump(from);
        await Task.Delay(50);
        var current = text?.Annotations.FirstOrDefault(a => a.Index == annotation.Index) ?? annotation;
        var r = _pageRects[annotation.PageIndex];
        if (r.IsEmpty) return;
        if (current.Ink is not null || current.FreeText is not null)
        {
            ClearSelection();
            Select(current);
            return;
        }
        var p = RotatedLayoutPoint(annotation.PageIndex, new Point(current.Bounds.Left, current.Bounds.Bottom));
        ShowAnnotationFlyout(current, new Point(r.X + p.X, r.Y + p.Y));
    }

    /// <summary>Whether this is another program's text box, whose text is drawn from its appearance, which writing /Contents wouldn't change.</summary>
    private static bool IsForeignText(PdfAnnotation annotation) => annotation is { Kind: AnnotationKind.FreeText, FreeText: null };

    private void ShowAnnotationFlyout(PdfAnnotation annotation, Point at)
    {
        if (_document is null) return;
        var document = _document;
        var header = new TextBlock
        {
            Text = string.Join(" · ", new[] { string.IsNullOrEmpty(annotation.Author) ? null : annotation.Author, annotation.Modified?.LocalDateTime.ToString("g") }.Where(s => s is not null)),
            Style = (Style)Application.Current.Resources["SecondaryCaptionTextBlockStyle"],
        };
        var box = new TextBox
        {
            Text = annotation.Contents,
            PlaceholderText = IsForeignText(annotation) ? "" : Strings.Get("NotePlaceholder"),
            IsReadOnly = IsForeignText(annotation),
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
            MaxHeight = 280,
            Width = 300,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var delete = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new FontIcon { Glyph = "\uE74D", FontSize = 14 }, new TextBlock { Text = Strings.Get("Delete") } } },
        };
        var flyout = new Flyout
        {
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new Grid { Children = { new TextBlock { Text = KindName(annotation.Kind), Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] } } },
                    header,
                    box,
                    delete,
                },
            },
        };
        if (string.IsNullOrEmpty(header.Text)) header.Visibility = Visibility.Collapsed;
        var edit = new NoteEdit(document, annotation, box, flyout);
        box.TextChanged += (_, _) => DraftVersion++;
        _noteEdits.Add(edit);
        delete.Click += async (_, _) =>
        {
            _noteEdits.Remove(edit);
            flyout.Hide();
            // The text typed into the note is written first, so undoing the deletion puts it back with the note.
            await CommitNoteAsync(edit);
            if (edit.Document == _document) DeleteAnnotation(annotation);
        };
        flyout.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        flyout.Closed += async (_, _) =>
        {
            if (!_noteEdits.Remove(edit)) return;
            await CommitNoteAsync(edit);
        };
        flyout.ShowAt(_host, new FlyoutShowOptions { Position = at, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    /// <summary>The text box of an open note flyout, whose text is written to the document when the flyout closes.</summary>
    private sealed class NoteEdit(PdfDocument document, PdfAnnotation annotation, TextBox box, Flyout flyout)
    {
        public PdfDocument Document { get; } = document;
        public PdfAnnotation Annotation { get; } = annotation;
        public Flyout Flyout { get; } = flyout;
        public string Text => box.Text;
        /// <summary>The contents last written to the document.</summary>
        public string Saved { get; set; } = annotation.Contents;
        public bool IsChanged => box.Text != Saved;
    }

    private readonly List<NoteEdit> _noteEdits = [];

    /// <summary>
    /// Writes the text of open note flyouts to the document. Closing the window, the document or
    /// reloading doesn't close the flyout first, so without this the text typed into it is lost.
    /// </summary>
    public async Task CommitPendingEditsAsync()
    {
        await CommitFormEditAsync();
        // Waits for the drawing edits before it too; one that failed doesn't stop the rest.
        await CommitTextEditAsync().ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        foreach (var edit in _noteEdits.ToList()) await CommitNoteAsync(edit);
    }

    private async Task CommitNoteAsync(NoteEdit edit)
    {
        if (!edit.IsChanged || edit.Document != _document) return;
        // Typing can go on while the flyout stays open; that's written when it closes.
        string text = edit.Text, saved = edit.Saved;
        // Set first, so a commit that starts meanwhile doesn't write the same text again.
        edit.Saved = text;
        int page = edit.Annotation.PageIndex;
        string? replaced;
        try
        {
            replaced = await edit.Document.SetAnnotationContentsAsync(edit.Annotation, text);
        }
        catch (Exception ex) when (IsEditFailure(ex))
        {
            // Still unsaved, so closing the window doesn't drop the text without asking.
            if (edit.Saved == text) edit.Saved = saved;
            ReportEditFailure(edit.Document, ex, Strings.Get("NoteChangeFailed"));
            return;
        }
        if (edit.Document != _document) return;
        if (replaced is not null) RecordContents(edit.Annotation, replaced, text);
        _texts.Remove(page);
        EnsureText(page);
        AnnotationsChanged?.Invoke(this, page);
    }

    // ---------------------------------------------------------------- annotation history

    /// <summary>A change to one annotation, which can be taken back and made again.</summary>
    private abstract class AnnotationChange(PdfAnnotation annotation)
    {
        /// <summary>The annotation as last read, to find it in the document by.</summary>
        public PdfAnnotation Annotation { get; protected set; } = annotation;
        public abstract Task UndoAsync(PdfDocument document);
        public abstract Task RedoAsync(PdfDocument document);
    }

    /// <summary>An annotation added or deleted. Taking back either is doing the other.</summary>
    private sealed class PresenceChange(PdfAnnotation annotation, bool added, AnnotationSnapshot? removed = null) : AnnotationChange(annotation)
    {
        private AnnotationSnapshot? _removed = removed;
        public bool Added => added;

        public override Task UndoAsync(PdfDocument document) => added ? RemoveAsync(document) : RestoreAsync(document);
        public override Task RedoAsync(PdfDocument document) => added ? RestoreAsync(document) : RemoveAsync(document);

        /// <summary>Whether this adds <paramref name="other"/>, which Recto named when it added it.</summary>
        public bool Adds(PdfAnnotation other) =>
            added && other.Name.Length > 0 && other.Name == Annotation.Name && other.PageIndex == Annotation.PageIndex && other.Subtype == Annotation.Subtype;

        private async Task RemoveAsync(PdfDocument document) => _removed = await document.RemoveAnnotationAsync(Annotation);

        private async Task RestoreAsync(PdfDocument document)
        {
            // Gone already when it was to be removed, so there's nothing to put back.
            if (_removed is null) return;
            Annotation = await document.RestoreAnnotationAsync(_removed);
            _removed = null;
        }
    }

    /// <summary>A note's text changed from <paramref name="before"/> to <paramref name="after"/>.</summary>
    private sealed class ContentsChange(PdfAnnotation annotation, string before, string after) : AnnotationChange(annotation)
    {
        public override Task UndoAsync(PdfDocument document) => document.SetAnnotationContentsAsync(Annotation, before);
        public override Task RedoAsync(PdfDocument document) => document.SetAnnotationContentsAsync(Annotation, after);
    }

    /// <summary>A drawing or text box changed in place.</summary>
    private sealed class DrawingChange(PdfAnnotation annotation, Func<PdfDocument, Task> undo, Func<PdfDocument, Task> redo) : AnnotationChange(annotation)
    {
        public override Task UndoAsync(PdfDocument document) => undo(document);
        public override Task RedoAsync(PdfDocument document) => redo(document);
    }

    /// <summary>Steps of annotation changes, each taken back or made again as a whole.</summary>
    private readonly Stack<AnnotationChange[]> _undo = new(), _redo = new();
    /// <summary>Changes whenever a step is recorded, to tell whether one was while an undo was being made.</summary>
    private int _historyVersion;
    /// <summary>One undo or redo at a time, so a held-down key takes back steps in order.</summary>
    private readonly SemaphoreSlim _historyTurn = new(1, 1);

    private void Record(params AnnotationChange[] step)
    {
        if (step.Length == 0) return;
        _undo.Push(step);
        _redo.Clear();
        _historyVersion++;
    }

    private void RecordContents(PdfAnnotation annotation, string before, string after)
    {
        // The first text typed into an annotation just added goes with it: undo takes back both, and redo puts back the text too.
        if (before.Length == 0 && _undo.TryPeek(out var last) && last.Any(c => c is PresenceChange p && p.Adds(annotation)))
        {
            _redo.Clear();
            _historyVersion++;
            return;
        }
        Record(new ContentsChange(annotation, before, after));
    }

    /// <summary>Takes back the last highlight, note or other annotation change.</summary>
    public async void Undo() => await StepHistoryAsync(undo: true);

    /// <summary>Makes again the last annotation change that was undone.</summary>
    public async void Redo() => await StepHistoryAsync(undo: false);

    private async Task StepHistoryAsync(bool undo)
    {
        var document = _document;
        // The menu of sizes for a text box is open: undoing would close the box, which it's kept open not to.
        if (document is null || _textEditHeld) return;
        await _historyTurn.WaitAsync();
        try
        {
            // A stroke still being written is the latest edit, and what's taken back. One that failed was reported already.
            await _drawingEdits.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            // Text typed into a note that's still open is the latest edit. Undo writes it first, so it's what's
            // taken back. Redo has nothing to make again after it, just as writing it would drop the steps that
            // could be redone; the note stays open with its text.
            bool drafting = HasPendingEdits;
            if (undo ? _undo.Count == 0 && !drafting : _redo.Count == 0 || drafting) return;
            await CommitPendingEditsAsync();
            // A draft that couldn't be written stays in its flyout or box, to be written when that closes.
            if (HasDrafts) return;
            // What was selected may be gone or elsewhere after this, and the next stroke starts a drawing of its own.
            Deselect();
            _lastInk = null;
            // The flyouts close, as they would show text the document no longer has.
            foreach (var edit in _noteEdits.ToList())
            {
                _noteEdits.Remove(edit);
                edit.Flyout.Hide();
            }
            var (from, to) = undo ? (_undo, _redo) : (_redo, _undo);
            if (document != _document || !from.TryPop(out var step)) return;
            int version = _historyVersion;
            var pages = new SortedSet<int>();
            try
            {
                foreach (var change in undo ? Enumerable.Reverse(step) : step)
                {
                    pages.Add(change.Annotation.PageIndex);
                    await (undo ? change.UndoAsync(document) : change.RedoAsync(document));
                }
                // The document closed or reloaded meanwhile: its history is gone. An edit made meanwhile drops
                // what could be redone, this too.
                if (document == _document && (!undo || version == _historyVersion)) to.Push(step);
            }
            catch (Exception ex) when (IsEditFailure(ex))
            {
                // Left out of the history: partly made, it can't be taken back or made again as a whole.
                ReportEditFailure(document, ex, Strings.Get(undo ? "UndoFailed" : "RedoFailed"));
            }
            if (document != _document) return;
            foreach (int page in pages)
            {
                InvalidatePage(page);
                AnnotationsChanged?.Invoke(this, page);
            }
            RevealAnnotationArea(step[0].Annotation);
        }
        finally
        {
            _historyTurn.Release();
        }
    }

    /// <summary>Scrolls to an annotation that undo or redo changed, unless it's in view already.</summary>
    private void RevealAnnotationArea(PdfAnnotation annotation)
    {
        var target = LayoutRect(annotation.PageIndex, annotation.Bounds);
        target.Intersect(VisibleContentRect());
        if (target.IsEmpty) EnsurePageVisible(annotation.PageIndex, annotation.Bounds);
    }

    public static string KindName(AnnotationKind kind) => Strings.Get(kind switch
    {
        AnnotationKind.Note => "KindNote",
        AnnotationKind.Highlight => "KindHighlight",
        AnnotationKind.Underline => "KindUnderline",
        AnnotationKind.StrikeOut => "KindStrikeOut",
        AnnotationKind.Squiggly => "KindSquiggly",
        AnnotationKind.FreeText => "KindFreeText",
        AnnotationKind.Shape => "KindShape",
        AnnotationKind.Ink => "KindInk",
        AnnotationKind.Stamp => "KindStamp",
        AnnotationKind.Attachment => "KindAttachment",
        _ => "KindOther",
    });

    private static async Task LaunchUriAsync(string uri)
    {
        if (LaunchPolicy.ParseExternalLink(uri) is not { } parsed) return;
        try
        {
            await Launcher.LaunchUriAsync(parsed);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or UnauthorizedAccessException)
        {
            // Nothing to open it with, or Windows refused: the link just doesn't open.
        }
    }
}
