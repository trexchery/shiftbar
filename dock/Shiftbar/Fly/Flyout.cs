using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Shiftbar.Fly;

/// The tray flyout, drawn by WPF: its picture is composed on the GPU on its own render thread, so motion keeps its frames
/// when the processor is busy. The window is a fixed transparent area at the tray; the card inside it grows, shrinks and
/// moves (no window resize ever runs during a motion). Pinned, it becomes a movable window that stays on the desktop.
internal sealed partial class Flyout : System.Windows.Window
{
    // The card sits at the window's bottom right (at the tray) or top left (pinned), with room around it for its shadow.
    const double ShadeL = 32, ShadeT = 32, ShadeR = 12, ShadeB = 12, Radius = 8;
    public const double Edge = Measures.Edge, ListWidth = AccountRow.BaseWidth + 2 * Edge + 2; // the card, whatever it shows

    readonly Grid _root;
    readonly Grid _host;
    readonly TranslateTransform _rise = new();
    readonly Border _shadow, _card;
    readonly DockPanel _body;
    readonly Grid _frame;
    readonly Canvas _header;
    readonly TextBlock _title, _status;
    readonly StackPanel _icons;
    readonly Pill _pin, _close, _refresh, _settingsIcon, _add;
    readonly Grid _footer;
    readonly StackPanel _list;
    readonly Scroller _scroll;
    readonly Grid _content;
    /// Under the row that is open, in the list of the accounts alone.
    /// Those of the open row, and a second set: one folds away while the other unfolds under another row.
    AccountTools _tools = new(notes: false), _folding = new(notes: false);
    IReadOnlyList<ProjectMapping> FoldersOf(Account a) => a.Provider == ProviderSwitch.Claude ? _last.Projects?.Where(m => m.Matches(a)).ToList() ?? [] : [];

    bool? _appliedDark;
    (string, bool) _statusShown;
    string _refreshed = "", _updated = "", _summary = "";
    bool _allSessions;
    int? _expanded, _ring; // RowKey: one email can be two accounts (two orgs)
    string? _shown;
    Dictionary<int, double?[]>? _carry;
    HashSet<int>? _wasActive;
    (Snapshot? Snap, string? Error, IReadOnlyList<ProjectMapping>? Projects, IReadOnlyList<LiveSession>? Sessions, double Line) _last = (null, null, null, null, Summary.DefaultLine);

    /// Claude accounts by number, the other engines' offset by 1000 per engine: each numbers from 1.
    static int RowKey(Account a) => a.Number + 1000 * (Array.IndexOf(ProviderCli.All, a.Provider) + 1);

    /// The other engines' accounts (or why they could not be read), listed under Claude's in ProviderCli.All order; only those in use.
    public IReadOnlyList<(string Provider, Snapshot? Snap, string? Error)> Others { get; set; } = [];

    /// The refresh states: `Offline` is the one the header shows; the rest live in the refresh button's tip.
    public const string Updating = "updating…", Offline = "offline";

    public bool Pinned { get; private set; }
    /// Pinned, and over every other window.
    public bool OnTop { get; private set; }
    /// Above 0 while a dialog of the flyout's own is up (a folder picker): losing focus to it must not hide the flyout.
    public int HoldOpen { get; set; }

    public SettingsList Settings => _agents.Settings;
    public bool SettingsOpen => _agents.InSettings;

    public event Action<Account>? SwitchRequested;
    public event Action<Account, string>? AccountAction;
    /// The browser profiles an account can have, and the one it has; null: that is not in use.
    public Func<Account, IReadOnlyList<BrowserChoice>?>? BrowserChoices;
    public event Action<LiveSession>? SessionTerminalRequested, ContinueRequested;
    public event Action? RefreshRequested, SettingsRequested, AddRequested, Moved, DismissStarted;
    public event Action? PinChanged;
    /// The flyout came on screen or started to go (a closing flyout is no longer shown for the tray's purposes).
    public event EventHandler? VisibleChanged;

