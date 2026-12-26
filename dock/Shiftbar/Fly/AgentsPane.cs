using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// What every agent is doing: first what needs the person, then one panel per computer with its load, its cores and, window by
/// window, the commands it runs; last the windows running nothing. A window is named once, in its CLI's colour, over what it
/// runs. Each piece is kept from one picture to the next: it changes in place, glides and fades in.
internal sealed class AgentsPane : StackPanel
{
    public const double BaseWidth = 462, CompactWidth = 420;
    public event Action<LiveSession>? TerminalClicked, ContinueClicked, KeepClicked;
    public event Action<AgentWindow>? WindowClicked;

    readonly StackPanel _items = new();
    readonly TextBlock _empty;
    readonly Dictionary<string, PaneItem> _kept = [];
    readonly Dictionary<string, PaneGroup> _groups = [];
    List<string> _order = [];

    public AgentsPane()
    {
        Width = BaseWidth;
        Margin = new Thickness(12, 0, 12, 8);
        HorizontalAlignment = HorizontalAlignment.Left;
        _empty = new TextBlock { Text = "No agent is open.", FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8.5), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 10, 20, 12) };
        Children.Add(_first);
        Children.Add(_strip);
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
            foreach (var i in _kept.Values) Frames.Stop(i.Shift);
            foreach (var g in _groups.Values) { Frames.Stop(g.Shift); Frames.Stop(g); g.Items.Children.Clear(); }
            _items.Children.Clear();
            _first.Children.Clear();
            _first.Margin = default;
            _kept.Clear();
            _groups.Clear();
            _order = [];
        }
    }

    /// Every piece in the order it is seen.
    IEnumerable<PaneItem> Pieces => _first.Children.Cast<UIElement>().Concat(_items.Children.Cast<UIElement>())
        .SelectMany(x => x is PaneGroup g ? g.Items.Children.OfType<PaneItem>() : [(PaneItem)x]);
    internal IEnumerable<AgentCard> Cards => Pieces.OfType<AgentCard>().Where(c => c.Kind != CardKind.Head);
    /// The windows' names over what they run.
    internal IEnumerable<AgentCard> Heads => Pieces.OfType<AgentCard>().Where(c => c.Kind == CardKind.Head);
    internal IEnumerable<MachineHead> MachineHeads => Pieces.OfType<MachineHead>();
    internal IReadOnlyList<string> Headings { get; private set; } = [];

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

    sealed record Piece(string Key, CardKind? Kind = null, WindowRuns? W = null, Run? Run = null, string Heading = "", bool Rule = false);
    /// Pieces that share a panel; without `Ground`, a card that is its own. `Count`: how many commands run in it.
    sealed record Block(string Key, IReadOnlyList<Piece> Pieces, bool Ground = true, Machine? Machine = null, string Name = "", int Count = 0);

    /// What is shown, top to bottom.
    static IEnumerable<Block> Plan(RunsView v, IReadOnlyDictionary<string, Ending> endings)
    {
        var now = DateTime.UtcNow;
        static bool Stopped(WindowRuns w) => w.Claude?.AtLimit == true;
        static Block Alone(WindowRuns w, CardKind kind) => new("w" + Key(w.Window), [new("w" + Key(w.Window), kind, w)], Ground: false);
        foreach (var w in v.Windows.Where(Stopped)) yield return Alone(w, CardKind.Stopped);
        foreach (var w in v.Windows.Where(w => !Stopped(w) && w.Window.Status == AgentWindow.Waiting)) yield return Alone(w, CardKind.Waiting);
        var runs = v.Windows.SelectMany(w => w.Runs.Select(r => (W: w, Run: r))).Concat(endings.Values.Select(e => (e.W, e.Run))).ToList();
        var ended = endings.Values.Select(e => e.Run).ToHashSet<Run>(ReferenceEqualityComparer.Instance);
        bool Late(Run r) => r.Overdue(now); // also of a computer out of reach: its runs keep their places
        var home = v.Machines.FirstOrDefault(m => m.Id == LocalMachine.Id) ?? v.Machines.FirstOrDefault();
        foreach (var m in Places(v))
        {
            // Windows as they came to this computer; in each, what is late first, what waits its turn last: a place, once taken, holds.
            var here = runs.Where(x => x.Run.Machine == m.Id || m == home && x.Run.Machine != Run.Unplaced && v.Machines.All(o => o.Id != x.Run.Machine)).ToList();
            var pieces = new List<Piece> { new("m" + m.Id) };
            foreach (var g in here.GroupBy(x => Key(x.W.Window)).OrderBy(g => g.Min(x => x.Run.StartedUtc)))
            {
                pieces.Add(new("h" + m.Id + g.Key, CardKind.Head, g.First().W, Rule: pieces.Count > 1));
                pieces.AddRange(g.OrderByDescending(x => Late(x.Run)).ThenBy(x => x.Run.Waiting).ThenBy(x => x.Run.StartedUtc).Select(x => new Piece(Key(x.W, x.Run), CardKind.Run, x.W, x.Run)));
            }
            yield return new("g" + m.Id, pieces, Machine: m, Name: m.Name, Count: here.Count(x => !ended.Contains(x.Run)));
        }
        // On no computer yet: they come after what runs, so that nothing above moves as they come and go.
        var next = runs.Where(x => x.Run.Machine == Run.Unplaced).OrderBy(x => x.Run.StartedUtc).ToList();
        if (next.Count > 0) yield return new("next", [new("next", Heading: "Up next"), .. next.Select(x => new Piece(Key(x.W, x.Run), CardKind.Run, x.W, x.Run))], Name: "Up next", Count: next.Count);
        var rest = v.Windows.Where(w => w.Runs.Count == 0 && !Stopped(w) && w.Window.Status != AgentWindow.Waiting && !endings.Values.Any(e => Key(e.W.Window) == Key(w.Window))).ToList();
        var title = rest.Count < v.Windows.Count ? "Other windows" : "Windows";
        if (rest.Count > 0) yield return new("rest", [new("rest", Heading: title), .. rest.Select(w => new Piece("w" + Key(w.Window), CardKind.Quiet, w))], Name: title);
    }

    public void Update(RunsView v, Func<LiveSession, WindowText> textOf, bool animate)
    {
        _shown = (v, textOf);
        Part(v, animate);
        _empty.Visibility = v.Windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Foreground = Look.Current.Muted;

        double Seen(FrameworkElement e) => e.TranslatePoint(new Point(0, 0), this).Y;
        var before = animate ? _kept.ToDictionary(c => c.Key, c => (Y: Seen(c.Value), In: _groups.FirstOrDefault(g => g.Value.Items.Children.Contains(c.Value)).Key)) : [];
        var stood = animate ? _groups.ToDictionary(g => g.Key, g => Seen(g.Value)) : [];
        var plan = Plan(v, _endings).ToList();
        Headings = [.. plan.Where(b => b.Count > 0 || b.Key == "rest").Select(b => b.Count > 0 ? $"{b.Name} {b.Count}" : b.Name)];
        var order = new List<string>();
        foreach (var b in plan)
        {
            order.Add("[" + b.Key);
            foreach (var p in b.Pieces)
            {
                order.Add(p.Key);
                _kept.TryGetValue(p.Key, out var item);
                if (p.Kind is { } kind)
                {
                    if (item is not AgentCard card) _kept[p.Key] = card = NewCard();
                    card.Update(kind, p.W!, p.Run, p.W!.Claude is { } s ? textOf(s) : null, p.Run == null || v.Known(p.Run), _endings.GetValueOrDefault(p.Key), p.Rule);
                }
                else if (b.Machine is { } m)
                {
                    if (item is not MachineHead head) _kept[p.Key] = head = new MachineHead(_compact) { Width = Width, Live = _live };
                    // Only of this moment: what is over has let go of its cores.
                    head.Update(m, [.. b.Pieces.Where(x => x.Run is { Waiting: false } && !_endings.ContainsKey(x.Key)).Select(x => (x.Key, x.W!.Window.Cli, x.Run!.Workers > 0 ? x.Run.Workers : x.Run.Cores)).Where(x => x.Item3 > 0)]);
                }
                else
                {
                    if (item is not PaneHeading h) _kept[p.Key] = h = new PaneHeading { Width = Width };
                    h.Update(p.Heading);
                }
            }
        }
        if (order.SequenceEqual(_order)) return;
        _order = order;
        foreach (var gone in _kept.Keys.Except(plan.SelectMany(b => b.Pieces).Select(p => p.Key)).ToList()) { Frames.Stop(_kept[gone].Shift); _kept.Remove(gone); }
        foreach (var g in _groups.Values) g.Items.Children.Clear();
        _items.Children.Clear();
        _first.Children.Clear();
        foreach (var gone in _groups.Keys.Except(plan.Where(b => b.Ground).Select(b => b.Key)).ToList()) { Frames.Stop(_groups[gone].Shift); _groups.Remove(gone); }
        foreach (var b in plan)
        {
            if (!b.Ground) { (_compact ? _first : _items).Children.Add(_kept[b.Pieces[0].Key]); continue; }
            if (!_groups.TryGetValue(b.Key, out var g)) _groups[b.Key] = g = new PaneGroup();
            foreach (var p in b.Pieces) g.Items.Children.Add(_kept[p.Key]);
            _items.Children.Add(g);
        }
        _first.Margin = new Thickness(0, 0, 0, _first.Children.Count > 0 ? 2 : 0);
        if (!animate) return;
        UpdateLayout();
        foreach (var b in plan)
        {
            double carried = 0;
            var ground = b.Ground ? _groups[b.Key] : null;
            var place = ground != null ? Seen(ground) - ground.Shift.Y : 0;
            if (ground != null && stood.TryGetValue(b.Key, out var was)) ground.Glide(carried = was - place);
            else ground?.Appear();
            var visitors = false;
            foreach (var p in b.Pieces)
            {
                var c = _kept[p.Key];
                var at = Seen(c) - c.Shift.Y - (ground?.Shift.Y ?? 0);
                if (before.TryGetValue(p.Key, out var from))
                {
                    c.Glide(from.Y - at - carried);
                    visitors |= ground != null && from.In != b.Key;
                }
                else if (ground == null || stood.ContainsKey(b.Key)) c.Appear(); // with a new panel, all of it comes at once
            }
            if (ground != null) SetZIndex(ground, visitors ? 1 : 0); // what comes over from another panel passes above the rest
        }
    }

    AgentCard NewCard()
    {
        var card = new AgentCard(_compact) { Width = Width, Live = _live };
        card.TerminalClicked += s => TerminalClicked?.Invoke(s);
        card.ContinueClicked += s => ContinueClicked?.Invoke(s);
        card.KeepClicked += s => KeepClicked?.Invoke(s);
        card.Clicked += x => WindowClicked?.Invoke(x);
        return card;
    }

    bool _live;
    /// On screen, with Windows' animations on: the lights breathe and the progress moves on by itself.
    public bool Live
    {
        get => _live;
        set { if (_live == value) return; _live = value; foreach (var c in Pieces) if (c is AgentCard a) a.Live = value; else if (c is MachineHead m) m.Live = value; }
    }

    /// Once a second while on screen: the running times move on.
    public void Tick() { foreach (var c in Cards) c.Tick(); }

    public void Restyle()
    {
        foreach (var c in _kept.Values) { c.InvalidateVisual(); (c as AgentCard)?.Tick(); (c as MachineHead)?.Cores.Restyle(); }
        foreach (var g in _groups.Values) g.InvalidateVisual();
        _empty.Foreground = Look.Current.Muted;
    }
}

