using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// What every agent is doing: the computers' load, what needs the person, then one card per command under the computer it
/// runs on, and last, in plain lines, the windows running nothing. A command is the loudest thing here; its window comes
/// second, in its CLI's colour. Each piece is kept from one picture to the next: it changes in place, glides and fades in.
internal sealed class AgentsPane : StackPanel
{
    public const double BaseWidth = 462, CompactWidth = 420;
    public event Action<LiveSession>? TerminalClicked, ContinueClicked, KeepClicked;
    public event Action<AgentWindow>? WindowClicked;

    readonly StackPanel _items = new();
    readonly Grid _machines = new() { Margin = new Thickness(0, 0, 0, 2) };
    readonly TextBlock _empty;
    readonly Dictionary<string, PaneItem> _kept = [];
    List<string> _order = [];

    public AgentsPane()
    {
        Width = BaseWidth;
        Margin = new Thickness(12, 0, 12, 8);
        HorizontalAlignment = HorizontalAlignment.Left;
        _empty = new TextBlock { Text = "No agent is open.", FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8.5), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 10, 20, 12) };
        Children.Add(_first);
        Children.Add(_strip);
        Children.Add(_machines);
        Children.Add(_items);
        Children.Add(_empty);
    }

    bool _compact;
    /// Compact: the windows that need their owner, over everything else.
    readonly StackPanel _first = new();
    readonly AccountStrip _strip = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8) };
    internal AccountStrip Strip => _strip;

    /// The dense view: the accounts in use as one line each, the computers as another, and the runs as rows of one card.
    public bool Compact
    {
        get => _compact;
        set
        {
            if (_compact == value) return;
            _compact = value;
            Width = value ? CompactWidth : BaseWidth;
            _strip.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            _machines.Children.Clear();
            foreach (var i in _kept.Values) Frames.Stop(i.Shift);
            _items.Children.Clear();
            _first.Children.Clear();
            _first.Margin = default;
            _kept.Clear();
            _order = [];
        }
    }

    internal IEnumerable<AgentCard> Cards => _first.Children.OfType<AgentCard>().Concat(_items.Children.OfType<AgentCard>());
    internal IEnumerable<string> Headings => _items.Children.OfType<PaneHeading>().Select(h => h.Said);
    internal IEnumerable<MachineCard> MachineCards => _machines.Children.OfType<MachineCard>();

    static string Key(AgentWindow w) => $"{w.Cli}:{(w.Session.Length > 0 ? w.Session : w.Pid > 0 ? w.Pid.ToString() : w.Folder)}:{w.Pid}";

    /// The other computers first, this one last, whatever each is doing: a place on screen never moves.
    static IEnumerable<Machine> Places(RunsView v) => v.Machines.OrderBy(m => m.Id == LocalMachine.Id);

    /// A run that has just ended keeps its card for a moment, ticked off, so that the eye sees what became of it.
    internal sealed record Ending(WindowRuns W, Run Run, bool? Ok, DateTime AtUtc);
    internal static readonly TimeSpan Farewell = TimeSpan.FromSeconds(3);
    internal TimeSpan Stay = Farewell;
    readonly Dictionary<string, Ending> _endings = [];
    internal IReadOnlyDictionary<string, Ending> Endings => _endings;
    System.Windows.Threading.DispatcherTimer? _leaving;
    (RunsView V, Func<LiveSession, WindowText> TextOf)? _shown;

    static string Key(WindowRuns w, Run r) => "r" + Key(w.Window) + r.Id;

    /// Notes the runs that were here and are gone, and forgets those whose moment is over.
    void Part(RunsView v, bool animate)
    {
        var now = DateTime.UtcNow;
        var live = v.Windows.SelectMany(w => w.Runs).Select(r => r.Id).ToHashSet();
        foreach (var k in _endings.Where(e => !animate || live.Contains(e.Value.Run.Id) || now - e.Value.AtUtc >= Stay).Select(e => e.Key).ToList()) _endings.Remove(k);
        if (animate)
            foreach (var (key, item) in _kept)
                // One that never got its turn was called off, and of a computer that went quiet nobody knows.
                if (item is AgentCard { Kind: CardKind.Run, Ended: null, Run: { Waiting: false } r, Window: { } w } && !live.Contains(r.Id) && v.Machines.Any(m => m.Id == r.Machine && m.Up))
                    _endings[key] = new(w, r, v.Ended.TryGetValue(r.Id, out var ok) ? ok : null, now);
        if (_endings.Count == 0) { _leaving?.Stop(); return; }
        if (_leaving == null)
        {
            _leaving = new(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            _leaving.Tick += (_, _) =>
            {
                if (_shown is not { } s || _endings.Values.All(e => DateTime.UtcNow - e.AtUtc < Stay)) return;
                Update(s.V, s.TextOf, _live);
            };
        }
        _leaving.Start();
    }

    /// What is shown, top to bottom.
    static IEnumerable<(string Key, CardKind? Kind, WindowRuns? W, Run? Run, string Heading, int Count)> Plan(RunsView v, IReadOnlyDictionary<string, Ending> endings)
    {
        var now = DateTime.UtcNow;
        static bool Stopped(WindowRuns w) => w.Claude?.AtLimit == true;
        foreach (var w in v.Windows.Where(Stopped)) yield return ("w" + Key(w.Window), CardKind.Stopped, w, null, "", 0);
        foreach (var w in v.Windows.Where(w => !Stopped(w) && w.Window.Status == AgentWindow.Waiting)) yield return ("w" + Key(w.Window), CardKind.Waiting, w, null, "", 0);
        var runs = v.Windows.SelectMany(w => w.Runs.Select(r => (W: w, Run: r))).Concat(endings.Values.Select(e => (e.W, e.Run))).ToList();
        var ended = endings.Values.Select(e => e.Run).ToHashSet<Run>(ReferenceEqualityComparer.Instance);
        bool Late(Run r) => r.Overdue(now); // also of a computer out of reach: its runs keep their places
        var home = v.Machines.FirstOrDefault(m => m.Id == LocalMachine.Id) ?? v.Machines.FirstOrDefault();
        foreach (var m in Places(v))
        {
            // Those gone long first, those waiting their turn last, and the rest as they started: a place, once taken, holds.
            var here = runs.Where(x => x.Run.Machine == m.Id || m == home && x.Run.Machine != Run.Unplaced && v.Machines.All(o => o.Id != x.Run.Machine))
                .OrderByDescending(x => Late(x.Run)).ThenBy(x => x.Run.Waiting).ThenBy(x => x.Run.StartedUtc).ToList();
            if (here.Count > 0 && v.Machines.Count > 1) yield return ("m" + m.Id, null, null, null, m.Up ? m.Name : m.Name + " · not reachable", here.Count(x => !ended.Contains(x.Run)));
            foreach (var x in here) yield return (Key(x.W, x.Run), CardKind.Run, x.W, x.Run, "", 0);
        }
        // On no computer yet: they come after what runs, so that nothing above moves as they come and go.
        var next = runs.Where(x => x.Run.Machine == Run.Unplaced).OrderBy(x => x.Run.StartedUtc).ToList();
        if (next.Count > 0) yield return ("next", null, null, null, "Up next", next.Count);
        foreach (var x in next) yield return (Key(x.W, x.Run), CardKind.Run, x.W, x.Run, "", 0);
        var rest = v.Windows.Where(w => w.Runs.Count == 0 && !Stopped(w) && w.Window.Status != AgentWindow.Waiting && !endings.Values.Any(e => Key(e.W.Window) == Key(w.Window))).ToList();
        if (rest.Count > 0 && rest.Count < v.Windows.Count) yield return ("rest", null, null, null, "Other windows", 0);
        foreach (var w in rest) yield return ("w" + Key(w.Window), CardKind.Quiet, w, null, "", 0);
    }

    public void Update(RunsView v, Func<LiveSession, WindowText> textOf, bool animate)
    {
        _shown = (v, textOf);
        Part(v, animate);
        ShowMachines(v);
        _empty.Visibility = v.Windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Foreground = Look.Current.Muted;

        var keys = new List<string>();
        var before = animate ? _kept.ToDictionary(c => c.Key, c => c.Value.TranslatePoint(new Point(0, 0), this).Y) : [];
        foreach (var (key, kind, w, run, heading, count) in Plan(v, _endings))
        {
            if (keys.Contains(key)) continue;
            keys.Add(key);
            _kept.TryGetValue(key, out var item);
            if (kind is not { } k)
            {
                if (item is not PaneHeading h) _kept[key] = h = new PaneHeading { Width = Width };
                h.Update(heading, count);
                continue;
            }
            if (item is not AgentCard card)
            {
                card = new AgentCard(_compact) { Width = Width, Live = _live };
                card.TerminalClicked += s => TerminalClicked?.Invoke(s);
                card.ContinueClicked += s => ContinueClicked?.Invoke(s);
                card.KeepClicked += s => KeepClicked?.Invoke(s);
                card.Clicked += x => WindowClicked?.Invoke(x);
                _kept[key] = card;
            }
            card.Update(k, w!, run, w!.Claude is { } s ? textOf(s) : null, run == null || v.Known(run), _endings.GetValueOrDefault(key));
        }
        for (var i = 0; i < keys.Count; i++)
            if (_kept[keys[i]] is AgentCard { Kind: CardKind.Run } run)
                run.Join(i > 0 && _kept[keys[i - 1]] is AgentCard { Kind: CardKind.Run }, i + 1 < keys.Count && _kept[keys[i + 1]] is AgentCard { Kind: CardKind.Run });
        if (keys.SequenceEqual(_order)) return;
        foreach (var gone in _kept.Keys.Except(keys).ToList()) { Frames.Stop(_kept[gone].Shift); _kept.Remove(gone); }
        _items.Children.Clear();
        _first.Children.Clear();
        foreach (var k in keys) (_compact && _kept[k] is AgentCard { Kind: CardKind.Stopped or CardKind.Waiting } ? _first : _items).Children.Add(_kept[k]);
        _first.Margin = new Thickness(0, 0, 0, _first.Children.Count > 0 ? 4 : 0);
        _order = keys;
        if (!animate) return;
        UpdateLayout();
        foreach (var k in keys)
        {
            var c = _kept[k];
            if (before.TryGetValue(k, out var y)) c.Glide(y - (c.TranslatePoint(new Point(0, 0), this).Y - c.Shift.Y));
            else c.Appear();
        }
    }

    void ShowMachines(RunsView v)
    {
        var one = v.Machines.Count == 1;
        var places = Places(v).ToList();
        var cards = MachineCards.ToList();
        if (cards.Count != v.Machines.Count || cards.Count > 0 && cards[0].Wide != (one || _compact) || cards.Count > 0 && cards[0].Slim != _compact)
        {
            _machines.Children.Clear();
            _machines.ColumnDefinitions.Clear();
            _machines.RowDefinitions.Clear();
            for (var c = 0; c < (one ? 1 : 2); c++) _machines.ColumnDefinitions.Add(new());
            for (var r = 0; r < (one ? v.Machines.Count : (v.Machines.Count + 1) / 2); r++) _machines.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var i = 0; i < v.Machines.Count; i++)
            {
                var card = new MachineCard(one || _compact, _compact, half: _compact && !one) { Margin = one ? new Thickness(0, 0, 0, 8) : new Thickness(i % 2 == 0 ? 0 : 4, 0, i % 2 == 1 ? 0 : 4, 8) };
                Grid.SetColumn(card, one ? 0 : i % 2);
                Grid.SetRow(card, one ? i : i / 2);
                _machines.Children.Add(card);
            }
            cards = MachineCards.ToList();
        }
        for (var i = 0; i < cards.Count; i++)
        {
            var id = places[i].Id;
            cards[i].Update(places[i], v.Windows.Sum(w => w.Runs.Count(r => r.Machine == id && !r.Waiting)));
        }
    }

    bool _live;
    /// On screen, with Windows' animations on: the lights breathe and the progress moves on by itself.
    public bool Live
    {
        get => _live;
        set { if (_live == value) return; _live = value; foreach (var c in Cards) c.Live = value; }
    }

    /// Once a second while on screen: the running times move on.
    public void Tick() { foreach (var c in Cards) c.Tick(); }

    public void Restyle()
    {
        foreach (var c in _kept.Values) { c.InvalidateVisual(); (c as AgentCard)?.Tick(); }
        foreach (var m in MachineCards) m.InvalidateVisual();
        _empty.Foreground = Look.Current.Muted;
    }
}

