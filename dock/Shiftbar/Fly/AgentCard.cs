using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

internal enum CardKind { Stopped, Waiting, Window, Run, Quiet }

/// One line of the agents' side: a window with what it is doing, one more command of an opened window, or a window stopped at
/// a limit, waiting for its person or running nothing. A click brings the window up; "+3 more" opens the rest of what it runs.
internal sealed class AgentCard : PaneItem
{
    public event Action<LiveSession>? TerminalClicked, ContinueClicked, KeepClicked;
    public event Action<AgentWindow>? Clicked;
    public event Action<AgentCard>? MoreClicked;

    const double Pad = 14, TextX = 32, Radius = Look.Corner;
    readonly bool _slim;
    readonly double NamePt, TextPt;
    AgentsPane.Piece? _p;
    WindowText? _text;
    bool _known = true, _down;
    Pill? _continue, _terminal, _keep;
    Tween _hover, _tick;
    readonly object _hoverOwner = new(), _tickOwner = new();
    AgentsPane.Ending? _ending;
    string? _stateDrawn;
    Rect _more = Rect.Empty;

    public AgentCard(bool slim = false)
    {
        _slim = slim;
        (NamePt, TextPt) = slim ? (10, 9) : (10.5, 9.4);
        Background = Brushes.Transparent;
    }

    /// Whether anyone is looking: only then does an ending play out.
    public bool Live { get; set; }

    public CardKind Kind => _p!.Kind!.Value;
    public WindowRuns? Window => _p?.W;
    /// Of a window: the command it is told by.
    public Run? Run => _p?.Run;
    internal int More => _p!.More;
    internal AgentsPane.Ending? Ended => _ending;
    internal Pill? ContinueButton => _continue;
    internal Pill? TerminalButton => _terminal;
    internal Pill? KeepButton => _keep;
    internal string? Kept => _text?.Kept;
    internal string Name_ => NameOf(_p!.W!.Window);
    internal string State => StateOf();
    internal string? Workers => _p!.Workers > 0 ? _p.Workers == 1 ? "1 worker" : $"{_p.Workers} workers" : null;
    internal string Says => Said().Text;
    internal bool Late => _known && _ending == null && Run?.Overdue(DateTime.UtcNow) == true;

