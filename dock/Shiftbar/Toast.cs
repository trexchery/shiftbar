using System.Drawing;
using System.Windows.Forms;
namespace Shiftbar;

/// How long a card lives and how visible it is: pure, the clock and the cursor are passed in. The fade-in runs once, from
/// when the card was shown; hovering only holds the card up (it restarts the life, and brings back a fade-out already
/// begun), never touches the fade-in: resetting that one is what once made a hovered card invisible under the cursor.
internal sealed class ToastClock(long shownAt, long lifeMs)
{
    public const int FadeMs = 180;
    long _lastActive = shownAt, _fadeFrom = -1;
    public bool Gone { get; private set; }

    /// Opacity now. `hovered`: the cursor is over the card.
    public double Update(long now, bool hovered)
    {
        if (hovered) { _lastActive = now; _fadeFrom = -1; }
        else if (_fadeFrom < 0 && now - _lastActive > lifeMs) _fadeFrom = now;
        var rise = Math.Clamp((now - shownAt) / (double)FadeMs, 0, 1);
        var opacity = _fadeFrom >= 0 ? rise * (1 - Math.Min(1, (now - _fadeFrom) / (double)FadeMs)) : rise;
        Gone = _fadeFrom >= 0 && opacity <= 0;
        return opacity;
    }

    /// The same notice came again while this one is up: its life starts over.
    public void Refresh(long now) { _lastActive = now; _fadeFrom = -1; }
}

/// Shiftbar's notice: a small rounded card at the bottom right of the screen, in place of Windows' balloon. It never
/// takes focus, rises in, stays while hovered, fades out after a few seconds, and opens the flyout when clicked (the little
/// x or a right click dismisses it without). Several stack upward on the screen where the stack began, whatever the cursor
/// does meanwhile; at most three at a time, the oldest going first; the same notice twice shows once. An optional action adds one primary button:
/// clicking it runs the action and dismisses the card. The card never takes focus, so every action must also be reachable
/// from the keyboard in the flyout (a stopped session's Continue on, an account row's Switch).
public sealed class Toast : Form
{
    static readonly List<Toast> Open = [];
    const int LifeMs = 7000, ActionLifeMs = 15000, Max = 3, FadeIntervalMs = 8, IdleIntervalMs = 120;
    static readonly Font TitleFont = Ui.CachedFont(9f, semibold: true), TextFont = Ui.CachedFont(8.5f);

    static string? _screen; // the display (device name) the stack sits on: chosen when the first card opens
    readonly System.Windows.Forms.Timer _tick = new() { Interval = FadeIntervalMs };
    ToastClock _clock = new(0, 0);
    bool _hover, _clockHeld;
    double _lastOpacity = -1;
    readonly SolidBrush _accentBrush;
    readonly string _title, _text;
    readonly Action? _click;
    internal readonly Pill? ActionButton;
    Icon? _appIcon;

    public static void Show(string title, string text, Color? accent = null, Action? click = null, (string Label, Action Run)? action = null)
    {
        if (Open.FirstOrDefault(t => t._title == title && t._text == Clip(text)) is { } same) { same._clock.Refresh(Environment.TickCount64); return; }
        while (Open.Count >= Max) Open[0].Close();
        new Toast(title, text, accent ?? Palette.Current.Live, click, action).Present();
    }

    static string Clip(string text) => text.Length > 220 ? text[..219] + "…" : text;