/// What Shiftbar knows of a Claude window beyond its runs: the line on the right, whether it is a warning, and where a
/// stopped one can go on. `Account`: the one it runs on, when that is not the one in use. `Kept`: the account it stays on
/// whatever Shiftbar switches; `KeepTip`: what a click on its pin does (null: no pin).
internal sealed record WindowText(string? State, bool Warn, string? ContinueLabel, string? ContinueTip, string? Account = null, string? Kept = null, string? KeepTip = null);

/// One computer: its name, how many runs it has, and its three loads.
internal sealed class MachineCard : Drawn
{
    public readonly bool Wide, Slim;
    Machine? _m;
    int _runs;
    readonly Tween[] _bars = new Tween[3];

    readonly bool _half;

    public MachineCard(bool wide, bool slim = false, bool half = false) { Wide = wide; Slim = slim; _half = half; Height = slim ? 30 : wide ? 36 : 90; ToolTipService.SetInitialShowDelay(this, 500); }

    public Machine? Machine => _m;

    public void Update(Machine m, int runs)
    {
        var now = Motion.Now;
        var first = _m == null;
        var moved = false;
        var next = new[] { m.Cpu ?? 0, m.RamPct ?? 0, m.DiskPct ?? 0 };
        for (var i = 0; i < 3; i++)
            if (first || !IsVisible || !Motion.Enabled) _bars[i].Snap(next[i]);
            else moved |= _bars[i].Set(next[i], 600, Motion.Settle, now);
        var same = !first && _runs == runs && _m! with { Cpu = m.Cpu } == m && $"{_m.Cpu:0}" == $"{m.Cpu:0}";
        (_m, _runs) = (m, runs);
        var tip = $"{m.Name}\nCPU {Cpu(m)}\nMemory {G(m.RamUsed)} of {G(m.RamTotal)} GB\nDisk {G(m.DiskFree)} of {G(m.DiskTotal)} GB free" + (m.Note != null ? "\n" + m.Note : "");
        if (!Equals(ToolTip, tip)) ToolTip = tip;
        if (moved) Animate(t => !_bars[0].Done(t) || !_bars[1].Done(t) || !_bars[2].Done(t));
        if (!same) InvalidateVisual();
    }