    public Flyout()
    {
        Title = "Shiftbar";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        RenderOptions.SetClearTypeHint(this, ClearTypeHint.Enabled);
        Left = Top = -32000;
        Width = Height = 10;
        // The app's message loop is WinForms': it must hand this window its keys.
        System.Windows.Forms.Integration.ElementHost.EnableModelessKeyboardInterop(this);

        _root = new Grid { Background = Brushes.Transparent };
        Content = _root;
        _host = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(ShadeL, ShadeT, ShadeR, ShadeB),
            RenderTransform = _rise,
        };
        _root.Children.Add(_host);
        // Its own element under the card, so that the card's letters stay sharp. Keeping it as a bitmap, no layered window and drawing
        // without the graphics card were all measured (MotionBench): none costs less.
        _shadow = new Border
        {
            CornerRadius = new CornerRadius(Radius),
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 24, ShadowDepth = 1, /* fades out inside the 12 px margin: no hard edge, nothing over the taskbar */ Direction = 270, Opacity = 0.32 },
        };
        _host.Children.Add(_shadow);
        _card = new Border
        {
            CornerRadius = new CornerRadius(Radius),
            BorderThickness = new Thickness(1),
            Width = ListWidth,
        };
        _host.Children.Add(_card);
        _body = new DockPanel { LastChildFill = true };
        _frame = new Grid();
        _frame.Children.Add(_body);
        _card.Child = _frame;
        _frame.Children.Add(_report);
        _report.Shut.Click += _report.Hide;
        _report.Go.Click += () => { _report.Hide(); _openIssue?.Invoke(); };
        _card.SizeChanged += (_, _) => ClipCard();

        // The header: the name and the accounts' summary. Over the agents and the settings there is none.
        _header = new Canvas { Height = Measures.Head, Background = Brushes.Transparent, ClipToBounds = true };
        DockPanel.SetDock(_header, Dock.Top);
        _title = new TextBlock { Text = "Shiftbar", FontFamily = Ink.TextFamily, FontWeight = Ink.Strong, FontSize = Ink.Pt(10.5) };
        Canvas.SetLeft(_title, Edge + 1);
        _status = new TextBlock { FontFamily = Ink.TextFamily, FontSize = Ink.Pt(9), TextTrimming = TextTrimming.CharacterEllipsis, Height = 16 };
        Canvas.SetLeft(_status, Edge + 1); Canvas.SetTop(_status, 31);
        _refresh = HeaderIcon(Ui.Refresh, "Refresh now");
        _refresh.Click += () => RefreshRequested?.Invoke();
        _settingsIcon = HeaderIcon(Ui.Settings, "Settings");
        _add = HeaderIcon(Ui.Add, "Add an account or a computer");
        _pin = HeaderIcon(Ui.Pin, "Keep on top");
        _close = HeaderIcon(Ui.Close, "Hide");
        _close.Visibility = Visibility.Collapsed;
        _settingsIcon.Click += () => SettingsRequested?.Invoke();
        _add.Click += () => AddRequested?.Invoke();
        _pin.Click += TurnPin;
        _close.Click += HideNow;
        _icons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var b in new[] { _refresh, _settingsIcon, _pin, _close, _add }) { b.Margin = new Thickness(2, 0, 0, 0); _icons.Children.Add(b); }
        _header.Children.Add(_title);
        _header.Children.Add(_status);
        _header.MouseLeftButtonDown += DragWindow;
        _header.SizeChanged += (_, _) => LayoutHeader();
        _body.Children.Add(_header);

        _content = new Grid { ClipToBounds = true }; // content taller than the card mid-handoff stays under the header
        _body.Children.Add(_content);

        // The foot: the actions, out of the way at the left, then how the accounts are, or what went wrong last.
        _footer = new Grid { Height = Measures.Foot, Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Bottom };
        var divider = new Border { Height = 1, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 8, 0), Tag = "divider" };
        _footer.Children.Add(divider);
        _icons.HorizontalAlignment = HorizontalAlignment.Left;
        _icons.VerticalAlignment = VerticalAlignment.Center;
        _footer.Children.Add(_icons);
        _footer.MouseLeftButtonDown += DragWindow;
        foreach (var t in new[] { _tools, _folding })
        {
            t.Act += (a, act) => AccountAction?.Invoke(a, act);
            t.Browsers = a => BrowserChoices?.Invoke(a);
            t.Alone = a => (_last.Snap?.Accounts ?? []).Concat(Others.SelectMany(o => o.Snap?.Accounts ?? [])).Count(o => o.Provider == a.Provider) == 1;
            t.Sheet.Margin = new Thickness(0, -2, 0, 0);
        }
        _list = new StackPanel { Margin = new Thickness(Edge, 0, 0, Edge - 5) };
        _scroll = new Scroller(_list) { Fades = true };
        var accounts = new DockPanel { LastChildFill = true, Tag = "accounts" };
        DockPanel.SetDock(_footer, Dock.Bottom);
        accounts.Children.Add(_footer);
        accounts.Children.Add(TwoColumns());
        _content.Children.Add(accounts);
        _accounts = accounts;

        ApplyTheme();
        Deactivated += (_, _) => { if (!Pinned && HoldOpen == 0) Dismiss(); else { TurnedAway(); if (!IsMouseOver) FoldSoon(); } };
        _fold.Tick += (_, _) => FoldAway();
        Activated += (_, _) => _fold.Stop();
        MouseEnter += (_, _) => _fold.Stop();
        MouseLeave += (_, _) => { if (!IsActive) FoldSoon(); };
        WatchTop();
        PreviewKeyDown += (_, e) => { if (HandleKeyIfNoMenu(e.Key)) e.Handled = true; };
        IsVisibleChanged += (_, _) => NotifyVisible();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += ScreensChanged;
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += ScreensChanged; // the taskbar's place and size among them
        Closed += (_, _) => { Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= ScreensChanged; Microsoft.Win32.SystemEvents.UserPreferenceChanged -= ScreensChanged; };
        Closed += (_, _) => { _disposed = true; Frames.Stop(this); };
        // Alt+F4 on the flyout hides it, as a click away does: only the app, leaving, closes it for good.
        Closing += (_, e) => { if (!_leaving) { e.Cancel = true; Dismiss(); } };
    }

    readonly DockPanel _accounts;
    bool _disposed;
    readonly ReportSheet _report = new();
    Action? _openIssue;
    internal ReportSheet ReportPage => _report;

    /// The report over the card, until a button, Escape or the card's own closing.
    public void ShowReport(string text, bool copied, Action openIssue)
    {
        _openIssue = openIssue;
        _report.Show(text, copied);
    }

    /// The mark on the gear: a newer version is out, told in the settings.
    public bool Newer { get => _newer; set { _newer = value; MarkGear(); } }
    bool _newer;

    void MarkGear()
    {
        _settingsIcon.Badge = _newer ? Look.Current.Live.Color : null;
        System.Windows.Automation.AutomationProperties.SetName(_settingsIcon, _newer ? "Settings, a new version is out" : "Settings");
        _settingsIcon.InvalidateVisual();
    }

    Pill HeaderIcon(string glyph, string tip) => new("", PillStyle.Icon, glyph) { ToolTip = tip };

    void LayoutHeader()
    {
        var w = _header.ActualWidth;
        var titled = !Agents_;
        _header.Height = titled ? 54 : Edge;
        _title.Visibility = titled ? Visibility.Visible : Visibility.Hidden;
        Canvas.SetTop(_title, 9);
        _icons.Margin = new Thickness(Edge - 8, 0, 0, 0);
        _icons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        _lastRun.Margin = new Thickness(_icons.DesiredSize.Width + 16, 0, Edge + (_footPill != null ? _footPill.Width + 8 : 0), 0);
        _status.Width = Math.Max(0, w - 2 * Edge);
    }

    /// The card's corners clip what is inside it (rows' hover fills, the settings list).
    void ClipCard()
    {
        double w = Math.Max(0, _card.ActualWidth - 2), h = Math.Max(0, _card.ActualHeight - 2);
        var c = _card.CornerRadius;
        var g = new StreamGeometry();
        using (var to = g.Open())
        {
            void Turn(double r, Point at) { if (r > 1) to.ArcTo(at, new Size(r - 1, r - 1), 0, false, SweepDirection.Clockwise, false, false); else to.LineTo(at, false, false); }
            double Off(double r) => Math.Max(0, r - 1);
            to.BeginFigure(new Point(Off(c.TopLeft), 0), true, true);
            to.LineTo(new Point(w - Off(c.TopRight), 0), false, false);
            Turn(c.TopRight, new Point(w, Off(c.TopRight)));
            to.LineTo(new Point(w, h - Off(c.BottomRight)), false, false);
            Turn(c.BottomRight, new Point(w - Off(c.BottomRight), h));
            to.LineTo(new Point(Off(c.BottomLeft), h), false, false);
            Turn(c.BottomLeft, new Point(0, h - Off(c.BottomLeft)));
            to.LineTo(new Point(0, Off(c.TopLeft)), false, false);
            Turn(c.TopLeft, new Point(Off(c.TopLeft), 0));
        }
        g.Freeze();
        _frame.Clip = g;
    }

    // ---- Shown or not ----

    bool _lastVisible;

    /// Shown, and not on its way out: what the tray means by the flyout being open.
    /// WinForms context menus open over the flyout (rows' menus, Add account): while any is, keys are theirs.
    static readonly List<System.Windows.Forms.ToolStripDropDown> _menus = [];

    internal static bool MenuOpen
    {
        get
        {
            _menus.RemoveAll(m => m.IsDisposed || !m.Visible);
            return _menus.Count > 0;
        }
    }

    /// Opens `menu` where the pointer is on `from`.
    internal static System.Windows.Forms.ContextMenuStrip ShowMenu(System.Windows.Media.Visual from, System.Windows.Forms.ContextMenuStrip menu, System.Windows.Point at)
    {
        MenuRenderer.Apply(menu);
        MenuRenderer.DisposeOnClose(menu);
        var s = System.Windows.PresentationSource.FromVisual(from) != null ? from.PointToScreen(at) : at;
        TrackMenu(menu);
        menu.Show(new System.Drawing.Point((int)Math.Round(s.X), (int)Math.Round(s.Y)));
        return menu;
    }

    /// Marks `menu` as holding the keys while it is open (shown and not yet closed).
    internal static void TrackMenu(System.Windows.Forms.ToolStripDropDown menu)
    {
        if (!_menus.Contains(menu)) _menus.Add(menu);
    }

    public bool Visible => IsVisible && !_closing && !_warming; // the unseen start-up showing is not "open"
    public bool IsDisposed => _disposed;
    public bool IsClosing => _closing;
    public bool HasContent => _list.Children.Count > 0;
    public IntPtr Handle
    {
        get
        {
            var h = new WindowInteropHelper(this).EnsureHandle();
            if (!_hooked && HwndSource.FromHwnd(h) is { } src) { _hooked = true; src.AddHook(SizeLimits); }
            return h;
        }
    }

    bool _hooked;

    /// The window keeps the size Anchor gives it (the card's cap plus its shadow), even on a screen shorter than that:
    /// Windows would otherwise trim it to the screen, and trim it again differently mid-handoff.
    static IntPtr SizeLimits(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == 0x0024) // WM_GETMINMAXINFO: ptMaxTrackSize at offset 32
        {
            Marshal.WriteInt32(lParam, 32, 32000);
            Marshal.WriteInt32(lParam, 36, 32000);
        }
        return IntPtr.Zero;
    }
    public bool IsHandleCreated => new WindowInteropHelper(this).Handle != IntPtr.Zero;
    public void BeginInvoke(Action a) => Dispatcher.BeginInvoke(a);
    public void Dispose() { if (_disposed) return; _leaving = true; Close(); }
    bool _leaving, _warming, _warmed;

    /// The first showing of a WPF window builds and compiles its whole picture (a few hundred ms): done once, unseen and
    /// unfocused off-screen, at start-up, so the first click on the tray opens at full speed.
    public void Prewarm()
    {
        if (_warmed || _disposed || IsVisible) return;
        _warmed = true;
        _warming = true;
        var activated = ShowActivated;
        ShowActivated = false;
        Anchor(true, true, -30000, -30000);
        SetHost(0, 0);
        Show();
        UpdateLayout();
        Dispatcher.BeginInvoke(() =>
        {
            if (_warming && IsVisible && !_opening) Hide();
            _warming = false;
            ShowActivated = activated;
        }, System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    void NotifyVisible()
    {
        if (_warming) return;
        var v = Visible;
        if (v == _lastVisible) return;
        _lastVisible = v;
        if (!v) ResetHiddenStateSoon();
        VisibleChanged?.Invoke(this, EventArgs.Empty);
    }

    void ResetHiddenStateSoon()
    {
        if (_closing) return; // after the closing lands
        ResetHiddenState();
    }

    /// What was asked for an account could not be done: its switch goes back.
    public void Refused() { _agents.Strip.Refused(); _tools.Refused(); }

    /// Hidden, the flyout forgets its keyboard ring and the expanded "+N more": each opening starts as the defaults.
    void ResetHiddenState()
    {
        if (SettingsOpen) Swap(false);
        _report.Hide();
        _fold.Stop();
        _agents.Strip.Reset();
        _tools.Leave();
        _scroll.ResetScroll();
        HiddenToTop();
        _afterOpen = null;
        _ring = null;
        foreach (var r in Rows()) r.Ring = false;
        if (_allSessions) { _allSessions = false; _shown = null; }
    }

    // ---- Pinned ----

    /// The first click keeps it on top, the second behind the other windows, the third puts it away.
    void TurnPin()
    {
        var first = !Pinned || _anew;
        var away = !first && !OnTop;
        SetPinned(!away, onTop: first);
        PinChanged?.Invoke();
        if (away) Dismiss();
    }

    /// Something else was clicked since: whoever comes back to a panel behind the others wants to see it, not to put it away. So the
    /// clicks begin anew.
    internal void TurnedAway()
    {
        if (!Pinned || OnTop) return;
        _anew = true;
        TellPin();
    }
    bool _anew;

    /// Runs once something else was clicked and the pointer has gone, while the panel stays: then an unfolded account folds.
    readonly DispatcherTimer _fold = new(DispatcherPriority.Background) { Interval = AccountStrip.Stay };

    internal void FoldSoon()
    {
        _fold.Stop();
        if (Visible && AnyUnfolded) _fold.Start();
    }

    bool AnyUnfolded => Agents_ ? _agents.Strip.Unfolded : Rows().Any(r => r.Expanded);

    void FoldAway()
    {
        // Not under a menu or a dialog of its own, nor while a name is being typed: it looks again later.
        if (MenuOpen || HoldOpen > (_held ? 1 : 0) || (Agents_ ? _agents.Strip.Busy : _tools.Busy)) return;
        _fold.Stop();
        if (Agents_) _agents.Strip.FoldAway();
        else if (Rows().FirstOrDefault(r => r.Expanded) is { } row) ToggleRow(row);
    }

    void TellPin() => _pin.ToolTip = !Pinned || _anew ? "Keep on top" : OnTop ? "Pin to desktop" : "Unpin and hide";

    /// It was put away, and is asked for again: it opens loose, so that the pin's first click always keeps it on top.
    public void Loosen()
    {
        if (!Pinned || Visible) return;
        SetPinned(false);
        PinChanged?.Invoke();
    }

    public void SetPinned(bool pinned, bool onTop = false)
    {
        onTop &= pinned;
        if (pinned == Pinned && onTop == OnTop) return;
        var turned = pinned != Pinned;
        var card = CardScreenRect();
        (Pinned, OnTop) = (pinned, onTop);
        Topmost = !pinned || onTop; // pinned, it behaves like a normal desktop window
        // How it is: a pin, a full one, a full one under a line.
        _pin.Glyph = pinned ? Ui.PinFilled : Ui.Pin;
        _pin.Capped = onTop;
        _anew = false;
        TellPin();
        StayOnTop();
        if (!turned) return;
        _close.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        _header.Cursor = pinned ? Cursors.SizeAll : null;
        LayoutHeader();
        // The card stays where it is on screen; only what it is anchored to changes.
        if (IsVisible && card is { } c) Settle(c);
    }

    /// Windows may take a window from the topmost ones while WPF still has it there: looked at with every reading, and put back.
    void StayOnTop()
    {
        if (OnTop && IsVisible && Handle is var h && (GetWindowLong(h, -20 /* GWL_EXSTYLE */) & 8 /* WS_EX_TOPMOST */) == 0)
            _ = SetWindowPos(h, -1 /* HWND_TOPMOST */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE */);
    }

    /// The pinned card's top left, in screen pixels.
    public int PinnedLeft => (int)Math.Round(CardScreenRect()?.X ?? 0);
    public int PinnedTop => (int)Math.Round(CardScreenRect()?.Y ?? 0);

    Rect? CardScreenRect()
    {
        if (!IsVisible || PresentationSource.FromVisual(_card) == null) return null;
        var tl = _card.PointToScreen(new Point(0, 0));
        var br = _card.PointToScreen(new Point(_card.ActualWidth, _card.ActualHeight));
        return new Rect(tl, br);
    }

    /// The panel in the hand: where its card and its window were, and the pointer, as it was taken (pixels).
    (Rect Card, Point Window, POINT From)? _inHand;
    readonly object _carrying = new();

    /// It moves the window itself: Windows' own way of it pushes a window back that is let go above the screen, and there the
    /// shadow's room is when the card lies on the top edge.
    void DragWindow(object sender, MouseButtonEventArgs e)
    {
        if (!Pinned || e.ChangedButton != MouseButton.Left || _inHand != null || sender is not FrameworkElement by) return;
        if (CardScreenRect() is not { } c || !GetWindowRect(Handle, out var w) || !GetCursorPos(out var last) || !by.CaptureMouse()) return;
        _inHand = (c, new(w.Left, w.Top), last);
        // Looked at once a frame: WPF tells of no move that leaves the pointer where it was over the window, which goes along with it.
        void Follow()
        {
            if (!GetCursorPos(out var p) || (p.X, p.Y) == (last.X, last.Y)) return;
            last = p;
            Carry(p.X, p.Y);
        }
        void Up(object _, MouseButtonEventArgs __) => End();
        // A window that opens meanwhile takes the mouse away; whoever still holds the button still holds the panel.
        void Lost(object _, MouseEventArgs __) { if (!ButtonHeld()) End(); }
        void End()
        {
            if (_inHand == null) return;
            by.MouseLeftButtonUp -= Up; by.LostMouseCapture -= Lost;
            by.ReleaseMouseCapture();
            Follow();
            _inHand = null;
            if (CardScreenRect() is { } at) Settle(at);
            _put = (PinnedLeft, PinnedTop, StuckTo);
            Moved?.Invoke();
        }
        by.MouseLeftButtonUp += Up; by.LostMouseCapture += Lost;
        Frames.Run(_carrying, _ =>
        {
            if (_inHand == null) return false;
            Follow();
            if (!by.IsMouseCaptured && !ButtonHeld()) End();
            return _inHand != null;
        });
        e.Handled = true;
    }

    /// The button that drags, as it is on the mouse itself (the right one where the two are swapped).
    static bool ButtonHeld() => Button().Held;
    /// `Pressed`: also since the last look, as a tap on a touchpad is.
    static (bool Held, bool Pressed) Button() => GetAsyncKeyState(GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 2 : 1) is var s ? (s < 0, (s & 1) != 0) : default;
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);

    /// Along with the pointer, and pulled in by the edges it comes near, as by a magnet.
    void Carry(int x, int y)
    {
        if (_inHand is not { } h) return;
        var c = h.Card;
        c.Offset(x - h.From.X, y - h.From.Y);
        var middle = new System.Drawing.Point((int)(c.X + c.Width / 2), (int)(c.Y + c.Height / 2));
        var (at, on) = Magnet(c, AreaAt(middle.X, middle.Y), Pull * ScaleAt(middle));
        Dress(on);
        _ = SetWindowPos(Handle, IntPtr.Zero, (int)Math.Round(h.Window.X + at.X - h.Card.X), (int)Math.Round(h.Window.Y + at.Y - h.Card.Y), 0, 0, 0x0001 | 0x0004 | 0x0010 /* SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE */);
    }

    // ---- The screen's edges and corners ----

    /// How near an edge pulls it in.
    const double Pull = 24;

    /// Which edges of the work area the card lies on.
    internal readonly record struct Edges(bool Left, bool Top, bool Right, bool Bottom)
    {
        public override string ToString() => string.Join(' ', new[] { Left ? "left" : "", Top ? "top" : "", Right ? "right" : "", Bottom ? "bottom" : "" }.Where(s => s.Length > 0));
        public static Edges Of(string? s) => new(s?.Contains("left") == true, s?.Contains("top") == true, s?.Contains("right") == true, s?.Contains("bottom") == true);
    }

    Edges _edges;
    /// The edges it keeps to, whatever becomes of the screen; "" where it stands free.
    public string StuckTo => _edges.ToString();

    /// Where a card at `c` goes: onto the edges it is near, or across. Pure, for tests.
    internal static (Rect Card, Edges On) Magnet(Rect c, Rect area, double pull)
    {
        bool right = Math.Abs(area.Right - c.Right) <= pull || c.Right > area.Right, left = !right && (Math.Abs(c.Left - area.Left) <= pull || c.Left < area.Left);
        bool bottom = Math.Abs(area.Bottom - c.Bottom) <= pull || c.Bottom > area.Bottom, top = !bottom && (Math.Abs(c.Top - area.Top) <= pull || c.Top < area.Top);
        return (new Rect(right ? area.Right - c.Width : left ? area.Left : c.X, bottom ? area.Bottom - c.Height : top ? area.Top : c.Y, c.Width, c.Height), new(left, top, right, bottom));
    }

    static Rect AreaAt(double x, double y)
    {
        var wa = Forms.Screen.FromPoint(new System.Drawing.Point((int)x, (int)y)).WorkingArea;
        return new(wa.X, wa.Y, wa.Width, wa.Height);
    }

    /// Lays the card, now at `c`, on the edges it is near, and holds on to those: it grows and shrinks away from them.
    void Settle(Rect c)
    {
        var scale = ScaleAt(new System.Drawing.Point((int)(c.X + c.Width / 2), (int)(c.Y + c.Height / 2)));
        var (at, on) = TestCorner != null ? (c, default) : Magnet(c, AreaAt(c.X + c.Width / 2, c.Y + c.Height / 2), Pull * scale);
        if (!Pinned) on = on with { Right = true, Bottom = true };
        Anchor(on.Right, on.Bottom, on.Right ? at.Right : at.X, on.Bottom ? at.Bottom : at.Y);
    }

    /// Lying on an edge, the card meets it square and casts no shadow over it.
    void Dress(Edges on)
    {
        if (_edges == on) return;
        _edges = on;
        double R(bool edge) => edge ? 0 : Radius;
        _card.CornerRadius = _shadow.CornerRadius = new CornerRadius(R(on.Left || on.Top), R(on.Right || on.Top), R(on.Right || on.Bottom), R(on.Left || on.Bottom));
        ClipCard();
        ClipShadow();
    }

    void ClipShadow()
    {
        // Where the card's upper and lower edge are in the window.
        var (up, down) = _host.VerticalAlignment == VerticalAlignment.Top ? (_host.Margin.Top, _host.Margin.Top + _card.ActualHeight) : (Height - ShadeB - _card.ActualHeight, Height - ShadeB);
        double l = _edges.Left ? ShadeL : 0, t = _edges.Top ? Math.Max(0, up) : 0, r = Width - (_edges.Right ? ShadeR : 0), b = _edges.Bottom ? down : Height;
        _root.Clip = _edges == default ? null : new RectangleGeometry(new Rect(l, t, Math.Max(0, r - l), Math.Max(0, b - t)));
    }

    /// A screen, its scale or the taskbar changed: back onto the same edges.
    void ScreensChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (_disposed || !IsVisible || TestCorner != null || CardScreenRect() is not { } c) return;
        if (Pinned) Stick(_edges, c);
        else PlaceAtTray();
    });

    /// Onto these edges of the screen the card is on; free of edges it only stays on the screen.
    void Stick(Edges on, Rect c)
    {
        var a = AreaAt(c.X + c.Width / 2, c.Y + c.Height / 2);
        double x = on.Right ? a.Right : on.Left ? a.Left : Math.Clamp(c.X, a.Left, Math.Max(a.Left, a.Right - c.Width)), y = on.Bottom ? a.Bottom : on.Top ? a.Top : Math.Clamp(c.Y, a.Top, Math.Max(a.Top, a.Bottom - c.Height));
        Anchor(on.Right, on.Bottom, x, y);
    }

    // ---- Theme and header ----

    void ApplyTheme()
    {
        var look = Look.Current;
        if (_appliedDark == look.IsDark) return;
        MarkGear();
        _appliedDark = look.IsDark;
        _card.Background = look.Back;
        _card.BorderBrush = look.Frame;
        _shadow.Background = look.Back;
        ((DropShadowEffect)_shadow.Effect).Opacity = look.IsDark ? 0.3 : 0.2; // soft, as Windows 11's own flyouts
        _title.Foreground = look.Text;
        _status.Foreground = look.Muted;
        foreach (var c in _footer.Children) if (c is Border { Tag: "divider" } d) d.Background = look.Border;
        foreach (var p in AllPills(this)) p.InvalidateVisual();
        _agents.Restyle();
        Resources[typeof(System.Windows.Controls.ToolTip)] = Tips(look);
    }

    /// The words under the pointer, on the flyout's own ground rather than Windows' white box.
    static Style Tips(Look look)
    {
        var box = new FrameworkElementFactory(typeof(Border));
        box.SetValue(Border.BackgroundProperty, look.Popup);
        box.SetValue(Border.BorderBrushProperty, look.Frame);
        box.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        box.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        box.SetValue(Border.PaddingProperty, new Thickness(9, 5, 9, 6));
        box.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        var s = new Style(typeof(System.Windows.Controls.ToolTip));
        s.Setters.Add(new Setter(System.Windows.Controls.Control.TemplateProperty, new ControlTemplate(typeof(System.Windows.Controls.ToolTip)) { VisualTree = box }));
        s.Setters.Add(new Setter(System.Windows.Controls.Control.ForegroundProperty, look.Soft));
        s.Setters.Add(new Setter(System.Windows.Controls.Control.FontFamilyProperty, Ink.TextFamily));
        s.Setters.Add(new Setter(System.Windows.Controls.Control.FontSizeProperty, Ink.Pt(8.25)));
        s.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 420.0));
        s.Seal();
        return s;
    }

    static IEnumerable<Pill> AllPills(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is Pill p) yield return p;
            foreach (var k in AllPills(c)) yield return k;
        }
    }

    /// The refresh state: a time, or `Updating`/`Offline`. The header shows the cross-account summary, after "offline" when
    /// offline; the refresh button's tip carries the rest.
    public void SetStatus(string text)
    {
        _refreshed = text;
        _updated = text is Updating or Offline or "" ? text : "updated " + text;
        _refresh.Spinning = text == Updating; // turns while a refresh runs, then eases upright
        ShowStatus();
    }

    internal string StatusText => _statusShown.Item1 ?? "";
    internal string? RefreshTip => _refresh.ToolTip as string;

    void ShowStatus()
    {
        var status = _summary;
        if (_refreshed == Offline) status = status.Length > 0 ? $"{Offline} · {status}" : Offline;
        if (_statusShown != (status, Look.Current.IsDark))
        {
            _statusShown = (status, Look.Current.IsDark);
            _status.Text = status;
        }
        ShowFoot();
        var tip = Spoken.Refresh(_updated);
        if (!Equals(_refresh.ToolTip, tip)) _refresh.ToolTip = tip;
    }

    // ---- Keys ----

    /// Esc hides (or leaves settings); Up/Down move a focus ring across the account rows; Enter switches to the ringed row.
    /// A WinForms menu over the flyout owns the keys; an open dropdown keeps Escape and the arrows.
    internal bool HandleKeyIfNoMenu(Key key) =>
        !MenuOpen && Mouse.Captured is not ComboBox && Keyboard.FocusedElement is not ComboBox { IsDropDownOpen: true } && HandleKey(key);

    internal bool HandleKey(Key key)
    {
        if (key == Key.Escape)
        {
            // What was opened last goes first.
            if (_report.Open) _report.Hide();
            else if (SettingsOpen) { if (!Settings.Leave() && !_agents.Strip.Leave()) CloseSettings(); }
            else if (Agents_ ? _agents.Strip.Leave() : _tools.Leave()) { }
            else if (_held) _setup?.Leave();
            else Dismiss();
            return true;
        }
        if (_report.Open || Agents_ || Keyboard.FocusedElement is TextBox || key is not (Key.Up or Key.Down or Key.Enter) || Rows().ToList() is not { Count: > 0 } rows) return false;
        if (key == Key.Enter && Keyboard.FocusedElement is Drawn or LineRow) return false; // Tab put the focus on a button: Enter is its
        var at = rows.FindIndex(r => r.Ring);
        if (key == Key.Enter)
        {
            if (at < 0) return false;
            if (!rows[at].Account.Active) SwitchRequested?.Invoke(rows[at].Account);
            return true;
        }
        SetRing(rows, at < 0 ? (key == Key.Down ? 0 : rows.Count - 1) : Math.Clamp(at + (key == Key.Down ? 1 : -1), 0, rows.Count - 1));
        return true;
    }

    internal IEnumerable<AccountRow> Rows() => _list.Children.OfType<AccountRow>();
    internal IEnumerable<SessionRow> SessionRows() => _list.Children.OfType<SessionRow>();
    internal UIElementCollection ListItems => _list.Children;

    void SetRing(List<AccountRow> rows, int index)
    {
        for (var i = 0; i < rows.Count; i++) rows[i].Ring = i == index;
        _ring = RowKey(rows[index].Account);
        var row = rows[index];
        if (row.TranslatePoint(new Point(0, 0), _list) is var p) _scroll.ScrollIntoView(p.Y, row.Height);
    }

    internal string? RingEmail => Rows().FirstOrDefault(r => r.Ring)?.Account.Email;

    // ---- Content ----

    /// `projects`: folder assignments; each row shows its own. `sessions`: the live Claude Code windows. `line`: the switch
    /// line "room" is measured against.
    public void Render(Snapshot? snap, string? error, IReadOnlyList<ProjectMapping>? projects = null, IReadOnlyList<LiveSession>? sessions = null,
        double line = Summary.DefaultLine)
    {
        _last = (snap, error, projects, sessions, line);
        if (_opening) { _pendingRender = _last; return; } // after the motion, in place
        var now = DateTimeOffset.Now;
        _summary = Summary.HeaderAll([.. snap?.Accounts ?? [], .. Others.SelectMany(o => o.Snap?.Accounts ?? [])], line, now);
        ShowStatus();
        _agents.Strip.Browsers = BrowserChoices;
        _agents.Strip.Update([.. (snap?.Accounts ?? []).Concat(Others.SelectMany(o => o.Snap?.Accounts ?? []))], a => a.Provider == ProviderSwitch.Claude ? projects?.Where(m => m.Matches(a)).ToList() : null,
            animate: Visible && Motion.Enabled && Agents_);
        _agents.Strip.Visibility = _agents.Strip.Apps.Any() && _setup?.Welcome != true ? Visibility.Visible : Visibility.Collapsed; // its margin, too
        // A refresh that changes nothing shown is no rebuild: tearing every row down and back up is what flickers.
        var shown = BuildFingerprint(snap, error, projects, sessions, line, _allSessions, Others, now) + string.Join(' ', Order.Apps.Concat(Order.Accounts));
        if (shown == _shown && _list.Children.Count > 0) { if (!Agents_ && _tools.Of is { } of) _tools.Show(of, FoldersOf(of)); return; } // its browser may be another
        if (!Agents_ && Visible && _tools.Busy) return; // a name is being typed there
        _shown = shown;
        ApplyTheme();
        // What the rows showed, so the new ones ease on from it (meters, and a ring for a newly active account).
        Dictionary<int, double?[]> before = [];
        HashSet<int> wasActive = [];
        foreach (var r in Rows())
        {
            before[RowKey(r.Account)] = r.MeterValues;
            if (r.Account.Active) wasActive.Add(RowKey(r.Account));
        }
        _carry = before;
        _wasActive = before.Count > 0 ? wasActive : null;
        foreach (var r in Rows()) Frames.Stop(r);
        _list.Children.Clear();
        var any = snap is { Accounts.Count: > 0 } || Others.Any(o => o.Snap is { Accounts.Count: > 0 });
        // Each CLI's accounts are one panel, under its name.
        void Top(string title, string cli, Snapshot? s, string? wrong)
        {
            if (wrong != null || s is not { Accounts.Count: > 0 }) _list.Children.Add(SectionLabel(title, cli));
            else _list.Children.Add(new AccountsTop(title, cli, _list.Children.Count == 0));
        }
        foreach (var (provider, its, wrong) in Arrangement.Show([(Provider: ProviderSwitch.Claude, Snap: snap, Error: error), .. Others], o => o.Provider, Order.Apps))
        {
            if (its is not { Accounts.Count: > 0 } && wrong == null) continue;
            Top(ProviderCli.Title(provider), provider, its, wrong);
            if (wrong != null) _list.Children.Add(Message("Couldn't refresh · " + wrong));
            foreach (var a in Arrangement.Show((its?.Accounts ?? []).OrderBy(a => a.Number), Arrangement.Key, Order.Accounts).OrderByDescending(a => a.Active))
                AddAccountRow(a, now);
        }
        if (_view == null) AddSessions(snap, sessions, now); // with the agents, they are among them
        if (!any && snap == null && error == null)
            _list.Children.Add(Message("Loading…"));
        else if (!any && error == null)
        {
            _list.Children.Add(Message("No accounts yet. Add the one you use with Claude Code, Codex, Grok or Antigravity."));
            var add = new Pill("Add account", PillStyle.Primary, Ui.Add) { Margin = new Thickness(12, 2, 0, 12), HorizontalAlignment = HorizontalAlignment.Left };
            add.Click += () => AddRequested?.Invoke();
            _list.Children.Add(add);
        }
        _carry = null;
        _wasActive = null;
    }

    void AddAccountRow(Account a, DateTimeOffset now)
    {
        var row = new AccountRow(a, now) { HorizontalAlignment = HorizontalAlignment.Left };
        row.SwitchClicked += x => SwitchRequested?.Invoke(x);
        row.ExpandRequested += ToggleRow;
        if (RowKey(a) == _expanded) row.SetExpanded(true, animate: false);
        if (_carry != null && _carry.TryGetValue(RowKey(a), out var was)) row.CarryFrom(was);
        // Became the active account of its engine since the last picture (a switch): one ring from its dot.
        if (a.Active && Visible && _wasActive != null && _carry!.ContainsKey(RowKey(a)) && !_wasActive.Contains(RowKey(a))) row.Ripple(60);
        row.Ring = RowKey(a) == _ring;
        _list.Children.Add(row);
        if (RowKey(a) != _expanded) return;
        _list.Children.Add(_tools.Sheet);
        _tools.Show(a, FoldersOf(a), animate: false);
    }

    /// The Sessions section under the accounts: one row per live window, stopped ones first, the rest past five as "+N more".
    /// Nothing at all when no window is open.
    void AddSessions(Snapshot? snap, IReadOnlyList<LiveSession>? sessions, DateTimeOffset now)
    {
        if (sessions is not { Count: > 0 }) return;
        _list.Children.Add(SectionLabel("Sessions"));
        var ordered = Sessions.Order(sessions);
        var shown = _allSessions || ordered.Count <= Sessions.Shown ? ordered : ordered.Take(Sessions.Shown).ToList();
        Account? Of(int? n) => n is { } k ? snap?.Accounts.FirstOrDefault(a => a.Number == k) : null;
        foreach (var s in shown)
        {
            var row = new SessionRow(s, Of(s.Account), Of(s.ContinueOn), now, Of(s.Stop?.Account)) { HorizontalAlignment = HorizontalAlignment.Left };
            row.TerminalClicked += x => SessionTerminalRequested?.Invoke(x);
            row.ContinueClicked += x => ContinueRequested?.Invoke(x);
            _list.Children.Add(row);
        }
        if (shown.Count < ordered.Count)
        {
            var more = new TextBlock
            {
                Text = $"+{ordered.Count - shown.Count} more",
                Tag = "more",
                Foreground = Look.Current.Muted,
                FontFamily = Ink.TextFamily,
                FontSize = Ink.Pt(9),
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(12, 4, 0, 8),
            };
            more.MouseLeftButtonUp += (_, e) => { e.Handled = true; ShowAllSessions(); };
            _list.Children.Add(more);
        }
    }

    internal void ShowAllSessions()
    {
        _allSessions = true;
        Render(_last.Snap, _last.Error, _last.Projects, _last.Sessions, _last.Line);
    }

    /// A small label above a group of rows; a CLI's in its own colour.
    static TextBlock SectionLabel(string title, string? cli = null) => new()
    {
        Text = title,
        Tag = "section",
        Foreground = cli != null ? Look.Current.Cli(cli) : Look.Current.Muted,
        FontFamily = Ink.TextFamily,
        FontWeight = Ink.Strong,
        FontSize = Ink.Pt(9),
        HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(1, 5, 0, 5),
    };

    static TextBlock Message(string text) => new()
    {
        Text = text,
        Tag = "message",
        Foreground = Look.Current.Muted,
        FontFamily = Ink.TextFamily,
        FontSize = Ink.Pt(9),
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = AccountRow.BaseWidth - 24,
        HorizontalAlignment = HorizontalAlignment.Left,
        Margin = new Thickness(12, 6, 0, 12),
    };

    /// Opens a row (closing the open one), or closes it: both move at once and the card follows them, one layout a frame.
    internal void ToggleRow(AccountRow row)
    {
        SnapOpen();
        var open = !row.Expanded;
        _expanded = open ? RowKey(row.Account) : null;
        foreach (var r in Rows())
            if (r != row && r.Expanded) r.SetExpanded(false);
        row.SetExpanded(open);
        if (!open) { _tools.Show(null); return; }
        // Both at once, so the card moves one way.
        _tools.Show(null);
        (_tools, _folding) = (_folding, _tools);
        _tools.Show(null, animate: false);
        _list.Children.Remove(_tools.Sheet);
        _list.Children.Insert(_list.Children.IndexOf(row) + 1, _tools.Sheet);
        _tools.Show(row.Account, FoldersOf(row.Account));
    }

    // ---- Fingerprint ----

    /// Zero-reflection fingerprint of what a render draws: equal text, equal flyout. Minutes, not seconds, for "in 2h 5m".
    static string BuildFingerprint(Snapshot? snap, string? error, IReadOnlyList<ProjectMapping>? projects, IReadOnlyList<LiveSession>? sessions,
        double line, bool allSessions, IReadOnlyList<(string Provider, Snapshot? Snap, string? Error)> others, DateTimeOffset now)
    {
        var sb = new System.Text.StringBuilder(512);
        sb.Append(now.Year).Append(now.Month).Append('-').Append(now.Day).Append('-').Append(now.Hour).Append(':').Append(now.Minute)
          .Append('|').Append(Palette.Current.IsDark ? 'D' : 'L')
          .Append('|').Append(allSessions ? '1' : '0')
          .Append('|').Append(line);
        AppendSlice(sb, "claude", snap, error, projects, sessions);
        foreach (var o in others) AppendSlice(sb, o.Provider, o.Snap, o.Error, null, null);
        return sb.ToString();
    }

    static void AppendSlice(System.Text.StringBuilder sb, string provider, Snapshot? snap, string? error,
        IReadOnlyList<ProjectMapping>? projects, IReadOnlyList<LiveSession>? sessions)
    {
        sb.Append("\n[").Append(provider).Append("]e=").Append(error);
        if (snap != null)
            foreach (var a in snap.Accounts)
            {
                sb.Append("\na:").Append(a.Number).Append('|').Append(a.Email).Append('|').Append(a.Active ? '1' : '0')
                  .Append('|').Append(a.UsageStatus).Append('|').Append(a.Alias).Append('|').Append(a.Disabled ? '1' : '0')
                  .Append('|').Append(a.LoginExpiresAt?.UtcTicks).Append('|').Append(a.UsageError)
                  .Append('|').Append(a.OrganizationUuid).Append('|').Append(a.UsageNote).Append('|').Append(a.Plan)
                  .Append('|').Append(a.LastGoodAgeSeconds).Append('|').Append(a.Provider);
                AppendUsage(sb, a.Usage);
                AppendUsage(sb, a.LastGoodUsage);
            }
        if (projects != null)
            foreach (var p in projects) sb.Append("\np:").Append(p.Folder).Append('|').Append(p.Email).Append('|').Append(p.Org);
        if (sessions != null)
            foreach (var s in sessions)
                sb.Append("\ns:").Append(s.Pid).Append('|').Append(s.SessionId).Append('|').Append(s.Cwd)
                  .Append('|').Append(s.Account).Append('|').Append(s.Status).Append('|').Append(s.StartedUtc.Ticks)
                  .Append('|').Append(s.AtLimit ? '1' : '0').Append('|').Append(s.Stop?.Orphan)
                  .Append('|').Append(s.Stop?.Limit?.ResetsAt?.UtcTicks).Append('|').Append(s.ContinueOn)
                  .Append('|').Append(s.ContinueIn).Append('|').Append(s.Stop?.Account);
    }

    static void AppendUsage(System.Text.StringBuilder sb, Usage? u)
    {
        if (u == null) { sb.Append(";u:-"); return; }
        sb.Append(";u:");
        AppendWindow(sb, u.FiveHour);
        AppendWindow(sb, u.SevenDay);
        if (u.Scoped != null) foreach (var w in u.Scoped) AppendWindow(sb, w);
        if (u.Spend is { } sp)
            sb.Append('$').Append(sp.Used).Append('/').Append(sp.Limit).Append('/').Append(sp.Pct)
              .Append('/').Append(sp.Currency).Append('/').Append(sp.ResetsAt?.UtcTicks);
    }

    static void AppendWindow(System.Text.StringBuilder sb, Window? w)
    {
        if (w == null) { sb.Append(','); return; }
        sb.Append('[').Append(w.Pct).Append(',').Append(w.ResetsAt?.UtcTicks).Append(',').Append(w.Name)
          .Append(',').Append(w.AheadOfPace).Append(',').Append(w.WillLastToReset).Append(',').Append(w.ProjectedExhaustionAt?.UtcTicks).Append(']');
    }

    // ---- Where it sits ----

    /// Tests pin the screen height (pixels) the flyout may fill: a small CI display would otherwise cap it and hide growth.
    internal int? WorkAreaHeight;

    /// The card's tallest: 80% of the screen's work area.
    internal double CardCap { get; private set; } = 600;

    /// Lays the window out with the card's right or left edge at `x` and its bottom or top at `y` (pixels); it grows away from them.
    void Anchor(bool right, bool bottom, double x, double y)
    {
        var at = new System.Drawing.Point((int)(right ? x - 1 : x), (int)(bottom ? y - 1 : y));
        var screen = Forms.Screen.FromPoint(at);
        var wa = screen.WorkingArea;
        var scale = ScaleAt(at);
        CardCap = Math.Floor((WorkAreaHeight ?? wa.Height) * Measures.Cap / scale);
        _card.MaxHeight = CardCap;
        KeepHeight();
        int Px(double dip) => (int)Math.Ceiling(dip * scale);
        int w = Px(ListWidth + ShadeL + ShadeR), h = Px(CardCap + ShadeT + ShadeB), above = Px(ShadeT);
        if (Pinned && TestCorner == null)
        {
            // Windows moves a window at once, but what is drawn in it comes a frame later. So the window's own corner stays where it is
            // under a card that was dragged from the bottom to the top or back: the room above it is kept, and any more is added below.
            var now = CardScreenRect();
            var tall = (int)Math.Round(now?.Height ?? Math.Min(CardCap, AgentsHeight) * scale);
            above = Px(CardCap + ShadeT) - tall; // to grow into, at the bottom
            if (now is { } c && scale == _scale && GetWindowRect(Handle, out var r) && (int)Math.Round(c.Y) - r.Top is var has && (!bottom || has >= above) && has <= h) above = has;
            h = above + (bottom ? tall : Px(CardCap)) + Px(ShadeB);
        }
        _scale = scale;
        _host.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _host.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        _host.Margin = new Thickness(ShadeL, bottom ? 0 : above / scale, ShadeR, ShadeB);
        var left = right ? (int)Math.Round(x + ShadeR * scale) - w : (int)Math.Round(x - ShadeL * scale);
        var top = bottom ? (int)Math.Round(y + ShadeB * scale) - h : (int)Math.Round(y) - above;
        Place(left, top, w, h);
        var on = TestCorner != null ? default : new Edges(!right && Math.Abs(x - wa.Left) < 1, !bottom && Math.Abs(y - wa.Top) < 1, right && Math.Abs(x - wa.Right) < 1, bottom && Math.Abs(y - wa.Bottom) < 1);
        Dress(on);
        ClipShadow(); // the window may have another size
    }

    /// The scale it was last laid out for.
    double _scale;

    void Place(int x, int y, int w, int h)
    {
        var hwnd = Handle;
        _ = SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0010 | 0x0004 /* SWP_NOACTIVATE | SWP_NOZORDER */);
        // WPF reads its new place and size from the window itself.
        var s = 1 / ScaleAt(new System.Drawing.Point(x + w / 2, y + h / 2));
        Left = x * s; Top = y * s; Width = w * s; Height = h * s;
    }

    static double ScaleAt(System.Drawing.Point p)
    {
        try
        {
            var mon = MonitorFromPoint(new POINT { X = p.X, Y = p.Y }, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (GetDpiForMonitor(mon, 0, out var dx, out _) == 0 && dx > 0) return dx / 96.0;
        }
        catch { }
        return Ui.Scale;
    }

    /// Tests: where the card's bottom right goes instead of the tray (off-screen), and no focus taken from the desktop.
    internal System.Drawing.Point? TestCorner;

    void PlaceAtTray()
    {
        if (TestCorner is { } c) { Anchor(true, true, c.X, c.Y); return; }
        if (_put is { } p && p.To != "right bottom") { PlaceAt(p.X, p.Y, p.To); return; }
        var wa = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        Anchor(true, true, wa.Right, wa.Bottom); // in the corner, to the pixel
    }

    /// Where it was put by hand: it opens there again, pinned or not. In the corner by the clock it opens on the screen that is clicked.
    (int X, int Y, string? To)? _put;

    /// Shows the pinned window at a saved spot, pulled back on-screen if a monitor went away; `stuckTo`: the edges it kept to
    /// (null: saved before it did, so those it is near). The first time: in the corner by the clock.
    public void ShowPinnedAt(int? x, int? y, string? stuckTo)
    {
        if (_warming) { _warming = false; ShowActivated = true; }
        StopMotion();
        if (x is { } left && y is { } top) _put = (left, top, stuckTo);
        PlaceAt(x, y, stuckTo);
        SetHost(1, 0);
        if (!IsVisible) Show();
        StayOnTop();
    }

    void PlaceAt(int? x, int? y, string? stuckTo)
    {
        var wa = Forms.Screen.FromPoint(new System.Drawing.Point(x ?? 0, y ?? 0)).WorkingArea;
        var scale = ScaleAt(new System.Drawing.Point(x ?? wa.Right, y ?? wa.Top));
        var cardW = _card.Width * scale;
        var px = Math.Clamp(x ?? wa.Right - cardW, wa.Left, Math.Max(wa.Left, wa.Right - cardW));
        var py = Math.Clamp(y ?? wa.Bottom, wa.Top, Math.Max(wa.Top, wa.Bottom - 200 * scale));
        var area = new Rect(wa.X, wa.Y, wa.Width, wa.Height);
        var on = x == null || y == null ? new(false, false, true, true) : stuckTo != null ? Edges.Of(stuckTo) : Magnet(new Rect(px, y.Value, cardW, AgentsHeight * scale), area, Pull * scale).On;
        Anchor(on.Right, on.Bottom, on.Right ? wa.Right : on.Left ? wa.Left : px, on.Bottom ? wa.Bottom : on.Top ? wa.Top : py);
    }

    /// Tests: shown without focus, the card's bottom right at `x`,`y` (off-screen by default), no motion.
    internal void ShowForTest(int x = -20000, int y = -20000)
    {
        ShowActivated = false;
        Anchor(true, true, x, y);
        SetHost(1, 0);
        if (!IsVisible) Show();
        UpdateLayout();
    }

    internal FrameworkElement CardElement => _card;
    internal FrameworkElement RootElement => _root;
    internal Scroller ListScroller => _scroll;
    internal Pill RefreshButton => _refresh;
    internal Pill SettingsButton => _settingsIcon;
    internal Pill PinButton => _pin;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int index, int value);
}
