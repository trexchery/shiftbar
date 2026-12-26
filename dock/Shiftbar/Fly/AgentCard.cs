using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

internal enum CardKind { Stopped, Waiting, Window, Run, Quiet }

/// One bar of the agents' side: a window with what it is doing, one more command of an opened window, or a window stopped at a
/// limit, waiting for its person or running nothing. First, on a slab in its app's colour, how long; then whose it is and what it
/// does, and along its foot how far the work is. A click brings the window up; "3 more" opens the rest of what it runs.
internal sealed class AgentCard : PaneItem
{
    public event Action<LiveSession>? TerminalClicked, ContinueClicked, KeepClicked;
    public event Action<AgentWindow>? Clicked;
    public event Action<AgentCard>? MoreClicked;

    const double Pad = 14, NamePt = 11.25, TextPt = 9.75, SmallPt = 9;
    public const double WideSlab = 104, SlimSlab = 78;
    readonly bool _slim;
    double Slab => _slim ? SlimSlab : WideSlab;
    double TextX => Slab + Pad;
    AgentsPane.Piece? _p;
    WindowText? _text;
    bool _known = true, _down;
    Pill? _continue, _terminal, _keep;
    Tween _hover, _tick;
    readonly object _hoverOwner = new(), _tickOwner = new();
    AgentsPane.Ending? _ending;
    string? _stateDrawn;
    Rect _more = Rect.Empty;
    /// How close the bars stand (AgentsPane.Dense).
    internal int Density { get; set; }

