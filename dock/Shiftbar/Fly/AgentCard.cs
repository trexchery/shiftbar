using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

internal enum CardKind { Stopped, Waiting, Window, Run, Quiet }

/// One bar of the agents' side: a window with what it is doing, a command of an opened window, or a window stopped at a
/// limit, waiting for its person or running nothing. First, on a slab in its app's colour, how long; then whose it is and what it
/// does, and along its foot how far the work is. A click brings the window up; "3 more" opens the rest of what it runs.
internal sealed class AgentCard : PaneItem
{
    public event Action<LiveSession>? TerminalClicked, ContinueClicked, KeepClicked;
    public event Action<AgentWindow>? Clicked;
    public event Action<AgentCard>? MoreClicked;

    const double Pad = 14, NamePt = 10.5, TextPt = 9.75, SmallPt = 9;
    /// The short name in its own narrow column, then the name.
    /// The middle of the gap between the slab and the name.
    internal const double BarHeight = Measures.Bar, Slab = Measures.Slab, Gutter = Slab + 7;
    const double TagX = Slab + Pad, TextX = TagX + 23;
    AgentsPane.Piece? _p;
    WindowText? _text;
    bool _known = true, _down;
    Pill? _continue, _keep;
    Tween _hover, _tick;
    readonly object _hoverOwner = new(), _tickOwner = new();
    AgentsPane.Ending? _ending;
    string? _stateDrawn;
    Rect _more = Rect.Empty;

    public AgentCard() => Background = Brushes.Transparent;

    /// Whether anyone is looking: only then does an ending play out.
    public bool Live { get => _live; set { if (_live == value) return; _live = value; if (_p != null) Flow(); } }
    bool _live;