    public static string NameOf(AgentWindow w) => w.Name ?? (w.Folder is { Length: > 0 } f ? Path.GetFileName(f.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : f : ProviderCli.Title(w.Cli));

    public void Update(AgentsPane.Piece p, WindowText? text, bool known, AgentsPane.Ending? ending)
    {
        var w = p.W!;
        var same = _p is { } o && _ending == ending && o with { W = w } == p && o.W!.Window == w.Window && o.W.Claude == w.Claude && _text == text && _known == known;
        (_p, _text, _known) = (p, text, known);
        if (same) return;
        if (ending != null && _ending == null)
        {
            if (Live) PlayEnding(); else _tick.Snap(1);
        }
        else if (ending == null && _ending != null) { Frames.Stop(_tickOwner); Opacity = 1; ClipToBounds = false; _tick.Snap(0); }
        _ending = ending;
        Height = Tall;
        Margin = new Thickness(0, 0, 0, Kind is CardKind.Stopped or CardKind.Waiting ? _slim ? 6 : 8 : 0); // cards of their own stand apart
        Buttons(w);
        Cursor = w.Window.Pid > 0 ? Cursors.Hand : null;
        InvalidateVisual();
    }

    /// The tick draws itself; a line whose last command this was then fades and folds up, so that what is under it is there
    /// when it is gone.
    void PlayEnding()
    {
        _tick.Set(1, 420, Motion.Settle, Motion.Now);
        var leave = new Tween(1);
        var drawn = false;
        leave.Set(0, Motion.Normal, Motion.Settle, Motion.Now, delay: AgentsPane.Farewell.TotalMilliseconds - Motion.Normal);
        Frames.Run(_tickOwner, now =>
        {
            if (_ending == null) return false;
            if (!drawn) { drawn = _tick.Done(now); InvalidateVisual(); } // up to its last frame, and not again while it stands
            if (!_p!.Leaves) return !drawn;
            var left = leave.Value(now);
            Opacity = Math.Clamp(left * 1.6 - 0.6, 0, 1);
            if (left < 1) { ClipToBounds = true; Height = Tall * left; }
            return !leave.Done(now);
        });
    }

    (CardKind, string?, string, WindowText?)? _buttons;

    /// Its buttons; the same ones as long as they would be the same, whatever else changes: one being pressed stays.
    void Buttons(WindowRuns w)
    {
        var now = (Kind, w.Claude?.SessionId, NameOf(w.Window), _text);
        if (_buttons == now) return;
        _buttons = now;
        Children.Clear();
        _continue = _terminal = _keep = null;
        if (Kind == CardKind.Run) return;
        var edge = Width - Pad + 5;
        if (Kind == CardKind.Stopped && w.Claude != null && _text?.ContinueLabel is { } go)
        {
            if (_slim) go = "Continue";
            _continue = new Pill(go, PillStyle.Primary, pt: 9, semibold: true, height: _slim ? 26 : 30);
            _continue.Width = Ink.Width(go, 9, semibold: true) + 24;
            edge = Width - Pad - _continue.Width;
            SetLeft(_continue, edge);
            SetTop(_continue, (Height - _continue.Height) / 2);
            _continue.Click += () => Tell(ContinueClicked);
            Children.Add(_continue);
            edge -= 4;
        }
        if (w.Claude == null) return;
        var top = Kind == CardKind.Window ? NameY - 2 : (Height - 24) / 2;
        // Of a window at work, right after its name; of the others, where their state stands.
        var x = Kind == CardKind.Window ? TextX + Math.Min(NameRoom, Math.Ceiling(Ink.Width(NameOf(w.Window), NamePt, true))) + 4 : edge - 50;
        if (_text?.KeepTip is { } tip)
        {
            _keep = new Pill("", PillStyle.Icon, _text.Kept != null ? Ui.PinFilled : Ui.Pin, height: 24) { Width = 24, ToolTip = tip };
            SetLeft(_keep, x);
            SetTop(_keep, top);
            _keep.Click += () => Tell(KeepClicked);
            Children.Add(_keep);
        }
        _terminal = new Pill("", PillStyle.Icon, Ui.Terminal, height: 24) { Width = 24, ToolTip = "New terminal in this folder" };
        SetLeft(_terminal, x + 26);
        SetTop(_terminal, top);
        _terminal.Click += () => Tell(TerminalClicked);
        Children.Add(_terminal);
        ShowButtons();
    }

    void Tell(Action<LiveSession>? what) { if (_p?.W?.Claude is { } s) what?.Invoke(s); }

    double Tall => _slim ? Kind switch { CardKind.Run => 27, CardKind.Window => 48, CardKind.Stopped => 44, CardKind.Waiting => 33, _ => 27 }
        : Kind switch { CardKind.Run => 29, CardKind.Window => 59, CardKind.Stopped => 58, CardKind.Waiting => 42, _ => 30 };
    double NameY => _slim ? 6 : 10;
    double DotY => _slim ? 15.5 : 20;
    /// What the name may take: the time, "late" and the two buttons come after it.
    double NameRoom => Width - Pad - TextX - 170;

    public void Tick() { if (_ending == null && _p != null && (Kind is CardKind.Run or CardKind.Window || StateOf() != _stateDrawn)) InvalidateVisual(); }

    // ---- Words ----

    /// How it stands, where that is out of the ordinary.
    (string Text, bool Bad) Said()
    {
        var r = Run!;
        if (_ending is { } end) return (end.Ok switch { true => "done", false => "failed", _ => "ended" }, end.Ok == false);
        if (!_known) return ("", false); // its computer's heading says so
        if (r.Phase != null) return (r.Phase, false);
        return (r.Waiting ? "waiting its turn" : "", false);
    }

    string StateOf()
    {
        if (Kind == CardKind.Stopped && _text?.State is { } s) return s;
        var w = _p!.W!.Window;
        var state = (w.Status switch { AgentWindow.Busy => "working", AgentWindow.Waiting => "waiting for you", AgentWindow.Unknown => "", _ => "idle" })
            + (w.SinceUtc is { } t && DateTime.UtcNow - t is { TotalMinutes: >= 1 } d ? " " + Sessions.Age(d) : "");
        return _text?.Account is { } a ? $"{state} · {a}" : state;
    }

    // ---- Picture ----

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_p is null || ActualHeight < 2) return; // folded up
        var look = Look.Current;
        double ppd = Ppd, hv = _hover.Value(Motion.Now);
        if (Kind is CardKind.Window or CardKind.Run) DrawRun(dc, look, hv, ppd);
        else DrawWindow(dc, look, hv, ppd);
    }

    void DrawWindow(DrawingContext dc, Look look, double hv, double ppd)
    {
        double width = ActualWidth, h = ActualHeight, right = width - Pad;
        var quiet = Kind == CardKind.Quiet;
        var shape = quiet ? new RectangleGeometry(new Rect(5, 0, width - 10, h), 6, 6) : new RectangleGeometry(new Rect(0.5, 0.5, width - 1, h - 1), Radius, Radius);
        var name = look.Cli(_p!.W!.Window.Cli);
        if (!quiet) look.Raise(dc, shape, look.AlertPen);
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
        _stateDrawn = StateOf();
        if (Kind == CardKind.Stopped)
        {
            var room = (_continue != null ? GetLeft(_continue) - 10 : right) - TextX;
            var top1 = _slim ? 4 : 9;
            Dot(dc, look.Lamp, _slim ? 14 : 19);
            var stopped = Ink.Line(NameOf(_p.W.Window), NamePt, true, name, ppd, room - (Kept != null ? PinW : 0));
            dc.DrawText(stopped, new Point(TextX, top1));
            if (Kept != null) Pinned(dc, look, TextX + stopped.Width, top1 + stopped.Baseline, ppd);
            dc.DrawText(Ink.Line(_stateDrawn, TextPt, false, look.Soft, ppd, room), new Point(TextX, _slim ? 22 : 30));
            return;
        }
        if (quiet) dc.DrawEllipse(_p.W.Window.Status == AgentWindow.Busy ? look.Ok : look.Muted, null, new Point(Pad + 4, h / 2 + 0.5), 2.5, 2.5);
        else Dot(dc, look.Lamp, h / 2);
        var state = Ink.Line(_stateDrawn, TextPt, false, quiet ? look.Muted : look.Soft, ppd, 260);
        var title = Ink.Line(NameOf(_p.W.Window), quiet ? TextPt : NamePt, !quiet, name, ppd, right - state.Width - 14 - TextX - (Kept != null ? PinW : 0));
        var top = Math.Round((h - title.Height) / 2);
        dc.DrawText(title, new Point(TextX, top));
        if (Kept != null) Pinned(dc, look, TextX + title.Width, top + title.Baseline, ppd);
        dc.PushOpacity(_terminal != null ? 1 - hv : 1); // the buttons take the state's place under the pointer
        dc.DrawText(state, new Point(right - state.Width, top + title.Baseline - state.Baseline));
        dc.Pop();
    }

    const double PinW = 17;

    /// The small pin after the name of a window that stays on its account.
    static void Pinned(DrawingContext dc, Look look, double x, double baseline, double ppd)
    {
        var pin = Ink.Line(Ui.PinFilled, 7.5, false, look.Soft, ppd, icon: true);
        dc.DrawText(pin, new Point(x + 5, Math.Round(baseline - pin.Height + 1)));
    }

    static void Dot(DrawingContext dc, SolidColorBrush c, double y) => dc.DrawEllipse(c, null, new Point(Pad + 4, y), 4, 4);

    /// A window and what it is doing on two lines; or one more of its commands, on one.
    void DrawRun(DrawingContext dc, Look look, double hv, double ppd)
    {
        var (w, r) = (_p!.W!.Window, Run!);
        double width = ActualWidth, h = ActualHeight, right = width - Pad;
        var window = Kind == CardKind.Window;
        var now = _ending?.AtUtc ?? DateTime.UtcNow;
        var late = Late;
        var bright = _known && !r.Waiting && _ending == null || _ending is { Ok: false };
        var shape = new RectangleGeometry(new Rect(5, window ? 3 : 0, width - 10, Math.Max(0, window ? h - 5 : h)), 6, 6);
        if (_p.Rule) dc.DrawRectangle(look.TileEdge, null, new Rect(Pad, 0, width - 2 * Pad, 1));
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
        dc.PushOpacity(_known ? 1 : look.IsDark ? 0.7 : 0.85);

        var dotY = window ? DotY : h / 2 + 0.5;
        if (_ending is { } end) Mark(dc, look, end, shape, dotY, ppd);
        else if (!_known) dc.DrawRoundedRectangle(look.Muted, null, new Rect(Pad, dotY - 1, 8, 2), 1, 1); // nobody knows
        else if (r.Waiting) dc.DrawEllipse(null, look.MutedPen, new Point(Pad + 4, dotY), 3.5, 3.5);
        else if (window) Dot(dc, late ? look.Lamp : look.Ok, dotY);
        else dc.DrawEllipse(late ? look.Lamp : look.Ok, null, new Point(Pad + 4, dotY), 2.5, 2.5);

        // The first line: whose it is (or what it is), and for how long.
        var clock = Ink.Line(_known ? Clock.Ticker(now - r.StartedUtc) : "", window ? NamePt : TextPt, window, late ? look.Warn : bright ? look.Text : look.Muted, ppd);
        var first = window ? Ink.Line(NameOf(w), NamePt, true, look.Cli(w.Cli), ppd, NameRoom) : null;
        var firstY = window ? NameY : Math.Round((h - clock.Height) / 2);
        if (first != null) dc.DrawText(first, new Point(TextX, firstY));
        dc.DrawText(clock, new Point(right - clock.Width, firstY + (first != null ? first.Baseline - clock.Baseline : 0)));
        var x = right - Math.Max(clock.Width, window ? 0 : 44) - (window ? 8 : 12);
        var baseline = firstY + (first ?? clock).Baseline;
        if (late)
        {
            var word = Ink.Line("late", TextPt, false, look.Warn, ppd);
            dc.DrawText(word, new Point(x -= word.Width, baseline - word.Baseline));
            x -= 12;
        }
        if (window)
        {
            if (_text?.Account is { } on)
            {
                var from = (_terminal != null ? GetLeft(_terminal) : TextX + first!.Width + 8) + (hv > 0 && _terminal != null ? 28 : 0);
                if (x - from > 40) { var acc = Ink.Line(on, TextPt, false, look.Muted, ppd, x - from); dc.DrawText(acc, new Point(from, baseline - acc.Baseline)); }
            }
            // The second line: what it is doing, how much more there is, and what it was given.
            (x, baseline) = (right, (_slim ? 25 : 31) + Ink.Line("X", TextPt, false, look.Soft, ppd).Baseline);
        }

        // From the right: workers, "+3 more", how it stands.
        var (said, bad) = Said();
        if (Workers is { } given && _known && _ending == null)
        {
            var figure = given[..given.IndexOf(' ')];
            var words = Ink.Line(given[figure.Length..], TextPt, false, look.Soft, ppd);
            var number = Ink.Line(figure, TextPt, true, look.Text, ppd);
            dc.DrawText(words, new Point(x -= words.WidthIncludingTrailingWhitespace, baseline - words.Baseline));
            dc.DrawText(number, new Point(x -= number.Width, baseline - number.Baseline));
            x -= 14;
        }
        if (said.Length > 0)
        {
            var word = Ink.Line(said, TextPt, bad, bad ? look.Critical : look.Muted, ppd);
            dc.DrawText(word, new Point(x -= word.Width, baseline - word.Baseline));
            x -= 14;
        }
        _more = Rect.Empty;
        if (_p.More > 0)
        {
            var chevron = Ink.Line(_p.Open ? "\uE70E" : "\uE70D", 6.5, false, look.Muted, ppd, icon: true);
            var more = Ink.Line($"+{_p.More} more", TextPt, false, look.Soft, ppd);
            var to = x;
            dc.DrawText(chevron, new Point(x -= chevron.Width, Math.Round(baseline - chevron.Height + 1)));
            dc.DrawText(more, new Point(x -= more.Width + 4, baseline - more.Baseline));
            _more = new Rect(x - 8, h / 2, to - x + 16, h / 2);
            x -= 14;
        }
        var label = Ink.Line(r.Label, TextPt, false, bright ? look.Soft : look.Muted, ppd, Math.Max(20, x - TextX));
        dc.DrawText(label, new Point(TextX, baseline - label.Baseline));
        dc.Pop();
    }

    /// What became of it, in the place of its light: a tick that draws itself while its colour passes over the line once.
    void Mark(DrawingContext dc, Look look, AgentsPane.Ending end, Geometry shape, double y, double ppd)
    {
        var p = _tick.Value(Motion.Now);
        var c = end.Ok switch { true => look.Ok, false => look.Critical, _ => look.Muted };
        if (end.Ok != null && p < 1) dc.DrawGeometry(Look.Fade(c, 0.16 * (1 - p)), null, shape);
        const double x = Pad + 4;
        var pen = new Pen(c, 1.9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (end.Ok == null) { dc.DrawEllipse(c, null, new Point(x, y), 3, 3); return; }
        dc.DrawEllipse(Look.Fade(c, 0.16), null, new Point(x, y), 8.5 * p, 8.5 * p);
        void Stroke(Point a, Point b, double part) { if (part > 0) dc.DrawLine(pen, a, a + (b - a) * Math.Min(1, part)); }
        if (end.Ok == true)
        {
            Stroke(new(x - 3.8, y + 0.2), new(x - 1.1, y + 2.9), p / 0.35);
            Stroke(new(x - 1.1, y + 2.9), new(x + 4, y - 2.9), (p - 0.35) / 0.65);
            return;
        }
        Stroke(new(x - 3, y - 3), new(x + 3, y + 3), p / 0.5);
        Stroke(new(x + 3, y - 3), new(x - 3, y + 3), (p - 0.5) / 0.5);
    }

    // ---- Pointer ----

    void Hover(bool on)
    {
        _hover.Set(on && _p?.W?.Window.Pid > 0 ? 1 : 0, on ? Motion.Faster : Motion.Fast, Motion.Fade);
        Frames.Run(_hoverOwner, now => { ShowButtons(); InvalidateVisual(); return !_hover.Done(now); });
    }

    void ShowButtons()
    {
        var hv = _hover.Value(Motion.Now);
        if (_terminal is { } t) (t.Opacity, t.IsHitTestVisible) = (hv, hv > 0.4);
        // Beside the name of a window at work its pin is always there to be found, quietly.
        if (_keep is { } k) (k.Opacity, k.IsHitTestVisible) = Kind == CardKind.Window ? ((Kept != null ? 0.9 : 0.4) is var o ? o + (1 - o) * hv : 1, true) : (hv, hv > 0.4);
    }

    protected override void OnMouseEnter(MouseEventArgs e) { Hover(true); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(MouseEventArgs e) { Hover(false); _down = false; base.OnMouseLeave(e); }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { _down = true; e.Handled = true; base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        base.OnMouseLeftButtonUp(e);
        if (_down) { if (_more.Contains(e.GetPosition(this))) PressMore(); else Press(); }
        _down = false;
    }

    internal void PressMore() => MoreClicked?.Invoke(this);
    internal void Press() { if (_p?.W is { Window.Pid: > 0 } w) Clicked?.Invoke(w.Window); }
}