/// What Shiftbar knows of a Claude window beyond its runs: the line on the right, whether it is a warning, and where a
/// stopped one can go on. `Account`: the one it runs on, when that is not the one in use. `Kept`: the account it stays on
/// whatever Shiftbar switches; `KeepTip`: what a click on its pin does (null: no pin).
internal sealed record WindowText(string? State, bool Warn, string? ContinueLabel, string? Account = null, string? Kept = null, string? KeepTip = null);

/// One piece of the column, which moves to its new place instead of jumping there.
internal abstract class PaneItem : Canvas
{
    public readonly TranslateTransform Shift = new();

    protected PaneItem() => RenderTransform = Shift;

    public void Glide(double dy) => Slide.Glide(Shift, dy);
    public void Appear() => Slide.Appear(this, Shift);

    protected double Ppd => VisualTreeHelper.GetDpi(this).PixelsPerDip;
}

/// What a panel that is no computer's holds.
internal sealed class PaneHeading : PaneItem
{
    string _text = "";

    public PaneHeading() => Height = 30;

    public void Update(string text) { if (_text == text) return; _text = text; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc) => dc.DrawText(Ink.Line(_text, 8.25, true, Look.Current.Muted, Ppd), new Point(14, 9));
}

internal enum CardKind { Stopped, Waiting, Head, Run, Quiet }