    static string Cpu(Machine m) => m.Cpu is { } c ? $"{c:0}%" : "–";
    static string G(double bytes) => $"{bytes / (1 << 30):0}";

    protected override void OnRender(DrawingContext dc)
    {
        if (_m is not { } m) return;
        var look = Look.Current;
        double w = ActualWidth, h = ActualHeight, now = Motion.Now, ppd = Ppd;
        look.Raise(dc, Round(new Rect(0.5, 0.5, w - 1, h - 1), 9), ground: look.Well);
        var name = Ink.Line(m.Name, 9.25, true, m.Up ? look.Text : look.Muted, ppd, Wide ? 84 : w - 90);
        double top = Slim ? 5 : 8;
        dc.DrawText(name, new Point(11, top));
        if (!m.Up)
        {
            var off = Ink.Line("not reachable", 8, false, look.Warn, ppd);
            dc.DrawText(off, new Point(w - 11 - off.Width, top + name.Baseline - off.Baseline));
            if (m.Note != null && !Wide) dc.DrawText(Ink.Line(m.Note, 8, false, look.Muted, ppd, w - 22), new Point(11, 30));
            return;
        }
        var figures = new[] { ("CPU", m.Cpu != null ? $"{_bars[0].Value(now):0}%" : "–"), // the figure moves with its bar
            ("RAM", m.RamTotal > 0 ? $"{G(m.RamUsed)} of {G(m.RamTotal)}G" : "–"), ("Disk", m.DiskTotal > 0 ? $"{G(m.DiskFree)}G free" : "–") };
        if (Wide)
        {
            var x = 11 + (_half ? Math.Min(name.Width + 12, 84) : 84.0);
            // Half a row has room for two: the disk takes the processor's place once it runs low.
            int[] shown = !_half ? [0, 1, 2] : m.DiskPct >= DiskLow ? [1, 2] : [0, 1];
            var part = (w - 11 - x) / shown.Length;
            if (_half)
            {
                foreach (var i in shown)
                {
                    dc.DrawText(Ink.Line(figures[i].Item1, 7.75, false, look.Muted, ppd), new Point(x, top + 2));
                    Bar(dc, look, x + 27, 12.5, part - 27 - (i == shown[^1] ? 0 : 9), _bars[i].Value(now), i);
                    x += part;
                }
                return;
            }
            for (var i = 0; i < 3; i++, x += part)
            {
                var label = Ink.Line(figures[i].Item1, 8, false, look.Muted, ppd);
                dc.DrawText(label, new Point(x, top + 1.5));
                var pct = Ink.Line(i == 0 ? figures[0].Item2 : i == 2 ? figures[2].Item2 : m.RamPct is { } p ? $"{p:0}%" : "–", 8, false, look.Text, ppd);
                Bar(dc, look, x + 30, Slim ? 12.5 : 16, part - 30 - (i == 2 ? 58 : 46), _bars[i].Value(now), i);
                dc.DrawText(pct, new Point(x + part - (i == 2 ? 0 : 14) - pct.Width, top + 1.5));
            }
            return;
        }
        var runs = Ink.Line(_runs == 0 ? "nothing running" : $"{_runs} running", 8.25, _runs > 0, _runs > 0 ? look.Ok : look.Muted, ppd);
        dc.DrawText(runs, new Point(w - 11 - runs.Width, 8 + name.Baseline - runs.Baseline));
        for (var i = 0; i < 3; i++)
        {
            var y = 30 + i * 18;
            dc.DrawText(Ink.Line(figures[i].Item1, 8, false, look.Muted, ppd), new Point(11, y));
            var figure = Ink.Line(figures[i].Item2, 8.25, true, look.Text, ppd);
            dc.DrawText(figure, new Point(w - 11 - figure.Width, y));
            Bar(dc, look, 41, y + 6, w - 41 - 11 - 66, _bars[i].Value(now), i);
        }
    }

    const double DiskLow = 90;

    /// Green, amber from 75%, red from 90%. A busy processor is what it is for: its bar never turns red. A disk is meant to
    /// fill: amber from 85%, red at its last twentieth.
    static void Bar(DrawingContext dc, Look look, double x, double y, double width, double pct, int kind)
    {
        dc.DrawGeometry(look.Track, null, Round(new Rect(x, y, width, 5), 2.5));
        if (pct <= 0.5) return;
        var fill = kind != 0 && pct >= (kind == 2 ? 95 : 90) ? look.CriticalBar : pct >= (kind switch { 0 => 90, 1 => 75, _ => 85 }) ? look.WarnBar : look.OkBar;
        look.Fill(dc, pct, new Rect(x, y, Math.Max(5, width * Math.Min(pct, 100) / 100), 5), fill);
    }
}

/// One piece of the column, which moves to its new place instead of jumping there.
internal abstract class PaneItem : Canvas
{
    public readonly TranslateTransform Shift = new();

    protected PaneItem() => RenderTransform = Shift;

    /// From `dy` away to its place.
    public void Glide(double dy)
    {
        if (Math.Abs(dy) < 0.5) return;
        if (!Motion.Enabled) { Shift.Y = 0; return; }
        var t = new Tween(dy);
        t.Set(0, Motion.Normal, Motion.Settle, Motion.Now);
        Shift.Y = dy;
        Frames.Run(Shift, now => { Shift.Y = t.Value(now); return !t.Done(now); });
    }

    public void Appear()
    {
        if (!Motion.Enabled) return;
        var t = new Tween(0);
        t.Set(1, Motion.Normal, Motion.Settle, Motion.Now);
        (Opacity, Shift.Y) = (0, Rise);
        Frames.Run(this, now => { Opacity = t.Value(now); if (!Frames.IsRunning(Shift)) Shift.Y = Rise * (1 - Opacity); return !t.Done(now); });
    }

