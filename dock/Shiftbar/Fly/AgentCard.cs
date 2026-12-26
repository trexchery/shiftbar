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

    const double Pad = 14, Radius = Look.Corner;
    readonly bool _slim;
    /// How long and how much stand first, in a column of their own; what it is about, at `TextX`, beside them.
    readonly double NamePt, TextPt, ClockPt, TextX;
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
        (NamePt, TextPt, ClockPt, TextX) = slim ? (10, 9, 11.25, 86) : (10.5, 9.4, 12.5, 96);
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

    (CardKind, string?, string, WindowText?, int)? _buttons;

    /// Its buttons; the same ones as long as they would be the same, whatever else changes: one being pressed stays.
    void Buttons(WindowRuns w)
    {
        var now = (Kind, w.Claude?.SessionId, NameOf(w.Window), _text, _p!.More);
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
        // Right after its name; of a stopped one, beside its button.
        var x = Kind == CardKind.Stopped ? edge - 50 : TextX + Math.Min(NameRoom, Math.Ceiling(Ink.Width(NameOf(w.Window), Kind == CardKind.Quiet ? TextPt : NamePt, Kind != CardKind.Quiet))) + MoreW + 4;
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
    /// What the name may take: "+3 more", its two buttons, "late" and its account come after it.
    double NameRoom => Width - Pad - TextX - (Kind == CardKind.Quiet && _text?.Account == null ? 56 : 110) - (MoreText is { } m ? Ink.Width(m, TextPt) : 0);
    string? MoreText => _p is { More: > 0 } p ? $"+{p.More} more" : null;
    /// How much "+3 more" and its chevron take, right after the name.
    double MoreW => MoreText is { } m ? Math.Ceiling(Ink.Width(m, TextPt)) + 26 : 0;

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
        var state = StatusOf(_p!.W!.Window);
        return _text?.Account is { } a ? $"{state} · {a}" : state;
    }

    static string StatusOf(AgentWindow w) =>
        $"{w.Status switch { AgentWindow.Busy => "working", AgentWindow.Waiting => "waiting for you", AgentWindow.Unknown => "open", _ => "idle" }} {Since(w)}".Trim();

    static string Since(AgentWindow w) => w.SinceUtc is { } t && DateTime.UtcNow - t is { TotalMinutes: >= 1 } d ? Sessions.Age(d) : "";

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
        var (window, room) = (_p.W.Window, right - TextX - (Kept != null ? PinW : 0));
        if (Kind == CardKind.Stopped)
        {
            if (_continue != null) room = GetLeft(_continue) - 10 - TextX;
            var top1 = _slim ? 4 : 9;
            var stopped = Ink.Line(NameOf(window), NamePt, true, name, ppd, room - (Kept != null ? PinW : 0));
            dc.DrawText(stopped, new Point(TextX, top1));
            if (Kept != null) Pinned(dc, look, TextX + stopped.Width, top1 + stopped.Baseline, ppd);
            // Its first word says how it stands, the rest why.
            var (word, why) = _stateDrawn.Split(": ", 2) is [var a, var b] && Ink.Width(a, TextPt, true) < TextX - Pad - 6 ? (a, b) : ("stopped", _stateDrawn);
            var lead = Ink.Line(word, TextPt, true, look.Warn, ppd);
            dc.DrawText(lead, new Point(Pad, top1 + stopped.Baseline - lead.Baseline));
            dc.DrawText(Ink.Line(why, TextPt, false, look.Soft, ppd, room), new Point(TextX, _slim ? 22 : 30));
            return;
        }
        var title = Ink.Line(NameOf(window), quiet ? TextPt : NamePt, !quiet, name, ppd, NameRoom);
        var top = Math.Round((h - title.Height) / 2);
        var baseline = top + title.Baseline;
        // One that rests steps back whole.
        dc.PushOpacity(quiet && window.Status != AgentWindow.Busy ? look.IsDark ? 0.75 : 0.85 : 1);
        dc.DrawText(title, new Point(TextX, top));
        dc.Pop();
        if (Kept != null) Pinned(dc, look, TextX + title.Width, baseline, ppd);
        // How long first, as of a window at work.
        var state = quiet ? StatusOf(window) : Since(window) is { Length: > 0 } since ? since : "waiting";
        var first = Ink.Line(state, quiet ? TextPt : NamePt, !quiet, quiet ? window.Status == AgentWindow.Busy ? look.Soft : look.Muted : look.Warn, ppd, TextX - Pad - 4);
        dc.DrawText(first, new Point(Pad, baseline - first.Baseline));
        var also = string.Join(" · ", new[] { quiet || state == "waiting" ? "" : "waiting for you", _text?.Account ?? "" }.Where(t => t.Length > 0));
        if (also.Length == 0) return;
        dc.PushOpacity(_terminal != null ? 1 - hv : 1); // the buttons take its place under the pointer
        var x = TextX + title.Width + (Kept != null ? PinW : 0) + 12;
        var more = Ink.Line(also, TextPt, false, quiet ? look.Muted : look.Soft, ppd, Math.Max(1, right - x));
        dc.DrawText(more, new Point(x, baseline - more.Baseline));
        dc.Pop();
    }

    const double PinW = 17;

    /// The small pin after the name of a window that stays on its account.
    static void Pinned(DrawingContext dc, Look look, double x, double baseline, double ppd)
    {
        var pin = Ink.Line(Ui.PinFilled, 7.5, false, look.Soft, ppd, icon: true);
        dc.DrawText(pin, new Point(x + 5, Math.Round(baseline - pin.Height + 1)));
    }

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

        // First how long, and under it with how many workers; then whose it is, and under that what it does.
        var first = window ? Ink.Line(NameOf(w), NamePt, true, look.Cli(w.Cli), ppd, NameRoom) : null;
        var body = Ink.Line("X", TextPt, false, look.Soft, ppd);
        var one = window ? NameY + first!.Baseline : Math.Round((h - body.Height) / 2) + body.Baseline;
        var two = window ? (_slim ? 25 : 31) + body.Baseline : one;
        var clock = Ink.Line(_known ? Clock.Ticker(now - r.StartedUtc) : "–", window ? ClockPt : TextPt, window, late ? look.Warn : bright ? look.Text : look.Muted, ppd);
        var (said, bad) = Said();
        if (window || _ending == null) dc.DrawText(clock, new Point(Pad, one - clock.Baseline));
        if (_ending is { } end)
        {
            Mark(dc, look, end, shape, two - body.Baseline + body.Height / 2 + 0.5, ppd);
            dc.DrawText(Ink.Line(said, TextPt, bad, bad ? look.Critical : look.Soft, ppd), new Point(Pad + 17, two - body.Baseline));
        }
        else if (window && _known && (r.Waiting ? "waiting" : Workers) is { } under)
        {
            var number = Ink.Line(r.Waiting ? "" : under[..under.IndexOf(' ')], TextPt, true, look.Text, ppd);
            dc.DrawText(number, new Point(Pad, two - number.Baseline));
            dc.DrawText(Ink.Line(r.Waiting ? under : under[under.IndexOf(' ')..], TextPt, false, r.Waiting ? look.Muted : look.Soft, ppd), new Point(Pad + number.Width, two - body.Baseline));
        }

        if (window)
        {
            dc.DrawText(first, new Point(TextX, one - first!.Baseline));
            _more = Rect.Empty;
            if (MoreText is { } others)
            {
                var more = Ink.Line(others, TextPt, false, look.Soft, ppd);
                var chevron = Ink.Line(_p.Open ? "\uE70E" : "\uE70D", 6.5, false, look.Soft, ppd, icon: true);
                var x = TextX + first.Width + 12;
                dc.DrawText(more, new Point(x, one - more.Baseline));
                dc.DrawText(chevron, new Point(x + more.Width + 4, one - more.Baseline + (more.Height - chevron.Height) / 2 + 1));
                _more = new Rect(x - 7, 0, more.Width + chevron.Width + 18, h / 2);
            }
            var after = (_keep != null ? GetLeft(_keep) + 28 : TextX + first.Width + 12 + MoreW) + (hv > 0 && _terminal != null ? 26 : 0);
            void Say(string text, SolidColorBrush c)
            {
                if (right - after < 30) return;
                var t = Ink.Line(text, TextPt, false, c, ppd, right - after);
                dc.DrawText(t, new Point(after, one - t.Baseline));
                after += t.Width + 12;
            }
            if (late) Say("late", look.Warn);
            if (_ending == null && _known && r.Phase is { } step) Say(char.ToLower(step[0]) + step[1..], look.Soft); // a step on its way
            if (_text?.Account is { } on) Say(on, look.Muted);
        }

        // What it does; what else there is to say of it comes right after.
        var tail = right;
        // Of one of the others: how it stands, or how many workers it has.
        var aside = window || _ending != null || !_known ? "" : r.Phase ?? Workers ?? (r.Waiting ? said : "");
        var note = aside.Length > 0 ? Ink.Line(aside, TextPt, false, look.Muted, ppd) : null;
        if (note != null) tail -= note.Width + 12;
        var label = Ink.Line(r.Label, TextPt, false, bright ? look.Soft : look.Muted, ppd, Math.Max(20, tail - TextX));
        dc.DrawText(label, new Point(TextX, two - label.Baseline));
        if (note != null) dc.DrawText(note, new Point(TextX + label.Width + 12, two - note.Baseline));
        dc.Pop();
    }

    /// What became of it: a tick that draws itself while its colour passes over the line once.
    void Mark(DrawingContext dc, Look look, AgentsPane.Ending end, Geometry shape, double y, double ppd)
    {
        var p = _tick.Value(Motion.Now);
        var c = end.Ok switch { true => look.Ok, false => look.Critical, _ => look.Muted };
        if (end.Ok != null && p < 1) dc.DrawGeometry(Look.Fade(c, 0.16 * (1 - p)), null, shape);
        const double x = Pad + 6;
        var pen = new Pen(c, 1.9) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        if (end.Ok == null) { dc.DrawEllipse(c, null, new Point(x, y), 3, 3); return; }
        dc.DrawEllipse(Look.Fade(c, 0.16), null, new Point(x, y), 7.5 * p, 7.5 * p);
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
