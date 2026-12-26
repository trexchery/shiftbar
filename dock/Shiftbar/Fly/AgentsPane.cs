using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// What every agent is doing: first what needs the person (when it is more than one: the head tells of a single one), then each
/// computer with its cores and one bar for each window at work there; last the windows running nothing. A window that runs several commands is told by one of them and opens
/// to show the rest. Each piece is kept from one picture to the next: it changes in place, glides and fades in.
internal sealed class AgentsPane : StackPanel
{
    public const double BaseWidth = 528, CompactWidth = 412;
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
        Margin = new Thickness(13, 0, 0, 0);
        HorizontalAlignment = HorizontalAlignment.Left;
        _empty = new TextBlock { Text = "No agent is open.", FontFamily = Ink.TextFamily, FontSize = Ink.Pt(8.5), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(3, 10, 20, 12) };
        Children.Add(_first);
        _strip.Width = CompactWidth;
        Children.Add(_strip);
        Children.Add(_items);
        Children.Add(_empty);
    }

    bool _compact;
    /// Compact: the windows that need their owner, over everything else.
    readonly StackPanel _first = new();
    readonly AccountStrip _strip = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 9) };
    internal AccountStrip Strip => _strip;

    /// The dense view: the accounts in use as one line each, the computers as another, and the bars slimmer.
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
    internal IEnumerable<AgentCard> Cards => Pieces.OfType<AgentCard>();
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
    void Part(RunsView? before, RunsView v, bool animate)
    {
        var now = DateTime.UtcNow;
        var live = v.Windows.SelectMany(w => w.Runs).Select(r => r.Id).ToHashSet();
        foreach (var k in _endings.Where(e => !animate || live.Contains(e.Value.Run.Id) || now - e.Value.AtUtc >= Stay).Select(e => e.Key).ToList()) _endings.Remove(k);
        if (animate && before != null)
            foreach (var w in before.Windows)
                foreach (var r in w.Runs)
                    // One that never got its turn was called off, and of a computer that went quiet nobody knows.
                    if (!r.Waiting && !live.Contains(r.Id) && v.Machines.Any(m => m.Id == r.Machine && m.Up))
                        _endings[Key(w, r)] = new(w, r, v.Ended.TryGetValue(r.Id, out var ok) ? ok : null, now);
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

    /// `Run`: of a window, the command it is told by; `More`: how many others it runs, shown under it once `Open`; `Workers`: what
    /// all of them were given; `Leaves`: nothing else is left of it.
    internal sealed record Piece(string Key, CardKind? Kind = null, WindowRuns? W = null, Run? Run = null, string Heading = "", int More = 0, int Workers = 0, bool Open = false, bool Leaves = true);
    /// Pieces that share a panel; without `Ground`, a card that is its own. `Count`: how many commands run in it.
    sealed record Block(string Key, IReadOnlyList<Piece> Pieces, bool Ground = true, Machine? Machine = null, string Name = "", int Count = 0);

    const string Rest = "rest";
    internal PaneHeading? Folded => _kept.GetValueOrDefault(Rest) as PaneHeading;
    /// The windows whose other commands are shown, and `Rest`: those that run nothing.
    readonly HashSet<string> _open = [];

    /// What a run was given; measured, where nobody said. Whatever runs is one at least.
    internal static int WorkersOf(Run r) => r.Waiting ? 0 : r.Workers > 0 ? r.Workers : Math.Max(1, r.Cores);

    /// The windows that wait for their person: stopped at a limit, or with a question.
    internal static IEnumerable<WindowRuns> Needing(RunsView v) => v.Windows.Where(w => w.Claude?.AtLimit == true || w.Window.Status == AgentWindow.Waiting);

    /// What is shown, top to bottom.
    IEnumerable<Block> Plan(RunsView v)
    {
        var (now, endings) = (DateTime.UtcNow, _endings);
        static bool Stopped(WindowRuns w) => w.Claude?.AtLimit == true;
        static Block Alone(WindowRuns w, CardKind kind) => new("w" + Key(w.Window), [new("w" + Key(w.Window), kind, w)], Ground: false);
        if (_compact || Needing(v).Take(2).Count() > 1)
        {
            foreach (var w in v.Windows.Where(Stopped)) yield return Alone(w, CardKind.Stopped);
            foreach (var w in v.Windows.Where(w => !Stopped(w) && w.Window.Status == AgentWindow.Waiting)) yield return Alone(w, CardKind.Waiting);
        }
        var runs = v.Windows.SelectMany(w => w.Runs.Select(r => (W: w, Run: r))).Concat(endings.Values.Select(e => (e.W, e.Run))).DistinctBy(x => Key(x.W, x.Run)).ToList();
        var ended = endings.Values.Select(e => e.Run).ToHashSet<Run>(ReferenceEqualityComparer.Instance);
        // Windows as they came; each is told by what is late, else by what has run longest: a place, once taken, holds.
        IEnumerable<Piece> Lines(string place, IEnumerable<(WindowRuns W, Run Run)> here)
        {
            foreach (var g in here.GroupBy(x => Key(x.W.Window)).OrderBy(g => g.Min(x => x.Run.StartedUtc)))
            {
                var all = g.OrderByDescending(x => x.Run.Overdue(endings.TryGetValue(Key(x.W, x.Run), out var e) ? e.AtUtc : now)).ThenBy(x => x.Run.Waiting).ThenBy(x => x.Run.StartedUtc).ToList();
                var going = all.Where(x => !ended.Contains(x.Run)).ToList();
                var key = "h" + place + g.Key;
                var (lead, more) = (all[0], going.Count(x => x.Run != all[0].Run));
                var open = more > 0 && _open.Contains(key);
                yield return new(key, CardKind.Window, lead.W, lead.Run, More: more, Workers: going.Sum(x => WorkersOf(x.Run)), Open: open, Leaves: going.Count == 0);
                if (open) foreach (var x in all.Skip(1)) yield return new(Key(x.W, x.Run), CardKind.Run, x.W, x.Run, Workers: WorkersOf(x.Run));
            }
        }
        var home = v.Machines.FirstOrDefault(m => m.Id == LocalMachine.Id) ?? v.Machines.FirstOrDefault();
        foreach (var m in Places(v))
        {
            var here = runs.Where(x => x.Run.Machine == m.Id || m == home && x.Run.Machine != Run.Unplaced && v.Machines.All(o => o.Id != x.Run.Machine)).ToList();
            yield return new("g" + m.Id, [new("m" + m.Id), .. Lines(m.Id, here)], Machine: m, Name: m.Name, Count: here.Count(x => !ended.Contains(x.Run)));
        }
        // On no computer yet: they come after what runs, so that nothing above moves as they come and go.
        var next = runs.Where(x => x.Run.Machine == Run.Unplaced).ToList();
        if (next.Count > 0) yield return new("next", [new("next", Heading: "Up next"), .. Lines("", next)], Name: "Up next", Count: next.Count);
        var rest = v.Windows.Where(w => w.Runs.Count == 0 && !Stopped(w) && w.Window.Status != AgentWindow.Waiting && !endings.Values.Any(e => Key(e.W.Window) == Key(w.Window))).DistinctBy(w => Key(w.Window)).ToList();
        // Those that run nothing are a single small line until asked for.
        if (rest.Count > 0)
        {
            var open = _open.Contains(Rest);
            var line = $"{rest.Count}{(rest.Count < v.Windows.DistinctBy(w => Key(w.Window)).Count() ? " more" : "")} window{(rest.Count > 1 ? "s" : "")}";
            yield return new(Rest, [new(Rest, Heading: line, More: rest.Count, Open: open), .. open ? rest.Select(w => new Piece("w" + Key(w.Window), CardKind.Quiet, w)) : []]);
        }
    }

    public void Update(RunsView v, Func<LiveSession, WindowText> textOf, bool animate)
    {
        Part(_shown?.V, v, animate);
        _shown = (v, textOf);
        _empty.Visibility = v.Windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _empty.Foreground = Look.Current.Muted;

        double Seen(FrameworkElement e) => e.TranslatePoint(new Point(0, 0), this).Y;
        var before = animate ? _kept.ToDictionary(c => c.Key, c => (Y: Seen(c.Value), In: _groups.FirstOrDefault(g => g.Value.Items.Children.Contains(c.Value)).Key)) : [];
        var stood = animate ? _groups.ToDictionary(g => g.Key, g => Seen(g.Value)) : [];
        // A line is on the panel once, whatever two sources say of the same thing.
        var once = new HashSet<string>();
        var plan = Plan(v).Select(b => b with { Pieces = [.. b.Pieces.Where(p => once.Add(p.Key))] }).Where(b => b.Pieces.Count > 0).ToList();
        Density = Dense(plan.SelectMany(b => b.Pieces).ToList(), plan.Count(b => b.Machine != null), plan.Count);
        Headings = [.. plan.Where(b => b.Count > 0).Select(b => $"{b.Name} {b.Count}")];
        var order = new List<string>();
        foreach (var b in plan)
        {
            order.Add("[" + b.Key);
            foreach (var p in b.Pieces)
            {
                order.Add(p.Key);
                _kept.TryGetValue(p.Key, out var item);
                if (p.Kind != null)
                {
                    if (item is not AgentCard card) _kept[p.Key] = card = NewCard();
                    card.Density = Density;
                    card.Update(p, p.W!.Claude is { } s ? textOf(s) : null, p.Run == null || v.Known(p.Run), p.Run is { } r ? _endings.GetValueOrDefault(Key(p.W, r)) : null);
                }
                else if (b.Machine is { } m)
                {
                    if (item is not MachineHead head) _kept[p.Key] = head = new MachineHead(_compact) { Width = Width };
                    // Only of this moment: what is over has let go of its cores.
                    head.Update(m, [.. b.Pieces.Where(x => x is { Kind: CardKind.Window, Workers: > 0 }).Select(x => (x.Key, x.W!.Window.Cli, x.Workers))]);
                }
                else
                {
                    if (item is not PaneHeading h) _kept[p.Key] = h = NewHeading(p);
                    h.Update(p.Heading, p.Open);
                }
            }
        }
        if (order.SequenceEqual(_order)) return;
        _order = [];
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
        _order = order; // only now: had anything gone wrong on the way, the next picture does it all again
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

    double _room = 540;
    /// How tall the pane may be without scrolling.
    public double Room { get => _room; set { if (Math.Abs(_room - value) < 1) return; _room = value; if (_shown is { } s) Update(s.V, s.TextOf, false); } }
    /// How close the bars stand: 0 at ease (the compact view starts at 1), 2 as many as can be. They draw together before the pane has to scroll.
    internal int Density { get; private set; }

    int Dense(IReadOnlyList<Piece> pieces, int machines, int blocks)
    {
        double At(int d) => machines * 64 + blocks * 8 + pieces.Where(p => p.Heading.Length > 0).Count() * 30 + pieces.Where(p => p.Kind != null).Sum(p => AgentCard.TallOf(p.Kind!.Value, d) + AgentCard.GapOf(d));
        // Back to more room only when there is some to spare: a command that comes and goes moves nothing.
        var over = _strip.Visibility == Visibility.Visible ? _strip.Height + 9 : 0;
        for (var d = _compact ? 1 : 0; d < 2; d++) if (At(d) + over + (d < Density ? 40 : 0) <= _room + 8) return d;
        return 2;
    }

    AgentCard NewCard()
    {
        var card = new AgentCard(_compact) { Width = Width, Live = _live };
        card.TerminalClicked += s => TerminalClicked?.Invoke(s);
        card.ContinueClicked += s => ContinueClicked?.Invoke(s);
        card.KeepClicked += s => KeepClicked?.Invoke(s);
        card.Clicked += x => WindowClicked?.Invoke(x);
        card.MoreClicked += c =>
        {
            Fold(_kept.First(k => k.Value == c).Key);
        };
        return card;
    }

    PaneHeading NewHeading(Piece p)
    {
        var h = new PaneHeading(folds: p.More > 0) { Width = Width };
        h.Clicked += () => Fold(p.Key);
        return h;
    }

    void Fold(string key)
    {
        if (!_open.Remove(key)) _open.Add(key);
        if (_shown is { } s) Update(s.V, s.TextOf, _live);
    }

    bool _live;
    /// On screen, with Windows' animations on. Nothing moves by itself: only what changes does, while it changes.
    public bool Live
    {
        get => _live;
        set { if (_live == value) return; _live = value; foreach (var c in Cards) c.Live = value; }
    }

    /// Once a second while on screen: the running times move on.
    public void Tick() { foreach (var c in Cards) c.Tick(); }

    public void Restyle()
    {
        foreach (var c in _kept.Values) { c.InvalidateVisual(); (c as MachineHead)?.Cores.Restyle(); }
        foreach (var g in _groups.Values) g.InvalidateVisual();
        _empty.Foreground = Look.Current.Muted;
    }
}

/// What Shiftbar knows of a Claude window beyond its runs: the line on the right, whether it is a warning, and where a
/// stopped one can go on. `Account`: the one it runs on, when that is not the one in use. `Kept`: the account it stays on
/// whatever Shiftbar switches; `KeepTip`: what a click on its pin does (null: no pin).
internal sealed record WindowText(string? State, bool Warn, string? ContinueLabel, string? Account = null, string? Kept = null, string? KeepTip = null, string Brief = "at its limit");

/// One piece of the column, which moves to its new place instead of jumping there.
internal abstract class PaneItem : Canvas
{
    public readonly TranslateTransform Shift = new();

    protected PaneItem() => RenderTransform = Shift;

    public void Glide(double dy) => Slide.Glide(Shift, dy);
    public void Appear() => Slide.Appear(this, Shift);

    protected double Ppd => VisualTreeHelper.GetDpi(this).PixelsPerDip;
}

/// What a panel that is no computer's holds; or, small, how many are folded away under it.
internal sealed class PaneHeading : PaneItem
{
    readonly bool _folds;
    string _text = "";
    bool _open, _down;

    public event Action? Clicked;

    public PaneHeading(bool folds = false)
    {
        (Height, _folds) = (folds ? 28 : 30, folds);
        if (!folds) return;
        Cursor = Cursors.Hand;
        Focusable = true;
    }

    internal string Text => _text;

    public void Update(string text, bool open = false) { if ((_text, _open) == (text, open)) return; (_text, _open) = (text, open); InvalidateVisual(); }

    internal void Press() => Clicked?.Invoke();
    protected override void OnKeyDown(KeyEventArgs e) { if (_folds && e.Key is (Key.Space or Key.Enter)) { e.Handled = true; Press(); } base.OnKeyDown(e); }

    protected override void OnMouseEnter(MouseEventArgs e) { InvalidateVisual(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(MouseEventArgs e) { _down = false; InvalidateVisual(); base.OnMouseLeave(e); }
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { if (_folds) _down = e.Handled = true; base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { if (_down) { _down = false; e.Handled = true; Press(); } base.OnMouseLeftButtonUp(e); }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        if (!_folds) { dc.DrawText(Ink.Line(_text, 10.5, true, look.Soft, Ppd), new Point(1, 5)); return; }
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, Width, Height));
        var ink = IsMouseOver ? look.Text : look.Muted;
        var t = Ink.Line(_text, 9, false, ink, Ppd);
        dc.DrawText(t, new Point(1, (Height - t.Height) / 2));
        var chevron = Ink.Line(_open ? "\uE70E" : "\uE70D", 6.5, false, ink, Ppd, icon: true);
        dc.DrawText(chevron, new Point(1 + t.Width + 6, (Height - chevron.Height) / 2 + 1));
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