    internal Toast(string title, string text, Color accent, Action? click, (string Label, Action Run)? action = null)
    {
        (_title, _text, _click) = (title, Clip(text), click);
        _accentBrush = new SolidBrush(accent);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Palette.Current.Card;
        Cursor = Cursors.Hand;
        Width = Ui.S(340);
        var textHeight = TextRenderer.MeasureText(_text, TextFont, new Size(Width - Ui.S(72), 0), TextFormatFlags.WordBreak).Height;
        Height = Ui.S(44) + Math.Min(textHeight, Ui.S(54));
        if (action is { } act)
        {
            ActionButton = new Pill(act.Label, PillStyle.Primary) { BackColor = Palette.Current.Card };
            ActionButton.Font = Ui.CachedFont(8.5f, semibold: true);
            ActionButton.Height = Ui.S(26);
            ActionButton.Width = TextRenderer.MeasureText(act.Label, ActionButton.Font).Width + Ui.S(20);
            ActionButton.Location = new Point(Ui.S(52), Height);
            ActionButton.Click += (_, _) => { Close(); act.Run(); };
            Controls.Add(ActionButton);
            Height += ActionButton.Height + Ui.S(12);
        }
        Opacity = 0;
        _lastOpacity = 0;
        _tick.Tick += (_, _) => Step();
        Click += (_, _) => { if (CloseBox.Contains(PointToClient(Cursor.Position))) { Close(); return; } _click?.Invoke(); Close(); };
        MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) Close(); };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW: never takes focus, never in Alt+Tab
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return cp;
        }
    }

    void Present()
    {
        Open.Add(this);
        Restack();
        _clock = new ToastClock(Environment.TickCount64, ActionButton != null ? ActionLifeMs : LifeMs);
        base.Show();
        SetFastMode(true);
        _tick.Start();
    }

    void SetFastMode(bool fast)
    {
        var want = fast ? FadeIntervalMs : IdleIntervalMs;
        if (_tick.Interval != want) _tick.Interval = want;
        if (fast && !_clockHeld) { _clockHeld = true; FrameClock.Acquire(); }
        else if (!fast && _clockHeld) { _clockHeld = false; FrameClock.Release(); }
    }

    /// Bottom right of the stack's display, newest lowest. The display is the one under the cursor when the stack began and
    /// stays so until it empties: a card closing while the cursor is on the other monitor must not drag the rest over.
    static void Restack()
    {
        if (Open.Count == 0) { _screen = null; return; }
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == _screen);
        if (screen == null) { screen = Screen.FromPoint(Cursor.Position); _screen = screen.DeviceName; }
        var wa = screen.WorkingArea;
        var y = wa.Bottom - Ui.S(12);
        for (var i = Open.Count - 1; i >= 0; i--)
        {
            var t = Open[i];
            y -= t.Height;
            t.GlideTo(new Point(wa.Right - t.Width - Ui.S(12), y));
            y -= Ui.S(8);
        }
    }

    Tween _x, _y;
    bool _placed;

    /// A new card slides in from the right as it fades in; the cards already up move to their new places in the stack.
    void GlideTo(Point home)
    {
        var now = Motion.Now;
        if (!_placed)
        {
            _placed = true;
            _x.From(home.X + Ui.S(28), home.X, 360, Motion.Enter, now);
            _y.Snap(home.Y);
        }
        else
        {
            _x.Set(home.X, Motion.Normal, Motion.Settle, now);
            _y.Set(home.Y, Motion.Normal, Motion.Settle, now);
        }
        Place(now);
        if (IsHandleCreated) SetFastMode(true);
    }

    bool Gliding(double now) => !_x.Done(now) || !_y.Done(now);

    void Place(double now)
    {
        var at = new Point((int)Math.Round(_x.Value(now)), (int)Math.Round(_y.Value(now)));
        if (Location != at) Location = at;
    }

    void Step()
    {
        var mnow = Motion.Now;
        var gliding = Gliding(mnow);
        if (gliding || Location.X != (int)_x.Target || Location.Y != (int)_y.Target) Place(mnow);
        var hovered = Bounds.Contains(Cursor.Position);
        if (hovered != _hover)
        {
            _hover = hovered;
            Invalidate(new Rectangle(Width - Ui.S(28), Ui.S(4), Ui.S(26), Ui.S(24)));
        }
        var next = _clock.Update(Environment.TickCount64, hovered);
        // Only invoke SetLayeredWindowAttributes when opacity visibly changes; drop to calm 120ms polling while stationary at 1.0.
        if (Math.Abs(next - _lastOpacity) > 0.002 || (next == 1.0 && _lastOpacity != 1.0) || (next == 0.0 && _lastOpacity != 0.0))
        {
            _lastOpacity = next;
            Opacity = next;
        }
        SetFastMode((next > 0.0 && next < 1.0) || gliding);
        if (_clock.Gone) Close();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        if (!_hover) { _hover = true; Invalidate(new Rectangle(Width - Ui.S(28), Ui.S(4), Ui.S(26), Ui.S(24))); }
        base.OnMouseEnter(e);
    }

    /// The dismiss x, top right; drawn and hit only while the cursor is over the card.
    Rectangle CloseBox => _hover ? new Rectangle(Width - Ui.S(26), Ui.S(6), Ui.S(20), Ui.S(20)) : Rectangle.Empty;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Ui.RoundCorners(Handle);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var pal = Palette.Current;
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.FillRectangle(_accentBrush, 0, 0, Ui.S(4), Height);
        g.DrawIcon(_appIcon ??= new Icon(TrayIcons.App, Ui.S(24), Ui.S(24)), new Rectangle(Ui.S(16), Ui.S(12), Ui.S(24), Ui.S(24)));
        TextRenderer.DrawText(g, _title, TitleFont, new Rectangle(Ui.S(52), Ui.S(10), Width - Ui.S(64), Ui.S(20)), pal.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _text, TextFont, new Rectangle(Ui.S(52), Ui.S(32), Width - Ui.S(72), (ActionButton?.Top ?? Height) - Ui.S(40)), pal.Muted, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (_hover) TextRenderer.DrawText(g, "×", TitleFont, CloseBox, pal.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        g.DrawRectangle(pal.FramePen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _tick.Stop();
        SetFastMode(false);
        Open.Remove(this);
        Restack();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { SetFastMode(false); _tick.Dispose(); _appIcon?.Dispose(); _accentBrush.Dispose(); }
        base.Dispose(disposing);
    }
}