    public CardKind Kind => _p!.Kind!.Value;
    /// It only heads its commands, which all stand under it, each with its own time.
    internal bool HeadsAll => _p is { Kind: CardKind.Window, Open: true };
    public WindowRuns? Window => _p?.W;
    /// Of a window: the command it is told by.
    public Run? Run => _p?.Run;
    internal int More => _p!.More;
    internal AgentsPane.Ending? Ended => _ending;
    internal Pill? ContinueButton => _continue;
    internal Pill? KeepButton => _keep;
    internal string? Kept => _text?.Kept;
    internal string Name_ => NameOf(_p!.W!.Window);
    internal string State => StateOf();
    internal string? Workers => _p!.Workers > 0 ? _p.Workers == 1 ? "1 worker" : $"{_p.Workers} workers" : null;
    internal string Says => Said().Text;
    internal bool Late => !HeadsAll && _known && _ending == null && Run?.Overdue(DateTime.UtcNow) == true;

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
        Margin = new Thickness(0, 0, 0, Gap);
        Buttons(w);
        Flow();
        Cursor = w.Window.Pid > 0 ? Cursors.Hand : null;
        InvalidateVisual();
    }

    /// The tick draws itself; a line whose last command this was then fades and folds up, so that what is under it is there
    /// when it is gone.
    void PlayEnding()
    {
        _tick.Set(1, 420, Motion.Settle, Motion.Now);
        _leave = new Tween(1);
        var drawn = false;
        _leave.Set(0, Motion.Normal, Motion.Settle, Motion.Now, delay: AgentsPane.Farewell.TotalMilliseconds - Motion.Normal);
        Frames.Run(_tickOwner, now =>
        {
            if (_ending == null) return false;
            if (!drawn) { drawn = _tick.Done(now); InvalidateVisual(); } // up to its last frame, and not again while it stands
            if (!_p!.Leaves) return !drawn;
            var left = _leave.Value(now);
            Opacity = Math.Clamp(left * 1.6 - 0.6, 0, 1);
            if (left < 1) { ClipToBounds = true; Height = Tall * left; Margin = new Thickness(0, 0, 0, Gap * left); }
            return !_leave.Done(now);
        });
    }

    Tween _leave;
    /// Its workers are on their way home: it goes once the last of them is there, after `ms`.
    internal void LeaveAfter(double ms) { _leave = new Tween(1); _leave.Set(0, Motion.Normal, Motion.Settle, Motion.Now, delay: ms); }

    Stream? _stream;
    internal Stream? Stream => _stream;

    /// On its way to the other computer, or its results on their way back.
    bool Away => !HeadsAll && _p is { Where.Length: > 0 } && _known && _ending == null && Run is { } r && (r.Going || r.Returning);

    /// Its project runs along its foot; only while it is on the way, and someone looks.
    void Flow()
    {
        if (!Away) { if (_stream != null) { _stream.Show(1, Look.Current.Core, false, on: false); Children.Remove(_stream); _stream = null; } return; }
        if (_stream == null) _stream = new();
        if (!Children.Contains(_stream)) Children.Add(_stream); // its buttons were made anew
        SetLeft(_stream, Slab);
        SetTop(_stream, Tall - 4);
        _stream.Show(Width - Slab, Look.Current.Cli(_p!.W!.Window.Cli), Run!.Returning, _live);
    }

    (CardKind, string?, string, WindowText?)? _buttons;

    /// Its buttons; the same ones as long as they would be the same, whatever else changes: one being pressed stays.
    void Buttons(WindowRuns w)
    {
        var now = (Kind, w.Claude?.SessionId, NameOf(w.Window), _text);
        if (_buttons == now) { Place(w); return; }
        _buttons = now;
        Children.Clear();
        _continue = _keep = null;
        if (Kind == CardKind.Run) return;
        if (Kind == CardKind.Stopped && w.Claude != null && _text?.ContinueLabel is { } go)
        {
            go = "Continue";
            _continue = new Pill(go, PillStyle.Primary, pt: 9, semibold: true, height: 24);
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
        var x = TextX + Math.Min(NameRoom, Math.Ceiling(Ink.Width(NameOf(w.Window), NamePt, true))) + 4;
        var top = NameTop + (Ink.Line("X", NamePt, true, Brushes.Black, 1).Height - 24) / 2;
        if (_keep is not { } pin) return;
        SetLeft(pin, x);
        SetTop(pin, top);
    }

    void Tell(Action<LiveSession>? what) { if (_p?.W?.Claude is { } s) what?.Invoke(s); }

    /// Every window's bar is as tall as the next one, whatever it does; a further command of one is a little less.
    double Tall => Kind == CardKind.Run ? 28 : BarHeight;
    const double Gap = Measures.Gap;
    double NameTop => Math.Round((Tall - Ink.Line("X", NamePt, true, Brushes.Black, 1).Height) / 2);
    string? MoreText => _p is { More: > 0 } p ? p.Open ? "" : $"+{p.More}" : null;
    double MoreW => MoreText is { } m ? Math.Ceiling(Ink.Width(m, SmallPt, true)) + 14 : 0;

    /// What stands at the end of the bar, small: how it is out of the ordinary, or how long it usually takes.
    (string Text, bool Warn) Note()
    {
        if (_p?.Run is not { } r || !_known || _ending != null) return ("", false);
        if (Late) return ("late", true);
        if (Away) return ("", false); // the word at its end
        if (r.Phase is { } step) return (char.ToLower(step[0]) + step[1..], false);
        if (r.Waiting) return ("", false); // its slab, or the word at its end, says so
        return ("", false);
    }

    /// Where its work is between the computers; shorter where the window's whole name would not stand beside it.
    string Journey
    {
        get
        {
            var r = Run!;
            string[] says = r.Returning ? ["bringing results back", "coming back"] : r.Phase == "Sending" ? ["sending to " + _p!.Where, "to " + _p.Where, "sending"] : ["setting up"];
            var room = Width - Pad - TextX - 12 - ButtonsW - (MoreW > 0 ? MoreW + 10 : 0) - Ink.Width(NameOf(_p!.W!.Window), NamePt, true);
            return says.FirstOrDefault(s => Kind == CardKind.Run || Ink.Width(s, SmallPt) <= room) ?? says[^1];
        }
    }

    /// The word at the end of a bar of one line: how it ended, that it is queued, or its workers. "late" stands before them.
    internal string Last => _ending != null ? Said().Text : !_known ? "" : Away ? Journey : !HeadsAll && _p?.Run?.Waiting == true ? "queued" : Workers ?? "";
    double LateW => Late ? Ink.Width("late", SmallPt, true) + 10 : 0;

    /// On a bar of one line, more of it after its name and its buttons, as far as there is room; the pointer's button goes over it.
    void After(DrawingContext dc, Look look, FormattedText name, double hv, string text, double end, double ppd, string? brief = null)
    {
        double from = TextX + name.Width + (_text?.KeepTip != null ? 34 : 14), room = end - 14 - from, free = 1;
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
            if (Kind == CardKind.Waiting) return Ink.Width("waiting for you", SmallPt) + 12;
            var one = LastW + LateW + (MoreW > 0 ? MoreW + 10 : 0);
            return one > 0 ? one + 12 : 0;
        }
    }

    /// What the name may take: what is at the bar's end and its pin come after it.
    internal double NameRoom => Math.Max(40, Width - Pad - TextX - EndW - ButtonsW);
    /// Its pin, after the name.
    internal double ButtonsW => _p?.W?.Claude != null && _text?.KeepTip != null ? 28 : 0;
    /// Beside "+3" the workers take as much room on every bar, so that all of those stand under each other.
    double LastW => Last.Length == 0 ? 0 : MoreW > 0 && Last == Workers ? Math.Max(Ink.Width(Last, SmallPt), Ink.Width("88 workers", SmallPt)) : Ink.Width(Last, SmallPt);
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

    // ---- To a screen reader ----

    /// The window and what it is doing; a press brings it up, and "+3" unfolds the rest of what it runs.
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Told(this)
    {
        Type = System.Windows.Automation.Peers.AutomationControlType.Button,
        Says = Aloud,
        Click = () => _p?.W?.Window.Pid > 0 ? Press : null,
        Fold = () => _p is { More: > 0 } p ? (p.Open, PressMore) : null,
    };

    string Aloud()
    {
        if (_p?.W is not { Window: var w }) return "";
        var account = _text?.Account;
        var who = Spoken.Join(NameOf(w), w.Tag, ProviderCli.Title(w.Cli));
        if (Kind == CardKind.Stopped) return Spoken.Join(who, "stopped", StateOf() is var s && s.StartsWith("stopped: ") ? s[9..] : StateOf(), _text?.Brief == null ? account : "");
        if (Kind == CardKind.Waiting) return Spoken.Join(who, "waiting for your answer", Since(w), account);
        if (Kind == CardKind.Quiet) return Spoken.Join(who, Status(w), Since(w), account);
        if (HeadsAll) return Spoken.Join(who, _known ? "" : "computer not reachable", Workers, $"{_p.More + 1} commands", account);
        var r = Run!;
        var ran = _known ? Clock.Ticker((_ending?.AtUtc ?? DateTime.UtcNow) - r.StartedUtc) : "computer not reachable";
        var more = _p.More > 0 ? _p.More == 1 ? "1 more command" : $"{_p.More} more commands" : "";
        // How it ended, where it is on its way, that it is queued or late, and its workers.
        return Spoken.Join(who, r.Label, ran, _ending != null || r.Phase != null ? Said().Text : Away ? Journey : r.Waiting && _known ? "queued" : "", Late ? "late" : "", Workers, more, account);
    }

    // ---- Picture ----

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_p is null || ActualHeight < 2) return; // folded up
        var look = Look.Current;
        double ppd = Ppd, hv = _hover.Value(Motion.Now);
        Ink.Seen(Seen, () =>
        {
            if (Kind is CardKind.Window or CardKind.Run) DrawRun(dc, look, hv, ppd);
            else DrawWindow(dc, look, hv, ppd);
        });
    }

    /// The bar itself: its slab, a line along its foot as far as `part`, and `lead` on the slab.
    void Ground(DrawingContext dc, Look look, double hv, double ppd, SolidColorBrush slab, SolidColorBrush ink, string lead, double part = 0, Color? edge = null)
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
        var pt = Kind switch { CardKind.Run => 10.5, _ => 13 };
        var t = Ink.Figure(lead, pt, ink, ppd);
        if (t.Width > Slab - 12) t = Ink.Figure(lead, Math.Max(9, Math.Floor(pt * (Slab - 12) / t.Width * 4) / 4), ink, ppd);
        dc.DrawText(t, new Point((Slab - t.Width) / 2, Math.Round((h - t.Height) / 2)));
    }

    void DrawWindow(DrawingContext dc, Look look, double hv, double ppd)
    {
        var w = _p!.W!.Window;
        double right = ActualWidth - Pad;
        _stateDrawn = StateOf();
        if (Kind == CardKind.Quiet)
        {
            var busy = w.Status == AgentWindow.Busy;
            Ground(dc, look, hv, ppd, busy ? look.Tint(w.Cli, 0.2) : look.Trough2, busy ? look.Cli(w.Cli) : look.Muted, Since(w) is { Length: > 0 } s ? s : "–");
            var name = Ink.Line(NameOf(w), NamePt, true, busy ? look.Text : look.Soft, ppd, NameRoom);
            dc.DrawText(name, new Point(TextX, NameTop));
            Tag(dc, look, w, NameTop + name.Baseline, ppd);
            var end = Ink.Line(QuietEnd, SmallPt, false, look.Muted, ppd);
            dc.DrawText(end, new Point(right - end.Width, NameTop + name.Baseline - end.Baseline));
            return;
        }
        var stopped = Kind == CardKind.Stopped;
        Ground(dc, look, hv, ppd, look.Alarm, look.OnAlarm, stopped ? "stopped" : Since(w) is { Length: > 0 } since ? since : "now");
        var title = Ink.Line(NameOf(w), NamePt, true, look.Text, ppd, NameRoom);
        dc.DrawText(title, new Point(TextX, NameTop));
        Tag(dc, look, w, NameTop + title.Baseline, ppd);
        var why = stopped ? _stateDrawn!.StartsWith("stopped: ") ? _stateDrawn[9..] : _stateDrawn! : string.Join(" · ", new[] { "waiting for your answer", _text?.Account ?? "" }.Where(t => t.Length > 0));
        if (stopped) After(dc, look, title, hv, why, right - EndW + 12, ppd, _text?.Brief);
        else
        {
            var end = Ink.Line("waiting for you", SmallPt, false, look.Muted, ppd);
            dc.DrawText(end, new Point(right - end.Width, NameTop + title.Baseline - end.Baseline));
            After(dc, look, title, hv, _text?.Account ?? "", right - end.Width, ppd);
        }
    }

    static void Tag(DrawingContext dc, Look look, AgentWindow w, double baseline, double ppd)
    {
        if (w.Tag is not { } tag) return;
        var t = Ink.Line(tag, 10, true, look.Muted, ppd);
        dc.DrawText(t, new Point(TagX, baseline - t.Baseline));
    }

    /// A window and what it is doing; or one more of its commands, on one line.
    void DrawRun(DrawingContext dc, Look look, double hv, double ppd)
    {
        var (w, r) = (_p!.W!.Window, Run!);
        var window = Kind == CardKind.Window;
        var now = _ending?.AtUtc ?? DateTime.UtcNow;
        var right = ActualWidth - Pad;
        var mine = look.Cli(w.Cli);
        var full = window && _known && !r.Waiting && !(Away && r.Going);
        var slab = full ? mine : look.Tint(w.Cli, 0.2);
        var ink = full ? look.OnSlab : mine;
        // How far it is, by what it usually takes; not known for a command that never ended before.
        var part = !HeadsAll && _known && !r.Waiting && !Away && r.Estimate is > 0 and var e ? Math.Clamp((now - r.StartedUtc).TotalSeconds / e, 0.01, 1) : 0;
        var line = Late ? look.Lamp.Color : Look.Lerp(look.Core.Color, mine.Color, 0.62); // what is late is the one bright line
        var lead = HeadsAll ? "" : !_known ? "–" : Clock.Ticker(now - r.StartedUtc);
        if (_ending is { } end)
        {
            // It ends in front of the eye: the bar runs full and takes the colour of how it ended.
            var p = _tick.Value(Motion.Now);
            var c = end.Ok switch { true => look.Ok, false => look.Critical, _ => look.Muted };
            slab = Look.B(Look.Lerp(slab.Color, c.Color, p));
            ink = look.OnSlab;
            part = end.Ok == true ? part + (1 - part) * p : part;
            line = Look.Lerp(line, c.Color, p);
        }
        if (!_known) dc.PushOpacity(look.IsDark ? 0.65 : 0.8);
        Ground(dc, look, hv, ppd, slab, ink, lead, part, line);
        if (!window)
        {
            var (note1, warn1) = Note();
            var tail = Ink.Line(_ending != null ? Said().Text : note1.Length > 0 ? note1 : Last, SmallPt, false, warn1 ? look.Warn : look.Muted, ppd);
            var label = Ink.Line(r.Label, TextPt, false, look.Soft, ppd, Math.Max(20, right - tail.Width - 12 - TextX));
            var y = Math.Round((Tall - label.Height) / 2);
            dc.DrawText(label, new Point(TextX, y));
            dc.DrawText(tail, new Point(right - tail.Width, y + label.Baseline - tail.Baseline));
            if (!_known) dc.Pop();
            return;
        }

        var name = Ink.Line(NameOf(w), NamePt, true, look.Text, ppd, NameRoom);
        dc.DrawText(name, new Point(TextX, NameTop));
        Tag(dc, look, w, NameTop + name.Baseline, ppd);
        var at = NameTop + name.Baseline;
        var (note, warn) = Note();
        _more = Rect.Empty;
        var x0 = right;
        if (Last is { Length: > 0 } last)
        {
            var t = Ink.Line(last, SmallPt, false, Away ? mine : look.Soft, ppd);
            dc.DrawText(t, new Point(x0 - t.Width, at - t.Baseline));
            x0 -= Math.Max(t.Width, LastW) + 10;
            if (_ending is { } over)
            {
                var c = over.Ok switch { true => look.Ok, false => look.Critical, _ => look.Muted };
                Mark(dc, over, c, x0 - 1, Tall / 2);
                x0 -= 16;
            }
        }
        if (Late)
        {
            var t = Ink.Line("late", SmallPt, true, look.Warn, ppd);
            dc.DrawText(t, new Point(x0 - t.Width, at - t.Baseline));
            x0 -= t.Width + 10;
        }
        if (MoreText is { } others)
        {
            var chevron = Ink.Line(_p.Open ? "\uE70E" : "\uE70D", 6.5, false, look.Soft, ppd, icon: true);
            var more = Ink.Line(others, SmallPt, true, look.Text, ppd);
            dc.DrawText(chevron, new Point(x0 - chevron.Width, HeadsAll ? Math.Round((Tall - chevron.Height) / 2) : at - more.Baseline + (more.Height - chevron.Height) / 2 + 1));
            double wide = chevron.Width + 4 + more.Width, mx = x0 - wide;
            dc.DrawText(more, new Point(mx, at - more.Baseline));
            x0 = mx;
            _more = new Rect(mx - 8, 0, wide + 16, Tall);
        }
        var says = HeadsAll ? _text?.Account ?? "" : _text?.Account is not { } on ? r.Label : $"{on} · {r.Label}";
        After(dc, look, name, hv, !HeadsAll && note.Length > 0 && !warn ? $"{note} · {says}" : says, x0, ppd);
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

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        base.OnMouseRightButtonUp(e);
        if (MenuOf() is { } menu) Flyout.ShowMenu(this, menu, e.GetPosition(this));
    }

    /// What else can be done with a Claude window: a click right on it.
    internal System.Windows.Forms.ContextMenuStrip? MenuOf()
    {
        if (_p?.W?.Claude == null || Kind == CardKind.Run) return null;
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("New terminal in this folder", null, (_, _) => Tell(TerminalClicked));
        if (_text?.KeepTip is { } keep) menu.Items.Add(keep, null, (_, _) => Tell(KeepClicked));
        return menu;
    }

    internal void PressMore() => MoreClicked?.Invoke(this);
    internal void Press() { if (_p?.W is { Window.Pid: > 0 } w) Clicked?.Invoke(w.Window); }
}