/// One command an agent runs, or one window: the name over what it runs, or stopped at a limit, waiting for its person, or
/// running nothing. A click brings the window up; a stopped one offers to go on.
internal sealed class AgentCard : PaneItem
{
    public event Action<LiveSession>? TerminalClicked, ContinueClicked, KeepClicked;
    public event Action<AgentWindow>? Clicked;

    const double Pad = 14, Radius = Look.Corner;
    readonly bool _slim;
    readonly double TextX, TitlePt, MetaPt, ClockPt, Line1, Line2, DotY;
    bool _rule;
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
        (TextX, TitlePt, MetaPt, ClockPt, Line1, Line2, DotY) = slim ? (31, 9, 8, 8.25, 4, 21, 12.5) : (32, 9.6, 8.25, 8.75, 2, 20, 11.5);
        Background = Brushes.Transparent;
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
        SetLeft(_light, Pad + 4 - LiveLight.Half);
        SetTop(_light, DotY - LiveLight.Half);
        _line.Place(TextX, _slim ? Height - 3 : Height - 4, Width - Pad - TextX, 2);
        if (!going || r.Estimate is not { } e || _ending is { Ok: null }) { _line.Show(null, 0, 0, false); return; }
        var gone = ((_ending?.AtUtc ?? now) - r.StartedUtc).TotalSeconds;
        if (_ending is { Ok: false }) _line.Show(look.Critical, Math.Clamp(gone / e, 0.02, 1), 0, false); // it stops where it failed
        else if (_ending != null) _line.Finish(_live);
        else _line.Show(late ? look.Lamp : look.Cli(_w!.Window.Cli), late ? 1 : Math.Clamp(gone / e, 0.02, 1), late ? 0 : e - gone, _live);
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