    public AgentCard(bool slim = false)
    {
        _slim = slim;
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
        var same = _p is { } o && Height == Tall && _ending == ending && o with { W = w } == p && o.W!.Window == w.Window && o.W.Claude == w.Claude && _text == text && _known == known;
        (_p, _text, _known) = (p, text, known);
        if (same) return;
        if (ending != null && _ending == null)
        {
            if (Live) PlayEnding(); else _tick.Snap(1);
        }
        else if (ending == null && _ending != null) { Frames.Stop(_tickOwner); Opacity = 1; ClipToBounds = false; _tick.Snap(0); }
        _ending = ending;
        Height = Tall;
        Margin = new Thickness(0, 0, 0, GapOf(Density));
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
            if (left < 1) { ClipToBounds = true; Height = Tall * left; Margin = new Thickness(0, 0, 0, GapOf(Density) * left); }
            return !leave.Done(now);
        });
    }

    (CardKind, string?, string, WindowText?, int)? _buttons;

    /// Its buttons; the same ones as long as they would be the same, whatever else changes: one being pressed stays.
    void Buttons(WindowRuns w)
    {
        var now = (Kind, w.Claude?.SessionId, NameOf(w.Window), _text, Density);
        if (_buttons == now) { Place(w); return; }
        _buttons = now;
        Children.Clear();
        _continue = _terminal = _keep = null;
        if (Kind == CardKind.Run) return;
        if (Kind == CardKind.Stopped && w.Claude != null && _text?.ContinueLabel is { } go)
        {
            if (_slim) go = "Continue";
            _continue = new Pill(go, PillStyle.Primary, pt: 9, semibold: true, height: Density == 2 ? 26 : 30);
            _continue.Width = Ink.Width(go, 9, semibold: true) + 24;
            _continue.Click += () => Tell(ContinueClicked);
            Children.Add(_continue);
        }
        if (w.Claude == null) return;
        if (_text?.KeepTip is { } tip)
        {
            _keep = new Pill("", PillStyle.Icon, _text.Kept != null ? Ui.PinFilled : Ui.Pin, height: 24) { Width = 24, ToolTip = tip };
            _keep.Click += () => Tell(KeepClicked);
            Children.Add(_keep);
        }
        _terminal = new Pill("", PillStyle.Icon, Ui.Terminal, height: 24) { Width = 24, ToolTip = "New terminal in this folder" };
        _terminal.Click += () => Tell(TerminalClicked);
        Children.Add(_terminal);
        Place(w);
        ShowButtons();
    }

    /// The buttons' places: right after the name; the one to go on at the bar's end.
    void Place(WindowRuns w)
    {
        if (_continue is { } go)
        {
            SetLeft(go, Width - Pad - go.Width + 4);
            SetTop(go, (Tall - go.Height) / 2);
        }
        var x = TextX + Math.Min(NameRoom, Math.Ceiling(Ink.Width(NameOf(w.Window), Name, true))) + 4;
        var top = NameTop + (Ink.Line("X", Name, true, Brushes.Black, 1).Height - 24) / 2;
        foreach (var b in new[] { _keep, _terminal })
        {
            if (b == null) continue;
            SetLeft(b, x);
            SetTop(b, top);
            x += 24;
        }
    }

    void Tell(Action<LiveSession>? what) { if (_p?.W?.Claude is { } s) what?.Invoke(s); }

    internal static double TallOf(CardKind kind, int density) => kind switch
    {
        CardKind.Run => density == 0 ? 32 : 28,
        CardKind.Quiet => density switch { 0 => 42, 1 => 38, _ => 32 },
        _ => density switch { 0 => 66, 1 => 52, _ => 36 },
    };
    internal static double GapOf(int density) => density == 2 ? 4 : 6;
    double Tall => TallOf(Kind, Density);
    /// Two lines: what it does stands under its name.
    bool Two => Kind is CardKind.Window or CardKind.Stopped or CardKind.Waiting && Density < 2;
    double Name => Kind == CardKind.Quiet || Density == 2 ? 10.5 : NamePt;
    double NameTop => Two ? Math.Round((Tall - 39) / 2) - (Density == 0 ? 1 : 0) : Math.Round((Tall - Ink.Line("X", Name, true, Brushes.Black, 1).Height) / 2);
    string? MoreText => _p is { More: > 0 } p ? Density == 2 ? $"{p.More} more" : p.More == 1 ? "1 more run" : $"{p.More} more runs" : null;
    double MoreW => MoreText is { } m ? Math.Ceiling(Ink.Width(m, SmallPt, true)) + 14 : 0;

    /// What stands at the end of the bar, small: how it is out of the ordinary, or how long it usually takes.
    (string Text, bool Warn) Note()
    {
        if (_p?.Run is not { } r || !_known || _ending != null) return ("", false);
        if (Late) return ("late", true);
        if (r.Phase is { } step) return (char.ToLower(step[0]) + step[1..], false);
        if (r.Waiting) return ("", false); // its slab, or the word at its end, says so
        return (r.Estimate is { } e && Two ? $"usual {Clock.Short(e)}" : "", false);
    }

    /// The word at the end of a bar of one line: how it ended, that it is queued, or its workers. "late" stands before them.
    internal string Last => _ending != null ? Said().Text : !_known ? "" : _p?.Run?.Waiting == true ? "queued" : Workers ?? "";
    double LateW => Late ? Ink.Width("late", SmallPt, true) + 10 : 0;

    /// On a bar of one line, more of it after its name and its buttons, as far as there is room; the pointer's button goes over it.
    void After(DrawingContext dc, Look look, FormattedText name, double hv, string text, double end, double ppd, string? brief = null)
    {
        double from = TextX + name.Width + (_text?.KeepTip != null ? 34 : 14), room = end - 14 - from, free = _terminal != null ? 1 - hv : 1;
        if (brief != null && Ink.Width(text, TextPt) > room) text = brief; // whole or not at all: half an address is a wrong one
        if (text.Length == 0 || free < 0.02 || room < Math.Min(brief != null ? double.MaxValue : 110, Ink.Width(text, TextPt))) return;
        var t = Ink.Line(text, TextPt, false, look.Muted, ppd, room);
        dc.PushOpacity(free);
        dc.DrawText(t, new Point(from, NameTop + name.Baseline - t.Baseline));
        dc.Pop();
    }

    /// How far to the left what stands at the bar's end reaches.
    double EndW
    {
        get
        {
            if (Kind == CardKind.Stopped) return _continue is { } b ? b.Width + 8 : 0;
            if (Kind == CardKind.Quiet) return Ink.Width(QuietEnd, SmallPt) + 12;
            if (Kind == CardKind.Waiting) return Two ? 0 : Ink.Width("waiting for you", SmallPt) + 12;
            var one = Two ? Math.Max(MoreW, Ink.Width(Note().Text, SmallPt)) : Ink.Width(Last, SmallPt) + LateW + (MoreW > 0 ? MoreW + 10 : 0);
            return one > 0 ? one + 12 : 0;
        }
    }

    /// What the name may take: what is at the bar's end and its two buttons come after it.
    internal double NameRoom => Math.Max(40, Width - Pad - TextX - EndW - ButtonsW);
    /// Its small buttons, after the name: the pin, and the terminal that comes with the pointer.
    internal double ButtonsW => _p?.W?.Claude == null ? 0 : 28 + (_text?.KeepTip != null ? 24 : 0);
    string QuietEnd => string.Join(" · ", new[] { _text?.Account ?? "", Status(_p!.W!.Window) }.Where(t => t.Length > 0));

    public void Tick() { if (_ending == null && _p != null && (Kind is CardKind.Run or CardKind.Window || StateOf() != _stateDrawn)) InvalidateVisual(); }

    // ---- Words ----

    /// How it stands, where that is out of the ordinary.
    (string Text, bool Bad) Said()
    {
        var r = Run!;
        if (_ending is { } end) return (end.Ok switch { true => "done", false => "failed", _ => "ended" }, end.Ok == false);
        if (!_known) return ("", false); // its computer's heading says so
        if (r.Phase != null) return (r.Phase, false);
        return (r.Waiting ? "queued" : "", false);
    }

    string StateOf()
    {
        if (Kind == CardKind.Stopped && _text?.State is { } s) return s;
        var state = StatusOf(_p!.W!.Window);
        return _text?.Account is { } a ? $"{state} · {a}" : state;
    }

    static string Status(AgentWindow w) => w.Status switch { AgentWindow.Busy => "working", AgentWindow.Waiting => "waiting for you", AgentWindow.Unknown => "open", _ => "idle" };
    static string StatusOf(AgentWindow w) => $"{Status(w)} {Since(w)}".Trim();

    internal static string Since(AgentWindow w) => w.SinceUtc is { } t && DateTime.UtcNow - t is { TotalMinutes: >= 1 } d ? Sessions.Age(d) : "";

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

    /// The bar itself: its slab, a line along its foot as far as `part`, and `lead` over `under` on the slab.
    void Ground(DrawingContext dc, Look look, double hv, double ppd, SolidColorBrush slab, SolidColorBrush ink, string lead, string under, double part = 0, Color? edge = null, Action<double, double>? mark = null)
    {
        double w = ActualWidth, h = Tall;
        var ground = hv > 0 ? Look.B(Look.Over(look.Card.Color, Look.WithAlpha(look.Hover.Color, hv))) : look.Card;
        Bar.Draw(dc, new Rect(0, 0, w, h), ground, look.IsDark ? null : look.TilePen, () =>
        {
            if (part > 0 && edge is { } line)
            {
                var wide = (w - Slab) * Math.Min(1, part);
                dc.DrawRectangle(look.Core, null, new Rect(Slab, h - 4, w - Slab, 4));
                dc.DrawRectangle(Look.B(line), null, new Rect(Slab, h - 4, wide, 4));
            }
            dc.DrawRectangle(slab, null, new Rect(0, 0, Slab, h));
        });
        var pt = Kind switch { CardKind.Run => 10.5, CardKind.Quiet => 12.75, _ => Density switch { 0 => 18.75, 1 => 15.75, _ => 13.5 } };
        var t = Ink.Figure(lead, pt, ink, ppd);
        if (t.Width > Slab - 12) t = Ink.Figure(lead, Math.Max(9, Math.Floor(pt * (Slab - 12) / t.Width * 4) / 4), ink, ppd);
        if (under.Length == 0 || !Two) { dc.DrawText(t, new Point((Slab - t.Width) / 2, Math.Round((h - t.Height) / 2))); return; }
        var small = Ink.Line(under, SmallPt, true, ink, ppd);
        double both = t.Height + small.Height - 5, top = Math.Round((h - both) / 2) - 1;
        dc.DrawText(t, new Point((Slab - t.Width) / 2, top));
        var sx = (Slab - small.Width) / 2 + (mark != null ? 8 : 0);
        dc.DrawText(small, new Point(sx, top + t.Height - 5));
        mark?.Invoke(sx - 10, top + t.Height - 5 + small.Height / 2 + 0.5);
    }

    void DrawWindow(DrawingContext dc, Look look, double hv, double ppd)
    {
        var w = _p!.W!.Window;
        double right = ActualWidth - Pad;
        _stateDrawn = StateOf();
        if (Kind == CardKind.Quiet)
        {
            var busy = w.Status == AgentWindow.Busy;
            Ground(dc, look, hv, ppd, busy ? look.Tint(w.Cli, 0.2) : look.Trough2, busy ? look.Cli(w.Cli) : look.Muted, Since(w) is { Length: > 0 } s ? s : "–", "");
            var name = Ink.Line(NameOf(w), Name, true, busy ? look.Text : look.Soft, ppd, NameRoom);
            dc.DrawText(name, new Point(TextX, NameTop));
            var end = Ink.Line(QuietEnd, SmallPt, false, look.Muted, ppd);
            dc.DrawText(end, new Point(right - end.Width, NameTop + name.Baseline - end.Baseline));
            return;
        }
        var stopped = Kind == CardKind.Stopped;
        Ground(dc, look, hv, ppd, look.Alarm, look.OnAlarm, stopped ? "stopped" : Since(w) is { Length: > 0 } since ? since : "now", "");
        var title = Ink.Line(NameOf(w), Name, true, look.Text, ppd, NameRoom);
        dc.DrawText(title, new Point(TextX, NameTop));
        var why = stopped ? _stateDrawn!.StartsWith("stopped: ") ? _stateDrawn[9..] : _stateDrawn! : string.Join(" · ", new[] { "waiting for your answer", _text?.Account ?? "" }.Where(t => t.Length > 0));
        if (Two) dc.DrawText(Ink.Line(why, TextPt, false, look.Soft, ppd, Math.Max(20, right - TextX - (stopped ? EndW : 0))), new Point(TextX, NameTop + 20));
        else if (stopped) After(dc, look, title, hv, why, right - EndW + 12, ppd, _text?.Brief);
        else
        {
            var end = Ink.Line("waiting for you", SmallPt, false, look.Muted, ppd);
            dc.DrawText(end, new Point(right - end.Width, NameTop + title.Baseline - end.Baseline));
            After(dc, look, title, hv, _text?.Account ?? "", right - end.Width, ppd);
        }
    }

    /// A window and what it is doing; or one more of its commands, on one line.
    void DrawRun(DrawingContext dc, Look look, double hv, double ppd)
    {
        var (w, r) = (_p!.W!.Window, Run!);
        var window = Kind == CardKind.Window;
        var now = _ending?.AtUtc ?? DateTime.UtcNow;
        var right = ActualWidth - Pad;
        var mine = look.Cli(w.Cli);
        var full = window && _known && !r.Waiting;
        var slab = full ? mine : look.Tint(w.Cli, 0.2);
        var ink = full ? look.OnSlab : mine;
        // How far it is, by what it usually takes; not known for a command that never ended before.
        var part = _known && !r.Waiting && r.Estimate is > 0 and var e ? Math.Clamp((now - r.StartedUtc).TotalSeconds / e, 0.01, 1) : 0;
        var line = Late ? look.Lamp.Color : Look.Lerp(look.Core.Color, mine.Color, 0.62); // what is late is the one bright line
        var lead = !_known ? "–" : Clock.Ticker(now - r.StartedUtc);
        var under = !_known ? "" : r.Waiting ? "queued" : Workers ?? "";
        Action<double, double>? mark = null;
        if (_ending is { } end)
        {
            // It ends in front of the eye: the bar runs full and takes the colour of how it ended.
            var p = _tick.Value(Motion.Now);
            var c = end.Ok switch { true => look.Ok, false => look.Critical, _ => look.Muted };
            slab = Look.B(Look.Lerp(slab.Color, c.Color, p));
            ink = look.OnSlab;
            part = end.Ok == true ? part + (1 - part) * p : part;
            line = Look.Lerp(line, c.Color, p);
            under = Said().Text;
            mark = (x, y) => Mark(dc, end, ink, x, y);
        }
        if (!_known) dc.PushOpacity(look.IsDark ? 0.65 : 0.8);
        Ground(dc, look, hv, ppd, slab, ink, lead, under, part, line, mark);
        if (!window)
        {
            var (note1, _) = Note();
            var tail = Ink.Line(_ending != null ? Said().Text : note1.Length > 0 ? note1 : Last, SmallPt, false, look.Muted, ppd);
            var label = Ink.Line(r.Label, TextPt, false, look.Soft, ppd, Math.Max(20, right - tail.Width - 12 - TextX));
            var y = Math.Round((Tall - label.Height) / 2);
            dc.DrawText(label, new Point(TextX, y));
            dc.DrawText(tail, new Point(right - tail.Width, y + label.Baseline - tail.Baseline));
            if (!_known) dc.Pop();
            return;
        }

        var name = Ink.Line(NameOf(w), Name, true, look.Text, ppd, NameRoom);
        dc.DrawText(name, new Point(TextX, NameTop));
        var at = NameTop + name.Baseline;
        var (note, warn) = Note();
        _more = Rect.Empty;
        var x0 = right;
        if (!Two && Last is { Length: > 0 } last)
        {
            var t = Ink.Line(last, SmallPt, false, look.Soft, ppd);
            dc.DrawText(t, new Point(x0 - t.Width, at - t.Baseline));
            x0 -= t.Width + 10;
        }
        if (!Two && Late)
        {
            var t = Ink.Line("late", SmallPt, true, look.Warn, ppd);
            dc.DrawText(t, new Point(x0 - t.Width, at - t.Baseline));
            x0 -= t.Width + 10;
        }
        if (MoreText is { } others)
        {
            var chevron = Ink.Line(_p.Open ? "\uE70E" : "\uE70D", 6.5, false, look.Soft, ppd, icon: true);
            var more = Ink.Line(others, SmallPt, true, look.Text, ppd);
            dc.DrawText(chevron, new Point(x0 - chevron.Width, at - more.Baseline + (more.Height - chevron.Height) / 2 + 1));
            double wide = chevron.Width + 4 + more.Width, mx = x0 - wide;
            dc.DrawText(more, new Point(mx, at - more.Baseline));
            x0 = mx;
            _more = new Rect(mx - 8, 0, wide + 16, Two ? Tall * 0.56 : Tall);
        }
        var says = _text?.Account is not { } on ? r.Label : Two ? $"{r.Label} · {on}" : $"{on} · {r.Label}";
        if (!Two) After(dc, look, name, hv, note.Length > 0 && !warn ? $"{note} · {says}" : says, x0, ppd);
        if (Two)
        {
            var body = at + 19;
            var end2 = right;
            if (_ending == null && note.Length > 0)
            {
                var t = Ink.Line(note, SmallPt, warn, warn ? look.Warn : look.Muted, ppd);
                dc.DrawText(t, new Point(right - t.Width, body - t.Baseline));
                end2 -= t.Width + 12;
            }
            var label = Ink.Line(says, TextPt, false, look.Soft, ppd, Math.Max(20, end2 - TextX));
            dc.DrawText(label, new Point(TextX, body - label.Baseline));
        }
        if (!_known) dc.Pop();
    }

    /// What became of it: a tick, or a cross, that draws itself.
    void Mark(DrawingContext dc, AgentsPane.Ending end, SolidColorBrush c, double x, double y)
    {
        var p = _tick.Value(Motion.Now);
        var pen = new Pen(c, 1.9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        void Stroke(Point a, Point b, double part) { if (part > 0) dc.DrawLine(pen, a, a + (b - a) * Math.Min(1, part)); }
        if (end.Ok == null) { dc.DrawEllipse(c, null, new Point(x, y), 2.5, 2.5); return; }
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
        // Beside the name of a window at work its pin is always there to be found, quietly; and of any that is kept.
        if (_keep is { } k) (k.Opacity, k.IsHitTestVisible) = Kind == CardKind.Window || Kept != null ? ((Kept != null ? 0.9 : 0.4) is var o ? o + (1 - o) * hv : 1, true) : (hv, hv > 0.4);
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
