using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// What every agent is doing: first what needs the person, then the accounts, then each computer with its cores and one bar
/// for each window at work there; last, folded, the windows running nothing. A window that runs several commands is told by one of
/// them and opens to show the rest. Each piece is kept from one picture to the next: it changes in place, glides and fades in.
internal sealed partial class AgentsPane : StackPanel
{
    public const double BaseWidth = Measures.List;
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
        _empty = new TextBlock { Text = "No agent is open. Start one in any terminal and it shows up here.", FontFamily = Ink.TextFamily, FontSize = Ink.Pt(9), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(1, 10, 0, 12) };
        Children.Add(_flights);
        SetZIndex(_flights, 9);
        Children.Add(_lifted);
        SetZIndex(_lifted, 10);
        Children.Add(_first);
        _strip.Width = BaseWidth;
        Children.Add(_strip);
        foreach (var a in new[] { Clis, Ask, Last }) a.Pressed += what => SetupPressed?.Invoke(what);
        Choices.Pressed += what => SetupPressed?.Invoke(what);
        foreach (var x in new UIElement[] { Clis, Choices, Ask, _items, Last, _empty }) _rest.Children.Add(x);
        Children.Add(_rest);
        Children.Add(Settings.View);
        Settings.View.Visibility = Visibility.Collapsed;
        Settings.View.Margin = new Thickness(0, 1, 0, 0);
        LayoutUpdated += (_, _) =>
        {
            // The settings scroll by themselves, in the room the accounts leave.
            if (!InSettings || Sight?.Invoke() is not { Tall: > 0 } sight) return;
            var room = Math.Max(140, sight.Tall - Settings.View.TranslatePoint(default, this).Y);
            if (Math.Abs(Settings.View.MaxHeight - room) > 0.5) Settings.View.MaxHeight = room;
        };
    }

    /// All that the settings take the place of.
    readonly StackPanel _rest = new();
    public readonly SettingsList Settings = new();
    public bool InSettings { get; private set; }

    /// The settings instead of the computers and windows, or those again.
    public void ShowSettings(bool on, bool animate)
    {
        if (InSettings == on) return;
        InSettings = on;
        _rest.Visibility = _flights.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        Settings.View.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        FrameworkElement now = on ? Settings.View : _rest;
        if (now.RenderTransform is not TranslateTransform shift || shift.IsFrozen) now.RenderTransform = shift = new();
        if (animate) Slide.Appear(now, shift);
    }

    readonly Flights _flights = new();
    internal Flights Flights => _flights;
    /// How each window's work stood with the other computers at the last picture, and since when it is at work there.
    readonly Dictionary<string, (Trip Trip, DateTime SinceUtc)> _trips = [];
    /// Its workers have only just come: all of them are shown at work, before the processor's load tells how many are.
    static readonly TimeSpan Fresh = TimeSpan.FromSeconds(4);

    /// The windows that need their owner, over everything else.
    readonly StackPanel _first = new();
    readonly AccountStrip _strip = new() { Margin = new Thickness(0, 0, 0, 5) };
    internal AccountStrip Strip => _strip;
    /// The setup's questions: the CLIs, while none has an account; over the computers; and under them.
    internal readonly Asks Clis = new(BaseWidth), Ask = new(BaseWidth), Last = new(BaseWidth);
    public event Action<string>? SetupPressed;
    /// The first start's switches, the very ones of Settings.
    internal readonly Sheet Choices = new() { Width = BaseWidth };
    bool _welcome, _wrong;

    /// `welcome`: the first start stands in place of the accounts and windows.
    public void ShowSetup(SetupView? clis, SetupView? now, bool welcome)
    {
        var choose = welcome && now != null;
        Choices.Show(choose ? Lines(now!) : [], after: 6);
        Clis.Show(clis);
        Ask.Show(now is { Last: false } && !choose ? now : null);
        Last.Show(now is { Last: true } ? now : null);
        (_welcome, _wrong) = (welcome, clis != null);
        _strip.Visibility = !welcome && _strip.Apps.Any() ? Visibility.Visible : Visibility.Collapsed;
        _items.Visibility = welcome ? Visibility.Collapsed : Visibility.Visible;
        ShowEmpty();
    }

    void ShowEmpty() => _empty.Visibility = !_welcome && !_wrong && _shown is { } s && s.V.Windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    static IReadOnlyList<Line> Lines(SetupView view) => [.. view.Rows.Select(r => r.Strip ? new Line(r.Key, LineKind.Choices, r.Text) { Choices = [.. r.Buttons.Select(b => new Choice(b.Do, b.Text, b.Primary))] }
        : r.Buttons.Length == 0 && r.On == null ? new Line(r.Key, LineKind.Note, r.Note ?? "")
        : r.On is { } on ? new Line(r.Key, LineKind.Bar, r.Text, r.Note ?? "", r.Buttons[0].Do) { On = on, Dim = r.Dim }
        : r.Icon == "pc" ? new Line(r.Key, LineKind.Bar, r.Text, r.Note ?? "", r.Buttons[0].Do) { Icon = "\uE7F4" }
        : new Line(r.Key, LineKind.Ask, "", r.Note ?? "") { Choices = [new(r.Buttons[0].Do, r.Buttons[0].Text)], Before = 0 })];

    /// Every piece in the order it is seen.
    IEnumerable<PaneItem> Pieces => _first.Children.Cast<UIElement>().Concat(_items.Children.Cast<UIElement>())
        .SelectMany(x => x is PaneGroup g ? g.Items.Children.OfType<PaneItem>() : [(PaneItem)x]);
    /// All that leaves an edge where the list has no room for it.
    internal IEnumerable<FrameworkElement> Edged => _first.Children.Cast<FrameworkElement>().Concat(_strip.Apps).Concat(new[] { Clis, Ask }.Where(a => a.Open))
        .Concat(_items.Children.Cast<UIElement>().SelectMany(x => x is PaneGroup g ? g.Items.Children.Cast<FrameworkElement>() : [(FrameworkElement)x])).Append(Last).Where(e => e is IEdged && e is not Asks { Open: false });
    internal IEnumerable<AgentCard> Cards => Pieces.OfType<AgentCard>();
    internal IEnumerable<MachineHead> MachineHeads => Pieces.OfType<MachineHead>();
    internal IReadOnlyList<string> Headings { get; private set; } = [];

    static string Key(AgentWindow w) => $"{w.Cli}:{(w.Session.Length > 0 ? w.Session : w.Pid > 0 ? w.Pid.ToString() : w.Folder)}:{w.Pid}";

    /// The other computers first, this one last, unless they were dragged elsewhere, whatever each is doing: a place on screen never
    /// moves by itself.
    IEnumerable<Machine> Places(RunsView v) => Arrangement.Show(v.Machines.OrderBy(m => m.Id == LocalMachine.Id), m => m.Id, _machines ?? Order.Machines);

    /// A run that has just ended keeps its card for a moment, ticked off, so that the eye sees what became of it.
    internal sealed record Ending(WindowRuns W, Run Run, bool? Ok, DateTime AtUtc)
    {
        /// When its card goes, where that is not after the usual moment: its workers are still flying home.
        public DateTime? GoesUtc { get; set; }
    }
    bool Over(Ending e) => DateTime.UtcNow >= (e.GoesUtc ?? e.AtUtc + Stay);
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
        foreach (var k in _endings.Where(e => !animate || live.Contains(e.Value.Run.Id) || Over(e.Value)).Select(e => e.Key).ToList()) _endings.Remove(k);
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
                if (_shown is not { } s || !_endings.Values.Any(Over)) return;
                Update(s.V, s.TextOf, _live);
            };
        }
        _leaving.Start();
    }

    /// `Run`: of a window, the command it is told by; `More`: how many others it runs; once `Open`, all of them stand under it and it only heads them; `Workers`: what
    /// all of them were given; `Leaves`: nothing else is left of it.
    internal sealed record Piece(string Key, CardKind? Kind = null, WindowRuns? W = null, Run? Run = null, string Heading = "", int More = 0, int Workers = 0, bool Open = false, bool Leaves = true, Trip Trip = Trip.None, string Where = "");
    /// How a window's work stands with another computer: on its way there, at work there, or on its way back.
    internal enum Trip { None, Going, There, Returning }
    /// Pieces that share a panel; without `Ground`, a card that is its own. `Count`: how many commands run in it; `Working`: how
    /// many windows are at work there.
    sealed record Block(string Key, IReadOnlyList<Piece> Pieces, bool Ground = true, Machine? Machine = null, string Name = "", int Count = 0, int Working = 0);

    /// The windows whose commands are shown one by one.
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
        foreach (var w in v.Windows.Where(Stopped)) yield return Alone(w, CardKind.Stopped);
        foreach (var w in v.Windows.Where(w => !Stopped(w) && w.Window.Status == AgentWindow.Waiting)) yield return Alone(w, CardKind.Waiting);
        var runs = v.Windows.SelectMany(w => w.Runs.Select(r => (W: w, Run: r))).Concat(endings.Values.Select(e => (e.W, e.Run))).DistinctBy(x => Key(x.W, x.Run)).ToList();
        var ended = endings.Values.Select(e => e.Run).ToHashSet<Run>(ReferenceEqualityComparer.Instance);
        // Windows as they came; each is told by what is late, else by what has run longest: a place, once taken, holds.
        IEnumerable<Piece> Lines(string place, IEnumerable<(WindowRuns W, Run Run)> here, string where = "")
        {
            foreach (var g in here.GroupBy(x => Key(x.W.Window)).OrderBy(g => g.Min(x => x.Run.StartedUtc)))
            {
                var all = g.OrderByDescending(x => x.Run.Overdue(endings.TryGetValue(Key(x.W, x.Run), out var e) ? e.AtUtc : now)).ThenBy(x => x.Run.Waiting).ThenBy(x => x.Run.StartedUtc).ToList();
                var going = all.Where(x => !ended.Contains(x.Run)).ToList();
                var key = "h" + place + g.Key;
                var (lead, more) = (all[0], going.Count(x => x.Run != all[0].Run));
                var open = more > 0 && _open.Contains(key);
                yield return new(key, CardKind.Window, lead.W, lead.Run, More: more, Workers: going.Sum(x => WorkersOf(x.Run)), Open: open, Leaves: going.Count == 0,
                    Trip: where.Length == 0 || going.All(x => x.Run.Waiting) ? Trip.None : going.All(x => x.Run.Waiting || x.Run.Going) ? Trip.Going : going.All(x => x.Run.Waiting || x.Run.Returning) ? Trip.Returning : Trip.There, Where: where);
                if (open) foreach (var x in all) yield return new(Key(x.W, x.Run), CardKind.Run, x.W, x.Run, Workers: WorkersOf(x.Run), Where: where);
            }
        }
        var rest = v.Windows.Where(w => w.Runs.Count == 0 && !Stopped(w) && w.Window.Status != AgentWindow.Waiting && !endings.Values.Any(e => Key(e.W.Window) == Key(w.Window))).DistinctBy(w => Key(w.Window)).ToList();
        var home = v.Machines.FirstOrDefault(m => m.Id == LocalMachine.Id) ?? v.Machines.FirstOrDefault();
        // They are on this computer too, and simply go on under what runs on it.
        Piece[] quiet = [.. rest.Select(w => new Piece("w" + Key(w.Window), CardKind.Quiet, w))];
        foreach (var m in Places(v))
        {
            var here = runs.Where(x => x.Run.Machine == m.Id || m == home && x.Run.Machine != Run.Unplaced && v.Machines.All(o => o.Id != x.Run.Machine)).ToList();
            yield return new("g" + m.Id, [new("m" + m.Id), .. Lines(m.Id, here, m == home || !m.Up ? "" : m.Name), .. m == home ? quiet : []], Machine: m, Name: m.Name, Count: here.Count(x => !ended.Contains(x.Run)),
                Working: here.Where(x => !x.Run.Waiting && !ended.Contains(x.Run)).Select(x => Key(x.W.Window)).Concat(m == home ? rest.Where(w => w.Window.Status == AgentWindow.Busy).Select(w => Key(w.Window)) : []).Distinct().Count());
        }
        // On no computer yet: they come after what runs, so that nothing above moves as they come and go.
        var next = runs.Where(x => x.Run.Machine == Run.Unplaced).ToList();
        if (next.Count > 0) yield return new("next", [new("next", Heading: "Up next"), .. Lines("", next)], Name: "Up next", Count: next.Count);
        if (home == null && quiet.Length > 0) yield return new("rest", quiet);
    }

    public void Update(RunsView v, Func<LiveSession, WindowText> textOf, bool animate)
    {
        Part(_shown?.V, v, animate);
        _shown = (v, textOf);
        ShowEmpty();
        _empty.Foreground = Look.Current.Muted;

        double Seen(FrameworkElement e) => e.TranslatePoint(new Point(0, 0), this).Y - ((e as IEdged)?.Tuck.Y ?? 0);
        var before = animate ? _kept.ToDictionary(c => c.Key, c => (Y: Seen(c.Value), In: _groups.FirstOrDefault(g => g.Value.Items.Children.Contains(c.Value)).Key)) : [];
        var stood = animate ? _groups.ToDictionary(g => g.Key, g => Seen(g.Value)) : [];
        // Where each window was: one that comes under another computer comes from there.
        var windows = animate ? _kept.Values.OfType<AgentCard>().Where(c => c.Kind != CardKind.Run && c.Window != null).GroupBy(c => Key(c.Window!.Window)).ToDictionary(g => g.Key, g => Seen(g.Last())) : [];
        // A line is on the panel once, whatever two sources say of the same thing.
        var once = new HashSet<string>();
        var plan = Plan(v).Select(b => b with { Pieces = [.. b.Pieces.Where(p => once.Add(p.Key))] }).Where(b => b.Pieces.Count > 0).ToList();
        Headings = [.. plan.Where(b => b.Count > 0).Select(b => $"{b.Name} {b.Count}")];
        var places = MachineHead.Lay(plan.Where(b => b.Machine != null).Select(b => (b.Machine!, b.Working)), Width);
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
                    card.Update(p, p.W!.Claude is { } s ? textOf(s) : null, p.Run == null || v.Known(p.Run), p is { Open: false, Run: { } r } ? _endings.GetValueOrDefault(Key(p.W, r)) : null);
                }
                else if (b.Machine is { } m)
                {
                    if (item is not MachineHead head) _kept[p.Key] = head = new MachineHead { Width = Width };
                    // Only of this moment: what is over has let go of its cores. Until all of its results are back it keeps them.
                    head.Update(m, b.Working, places, [.. b.Pieces.Where(x => x is { Kind: CardKind.Window, Workers: > 0 }).Select(x => Work(x, animate))]);
                }
                else
                {
                    if (item is not PaneHeading h) _kept[p.Key] = h = new PaneHeading { Width = Width };
                    h.Update(p.Heading);
                }
            }
        }
        // Once every line has its card: a window may be new and already at work elsewhere.
        foreach (var b in plan)
            if (b.Pieces.Select(p => _kept[p.Key]).OfType<MachineHead>().FirstOrDefault() is { } head)
                foreach (var x in b.Pieces.Where(x => x.Kind == CardKind.Window)) Travel(x, head.Cores, animate);
        foreach (var gone in _trips.Keys.Except(order).ToList()) _trips.Remove(gone);
        if (order.SequenceEqual(_order)) return;
        _order = [];
        foreach (var gone in _kept.Keys.Except(plan.SelectMany(b => b.Pieces).Select(p => p.Key)).ToList()) { Frames.Stop(_kept[gone].Shift); _kept.Remove(gone); }
        foreach (var g in _groups.Values) g.Items.Children.Clear();
        _items.Children.Clear();
        _first.Children.Clear();
        foreach (var gone in _groups.Keys.Except(plan.Where(b => b.Ground).Select(b => b.Key)).ToList()) { Frames.Stop(_groups[gone].Shift); _groups.Remove(gone); }
        foreach (var b in plan)
        {
            if (!b.Ground) { _first.Children.Add(_kept[b.Pieces[0].Key]); continue; }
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
                else if (p.Kind is CardKind.Window or CardKind.Quiet && windows.TryGetValue(Key(p.W!.Window), out var y))
                {
                    c.Glide(y - at - carried);
                    visitors = ground != null;
                }
                else if (ground == null || stood.ContainsKey(b.Key)) c.Appear(); // with a new panel, all of it comes at once
            }
            if (ground != null) SetZIndex(ground, visitors ? 1 : 0); // what comes over from another panel passes above the rest
        }
    }

    /// What a window has of a processor. On the way there and back, its cores are kept for it.
    CoreStrip.Work Work(Piece p, bool animate)
    {
        var was = _trips.GetValueOrDefault(p.Key);
        var comes = p.Trip == Trip.There && was.Trip != Trip.There;
        return new(p.Key, p.W!.Window.Cli, p.Workers, p.Trip is Trip.Going or Trip.Returning, p.Trip == Trip.There && (comes || DateTime.UtcNow - was.SinceUtc < Fresh), comes && animate);
    }

    /// The workers fly to their cores once the work begins there, and home when all of it is over; its card goes with the last one's landing.
    void Travel(Piece p, CoreStrip cores, bool animate)
    {
        var was = _trips.GetValueOrDefault(p.Key).Trip;
        if (p.Trip != was) _trips[p.Key] = (p.Trip, DateTime.UtcNow);
        static bool Out(Trip t) => t is Trip.There or Trip.Returning;
        var back = Out(was);
        if (!animate || back == Out(p.Trip) || !back && p.Trip != Trip.There) return;
        var at = back ? cores.Left(p.Key) : cores.Of(p.Key);
        if (at.Count == 0) return;
        var card = _kept[p.Key];
        var (bar, strip) = (default(Point), default(Point));
        Point Bar() => card.IsDescendantOf(this) ? bar = card.TranslatePoint(new Point(AgentCard.Gutter, card.ActualHeight / 2), this) : bar;
        Rect Core(int i)
        {
            if (cores.IsDescendantOf(this)) strip = cores.TranslatePoint(default, this);
            var r = cores.Place(i);
            r.Offset(strip.X, strip.Y);
            return r;
        }
        if (back && p.Leaves)
        {
            var ms = Flights.Ms + (at.Count - 1) * Flights.Apart;
            foreach (var e in _endings.Values.Where(e => Key(e.W.Window) == Key(p.W!.Window) && e.Run.Machine == p.Run!.Machine)) e.GoesUtc = DateTime.UtcNow.AddMilliseconds(ms + Motion.Normal);
            if (card is AgentCard leaving) leaving.LeaveAfter(ms);
        }
        _flights.Launch(Bar, Core, at, Look.Current.Cli(p.W!.Window.Cli), back);
    }

    AgentCard NewCard()
    {
        var card = new AgentCard { Width = Width, Live = _live };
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
        _strip.Restyle();
        Settings.Sheet.Restyle();
        Choices.Restyle();
        foreach (var a in new[] { Clis, Ask, Last }) a.Restyle();
        _empty.Foreground = Look.Current.Muted;
    }
}