    public void Update(CardKind kind, WindowRuns w, Run? run, WindowText? text, bool known, AgentsPane.Ending? ending = null, bool rule = false)
    {
        var same = _rule == rule && _ending == ending && _w != null && _kind == kind && _w.Window == w.Window && _w.Claude == w.Claude && _run == run && _text == text && _known == known;
        (_kind, _w, _run, _text, _known, _rule) = (kind, w, run, text, known, rule);
        if (same) return;
        if (ending != null && _ending == null && _live)
        {
            _tick.Set(1, 420, Motion.Settle, Motion.Now);
            var leave = new Tween(1);
            leave.Set(0, Motion.Normal, Motion.Settle, Motion.Now, delay: AgentsPane.Farewell.TotalMilliseconds - Motion.Normal);
            Frames.Run(_tickOwner, now => { if (!_tick.Done(now)) InvalidateVisual(); if (_ending == null) return false; Leave(leave.Value(now)); if (_tick.Done(now) && Opacity == 1) InvalidateVisual(); return !leave.Done(now); });
        }
        else if (ending != null && _ending == null) _tick.Snap(1);
        else if (ending == null && _ending != null) { Frames.Stop(_tickOwner); Opacity = 1; ClipToBounds = false; _tick.Snap(0); }
        _ending = ending;
        Height = Tall(kind);
        Margin = new Thickness(0, 0, 0, Below(kind));
        Children.Clear();
        _continue = _terminal = _keep = null;
        if (kind == CardKind.Run) { Children.Add(_line); Children.Add(_light); Lights(); }
        var edge = Width - Pad + 5;
        if (kind == CardKind.Stopped && w.Claude is { } stopped && text?.ContinueLabel is { } go)
        {
            if (_slim) go = "Continue";
            _continue = new Pill(go, PillStyle.Primary, pt: 8.25, semibold: true, height: _slim ? 25 : 28);
            _continue.Width = Ink.Width(go, 8.25, semibold: true) + 24;
            edge = Width - Pad - _continue.Width;
            SetLeft(_continue, edge);
            SetTop(_continue, _slim ? 8 : 13);
            _continue.Click += () => ContinueClicked?.Invoke(stopped);
            Children.Add(_continue);
            edge -= 4;
        }
        if (w.Claude is { } s && kind != CardKind.Run) // of a window that runs something, beside its name
        {
            _terminal = new Pill("", PillStyle.Icon, Ui.Terminal, height: 24) { Width = 24, ToolTip = "New terminal in this folder", Opacity = 0, IsHitTestVisible = false };
            SetLeft(_terminal, edge - 24);
            SetTop(_terminal, kind == CardKind.Head ? HeadY - 4 : (Height - 24) / 2);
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
        InvalidateVisual();
    }

    /// 1 here, 0 gone: it fades and folds up at once, so that what is under it is there when it is gone.
    void Leave(double left)
    {
        Opacity = Math.Clamp(left * 1.6 - 0.6, 0, 1);
        if (left >= 1) return;
        ClipToBounds = true;
        Height = Tall(CardKind.Run) * left;
    }

    double Tall(CardKind kind) => _slim ? kind switch { CardKind.Run => 27, CardKind.Head => 28, CardKind.Stopped => 41, CardKind.Waiting => 30, _ => 24 }
        : kind switch { CardKind.Run => 42, CardKind.Head => 31, CardKind.Stopped => 54, CardKind.Waiting => 38, _ => 27 };
    /// Cards of their own stand apart; the rest are rows of a panel.
    double Below(CardKind kind) => kind is CardKind.Stopped or CardKind.Waiting ? _slim ? 6 : 8 : 0;
    double HeadY => _slim ? 8 : 11;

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

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_w is not { } w || ActualHeight < 2) return; // folded up
        var look = Look.Current;
        double ppd = Ppd, width = ActualWidth, h = ActualHeight, right = width - Pad, hv = _hover.Value(Motion.Now);
        // A card's own ground; or, of a row, what lights up under the pointer.
        var shape = _kind is CardKind.Stopped or CardKind.Waiting ? new RectangleGeometry(new Rect(0.5, 0.5, width - 1, h - 1), Radius, Radius)
            : new RectangleGeometry(new Rect(5, _kind == CardKind.Head ? HeadY - 5 : 0, width - 10, _kind == CardKind.Head ? 26 : h), 6, 6);
        var name = look.Cli(w.Window.Cli);
        if (_kind == CardKind.Run) { DrawRun(dc, look, w, _run!, shape, right, hv, ppd); return; }
        if (_kind == CardKind.Head)
        {
            if (_rule) dc.DrawRectangle(look.TileEdge, null, new Rect(Pad, 3, width - 2 * Pad, 1));
            if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
            var state_ = _text?.Account is { } on ? Ink.Line(on, MetaPt, false, look.Muted, ppd, 200) : null;
            var head = Ink.Line(NameOf(w.Window), _slim ? 8.5 : 9, true, name, ppd, right - Pad - 60 - (state_?.Width ?? 0));
            dc.DrawText(head, new Point(Pad, HeadY));
            var end = Pad + head.Width;
            if (Kept != null) end = Pinned(dc, look, end, HeadY + head.Baseline, ppd);
            if (state_ != null) dc.DrawText(state_, new Point(end + 9, HeadY + head.Baseline - state_.Baseline));
            return;
        }