    const double Rise = 9;

    protected double Ppd => VisualTreeHelper.GetDpi(this).PixelsPerDip;
}

/// A computer's name over its runs, with how many there are.
internal sealed class PaneHeading : PaneItem
{
    string _text = "";
    int _count;
    public string Said => _count > 0 ? $"{_text} {_count}" : _text;

    public PaneHeading() => Height = 30;

    public void Update(string text, int count) { if ((_text, _count) == (text, count)) return; (_text, _count) = (text, count); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        var name = Ink.Line(_text, 8.25, true, look.Muted, Ppd);
        dc.DrawText(name, new Point(2, 8));
        if (_count == 0) return;
        AgentCard.Badge(dc, look, _count.ToString(), 2 + name.Width + 8, 8 + name.Baseline, Ppd);
    }
}

internal enum CardKind { Stopped, Waiting, Run, Quiet }

/// One command an agent runs, or one window: stopped at a limit, waiting for its person, or running nothing. A click brings
/// the window up; a stopped one offers to go on.
internal sealed class AgentCard : PaneItem
{
    public event Action<LiveSession>? TerminalClicked, ContinueClicked, KeepClicked;
    public event Action<AgentWindow>? Clicked;

    const double Pad = 12, Radius = 9;
    readonly bool _slim;
    readonly double TextX, TitlePt, MetaPt, ClockPt, Line1, Line2, DotY;
    bool _joinsAbove, _joinsBelow;
    CardKind _kind;
    WindowRuns? _w;
    Run? _run;
    WindowText? _text;
    bool _known = true, _down;
    Pill? _continue, _terminal, _keep;
    Tween _hover;
    readonly object _hoverOwner = new();
    string? _stateDrawn;

    public AgentCard(bool slim = false)
    {
        _slim = slim;
        (TextX, TitlePt, MetaPt, ClockPt, Line1, Line2, DotY) = slim ? (29, 9, 7.75, 8.25, 4, 21, 13) : (31, 9.6, 8.25, 8.75, 8, 29, 17);
        ClipToBounds = slim;
        Background = Brushes.Transparent;
        ToolTipService.SetInitialShowDelay(this, 600);
    }

    readonly LiveLight _light = new();
    readonly ProgressLine _line = new();
    AgentsPane.Ending? _ending;
    Tween _tick;
    readonly object _tickOwner = new();
    bool _live;

    internal AgentsPane.Ending? Ended => _ending;
    internal ProgressLine Line => _line;
    internal LiveLight Light => _light;

    /// Whether anyone is looking: the light breathes and the line moves on.
    public bool Live { get => _live; set { if (_live == value) return; _live = value; Lights(); } }

    /// The parts of the card that move by themselves, apart from its picture so that it need not be drawn again for them.
    void Lights()
    {
        if (_run is not { } r || _kind != CardKind.Run) return;
        var now = DateTime.UtcNow;
        bool going = _known && !r.Waiting, late = going && r.Overdue(now);
        var look = Look.Current;
        _light.Show(going && _ending == null ? late ? look.Lamp : look.Ok : null, _live);
        SetLeft(_light, Pad + 5 - LiveLight.Half);
        SetTop(_light, DotY - LiveLight.Half);
        // Rows of one card: on the line to the next row.
        if (_slim) _line.Place(1, Height - 2.5, Width - 2, 2, _joinsBelow ? 0 : Radius, glow: false); else _line.Place(1, Height - 3.5, Width - 2, 2.5, Radius);
        if (!going || r.Estimate is not { } e || _ending is { Ok: null }) { _line.Show(null, 0, 0, false); return; }
        var gone = ((_ending?.AtUtc ?? now) - r.StartedUtc).TotalSeconds;
        if (_ending is { Ok: false }) _line.Show(look.CriticalBar, Math.Clamp(gone / e, 0.02, 1), 0, false); // it stops where it failed
        else if (_ending != null) _line.Finish(_live);
        else _line.Show(late ? look.WarnBar : look.OkBar, late ? 1 : Math.Clamp(gone / e, 0.02, 1), late ? 0 : e - gone, _live);
    }

    public CardKind Kind => _kind;
    public WindowRuns? Window => _w;
    public Run? Run => _run;
    internal Pill? ContinueButton => _continue;
    internal Pill? TerminalButton => _terminal;
    internal Pill? KeepButton => _keep;
    internal string? Kept => _text?.Kept;
    internal string Name_ => NameOf(_w!.Window);
    internal string State => StateOf();
    internal string? Workers => _run is { } r ? WorkersOf(r) : null;
    internal (string Text, bool Warn) Side => RightOf(_run!);

