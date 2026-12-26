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

    /// What is shown, top to bottom.
    static IEnumerable<(string Key, CardKind? Kind, WindowRuns? W, Run? Run, string Heading, int Count)> Plan(RunsView v)
    {
        var now = DateTime.UtcNow;
        static bool Stopped(WindowRuns w) => w.Claude?.AtLimit == true;
        foreach (var w in v.Windows.Where(Stopped)) yield return ("w" + Key(w.Window), CardKind.Stopped, w, null, "", 0);
        foreach (var w in v.Windows.Where(w => !Stopped(w) && w.Window.Status == AgentWindow.Waiting)) yield return ("w" + Key(w.Window), CardKind.Waiting, w, null, "", 0);
        var runs = v.Windows.SelectMany(w => w.Runs.Select(r => (W: w, Run: r))).ToList();
        bool Late(Run r) => v.Known(r) && r.Overdue(now);
        foreach (var m in v.Machines.OrderByDescending(m => runs.Any(x => x.Run.Machine == m.Id && Late(x.Run)))) // a computer with a late run leads
        {
            // Those gone long first, those waiting their turn last, and the rest as they started: a place, once taken, holds.
            var here = runs.Where(x => x.Run.Machine == m.Id || m.Id == v.Machines[0].Id && v.Machines.All(o => o.Id != x.Run.Machine))
                .OrderByDescending(x => Late(x.Run)).ThenBy(x => x.Run.Waiting).ThenBy(x => x.Run.StartedUtc).ToList();
            if (here.Count > 0 && v.Machines.Count > 1) yield return ("m" + m.Id, null, null, null, m.Up ? m.Name : m.Name + " · not reachable", here.Count);
            foreach (var x in here) yield return ("r" + Key(x.W.Window) + x.Run.Id, CardKind.Run, x.W, x.Run, "", 0);
        }
        var rest = v.Windows.Where(w => w.Runs.Count == 0 && !Stopped(w) && w.Window.Status != AgentWindow.Waiting).ToList();
        if (rest.Count > 0 && rest.Count < v.Windows.Count) yield return ("rest", null, null, null, "Other windows", 0);
        foreach (var w in rest) yield return ("w" + Key(w.Window), CardKind.Quiet, w, null, "", 0);
    }

    public void Update(RunsView v, Func<LiveSession, WindowText> textOf, bool animate)
    {
        ShowMachines(v);
        _empty.Visibility = v.Windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Foreground = Look.Current.Muted;

        var keys = new List<string>();
        var before = animate ? _kept.ToDictionary(c => c.Key, c => c.Value.TranslatePoint(new Point(0, 0), this).Y) : [];
        foreach (var (key, kind, w, run, heading, count) in Plan(v))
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
                card = new AgentCard(_compact) { Width = Width };
                card.TerminalClicked += s => TerminalClicked?.Invoke(s);
                card.ContinueClicked += s => ContinueClicked?.Invoke(s);
                card.KeepClicked += s => KeepClicked?.Invoke(s);
                card.Clicked += x => WindowClicked?.Invoke(x);
                _kept[key] = card;
            }
            card.Update(k, w!, run, w!.Claude is { } s ? textOf(s) : null, run == null || v.Known(run));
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
            var id = v.Machines[i].Id;
            cards[i].Update(v.Machines[i], v.Windows.Sum(w => w.Runs.Count(r => r.Machine == id && !r.Waiting)));
        }
    }

    /// Once a second while on screen: the running times move on.
    public void Tick() { foreach (var c in Cards) c.Tick(); }

    public void Restyle()
    {
        foreach (var c in _kept.Values) c.InvalidateVisual();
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
        dc.DrawGeometry(look.Well, look.FramePen, Round(new Rect(0.5, 0.5, w - 1, h - 1), 9));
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
        var figures = new[] { ("CPU", Cpu(m)), ("RAM", m.RamTotal > 0 ? $"{G(m.RamUsed)} of {G(m.RamTotal)}G" : "–"), ("Disk", m.DiskTotal > 0 ? $"{G(m.DiskFree)}G free" : "–") };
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
                var pct = Ink.Line(i == 0 ? Cpu(m) : i == 2 ? figures[2].Item2 : m.RamPct is { } p ? $"{p:0}%" : "–", 8, false, look.Text, ppd);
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
        dc.DrawGeometry(fill, null, Round(new Rect(x, y, Math.Max(5, width * Math.Min(pct, 100) / 100), 5), 2.5));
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
        t.Set(1, Motion.Normal, Motion.Fade, Motion.Now);
        Opacity = 0;
        Frames.Run(this, now => { Opacity = t.Value(now); return !t.Done(now); });
    }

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

    public void Update(CardKind kind, WindowRuns w, Run? run, WindowText? text, bool known)
    {
        var same = _w != null && _kind == kind && _w.Window == w.Window && _w.Claude == w.Claude && _run == run && _text == text && _known == known;
        (_kind, _w, _run, _text, _known) = (kind, w, run, text, known);
        if (same) return;
        Height = _slim ? kind switch { CardKind.Run or CardKind.Stopped => 41, CardKind.Waiting => 30, _ => 24 }
            : kind switch { CardKind.Run or CardKind.Stopped => 54, CardKind.Waiting => 36, _ => 27 };
        Margin = new Thickness(0, 0, 0, kind == CardKind.Quiet || _joinsBelow ? 0 : _slim ? 4 : 6);
        Children.Clear();
        _continue = _terminal = _keep = null;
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

    /// In the compact view the runs of one computer are rows of one card.
    public void Join(bool above, bool below)
    {
        (above, below) = (above && _slim, below && _slim);
        if ((_joinsAbove, _joinsBelow) == (above, below)) return;
        (_joinsAbove, _joinsBelow) = (above, below);
        Margin = new Thickness(0, 0, 0, below ? 0 : _slim ? 4 : 6);
        InvalidateVisual();
    }

    public void Tick() { if (_w != null && (_kind == CardKind.Run || StateOf() != _stateDrawn)) InvalidateVisual(); }

    // ---- Words ----

    static string? WorkersOf(Run r) => r.Workers > 0 ? r.Workers == 1 ? "1 worker" : $"{r.Workers} workers" : r.Cores > 0 ? r.Cores == 1 ? "1 core" : $"{r.Cores} cores" : null;

    (string Text, bool Warn) RightOf(Run r)
    {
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
        if (_w is not { } w) return;
        var look = Look.Current;
        double ppd = Ppd, width = ActualWidth, h = ActualHeight, right = width - Pad, hv = _hover.Value(Motion.Now);
        double from = _joinsAbove ? -20 : 0.5, to = _joinsBelow ? h + 20 : h - 0.5; // a joined end lies past the row, clipped away
        var shape = new RectangleGeometry(new Rect(0.5, from, width - 1, to - from), Radius, Radius);
        var name = look.Cli(w.Window.Cli);
        if (_kind == CardKind.Run) { DrawRun(dc, look, w, _run!, shape, right, h, hv, ppd); return; }

        var quiet = _kind == CardKind.Quiet;
        if (!quiet) dc.DrawGeometry(look.Tile, look.AlertPen, shape);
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

    void DrawRun(DrawingContext dc, Look look, WindowRuns w, Run r, Geometry shape, double right, double h, double hv, double ppd)
    {
        var now = DateTime.UtcNow;
        var late = _known && r.Overdue(now);
        var going = _known && !r.Waiting;
        dc.DrawGeometry(look.Tile, look.TilePen, shape);
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
        dc.PushOpacity(_known ? 1 : 0.6);

        // How far along it is, along the foot of the card; one gone long has all of it, in amber.
        if (going && r.Estimate is { } e)
        {
            var part = late ? 1 : Math.Clamp((now - r.StartedUtc).TotalSeconds / e, 0.02, 1);
            // Rows of one card: under the words, clear of the line to the next row.
            var (x0, w0, y0, thick) = _slim ? (TextX, right - TextX, h - 5, 2.0) : (1.0, ActualWidth - 2, h - 3.5, 2.5);
            dc.PushClip(shape);
            dc.DrawRectangle(look.Track, null, new Rect(x0, y0, w0, thick));
            dc.DrawRectangle(late ? look.WarnBar : look.OkBar, null, new Rect(x0, y0, w0 * part, thick));
            dc.Pop();
        }

        if (_joinsBelow) dc.DrawRectangle(look.TileEdge, null, new Rect(1, h - 1, ActualWidth - 2, 1));
        if (going) Dot(dc, late ? look.Lamp : look.Ok, DotY, true);
        else if (!_known) dc.DrawRoundedRectangle(look.Muted, null, new Rect(Pad + 1, DotY - 1, 8, 2), 1, 1); // nobody knows
        else dc.DrawEllipse(null, look.MutedPen, new Point(Pad + 5, DotY), 3.5, 3.5);

        var clock = Ink.Time(Clock.Ticker(now - r.StartedUtc), ClockPt, late ? look.Warn : look.Soft, ppd);
        if (!_known) clock = Ink.Time("", ClockPt, look.Soft, ppd);
        var title = Ink.Line(r.Label, TitlePt, going, going ? look.Text : look.Soft, ppd, right - clock.Width - 14 - TextX);
        dc.DrawText(title, new Point(TextX, Line1));
        dc.DrawText(clock, new Point(right - clock.Width, Line1 + title.Baseline - clock.Baseline));

        var (rt, warn) = RightOf(r);
        var side = Ink.Line(rt, MetaPt, warn, warn ? look.Warn : look.Muted, ppd);
        dc.PushOpacity(_terminal != null ? 1 - hv : 1);
        if (rt.Length > 0) dc.DrawText(side, new Point(right - side.Width, Line2));
        dc.Pop();

        var badge = WorkersOf(r);
        var task = r.Task != null ? Ink.Line(r.Task, MetaPt, false, look.Muted, ppd) : null;
        var taken = (badge != null ? Ink.Width(badge, 7.5) + 18 : 0) + (task != null ? task.Width + 8 : 0) + (rt.Length > 0 ? side.Width + 12 : 0) + (Kept != null ? PinW : 0);
        var name = Ink.Line(NameOf(w.Window), MetaPt, false, look.Cli(w.Window.Cli), ppd, Math.Max(60, right - TextX - taken));
        dc.DrawText(name, new Point(TextX, Line2));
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
        dc.DrawGeometry(look.Well, look.FramePen, shape);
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