        var quiet = _kind == CardKind.Quiet;
        if (!quiet) look.Raise(dc, shape, look.AlertPen);
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
        _stateDrawn = StateOf();
        var state = Ink.Line(_stateDrawn, MetaPt, false, quiet ? look.Muted : look.Soft, ppd, 260); // the dot and the frame are amber: the words need not be
        if (_kind == CardKind.Stopped)
        {
            var room = (_continue != null ? GetLeft(_continue) - 10 : right) - TextX - (Kept != null ? PinW : 0);
            Dot(dc, look.Lamp, _slim ? 13 : 18, true);
            var stopped = Ink.Line(NameOf(w.Window), TitlePt, true, name, ppd, room);
            dc.DrawText(stopped, new Point(TextX, Line1 + (_slim ? 0 : 7)));
            if (Kept != null) Pinned(dc, look, TextX + stopped.Width, Line1 + (_slim ? 0 : 7) + stopped.Baseline, ppd);
            dc.DrawText(Ink.Line(_stateDrawn, MetaPt, false, look.Soft, ppd, room), new Point(TextX, Line2 + (_slim ? 0 : 9)));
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
        var at = new Point(Pad + 4, y);
        if (lit) dc.DrawEllipse(Look.Fade(c, 0.2), null, at, 7, 7);
        dc.DrawEllipse(c, null, at, lit ? 4 : 2.5, lit ? 4 : 2.5);
    }