    public static string NameOf(AgentWindow w) => w.Name ?? (w.Folder is { Length: > 0 } f ? Path.GetFileName(f.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : f : ProviderCli.Title(w.Cli));

    public void Update(CardKind kind, WindowRuns w, Run? run, WindowText? text, bool known, AgentsPane.Ending? ending = null)
    {
        var same = _ending == ending && _w != null && _kind == kind && _w.Window == w.Window && _w.Claude == w.Claude && _run == run && _text == text && _known == known;
        (_kind, _w, _run, _text, _known) = (kind, w, run, text, known);
        if (same) return;
        if (ending != null && _ending == null && _live)
        {
            _tick.Set(1, 420, Motion.Settle, Motion.Now);
            var leave = new Tween(1);
            leave.Set(0, Motion.Normal, Motion.Settle, Motion.Now, delay: AgentsPane.Farewell.TotalMilliseconds - Motion.Normal);
            Frames.Run(_tickOwner, now => { if (!_tick.Done(now)) InvalidateVisual(); if (_ending == null) return false; Leave(leave.Value(now)); if (_tick.Done(now) && Opacity == 1) InvalidateVisual(); return !leave.Done(now); });
        }
        else if (ending != null && _ending == null) _tick.Snap(1);
        else if (ending == null && _ending != null) { Frames.Stop(_tickOwner); Opacity = 1; ClipToBounds = _slim; _tick.Snap(0); }
        _ending = ending;
        Height = _slim ? kind switch { CardKind.Run or CardKind.Stopped => 41, CardKind.Waiting => 30, _ => 24 }
            : kind switch { CardKind.Run or CardKind.Stopped => 54, CardKind.Waiting => 36, _ => 27 };
        Margin = new Thickness(0, 0, 0, kind == CardKind.Quiet || _joinsBelow ? 0 : _slim ? 4 : 6);
        Children.Clear();
        _continue = _terminal = _keep = null;
        if (kind == CardKind.Run) { Children.Add(_line); Children.Add(_light); Lights(); }
        var edge = Width - Pad + 4;
        if (kind == CardKind.Stopped && w.Claude is { } stopped && text?.ContinueLabel is { } go)
        {
            if (_slim) go = "Continue";
            _continue = new Pill(go, PillStyle.Primary, pt: 8.25, semibold: true, height: _slim ? 25 : 28) { ToolTip = text.ContinueTip };
            _continue.Width = Ink.Width(go, 8.25, semibold: true) + 24;
            edge = Width - Pad - _continue.Width;
            SetLeft(_continue, edge);
            SetTop(_continue, _slim ? 8 : 13);
            _continue.Click += () => ContinueClicked?.Invoke(stopped);
            Children.Add(_continue);
            edge -= 4;
        }
        if (w.Claude is { } s)
        {
            _terminal = new Pill("", PillStyle.Icon, Ui.Terminal, height: 24) { Width = 24, ToolTip = "New terminal in this folder", Opacity = 0, IsHitTestVisible = false };
            SetLeft(_terminal, edge - 24);
            SetTop(_terminal, kind == CardKind.Run ? Height - (_slim ? 23 : 28) : (Height - 24) / 2);
            _terminal.Click += () => TerminalClicked?.Invoke(s);
            Children.Add(_terminal);
            if (text?.KeepTip is { } tip)
            {
                _keep = new Pill("", PillStyle.Icon, text.Kept != null ? Ui.Unpin : Ui.Pin, height: 24) { Width = 24, ToolTip = tip, Opacity = 0, IsHitTestVisible = false };
                SetLeft(_keep, edge - 24 - 26);
                SetTop(_keep, GetTop(_terminal));
                _keep.Click += () => KeepClicked?.Invoke(s);
                Children.Add(_keep);
            }
        }
        ShowTerminal();
        Cursor = w.Window.Pid > 0 ? Cursors.Hand : null;
        ToolTip = string.Join("\n", new[] { NameOf(w.Window), ProviderCli.Title(w.Window.Cli) + (w.Window.Folder is { } f ? " · " + f : ""), run?.Command is { } c ? Labels.Tidy(c) : null }.OfType<string>());
        InvalidateVisual();
    }

    /// 1 here, 0 gone: it fades and folds up at once, so that what is under it is there when it is gone.
    void Leave(double left)
    {
        Opacity = Math.Clamp(left * 1.6 - 0.6, 0, 1);
        if (left >= 1) return;
        ClipToBounds = true;
        Height = (_slim ? 41 : 54) * left;
        Margin = new Thickness(0, 0, 0, _joinsBelow ? 0 : (_slim ? 4 : 6) * left);
    }

    /// In the compact view the runs of one computer are rows of one card.
    public void Join(bool above, bool below)
    {
        (above, below) = (above && _slim, below && _slim);
        if ((_joinsAbove, _joinsBelow) == (above, below)) return;
        (_joinsAbove, _joinsBelow) = (above, below);
        Margin = new Thickness(0, 0, 0, below ? 0 : _slim ? 4 : 6);
        Lights();
        InvalidateVisual();
    }

    public void Tick() { if (_ending != null) return; Lights(); if (_w != null && (_kind == CardKind.Run || StateOf() != _stateDrawn)) InvalidateVisual(); }

    // ---- Words ----

    static string? WorkersOf(Run r) => r.Workers > 0 ? r.Workers == 1 ? "1 worker" : $"{r.Workers} workers" : r.Cores > 0 ? r.Cores == 1 ? "1 core" : $"{r.Cores} cores" : r.Measured ? "<1 core" : null; // hardly anything: it waits for something

    (string Text, bool Warn) RightOf(Run r)
    {
        if (_ending is { } end) return (end.Ok switch { true => "done", false => "failed", _ => "ended" }, end.Ok == false);
        if (!_known) return ("", false); // its computer's heading says so
        if (r.Phase != null) return (r.Phase, false);
        if (r.Waiting) return ("waiting its turn", false);
        if (r.Estimate is not { } e) return ("", false);
        var now = DateTime.UtcNow;
        if (r.Overdue(now)) return ($"late · usually {Clock.Short(e)}", true);
        var left = e - (now - r.StartedUtc).TotalSeconds;
        return left > 0 ? ($"~{(left < 55 ? Clock.Short(Math.Ceiling(left / 5) * 5) : left < 5400 ? $"{Math.Round(left / 60)}m" : Clock.Short(left))} left", false) : ("almost done", false);
    }

    string StateOf()
    {
        if (_kind == CardKind.Stopped && _text?.State is { } s) return s;
        var w = _w!.Window;
        var state = (w.Status switch { AgentWindow.Busy => "working", AgentWindow.Waiting => "waiting for you", _ => "idle" })
            + (w.SinceUtc is { } t && DateTime.UtcNow - t is { TotalMinutes: >= 1 } d ? " " + Sessions.Age(d) : "");
        return _text?.Account is { } a ? $"{state} · {a}" : state;
    }

    // ---- Picture ----

    /// A small figure on its own ground, sitting on the line of the words beside it. Returns its right edge.
    internal static double Badge(DrawingContext dc, Look look, string text, double x, double baseline, double ppd, bool slim = false)
    {
        var ft = Ink.Line(text, 7.5, false, look.Soft, ppd);
        var r = new Rect(x, Math.Round(baseline - ft.Baseline) - (slim ? 0 : 1), Math.Ceiling(ft.Width) + 10, slim ? 13 : 16);
        dc.DrawRoundedRectangle(look.Badge, null, r, 4.5, 4.5);
        dc.DrawText(ft, new Point(x + 5, baseline - ft.Baseline));
        return r.Right;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_w is not { } w || ActualHeight < 2) return; // folded up
        var look = Look.Current;
        double ppd = Ppd, width = ActualWidth, h = ActualHeight, right = width - Pad, hv = _hover.Value(Motion.Now);
        double from = _joinsAbove ? -20 : 0.5, to = _joinsBelow ? h + 20 : h - 0.5; // a joined end lies past the row, clipped away
        var shape = new RectangleGeometry(new Rect(0.5, from, width - 1, to - from), Radius, Radius);
        var name = look.Cli(w.Window.Cli);
        if (_kind == CardKind.Run) { DrawRun(dc, look, w, _run!, shape, right, h, hv, ppd); return; }

        var quiet = _kind == CardKind.Quiet;
        if (!quiet) look.Raise(dc, shape, !_joinsAbove, look.AlertPen);
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
        _stateDrawn = StateOf();
        var state = Ink.Line(_stateDrawn, MetaPt, false, quiet ? look.Muted : look.Soft, ppd, 260); // the dot and the frame are amber: the words need not be
        if (_kind == CardKind.Stopped)
        {
            var room = (_continue != null ? GetLeft(_continue) - 10 : right) - TextX - (Kept != null ? PinW : 0);
            Dot(dc, look.Lamp, DotY, true);
            var stopped = Ink.Line(NameOf(w.Window), TitlePt, true, name, ppd, room);
            dc.DrawText(stopped, new Point(TextX, Line1));
            if (Kept != null) Pinned(dc, look, TextX + stopped.Width, Line1 + stopped.Baseline, ppd);
            dc.DrawText(Ink.Line(_stateDrawn, MetaPt, false, look.Soft, ppd, room), new Point(TextX, Line2));
            return;
        }
        if (quiet) Dot(dc, w.Window.Status == AgentWindow.Busy ? look.Ok : look.Muted, h / 2 + 0.5, false);
        else Dot(dc, look.Lamp, h / 2, true);
        var title = Ink.Line(NameOf(w.Window), quiet ? 8.75 : TitlePt, !quiet, name, ppd, right - state.Width - 14 - TextX - (Kept != null ? PinW : 0));
        var top = Math.Round((h - title.Height) / 2);
        dc.DrawText(title, new Point(TextX, top));
        if (Kept != null) Pinned(dc, look, TextX + title.Width, top + title.Baseline, ppd);
        dc.PushOpacity(_terminal != null ? 1 - hv : 1); // the terminal button takes the state's place under the pointer
        dc.DrawText(state, new Point(right - state.Width, top + title.Baseline - state.Baseline));
        dc.Pop();
    }