/// What Shiftbar knows of a Claude window beyond its runs: the line on the right, whether it is a warning, and where a
/// stopped one can go on. `Account`: the one it runs on, when that is not the one in use. `Kept`: the account it stays on
/// whatever Shiftbar switches; `KeepTip`: what a click on its pin does (null: no pin).
internal sealed record WindowText(string? State, bool Warn, string? ContinueLabel, string? Account = null, string? Kept = null, string? KeepTip = null, string Brief = "at its limit");

/// One piece of the pane, which moves to its new place instead of jumping there.
internal abstract class PaneItem : Canvas, IEdged
{
    public readonly TranslateTransform Shift = new();
    public TranslateTransform Tuck { get; } = new();

    protected PaneItem() => RenderTransform = new TransformGroup { Children = { Shift, Tuck } };

    public virtual double EdgeY => 3;
    public virtual bool Heads => false;
    double _seen = 1;
    public double Seen { get => _seen; set { if (_seen == value) return; _seen = value; InvalidateVisual(); } }
    public double Moving => Shift.Y + ((VisualTreeHelper.GetParent(this) as FrameworkElement)?.Parent is PaneGroup g ? g.Shift.Y : 0);

    public void Glide(double dy) => Slide.Glide(Shift, dy);
    public void Appear() => Slide.Appear(this, Shift);

    protected double Ppd => VisualTreeHelper.GetDpi(this).PixelsPerDip;
}

/// What a panel that is no computer's holds; or, small, how many are folded away under it.
internal sealed class PaneHeading : PaneItem
{
    string _text = "";

    public PaneHeading() => Height = 30;

    public void Update(string text) { if (_text == text) return; _text = text; InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc) => dc.DrawText(Ink.Line(_text, 10.5, true, Look.Current.Soft, Ppd), new Point(1, 5));
}