    /// What became of it, in the place of its light: a tick that draws itself while its colour passes over the card once.
    void Mark(DrawingContext dc, Look look, AgentsPane.Ending end, Geometry shape, double ppd)
    {
        var p = _tick.Value(Motion.Now);
        var c = end.Ok switch { true => look.Ok, false => look.Critical, _ => look.Muted };
        if (end.Ok != null && p < 1) dc.DrawGeometry(Look.Fade(c, 0.16 * (1 - p)), null, shape);
        double x = Pad + 4, y = DotY;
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

    void DrawRun(DrawingContext dc, Look look, WindowRuns w, Run r, Geometry shape, double right, double hv, double ppd)
    {
        var now = _ending?.AtUtc ?? DateTime.UtcNow;
        var late = _known && _ending == null && r.Overdue(now);
        var going = _known && !r.Waiting && _ending == null;
        if (hv > 0) dc.DrawGeometry(Look.Fade(look.Hover, hv), null, shape);
        dc.PushOpacity(_known ? 1 : look.IsDark ? 0.7 : 0.85);

        if (_ending is { } end) Mark(dc, look, end, shape, ppd);
        else if (going) { } // its light is a part of its own
        else if (!_known) dc.DrawRoundedRectangle(look.Muted, null, new Rect(Pad, DotY - 1, 8, 2), 1, 1); // nobody knows
        else dc.DrawEllipse(null, look.MutedPen, new Point(Pad + 4, DotY), 3.5, 3.5);

        var bright = going || _ending is { Ok: false };
        var clock = Ink.Time(_known ? Clock.Ticker(now - r.StartedUtc) : "", ClockPt, late ? look.Warn : bright ? look.Text : look.Muted, ppd);
        var (said, warn) = RightOf(r);
        var side = Ink.Line(said, MetaPt, warn, warn ? _ending != null ? look.Critical : look.Warn : look.Muted, ppd);
        var workers = WorkersOf(r);
        // On no computer yet it is under no window's name: it says itself whose it is.
        var whose = r.Machine == Run.Unplaced ? Ink.Line(NameOf(w.Window), MetaPt, false, look.Cli(w.Window.Cli), ppd, 180) : null;
        var edge = right - Math.Max(clock.Width, _slim ? 44 : 0);
        double room;
        if (_slim)
        {
            // One line: what runs, what it was given, and how it stands when that is out of the ordinary.
            var stands = _ending != null || r.Waiting || !_known ? said : late ? "late" : null;
            var note = Ink.Line(string.Join(" · ", new[] { workers, stands }.OfType<string>().Where(t => t.Length > 0)), MetaPt, warn, warn ? _ending != null ? look.Critical : look.Warn : look.Muted, ppd);
            dc.DrawText(note, new Point(edge - 14 - note.Width, Line1 + 1));
            room = edge - 14 - note.Width - 12 - TextX;
        }
        else room = edge - 14 - TextX;
        var title = Ink.Line(r.Label, TitlePt, bright, bright ? look.Text : look.Soft, ppd, room);
        dc.DrawText(title, new Point(TextX, Line1));
        dc.DrawText(clock, new Point(right - clock.Width, Line1 + title.Baseline - clock.Baseline));
        if (!_slim)
        {
            // What only waits says so where the others say what they were given.
            var waits = r.Waiting && _ending == null && said.Length > 0;
            if (said.Length > 0 && !waits) dc.DrawText(side, new Point(right - side.Width, Line2));
            var x = TextX;
            if (whose != null) { dc.DrawText(whose, new Point(x, Line2)); x += whose.Width + 10; }
            var facts = string.Join(" · ", new[] { waits ? said : null, workers, r.Task }.OfType<string>());
            if (facts.Length > 0) dc.DrawText(Ink.Line(facts, MetaPt, false, look.Muted, ppd, Math.Max(20, right - side.Width - 12 - x)), new Point(x, Line2));
        }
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
        var hv = _hover.Value(Motion.Now);
        if (_terminal is { } t) (t.Opacity, t.IsHitTestVisible) = (hv, hv > 0.4);
        // Beside a window's name its pin is always there to be found, quietly.
        if (_keep is { } k) (k.Opacity, k.IsHitTestVisible) = _kind == CardKind.Head ? (0.45 + 0.55 * hv, true) : (hv, hv > 0.4);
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

/// How far along a run is, under its words: one strip that slides in from the left, so that it moves without being drawn again.
internal sealed class ProgressLine : Canvas
{
    readonly TranslateTransform _at = new();
    readonly Strip _strip;
    double _w, _part = -1, _left;
    (double, double, double, double)? _place;

    public ProgressLine() { IsHitTestVisible = false; _strip = new() { RenderTransform = _at }; Children.Add(_strip); }

    internal Brush? Fill => _strip.Brush;
    /// Where the strip's end is now, 0 to 1.
    internal double Part => _w <= 0 ? 0 : 1 + _at.X / _w;

    public void Place(double x, double y, double w, double thick)
    {
        if (_place == (x, y, w, thick)) return;
        _place = (x, y, w, thick);
        (_w, _part) = (w, -1);
        SetLeft(this, x);
        SetTop(this, y);
        (Width, Height) = (_strip.Width, _strip.Height) = (w, thick);
        var clip = new RectangleGeometry(new Rect(0, 0, w, thick), thick / 2, thick / 2);
        clip.Freeze();
        Clip = clip;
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
        if (_strip.Brush != null) dc.DrawRectangle(Look.Current.Track, null, new Rect(0, 0, _w, Height));
    }

    sealed class Strip : FrameworkElement
    {
        public Brush? Brush;
        protected override void OnRender(DrawingContext dc) { if (Brush != null && Width > 0) dc.DrawRoundedRectangle(Brush, null, new Rect(-8, 0, Width + 8, Height), Height / 2, Height / 2); }
    }
}

/// The header's few words on the agents: green for what runs, amber for what needs the person.
internal sealed class StatePills : Drawn
{
    IReadOnlyList<(string Text, bool? Warn)> _pills = [];
    public IReadOnlyList<(string Text, bool? Warn)> Pills => _pills;

    public StatePills() => Height = 24;

    public void Update(IReadOnlyList<(string Text, bool? Warn)> pills)
    {
        if (_pills.SequenceEqual(pills)) return;
        _pills = pills;
        Width = Math.Max(1, pills.Sum(p => Math.Ceiling(Ink.Width(p.Text, 9, true)) + 13 + 18));
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        double x = 0;
        foreach (var (text, warn) in _pills)
        {
            var ft = Ink.Line(text, 9, true, warn == true ? look.Warn : warn == false ? look.Text : look.Muted, Ppd);
            dc.DrawEllipse(warn switch { true => look.Lamp, false => look.Ok, _ => look.Faint }, null, new Point(x + 4, Height / 2 + 0.5), 3.5, 3.5);
            dc.DrawText(ft, new Point(x + 13, Math.Round((Height - ft.Height) / 2)));
            x += Math.Ceiling(ft.Width) + 13 + 18;
        }
    }
}

/// The accounts in use, one line each: whose it is, and how much of its 5 hours and its week is gone.
internal sealed class AccountStrip : Drawn
{
    const double Row = 26;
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
        var shape = Round(new Rect(0.5, 0.5, w - 1, h - 1), Look.Corner);
        look.Raise(dc, shape);
        dc.PushClip(shape);
        for (var i = 0; i < _accounts.Count; i++)
        {
            var a = _accounts[i];
            var y = i * Row;
            if (i > 0) dc.DrawRectangle(look.TileEdge, null, new Rect(14, y, w - 28, 1));
            var cli = Ink.Line(ProviderCli.Title(a.Provider), 8.25, true, look.Cli(a.Provider), ppd);
            dc.DrawText(cli, new Point(14, y + 5));
            const double meter = 98;
            dc.DrawText(Ink.Line(a.ShortName, 8.25, false, look.Soft, ppd, w - 12 - 2 * meter - 90), new Point(88, y + 5));
            var x = w - 14 - 2 * meter;
            foreach (var kind in new[] { "5h", "wk" })
            {
                x += meter;
                if (AccountRow.MetersOf(a).FirstOrDefault(m => m.Kind == kind) is not { Pct: { } pct }) continue;
                dc.DrawText(Ink.Line(kind, 7.5, false, look.Muted, ppd), new Point(x - meter + 8, y + 5.5));
                // Gone: when it is back says more than a full bar.
                if (pct >= 99.5 && Format.Left(AccountRow.LimitsOf(a).First(l => l.Kind == kind).ResetsAt, DateTimeOffset.UtcNow) is { Length: > 0 } back)
                {
                    var said = Ink.Line("back in " + back, 8, true, look.Critical, ppd);
                    dc.DrawText(said, new Point(x - said.Width, y + 5));
                    continue;
                }
                dc.DrawGeometry(look.Track, null, Round(new Rect(x - meter + 26, y + 11, 38, 4), 2));
                dc.PushOpacity(a.Usage != null ? 1 : 0.5);
                if (pct > 0.5) dc.DrawGeometry(pct >= 95 ? look.Critical : pct >= Palette.WarnPct ? look.Lamp : look.Ok, null, Round(new Rect(x - meter + 26, y + 11, Math.Max(4, 38 * Math.Min(pct, 100) / 100), 4), 2));
                dc.Pop();
                var figure = Ink.Line($"{pct:0}%", 8, false, pct >= Palette.WarnPct ? look.Meter(pct) : look.Text, ppd);
                dc.DrawText(figure, new Point(x - figure.Width, y + 5));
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

    string Tip => _compact ? "Standard view" : "Compact view";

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