    const double PinW = 17;

    /// The small pin after the name of a window that stays on its account. Returns its right edge.
    static double Pinned(DrawingContext dc, Look look, double x, double baseline, double ppd)
    {
        var pin = Ink.Line(Ui.PinFilled, 7.5, false, look.Soft, ppd, icon: true);
        dc.DrawText(pin, new Point(x + 5, Math.Round(baseline - pin.Height + 1)));
        return x + PinW;
    }

    /// The state of a row, in the one place it is looked for; `lit` for what is going on or needs the person.
    static void Dot(DrawingContext dc, SolidColorBrush c, double y, bool lit)
    {
        var at = new Point(Pad + 5, y);
        if (lit) dc.DrawEllipse(Look.Fade(c, 0.2), null, at, 7, 7);
        dc.DrawEllipse(c, null, at, lit ? 4 : 2.5, lit ? 4 : 2.5);
    }

    /// What became of it, in the place of its light: a tick that draws itself while its colour passes over the card once.
    void Mark(DrawingContext dc, Look look, AgentsPane.Ending end, Geometry shape, double ppd)
    {
        var p = _tick.Value(Motion.Now);
        var c = end.Ok switch { true => look.Ok, false => look.Critical, _ => look.Muted };
        if (end.Ok != null && p < 1) dc.DrawGeometry(Look.Fade(c, 0.16 * (1 - p)), null, shape);
        double x = Pad + 5, y = DotY;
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

    void DrawRun(DrawingContext dc, Look look, WindowRuns w, Run r, Geometry shape, double right, double h, double hv, double ppd)
    {
        var now = _ending?.AtUtc ?? DateTime.UtcNow;
        var late = _known && _ending == null && r.Overdue(now);
        var going = _known && !r.Waiting && _ending == null;
        look.Raise(dc, shape, !_joinsAbove);
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
        dc.PushOpacity(_known ? 1 : look.IsDark ? 0.7 : 0.85);

        if (_joinsBelow) dc.DrawRectangle(look.TileEdge, null, new Rect(1, h - 1, ActualWidth - 2, 1));
        if (_ending is { } end) Mark(dc, look, end, shape, ppd);
        else if (going) { } // its light is a part of its own
        else if (!_known) dc.DrawRoundedRectangle(look.Muted, null, new Rect(Pad + 1, DotY - 1, 8, 2), 1, 1); // nobody knows
        else dc.DrawEllipse(null, look.MutedPen, new Point(Pad + 5, DotY), 3.5, 3.5);

        var clock = Ink.Time(Clock.Ticker(now - r.StartedUtc), ClockPt, late ? look.Warn : look.Soft, ppd);
        if (!_known) clock = Ink.Time("", ClockPt, look.Soft, ppd);
        var title = Ink.Line(r.Label, TitlePt, going || _ending is { Ok: false }, going || _ending is { Ok: false } ? look.Text : look.Soft, ppd, right - clock.Width - 14 - TextX);
        dc.DrawText(title, new Point(TextX, Line1));
        dc.DrawText(clock, new Point(right - clock.Width, Line1 + title.Baseline - clock.Baseline));

        var (rt, warn) = RightOf(r);
        var side = Ink.Line(rt, MetaPt, warn, warn ? _ending != null ? look.Critical : look.Warn : look.Muted, ppd);
        dc.PushOpacity(_terminal != null ? 1 - hv : 1);
        if (rt.Length > 0) dc.DrawText(side, new Point(right - side.Width, Line2));
        dc.Pop();

        var badge = WorkersOf(r);
        var task = r.Task != null ? Ink.Line(r.Task, MetaPt, false, look.Muted, ppd) : null;
        var taken = (badge != null ? Ink.Width(badge, 7.5) + 18 : 0) + (task != null ? task.Width + 8 : 0) + (rt.Length > 0 ? side.Width + 12 : 0) + (Kept != null ? PinW : 0);
        var name = Ink.Line(NameOf(w.Window), MetaPt, false, look.Cli(w.Window.Cli), ppd, Math.Max(60, right - TextX - taken));
        dc.Pop();
        dc.DrawText(name, new Point(TextX, Line2)); // whose it is stays plain, whatever is known of the run
        dc.PushOpacity(_known ? 1 : look.IsDark ? 0.7 : 0.85);
        var x = TextX + name.Width + 8;
        if (Kept != null) x = Pinned(dc, look, TextX + name.Width, Line2 + name.Baseline, ppd) + 7;
        if (badge != null) x = Badge(dc, look, badge, x, Line2 + name.Baseline, ppd, _slim) + 8;
        if (task != null) dc.DrawText(task, new Point(x, Line2));
        dc.Pop();
    }

    // ---- Pointer ----

    void Hover(bool on)
    {
        _hover.Set(on && _w?.Window.Pid > 0 ? 1 : 0, on ? Motion.Faster : Motion.Fast, Motion.Fade);
        ShowTerminal();
        Frames.Run(_hoverOwner, now => { ShowTerminal(); InvalidateVisual(); return !_hover.Done(now); });
    }

    void ShowTerminal()
    {
        foreach (var b in new[] { _terminal, _keep }.OfType<Pill>())
        {
            b.Opacity = _hover.Value(Motion.Now);
            b.IsHitTestVisible = b.Opacity > 0.4;
        }
    }

    protected override void OnMouseEnter(MouseEventArgs e) { Hover(true); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(MouseEventArgs e) { Hover(false); _down = false; base.OnMouseLeave(e); }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { _down = true; e.Handled = true; base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        e.Handled = true;
        base.OnMouseLeftButtonUp(e);
        if (_down) Press();
        _down = false;
    }

    internal void Press() { if (_w is { Window.Pid: > 0 } w) Clicked?.Invoke(w.Window); }
}

/// The light of a run under way: a steady core in a halo that breathes, every light on the panel in one breath.
internal sealed class LiveLight : FrameworkElement
{
    public const double Half = 10;
    static readonly DependencyProperty BreathProperty = DependencyProperty.Register("Breath", typeof(double), typeof(LiveLight), new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsRender));
    [ThreadStatic] static System.Windows.Media.Animation.AnimationClock? _breath;
    SolidColorBrush? _color;
    bool _moving;

    public LiveLight() { Width = Height = Half * 2; IsHitTestVisible = false; }

    internal bool Moving => _moving;
    internal SolidColorBrush? Color => _color;

    public void Show(SolidColorBrush? color, bool moving)
    {
        moving &= color != null;
        if (_color != color) { _color = color; InvalidateVisual(); }
        if (_moving == moving) return;
        _moving = moving;
        ApplyAnimationClock(BreathProperty, moving ? _breath ??= Breath() : null);
    }

    static System.Windows.Media.Animation.AnimationClock Breath()
    {
        var a = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromSeconds(1.5))
        {
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
        };
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(a, Calm);
        return a.CreateClock();
    }

