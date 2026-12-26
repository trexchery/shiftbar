using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// What every agent is doing: the computers' load on top, then a card per open window with the commands it has running.
/// Cards are kept from one picture to the next: they change in place, glide when their order changes, and fade in.
internal sealed class AgentsPane : StackPanel
{
    public const double BaseWidth = 432;
    public event Action<LiveSession>? TerminalClicked, ContinueClicked;
    public event Action<AgentWindow>? WindowClicked;

    readonly StackPanel _windows = new();
    readonly Grid _machines = new() { Margin = new Thickness(0, 0, 0, 2) };
    readonly TextBlock _empty;
    readonly Dictionary<string, WindowCard> _cards = [];
    List<string> _order = [];

    public AgentsPane()
    {
        Width = BaseWidth;
        Margin = new Thickness(2, 0, 8, 4);
        HorizontalAlignment = HorizontalAlignment.Left;
        _empty = new TextBlock { Text = "No agent is open.", FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8.5), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 10, 20, 12) };
        Children.Add(_machines);
        Children.Add(_windows);
        Children.Add(_empty);
    }

    internal IEnumerable<WindowCard> Cards => _windows.Children.OfType<WindowCard>();
    internal IEnumerable<MachineCard> MachineCards => _machines.Children.OfType<MachineCard>();

    static string Key(AgentWindow w) => $"{w.Cli}:{(w.Session.Length > 0 ? w.Session : w.Pid > 0 ? w.Pid.ToString() : w.Folder)}:{w.Pid}";

    /// `nameOf`: an account's short name, for a window on another account than the one in use.
    public void Update(RunsView v, Func<LiveSession, WindowText> textOf, bool animate)
    {
        ShowMachines(v);
        _empty.Visibility = v.Windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Foreground = Look.Current.Muted;

        var keys = new List<string>();
        var before = animate ? _cards.ToDictionary(c => c.Key, c => c.Value.TranslatePoint(new Point(0, 0), _windows).Y) : [];
        foreach (var w in v.Windows)
        {
            var key = Key(w.Window);
            if (keys.Contains(key)) continue;
            keys.Add(key);
            if (!_cards.TryGetValue(key, out var card))
            {
                card = new WindowCard();
                card.TerminalClicked += s => TerminalClicked?.Invoke(s);
                card.ContinueClicked += s => ContinueClicked?.Invoke(s);
                card.Clicked += x => WindowClicked?.Invoke(x);
                _cards[key] = card;
            }
            card.Update(w, w.Claude is { } s ? textOf(s) : null, v.Machines);
        }
        if (keys.SequenceEqual(_order)) return;
        foreach (var gone in _cards.Keys.Except(keys).ToList()) { Frames.Stop(_cards[gone].Shift); _cards.Remove(gone); }
        _windows.Children.Clear();
        foreach (var k in keys) _windows.Children.Add(_cards[k]);
        _order = keys;
        if (!animate) return;
        UpdateLayout();
        foreach (var k in keys)
        {
            var c = _cards[k];
            if (before.TryGetValue(k, out var y)) c.Glide(y - (c.TranslatePoint(new Point(0, 0), _windows).Y - c.Shift.Y));
            else c.Appear();
        }
    }

    void ShowMachines(RunsView v)
    {
        var one = v.Machines.Count == 1;
        var cards = MachineCards.ToList();
        if (cards.Count != v.Machines.Count || cards.Count > 0 && cards[0].Wide != one)
        {
            _machines.Children.Clear();
            _machines.ColumnDefinitions.Clear();
            _machines.RowDefinitions.Clear();
            for (var c = 0; c < (one ? 1 : 2); c++) _machines.ColumnDefinitions.Add(new());
            for (var r = 0; r < (v.Machines.Count + 1) / 2; r++) _machines.RowDefinitions.Add(new() { Height = GridLength.Auto });
            for (var i = 0; i < v.Machines.Count; i++)
            {
                var card = new MachineCard(one) { Margin = new Thickness(i % 2 == 0 ? 0 : 3, 0, one || i % 2 == 1 ? 0 : 3, 6) };
                Grid.SetColumn(card, i % 2);
                Grid.SetRow(card, i / 2);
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

    public void Restyle() { foreach (var c in Cards) c.InvalidateVisual(); foreach (var m in MachineCards) m.InvalidateVisual(); _empty.Foreground = Look.Current.Muted; }
}

/// What Shiftbar knows of a Claude window beyond its runs: the line on the right, whether it is a warning, and where a
/// stopped one can go on. `Account`: the one it runs on, when that is not the one in use.
internal sealed record WindowText(string? State, bool Warn, string? ContinueLabel, string? ContinueTip, string? Account = null);

/// One computer: its name, how many runs it has, and its three loads.
internal sealed class MachineCard : Drawn
{
    public readonly bool Wide;
    Machine? _m;
    int _runs;
    readonly Tween[] _bars = new Tween[3];

    public MachineCard(bool wide) { Wide = wide; Height = wide ? 34 : 88; ToolTipService.SetInitialShowDelay(this, 500); }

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
        dc.DrawGeometry(look.Tile, look.TilePen, Round(new Rect(0.5, 0.5, w - 1, h - 1), 9));
        var name = Ink.Line(m.Name, 8.5, true, m.Up ? look.Text : look.Muted, ppd, Wide ? 84 : w - 90);
        dc.DrawText(name, new Point(11, 8));
        if (!m.Up)
        {
            var off = Ink.Line("not reachable", 8, false, look.Warn, ppd);
            dc.DrawText(off, new Point(w - 11 - off.Width, 8 + name.Baseline - off.Baseline));
            if (m.Note != null) dc.DrawText(Ink.Line(m.Note, 8, false, look.Muted, ppd, w - 22), new Point(11, 30));
            return;
        }
        var figures = new[] { ("CPU", Cpu(m)), ("RAM", m.RamTotal > 0 ? $"{G(m.RamUsed)} of {G(m.RamTotal)}G" : "–"), ("Disk", m.DiskTotal > 0 ? $"{G(m.DiskFree)}G free" : "–") };
        if (Wide)
        {
            var x = 11 + 84.0;
            var part = (w - 11 - x) / 3;
            for (var i = 0; i < 3; i++, x += part)
            {
                var label = Ink.Line(figures[i].Item1, 8, false, look.Muted, ppd);
                dc.DrawText(label, new Point(x, 9));
                var pct = Ink.Line(i == 0 ? Cpu(m) : (i == 1 ? m.RamPct : m.DiskPct) is { } p ? $"{p:0}%" : "–", 8, false, look.Text, ppd);
                Bar(dc, look, x + 30, 15, part - 30 - (i == 2 ? 32 : 46), _bars[i].Value(now), i);
                dc.DrawText(pct, new Point(x + part - (i == 2 ? 0 : 14) - pct.Width, 9));
            }
            return;
        }
        var runs = Ink.Line(_runs == 0 ? "nothing running" : _runs == 1 ? "1 run" : $"{_runs} runs", 8, false, look.Muted, ppd);
        dc.DrawText(runs, new Point(w - 11 - runs.Width, 8 + name.Baseline - runs.Baseline));
        for (var i = 0; i < 3; i++)
        {
            var y = 30 + i * 18;
            dc.DrawText(Ink.Line(figures[i].Item1, 8, false, look.Muted, ppd), new Point(11, y));
            var figure = Ink.Line(figures[i].Item2, 8, false, look.Text, ppd);
            dc.DrawText(figure, new Point(w - 11 - figure.Width, y));
            Bar(dc, look, 41, y + 6, w - 41 - 11 - 66, _bars[i].Value(now), i);
        }
    }

    /// Green, amber from 75%, red from 90%. A busy processor is what it is for: its bar never turns red.
    static void Bar(DrawingContext dc, Look look, double x, double y, double width, double pct, int kind)
    {
        dc.DrawGeometry(look.Track, null, Round(new Rect(x, y, width, 4), 2));
        if (pct <= 0.5) return;
        var fill = pct >= 90 && kind != 0 ? look.Critical : pct >= (kind == 0 ? 90 : 75) ? look.Warn : look.Ok;
        dc.DrawGeometry(fill, null, Round(new Rect(x, y, Math.Max(4, width * Math.Min(pct, 100) / 100), 4), 2));
    }
}

/// One agent window: its name as its tab has it, in its CLI's colour, and under it each command it runs. A click brings
/// the window up; a stopped one offers to go on.
internal sealed class WindowCard : Canvas
{
    public event Action<LiveSession>? TerminalClicked, ContinueClicked;
    public event Action<AgentWindow>? Clicked;

    const double Pad = 11, NamePt = 9, TitlePt = 9, MetaPt = 8, ClockPt = 8.5, NameLine = 17, RunTop = 6, TitleLine = 17, MetaLine = 15;
    public readonly TranslateTransform Shift = new();
    WindowRuns? _w;
    WindowText? _text;
    IReadOnlyList<Machine> _machines = [];
    Pill? _continue, _terminal;
    bool _down;
    Tween _hover;

    public WindowCard()
    {
        Width = AgentsPane.BaseWidth;
        Margin = new Thickness(0, 0, 0, 5);
        Background = Brushes.Transparent;
        RenderTransform = Shift;
        ToolTipService.SetInitialShowDelay(this, 600);
    }

    public WindowRuns? Window => _w;
    internal Pill? ContinueButton => _continue;
    internal Pill? TerminalButton => _terminal;
    internal string Name_ => NameOf(_w!.Window);
    internal string? State => StateOf();

    public static string NameOf(AgentWindow w) => w.Name ?? (w.Folder is { Length: > 0 } f ? Path.GetFileName(f.TrimEnd('\\', '/')) is { Length: > 0 } leaf ? leaf : f : ProviderCli.Title(w.Cli));

    public void Update(WindowRuns w, WindowText? text, IReadOnlyList<Machine> machines)
    {
        var same = _w != null && _w.Window == w.Window && _w.Claude == w.Claude && _w.Runs.SequenceEqual(w.Runs) && _text == text && _machines.Select(m => (m.Id, m.Name, m.Up)).SequenceEqual(machines.Select(m => (m.Id, m.Name, m.Up)));
        (_w, _text, _machines) = (w, text, machines);
        if (same) return;
        var h = 7 + NameLine + 7 + w.Runs.Sum(r => RunTop + TitleLine + (Meta(r).Length > 0 || Right(r).Text.Length > 0 ? MetaLine : 0));
        Children.Clear();
        _continue = _terminal = null;
        if (w.Claude is { } s)
        {
            _terminal = new Pill("", PillStyle.Icon, Ui.Terminal, height: 24) { Width = 24, ToolTip = "New terminal in this folder", Opacity = 0, IsHitTestVisible = false };
            SetLeft(_terminal, Width - 6 - 24);
            SetTop(_terminal, 3.5);
            _terminal.Click += () => TerminalClicked?.Invoke(s);
            Children.Add(_terminal);
            if (text?.ContinueLabel is { } go)
            {
                _continue = new Pill(go, PillStyle.Primary, pt: 8, semibold: true, height: 26) { ToolTip = text.ContinueTip };
                _continue.Width = Ink.Width(go, 8, semibold: true) + 20;
                SetLeft(_continue, Pad);
                SetTop(_continue, h - 1);
                _continue.Click += () => ContinueClicked?.Invoke(s);
                Children.Add(_continue);
                h += 33;
            }
        }
        ShowTerminal();
        Height = h;
        Cursor = w.Window.Pid > 0 ? Cursors.Hand : null;
        ToolTip = string.Join("\n", new[] { ProviderCli.Title(w.Window.Cli) + (w.Window.Folder is { } f ? " · " + f : "") }.Concat(w.Runs.Where(r => r.Command != null).Select(r => Labels.Tidy(r.Command!))));
        InvalidateVisual();
    }

    string? _stateDrawn;
    public void Tick() { if (_w is { Runs.Count: > 0 } || _w != null && StateOf() != _stateDrawn) InvalidateVisual(); }

    // ---- Words ----

    /// Where it runs (with more than one computer), its workers, the agent's own number for it, and what it waits for.
    string Meta(Run r)
    {
        var parts = new List<string>();
        if (r.Phase != null) parts.Add(r.Phase);
        else if (r.Waiting && Away(r) == null) parts.Add("Waiting its turn");
        if (_machines.Count > 1 && _machines.FirstOrDefault(m => m.Id == r.Machine) is { } m) parts.Add(m.Name);
        if (r.Workers > 0) parts.Add(r.Workers == 1 ? "1 worker" : $"{r.Workers} workers");
        else if (r.Cores > 0) parts.Add(r.Cores == 1 ? "1 core" : $"{r.Cores} cores");
        if (r.Task != null) parts.Add(r.Task);
        return string.Join(" · ", parts);
    }

    Machine? Away(Run r) => _machines.FirstOrDefault(m => m.Id == r.Machine && !m.Up);

    (string Text, bool Warn) Right(Run r)
    {
        if (Away(r) != null || r.Estimate is not { } e || r.Waiting) return ("", false);
        var now = DateTime.UtcNow;
        if (r.Overdue(now)) return ($"late · usually {Clock.Short(e)}", true);
        var left = e - (now - r.StartedUtc).TotalSeconds;
        return left > 0 ? ($"~{(left < 55 ? Clock.Short(Math.Ceiling(left / 5) * 5) : left < 5400 ? $"{Math.Round(left / 60)}m" : Clock.Short(left))} left", false) : ("almost done", false);
    }

    string? StateOf()
    {
        if (_text?.State is { } s) return s;
        var w = _w!.Window;
        if (_w.Runs.Count > 0) return _text?.Account;
        var state = (w.Status switch { AgentWindow.Busy => "working", AgentWindow.Waiting => "waiting for you", _ => "idle" })
            + (w.SinceUtc is { } t && DateTime.UtcNow - t is { TotalMinutes: >= 1 } d ? " " + Sessions.Age(d) : "");
        return _text?.Account is { } a ? $"{state} · {a}" : state;
    }

    // ---- Picture ----

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_w is not { } w) return;
        var look = Look.Current;
        var ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double width = ActualWidth, h = ActualHeight, right = width - Pad;
        var shape = new RectangleGeometry(new Rect(0.5, 0.5, width - 1, h - 1), 9, 9);
        dc.DrawGeometry(look.Tile, look.TilePen, shape);
        var hv = _hover.Value(Motion.Now);
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);

        var edge = right;
        _stateDrawn = StateOf();
        if (_stateDrawn is { } state)
        {
            var st = Ink.Line(state, MetaPt, false, _text?.Warn == true || w.Window.Status == AgentWindow.Waiting ? look.Warn : look.Muted, ppd, 190);
            // The terminal button takes the state's place under the pointer.
            dc.PushOpacity(_terminal != null ? 1 - hv : 1);
            dc.DrawText(st, new Point(right - st.Width, 7 + Ink.Line("x", NamePt, true, look.Text, ppd).Baseline - st.Baseline));
            dc.Pop();
            edge -= st.Width + 10;
        }
        else if (_terminal != null) edge -= 24;
        dc.DrawText(Ink.Line(NameOf(w.Window), NamePt, true, look.Cli(w.Window.Cli), ppd, Math.Max(40, edge - Pad)), new Point(Pad, 7));

        var y = 7 + NameLine;
        var now = DateTime.UtcNow;
        foreach (var r in w.Runs)
        {
            y += RunTop;
            var away = Away(r) != null;
            var late = !away && r.Overdue(now);
            if (r.Waiting || away) dc.DrawEllipse(null, look.MutedPen, new Point(Pad + 4, y + 8.5), 3, 3);
            else dc.DrawEllipse(late ? look.Warn : look.Ok, null, new Point(Pad + 4, y + 8.5), 3.5, 3.5);
            var clock = away ? Ink.Line("not reachable", MetaPt, false, look.Muted, ppd) : Ink.Time(Clock.Ticker(now - r.StartedUtc), ClockPt, late ? look.Warn : look.Soft, ppd);
            dc.DrawText(clock, new Point(right - clock.Width, y + 1.5));
            const double tx = Pad + 15;
            dc.DrawText(Ink.Line(r.Label, TitlePt, false, r.Waiting || away ? look.Muted : look.Text, ppd, right - clock.Width - 12 - tx), new Point(tx, y));
            y += TitleLine;
            var meta = Meta(r);
            var (rt, warn) = Right(r);
            if (meta.Length == 0 && rt.Length == 0) continue;
            var side = Ink.Line(rt, MetaPt, false, warn ? look.Warn : look.Muted, ppd);
            if (rt.Length > 0) dc.DrawText(side, new Point(right - side.Width, y));
            if (meta.Length > 0) dc.DrawText(Ink.Line(meta, MetaPt, false, look.Muted, ppd, right - (rt.Length > 0 ? side.Width + 10 : 0) - tx), new Point(tx, y));
            y += MetaLine;
        }
    }

    // ---- Motion and pointer ----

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

    void Hover(bool on)
    {
        _hover.Set(on && _w?.Window.Pid > 0 ? 1 : 0, on ? Motion.Faster : Motion.Fast, Motion.Fade);
        ShowTerminal();
        Frames.Run(_hoverOwner, now => { ShowTerminal(); InvalidateVisual(); return !_hover.Done(now); });
    }

    readonly object _hoverOwner = new();

    void ShowTerminal()
    {
        if (_terminal == null) return;
        _terminal.Opacity = _hover.Value(Motion.Now);
        _terminal.IsHitTestVisible = _terminal.Opacity > 0.4;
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
