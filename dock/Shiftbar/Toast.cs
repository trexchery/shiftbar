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
    const int LifeMs = 7000, ActionLifeMs = 15000, Max = 3;

    static string? _screen; // the display (device name) the stack sits on: chosen when the first card opens
    readonly System.Windows.Forms.Timer _tick = new() { Interval = 15 };
    ToastClock _clock = new(0, 0);
    bool _hover;
    readonly Color _accent;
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
        (_title, _text, _accent, _click) = (title, Clip(text), accent, click);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        BackColor = Palette.Current.Card;
        Cursor = Cursors.Hand;
        Width = Ui.S(340);
        var textHeight = TextRenderer.MeasureText(_text, Ui.Font(8.5f), new Size(Width - Ui.S(72), 0), TextFormatFlags.WordBreak).Height;
        Height = Ui.S(44) + Math.Min(textHeight, Ui.S(54));
        if (action is { } act)
        {
            ActionButton = new Pill(act.Label, PillStyle.Primary) { BackColor = Palette.Current.Card };
            ActionButton.Font = Ui.Font(8.5f, semibold: true);
            ActionButton.Height = Ui.S(26);
            ActionButton.Width = TextRenderer.MeasureText(act.Label, ActionButton.Font).Width + Ui.S(20);
            ActionButton.Location = new Point(Ui.S(52), Height);
            ActionButton.Click += (_, _) => { Close(); act.Run(); };
            Controls.Add(ActionButton);
            Height += ActionButton.Height + Ui.S(12);
        }
        Opacity = 0;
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
        _tick.Start();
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
            t.Location = new Point(wa.Right - t.Width - Ui.S(12), y);
            y -= Ui.S(8);
        }
    }

    void Step()
    {
        var hovered = Bounds.Contains(Cursor.Position);
        if (hovered != _hover) { _hover = hovered; Invalidate(); } // the x shows while hovered
        Opacity = _clock.Update(Environment.TickCount64, hovered);
        if (_clock.Gone) Close();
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
        using (var bar = new SolidBrush(_accent)) g.FillRectangle(bar, 0, 0, Ui.S(4), Height);
        g.DrawIcon(_appIcon ??= new Icon(TrayIcons.App, Ui.S(24), Ui.S(24)), new Rectangle(Ui.S(16), Ui.S(12), Ui.S(24), Ui.S(24)));
        using var titleFont = Ui.Font(9f, semibold: true);
        using var textFont = Ui.Font(8.5f);
        TextRenderer.DrawText(g, _title, titleFont, new Rectangle(Ui.S(52), Ui.S(10), Width - Ui.S(64), Ui.S(20)), pal.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(g, _text, textFont, new Rectangle(Ui.S(52), Ui.S(32), Width - Ui.S(72), (ActionButton?.Top ?? Height) - Ui.S(40)), pal.Muted, TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (_hover) TextRenderer.DrawText(g, "×", titleFont, CloseBox, pal.Muted, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        using var pen = new Pen(pal.IsDark ? Color.FromArgb(56, 56, 56) : Color.FromArgb(220, 220, 220));
        g.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Open.Remove(this);
        Restack();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _tick.Dispose(); _appIcon?.Dispose(); }
        base.Dispose(disposing);
    }
}