    /// Frames a second for what moves all the time: smooth enough at this size, and cheap.
    internal const int Calm = 20;

    protected override void OnRender(DrawingContext dc)
    {
        if (_color is not { } c) return;
        var b = (double)GetValue(BreathProperty);
        var at = new Point(Half, Half);
        dc.DrawEllipse(Look.Fade(c, 0.26 - 0.16 * b), null, at, 6 + 3 * b, 6 + 3 * b);
        dc.DrawEllipse(c, null, at, 4, 4);
    }
}

/// How far along a run is, along the foot of its card: one strip that slides in from the left, so that it moves without being
/// drawn again, its light rising a little above the line.
internal sealed class ProgressLine : Canvas
{
    const double Glow = 16;
    readonly TranslateTransform _at = new();
    readonly Strip _strip;
    double _w, _thick, _part = -1, _left;
    (double, double, double, double, double, bool)? _place;

    public ProgressLine() { IsHitTestVisible = false; _strip = new() { RenderTransform = _at }; Children.Add(_strip); }

    internal Brush? Fill => _strip.Brush;
    /// Where the strip's end is now, 0 to 1.
    internal double Part => _w <= 0 ? 0 : 1 + _at.X / _w;

    public void Place(double x, double y, double w, double thick, double radius, bool glow = true)
    {
        if (_place == (x, y, w, thick, radius, glow)) return;
        _place = (x, y, w, thick, radius, glow);
        (_w, _thick, _part) = (w, thick, -1);
        var up = glow ? Glow : 0;
        SetLeft(this, x);
        SetTop(this, y - up);
        (Width, Height) = (w, up + thick);
        // The card's own rounded foot; its other corners lie far above.
        var clip = radius > 0 ? new RectangleGeometry(new Rect(0, -40, w, 40 + up + thick + 0.5), radius - 1, radius - 1) : new RectangleGeometry(new Rect(0, 0, w, up + thick));
        clip.Freeze();
        Clip = clip;
        (_strip.Width, _strip.Height, _strip.Thick) = (w, up + thick, thick);
        _strip.InvalidateVisual();
        InvalidateVisual();
    }

    /// `part` of the way now, all of it in `left` seconds.
    public void Show(Brush? fill, double part, double left, bool moving)
    {
        if (_finished) { _finished = false; BeginAnimation(OpacityProperty, null); Opacity = 1; }
        if (_strip.Brush != fill) { _strip.Brush = fill; _strip.InvalidateVisual(); InvalidateVisual(); _part = -1; }
        if (fill == null) { _at.BeginAnimation(TranslateTransform.XProperty, null); _part = -1; return; }
        var to = (part - 1) * _w;
        if (!moving || left <= 0) { _at.BeginAnimation(TranslateTransform.XProperty, null); _at.X = to; (_part, _left) = (-1, 0); return; }
        // Under way and on time: it carries itself.
        if (_part >= 0 && Math.Abs(_at.X - to) < 2) return;
        var from = _part < 0 ? to : _at.X;
        (_part, _left) = (part, left);
        Run(from, 0, left);
    }

    bool _finished;
    /// Done: the rest of the way at once, and then the line has nothing more to say.
    public void Finish(bool moving)
    {
        if (_finished) return;
        _finished = true;
        if (!moving) { _at.BeginAnimation(TranslateTransform.XProperty, null); _at.X = 0; Opacity = 0; return; }
        BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromSeconds(0.45)) { BeginTime = TimeSpan.FromSeconds(0.4) });
        Run(_at.X, 0, 0.3, new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut });
    }

    void Run(double from, double to, double seconds, System.Windows.Media.Animation.IEasingFunction? ease = null)
    {
        var a = new System.Windows.Media.Animation.DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds)) { EasingFunction = ease };
        if (ease == null) System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(a, LiveLight.Calm);
        _at.BeginAnimation(TranslateTransform.XProperty, a);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_strip.Brush != null) dc.DrawRectangle(Look.Current.Track, null, new Rect(0, Height - _thick, _w, _thick));
    }

    sealed class Strip : FrameworkElement
    {
        public Brush? Brush;
        public double Thick;
        static readonly Brush Up = Mask(new Point(0, 0), new Point(0, 1), (0, 0), (1, 0.13)), Tip = Mask(new Point(0, 0), new Point(1, 0), (0, 0.35), (0.7, 1), (0.93, 1), (1, 0));
        static Brush Mask(Point a, Point b, params (double At, double Alpha)[] stops)
        {
            var g = new LinearGradientBrush(new GradientStopCollection(stops.Select(s => new GradientStop(System.Windows.Media.Color.FromArgb((byte)(s.Alpha * 255), 0, 0, 0), s.At))), a, b);
            g.Freeze();
            return g;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (Brush == null || Width <= 0) return;
            var glow = Height - Thick;
            if (glow > 0)
            {
                dc.PushOpacityMask(Tip);
                dc.PushOpacityMask(Up);
                dc.DrawRectangle(Brush, null, new Rect(0, 0, Width, glow));
                dc.Pop();
                dc.Pop();
            }
            dc.DrawRectangle(Brush, null, new Rect(0, glow, Width, Thick));
        }
    }
}

/// The header's few words on the agents, each on its own ground: green for what runs, amber for what needs the person.
internal sealed class StatePills : Drawn
{
    IReadOnlyList<(string Text, bool? Warn)> _pills = [];
    public IReadOnlyList<(string Text, bool? Warn)> Pills => _pills;

    public StatePills() => Height = 24;

    public void Update(IReadOnlyList<(string Text, bool? Warn)> pills)
    {
        if (_pills.SequenceEqual(pills)) return;
        _pills = pills;
        Width = Math.Max(1, pills.Sum(p => Math.Ceiling(Ink.Width(p.Text, 8.25, true)) + 30 + 7));
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        double x = 0;
        foreach (var (text, warn) in _pills)
        {
            var c = warn switch { true => look.Warn, false => look.Ok, _ => look.Muted };
            var lamp = warn == true ? look.Lamp : c;
            var ft = Ink.Line(text, 8.25, true, c, Ppd);
            var w = Math.Ceiling(ft.Width) + 30;
            dc.DrawRoundedRectangle(Look.Fade(lamp, 0.12), Look.P(Look.Fade(lamp, 0.28), 1), new Rect(x + 0.5, 0.5, w - 1, Height - 1), 11.5, 11.5);
            dc.DrawEllipse(lamp, null, new Point(x + 12.5, Height / 2), 3, 3);
            dc.DrawText(ft, new Point(x + 20, Math.Round((Height - ft.Height) / 2)));
            x += w + 7;
        }
    }
}

/// The accounts in use, one line each: whose it is, and how much of its 5 hours and its week is gone.
internal sealed class AccountStrip : Drawn
{
    const double Row = 23;
    IReadOnlyList<Account> _accounts = [];
    string _shown = "";
    public IReadOnlyList<Account> Accounts => _accounts;

    public void Update(IReadOnlyList<Account> accounts)
    {
        var shown = string.Join("|", accounts.Select(a => $"{a.Provider} {a.ShortName} {string.Join(",", AccountRow.MetersOf(a).Select(m => $"{m.Kind}{m.Pct:0}"))} {a.Usage != null}"));
        if (shown == _shown) return;
        (_accounts, _shown) = (accounts, shown);
        Height = accounts.Count * Row;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_accounts.Count == 0) return;
        var look = Look.Current;
        double w = ActualWidth, h = ActualHeight, ppd = Ppd;
        var shape = Round(new Rect(0.5, 0.5, w - 1, h - 1), 9);
        look.Raise(dc, shape, ground: look.Well);
        dc.PushClip(shape);
        for (var i = 0; i < _accounts.Count; i++)
        {
            var a = _accounts[i];
            var y = i * Row;
            if (i > 0) dc.DrawRectangle(look.TileEdge, null, new Rect(1, y, w - 2, 1));
            dc.DrawRectangle(look.Cli(a.Provider), null, new Rect(0, y, 3.5, Row));
            var cli = Ink.Line(ProviderCli.Title(a.Provider), 8.25, true, look.Cli(a.Provider), ppd);
            dc.DrawText(cli, new Point(12, y + 4));
            const double meter = 98;
            dc.DrawText(Ink.Line(a.ShortName, 8.25, false, look.Soft, ppd, w - 12 - 2 * meter - 90), new Point(84, y + 4));
            var x = w - 12 - 2 * meter;
            foreach (var kind in new[] { "5h", "wk" })
            {
                x += meter;
                if (AccountRow.MetersOf(a).FirstOrDefault(m => m.Kind == kind) is not { Pct: { } pct }) continue;
                dc.DrawText(Ink.Line(kind, 7.5, false, look.Muted, ppd), new Point(x - meter + 8, y + 5));
                // Gone: when it is back says more than a full bar.
                if (pct >= 99.5 && Format.Left(AccountRow.LimitsOf(a).First(l => l.Kind == kind).ResetsAt, DateTimeOffset.UtcNow) is { Length: > 0 } back)
                {
                    var said = Ink.Line("back in " + back, 8, true, look.Critical, ppd);
                    dc.DrawText(said, new Point(x - said.Width, y + 4));
                    continue;
                }
                dc.DrawGeometry(look.Track, null, Round(new Rect(x - meter + 26, y + 9.5, 38, 5), 2.5));
                dc.PushOpacity(a.Usage != null ? 1 : 0.5);
                if (pct > 0.5) dc.DrawGeometry(look.MeterBar(pct), null, Round(new Rect(x - meter + 26, y + 9.5, Math.Max(5, 38 * Math.Min(pct, 100) / 100), 5), 2.5));
                dc.Pop();
                var figure = Ink.Line($"{pct:0}%", 8, false, pct >= Palette.WarnPct ? look.Meter(pct) : look.Text, ppd);
                dc.DrawText(figure, new Point(x - figure.Width, y + 4));
            }
        }
        dc.Pop();
    }
}

/// Standard or compact: two small pictures on one track, a thumb that slides under the one in use.
internal sealed class ViewSwitch : Drawn
{
    const double Part = 28;
    public event Action<bool>? Changed;
    bool _compact;
    Tween _at;

    public ViewSwitch()
    {
        Width = Part * 2 + 4;
        Height = 26;
        Cursor = Cursors.Hand;
        VerticalAlignment = VerticalAlignment.Center;
        ToolTip = Tip;
        Keyboardable();
    }

    string Tip => _compact ? "Compact view · click for standard" : "Standard view · click for compact";

    public bool Compact
    {
        get => _compact;
        set
        {
            if (_compact == value) return;
            _compact = value;
            ToolTip = Tip;
            if (Motion.Enabled && IsVisible && _at.Set(value ? 1 : 0, Motion.Normal, Motion.Settle, Motion.Now)) Animate(now => !_at.Done(now));
            else _at.Snap(value ? 1 : 0);
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        var at = _at.Value(Motion.Now);
        dc.DrawGeometry(look.Badge, null, Round(new Rect(0, 0, ActualWidth, Height), 8));
        dc.DrawGeometry(look.Thumb, null, Round(new Rect(2 + at * Part, 2, Part, Height - 4), 6));
        for (var i = 0; i < 2; i++)
        {
            var pen = i == 1 == _compact ? look.ThumbPen : look.MutedPen;
            double x = 2 + i * Part + (Part - 14) / 2, y = (Height - 11) / 2;
            if (i == 0) // two columns
            {
                dc.DrawRoundedRectangle(null, pen, new Rect(x + 0.5, y + 0.5, 13, 10), 2, 2);
                dc.DrawLine(pen, new Point(x + 5.5, y + 0.5), new Point(x + 5.5, y + 10.5));
            }
            else // lines
                for (var k = 0; k < 3; k++) dc.DrawLine(pen, new Point(x + 1, y + 1.5 + k * 4), new Point(x + 13, y + 1.5 + k * 4));
        }
    }

    internal void Press() => KeyPress();
    protected override void KeyPress() => Changed?.Invoke(!_compact);
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { e.Handled = true; base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { e.Handled = true; base.OnMouseLeftButtonUp(e); KeyPress(); }
}
