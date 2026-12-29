using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The panel under the menu bar item: a borderless window, its three parts (the head, the agents or the accounts, the actions) and a
/// timer while it is open. `layout` says what stands where; `state()` gives what to show; `act(what, about)` does what a click asks:
/// `what` and `about` are a `Hit`'s, or "open" with a bool, "arranged" with an `Arrangement`, "rename" with a `Renamed`.
/// Its parts: this file, the window and what it shows; MacPanel.Pin.cs, its pin, its place and the pointer; MacPanel.List.cs, the
/// list's end and what is dragged; MacPanel.Field.cs, what is typed.
internal sealed unsafe partial class MacPanel : IHand
{
    readonly ILayout _layout;
    readonly Func<PanelState> _state;
    readonly Action<string, object?> _act;
    readonly HashSet<string> _opened = [];
    Dictionary<string, int> _told = [];
    double? _toldUntil;
    /// The accounts' tiles, and where they are going.
    IReadOnlyDictionary<Whose, Place>? _at, _goal;
    (IReadOnlyDictionary<Whose, Place> From, double Since)? _leaves;
    NS.Timer? _timer, _mover, _spinner;
    readonly Spin _spin = new();
    Scene _actions = new();
    HashSet<string>? _askedNow;
    /// How often the refresh button was drawn turned, for measurements.
    public int Turns { get; private set; }
    Ease _ease = new();
    HashSet<string> _ended = [];
    readonly Endings _endings = new();
    readonly CoreFades _cores = new();
    /// Parts that were not there a moment ago, and since when.
    readonly Dictionary<string, double> _born = [];
    nint _monitor, _item;
    double _closedAt = double.NegativeInfinity;

    readonly Back _back;
    readonly SceneView _head, _body, _foot, _rows;
    readonly Sky _sky;
    readonly Ends _ends;
    readonly nint _scroll, _clip;
    (double Height, double Head, double? Above)? _size;
    bool _problem;
    /// The accounts, while the settings scroll under them; and how they are laid out.
    Scene? _above;

    // Work on other computers, and where every part was.
    IReadOnlyDictionary<string, Trip>? _trips;
    Dictionary<string, double> _stood = [];
    List<Piece> _lastParts = [];
    (Dictionary<string, double> From, double Since)? _glide;
    public nint Window { get; }
    public Shown Shown { get; private set; } = new();
    /// The setup looks for computers, and the person may be at the other one: a click elsewhere does not close it.
    public bool Held { get; set; }
    /// A folder is picked, in the system's window.
    public bool Picking { get; set; }
    public bool Visible => !_closing && Is(Window, "isVisible");
    /// How often it was drawn anew while something moved, for measurements.
    public int Frames { get; private set; }
#if PROOF
    internal readonly List<double> Times = [];
#endif

    public MacPanel(ILayout layout, Func<PanelState> state, Action<string, object?> act)
    {
        (_layout, _state, _act) = (layout, state, act);
        Classes();
        var size = new Rect(0, 0, Panel.Wide, Panel.Height);
        Window = Do(Alloc("ShiftbarPanel"), "initWithContentRect:styleMask:backing:defer:", size, 128, 2, true); // borderless, nonactivating; buffered
        Tie(Window, this);
        Do(Window, "setOpaque:", false);
        Do(Window, "setBackgroundColor:", Do(Class("NSColor"), "clearColor"));
        Do(Window, "setHasShadow:", true);
        Do(Window, "setReleasedWhenClosed:", false);
        Do(Window, "setHidesOnDeactivate:", false);
        Stand();
        Do(Window, "setAccessibilityLabel:", NS.Str("Shiftbar"));
        _back = new() { Frame = size };
        Do(_back.Id, "setWantsLayer:", true);
        Do(Do(_back.Id, "layer"), "setCornerRadius:", 12.0);
        Do(Do(_back.Id, "layer"), "setMasksToBounds:", true);
        Do(Window, "setContentView:", _back.Id);
        _head = new(Clicked);
        _body = new(Clicked) { Hand = this };
        _sky = new();
        _body.Hold(_sky);
        _foot = new(Clicked);
        _rows = new(Clicked) { Hand = this };
        _scroll = Do(Alloc("ShiftbarScroll"), "initWithFrame:", new Rect(0, 0, 10, 10));
        Tie(_scroll, this);
        Do(_scroll, "setDrawsBackground:", false);
        Do(_scroll, "setDocumentView:", _body.Id);
        Do(_scroll, "setScrollerStyle:", 1); // over what is there, and only while it is used
        Do(_scroll, "setAutohidesScrollers:", true);
        _clip = Do(_scroll, "contentView");
        Do(_clip, "setPostsBoundsChangedNotifications:", true);
        Do(Do(Class("NSNotificationCenter"), "defaultCenter"), "addObserver:selector:name:object:", NS.Target(_ => { if (_listed != null) ShowList(); }), Sel("go:"),
            NS.Const("NSViewBoundsDidChangeNotification"), _clip);
        _ends = new(this);
        foreach (var view in new[] { _head.Id, _scroll, _ends.Id, _rows.Id, _foot.Id }) Do(_back.Id, "addSubview:", view);
        Watch();
    }

    // ---- Its classes ----

    static bool _made;
    static void Classes()
    {
        if (_made) return;
        _made = true;
        Make("ShiftbarPanel", "NSPanel", ("canBecomeKeyWindow", (nint)(delegate* unmanaged<nint, nint, byte>)&Yes, "B@:"),
            // It comes out of the menu bar, and macOS would push it below.
            ("constrainFrameRect:toScreen:", (nint)(delegate* unmanaged<nint, nint, Rect, nint, Rect>)&Anywhere, "{CGRect={CGPoint=dd}{CGSize=dd}}@:{CGRect={CGPoint=dd}{CGSize=dd}}@"),
            ("cancelOperation:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Cancel, "v@:@"), ("keyDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Key, "v@:@"), ("performKeyEquivalent:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&Equivalent, "B@:@"));
        Make("ShiftbarScroll", "NSScrollView", ("+isCompatibleWithResponsiveScrolling", (nint)(delegate* unmanaged<nint, nint, byte>)&No, "B@:"),
            ("scrollWheel:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Wheel, "v@:@"));
        Make("ShiftbarTyping", "NSObject", ("control:textView:doCommandBySelector:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, byte>)&Command, "B@:@@:"));
    }

    [UnmanagedCallersOnly] static Rect Anywhere(nint self, nint _, Rect frame, nint screen) => frame;
    [UnmanagedCallersOnly] static byte Yes(nint self, nint _) => 1;
    [UnmanagedCallersOnly] static byte No(nint self, nint _) => 0;
    [UnmanagedCallersOnly] static void Cancel(nint self, nint _, nint sender) => Safely(() => Mine<MacPanel>(self)?.Escape()); // Esc
    [UnmanagedCallersOnly] static byte Equivalent(nint self, nint _, nint e) => Edit(e, Do(self, "firstResponder")) ? (byte)1 : (byte)Up(self, "ShiftbarPanel", "performKeyEquivalent:", e);
    [UnmanagedCallersOnly]
    static void Key(nint self, nint _, nint e)
    {
        if (!Safely(() => Mine<MacPanel>(self)?.Typed_(e) ?? false, false)) Up(self, "ShiftbarPanel", "keyDown:", e);
    }
    /// The list moves together with what lies over it, and comes to rest on a whole piece.
    [UnmanagedCallersOnly]
    static void Wheel(nint self, nint _, nint e)
    {
        Safely(() => Mine<MacPanel>(self)?.Turned(Do(e, "phase")));
        Up(self, "ShiftbarScroll", "scrollWheel:", e);
    }

    /// Cut, copy and paste where something is typed: an app of the menu bar has no Edit menu that would do it.
    internal static bool Edit(nint e, nint at)
    {
        if ((Do(e, "modifierFlags") & 1 << 20) == 0) return false; // Command
        var does = NS.Text(Do(e, "charactersIgnoringModifiers")) switch { "x" => "cut:", "c" => "copy:", "v" => "paste:", "a" => "selectAll:", "z" => "undo:", _ => null };
        return does != null && at != 0 && Is(at, "tryToPerform:with:", Sel(does), 0);
    }

    // ---- The menu bar item ----

    /// Takes the item's click: the left one opens the panel, the right one `menu`.
    public void Attach(nint item, Action menu)
    {
        _item = item;
        var button = Do(item, "button");
        Do(button, "setTarget:", NS.Target(_ =>
        {
            var e = Do(Do(Class("NSApplication"), "sharedApplication"), "currentEvent");
            if (e != 0 && (Do(e, "type") == 4 || (Do(e, "modifierFlags") & 1 << 18) != 0)) menu(); // the right button, or Control
            else if (Visible && _pinned) Raise(); // it may lie under other windows
            else if (Visible) Close();
            else if (Clock.Steady() - _closedAt > 0.3) Open(); // not when the same click has just closed it
        }));
        Do(button, "setAction:", Sel("go:"));
        Do(button, "sendActionOn:", 1 << 2 | 1 << 4); // either button let go
    }

    /// Whether the item stands in the menu bar of a screen yet.
    public bool Hangs
    {
        get
        {
            var button = _item != 0 ? Do(Do(_item, "button"), "window") : 0;
            if (button == 0 || Do(button, "screen") is not (not 0 and var screen)) return false;
            Rect its = ObjC.Frame(button, "frame"), all = ObjC.Frame(screen, "frame");
            return its.W > 1 && its.Y + its.H > all.Y + all.H - 8; // at first it stands lower, on its way
        }
    }

    // ---- Open and closed ----

    /// `quietly`: it takes no key from the window the person types in.
    public void Open(bool quietly = false)
    {
        if (!quietly) Loosen();
        Stop();
        var rebound = _closing;
        _fader?.End();
        (_fader, _closing) = (null, false);
        Do(Window, "setIgnoresMouseEvents:", false);
        _grabbed = null;
        (_hold, _landing) = (null, null);
        var trouble = Shown.Trouble.Where(t => Clock.Steady() - t.Value.When < 600).ToDictionary(t => t.Key, t => t.Value); // not old, it is still to be read
        (Shown, _ease, _ended) = (new(Math.Max(0.6, Num(Class("NSEvent"), "doubleClickInterval") + 0.1)) { Trouble = trouble }, new() { Rich = true, Unfolding = 0.22 }, []);
        (_size, _told, _at, _goal, _askedNow) = (null, [], null, null, null);
        _keys.Reset();
        _spin.Set(false, double.NegativeInfinity);
        (_trips, _stood, _glide) = (null, [], null);
        _endings.Clear();
        _cores.Clear();
        _born.Clear();
        _washes.Clear();
        _shades = new() { Curve = Shiftbar.Motion.Fade };
        _sky.Clear();
        _lights.Ways.Clear();
        (_deck, _listed, _heldBy, _going) = (new(), null, false, null);
        if (ToTop) ScrollTo(0);
        (_opening, _lastParts) = (null, []);
        if (!quietly && !_pinned && !NS.Still) Come(rebound, Clock.Steady());
        else SetHost(1, 0);
        Refresh();
        if (_opening != null) Go();
        Do(Window, quietly ? "orderFrontRegardless" : "makeKeyAndOrderFront:", 0);
        _timer = new(1, true, Refresh, tracking: true);
        if (_outside == 0) _outside = NS.ForGood((nint)(delegate* unmanaged<nint, nint, void>)&Elsewhere);
        _open = this;
        _monitor = Keep(Do(Class("NSEvent"), "addGlobalMonitorForEventsMatchingMask:handler:", 1 << 1 | 1 << 3, _outside)); // either button down
        _act("open", true);
    }

    static nint _outside;
    static MacPanel? _open;
    /// A click in another app.
    [UnmanagedCallersOnly] static void Elsewhere(nint block, nint e) => Safely(() => { if (_open is { _pinned: false, Held: false, Picking: false } p) p.Close(); else { _open?.TurnedAway(); _open?.TurnedToTop(); } });

    /// Opens with the settings showing.
    public void Settings()
    {
        if (!Visible) Open();
        if (!Shown.Settings) Clicked("settings", null);
    }

    /// What is typed or asked is given up first, then the settings, then the panel closes.
    public void Escape()
    {
        if (_state().Problem != null) { Clicked("report-close", null); return; }
        var settings = Shown.Settings;
        if (Shown.Leave())
        {
            if (settings != Shown.Settings) Swapped();
            Refresh();
        }
        else if (Held) Clicked("setup", "leave");
        else Close();
    }

    /// It did not work: that stands where it was asked for (`Shown.Trouble`). False: that is not on screen now.
    public bool Refused(string about, string why)
    {
        Shown.Trouble[about] = (why, Clock.Steady());
        if (Shown is { Tile: "remove", Account: { } whose } && about == Shown.Of(whose)) Shown.Tile = null;
        if (!Visible) return false;
        Refresh();
        return Shown.Shows(about);
    }

    public void Close()
    {
        if (!Visible) return;
        Drop();
        TypeNothing();
        Cursor(false);
        if (MayGoUp) Told();
        _closedAt = Clock.Steady();
        Stop();
        if (_pinned || NS.Still)
        {
            Do(Window, "orderOut:", 0);
            SetHost(1, 0);
            _opening = null;
        }
        else Leave();
        _act("open", false);
    }

    void Stop()
    {
        _timer?.End();
        _spinner?.End();
        (_timer, _spinner) = (null, null);
        Rest();
        if (_monitor != 0)
        {
            Do(Class("NSEvent"), "removeMonitor:", _monitor);
            ObjC.Drop(_monitor);
            _monitor = 0;
        }
    }

    /// The settings have come in place of the computers, or gone: what stands there now unfolds, from the top of the list.
    void Swapped()
    {
        (_trips, _going) = (null, null);
        _endings.Clear();
        _born.Clear();
        ScrollTo(0);
        if (!NS.Still) _ease.Ways["under"] = new(0, 0, 0, 0.2);
    }

    // ---- What it shows ----

    Look Seen => NS.Text(Do(Do(Window, "effectiveAppearance"), "bestMatchFromAppearancesWithNames:", NS.List(NS.Const("NSAppearanceNameAqua"), NS.Const("NSAppearanceNameDarkAqua")))) == "NSAppearanceNameDarkAqua" ? Look.Night : Look.Day;

    /// All of it, as it is now. Called each second while it is open, sixty times a second while something moves, and after a click.
    public void Refresh()
    {
        var state = Arranged();
        var (now, view, look) = (Clock.Wall(), state.View, Seen);
        if (_problem != (state.Problem != null)) // a report has come over the panel, or gone: from the top
        {
            _problem = !_problem;
            Swapped();
            _deck = new();
        }
        bool strip = state.Strip == true && !_problem, visible = Visible, still = NS.Still;
        double head = strip ? Panel.Head : Panel.Title, foot = Panel.Foot;
        var tall = strip || Shown.Settings || _problem ? Panel.Height : 0; // it keeps its height whatever the agents do
        var moment = _ease.Now = Clock.Steady();
        _ease.Still = still || !visible;
        PlaceTiles(state.Accounts);
        var opening = Opened_(moment);
        var watched = visible && !still;
        // Work that begins on another computer: its cores wait for the workers that now set out, then all of them are lit for a while.
        foreach (var (key, set) in _cores.Launched.ToList())
            if (moment >= set + 5) _cores.Launched.Remove(key);
        if (view != null)
        {
            if (_trips != null && watched)
                foreach (var (key, leg) in _layout.Trips(view, now))
                    if (leg == Leg.There && _trips.GetValueOrDefault(key) is not { Out: true } && !_cores.Launched.ContainsKey(key)) _cores.Launched[key] = moment;
            var before = _endings.All.Keys.ToHashSet();
            state = state with { View = view = _endings.Update(view, now, moment, watched, Flight) };
            foreach (var (id, over) in _endings.All)
                if (!before.Contains(id))
                    foreach (var when in new[] { over.Until - Endings.Fold, over.Until })
                        _ = new NS.Timer(Math.Max(0, when - moment) + 0.01, false, () => { if (Visible) Refresh(); });
        }
        else _endings.Clear();
        var coming = _cores.Launched.Where(l => moment < l.Value + Sky.Flight + 4).Select(l => l.Key).ToHashSet();
        var body = _layout.Body(state, look, now, new()
        {
            At = _at, Opened = _opened, Fresh = coming, Held = _hold is { Kind: "tile" } h ? h.Whose : null, Shown = Shown, Ease = _ease, Hold = _hold, Over = Lights(),
            Endings = _endings, Cores = watched ? _cores : null, Opening = opening != null && _opening is { Cascade: true } && !state.Strips ? opening : null,
        });
        var cascade = opening != null && _opening is { Cascade: true } && !Shown.Settings;
        if (cascade && !state.Strips) body = Arrive.Opening(body, opening!.Value, look);
        if (_cores.Moving(moment)) Go();
        if (_ease.Moving) Go();
        // Never more than so much of the screen; with the accounts alone, as much of that as they need.
        var cap = Math.Floor(Screen_().H * Fly.Measures.Cap);
        var height = Math.Min(cap, tall > 0 ? tall : head + body.Height + foot);
        // The accounts stay where they are and the settings scroll under them, while there is room for a few of those.
        var (above, listed) = body.Below != null ? Moves.Parted(body) : (null, body);
        if (above != null && above.Height > height - head - foot - 200) (above, listed) = (null, body);
        if (Shown.Settings && above == null != (_above == null)) ScrollTo(0);
        (_above, body) = (above, listed);
        if (_size != (height, head, above?.Height)) LayOut(height, head, foot, above?.Height ?? 0);
        if (_back.Look != look)
        {
            _back.Look = look;
            _back.Paint();
        }
        var seen = ObjC.Frame(_scroll, "frame");
        var at = ScrolledTo;
        _deck.Plain = Shown.Settings || !state.Strips;
        Do(_scroll, "setHasVerticalScroller:", _deck.Plain && !Shown.Settings); // the accounts alone have a thumb, as on Windows
        Do(_scroll, "setScrollerStyle:", 1); // over the list: with a mouse attached the system would give it a strip of its own
        _deck.Place(body, at, seen.H, moment, still || !visible);
        var end = _deck.End(body.Height, seen.H);
        var gone = at > end + 0.6 && visible && !still; // it has become shorter: it glides to its end, and is as long as that takes
        Do(_body.Id, "setFrameSize:", new Size(seen.W, seen.H + (gone ? at : end)));
        if (gone && _going == null && !_heldBy) GlideTo(end);
        _alone = !state.Strips && !_problem;
        _head.Show(_keys.Ringed(_layout.Header(state, look, now), HeadView, look));
        Travel(above ?? _deck.Seen(body), look, visible, still);
        _sky.Frame = _body.Bounds;
        if (_landing is { } l && moment - l.Since >= 0.2) _landing = null;
        _whole = body;
        var (was, part, ease) = OnTheWay();
        foreach (var (key, since) in _born.ToList())
            if (moment - since >= Shiftbar.Motion.Normal / 1000) _born.Remove(key);
        var drawn = Moves.Lifted(Arrive.Born(Moves.Moved(above ?? body, was, part, ease), _born, moment, look), _hold ?? _landing?.Hold, look);
        _listed = above != null ? body : drawn;
        _rows.Show(above == null ? new() : _keys.Ringed(drawn with { Ops = [.. drawn.Ops, .. OverIt ? Hovering() : []] }, RowsView, look));
        ShowList();
        var actions = _layout.Footer(state, look, now, _pinned, Shown.Settings, _onTop, _anew, HintNow(moment));
        // The actions come last.
        if (cascade)
        {
            var faded = Shiftbar.Motion.Fade(Math.Clamp((opening!.Value - Shiftbar.Motion.Cascade.FooterAt) / Shiftbar.Motion.Cascade.FooterMs, 0, 1));
            actions = actions with { Ops = [.. actions.Ops.Select(o => o.Pale(look["back"], faded))] };
        }
        _actions = actions;
        _spin.Set(state.Refreshing && !still && visible, moment);
        ShowFoot();
        if (visible && _spin.Moving(moment)) _spinner ??= new(1 / 60.0, true, () => { ShowFoot(); Shade(); }, tracking: true);
        Announce(above, body, actions);
        TypeHere(above?.Field ?? body.Field, look, above?.Field != null ? _rows : _body);
        var fresh = body.Ends.Keys.Where(k => k != "under" && !_ended.Contains(k) && moment - _ease.Ways[k].Since < 1).ToList();
        _ended = [.. body.Ends.Keys];
        if (fresh.Count > 0 && _deck.Shows(body.Ends[fresh[^1]], end) is { } to) GlideTo(to); // all that has unfolded is to be seen
        else if (above != null && !(_ease.Moving || _going != null || _heldBy || _hold != null))
            GlideTo(_deck.Settle(ScrolledTo, end), 0.16); // an account has unfolded over them: they rest on a whole one again
        Shade();
    }

    /// The actions, the refresh button turned as far as it is just now; once it has come to rest, nothing is drawn for it.
    void ShowFoot()
    {
        var now = Clock.Steady();
        var turn = _spin.Angle(now);
        var actions = turn == 0 ? _actions : _actions with { Ops = [.. _actions.Ops.Select(o => o is IconOp { Name: "arrow.clockwise" } i ? i with { Turn = turn } : o)] };
        _foot.Show(_keys.Ringed(actions, FootView, _back.Look));
        if (_spinner == null) return;
        Turns++;
        if (_spin.Moving(now)) return;
        _spinner.End();
        _spinner = null;
    }

    /// A question that has just opened is said by a screen reader, as on Windows.
    void Announce(Scene? above, Scene body, Scene foot)
    {
        var asked = new[] { above, body, foot }.SelectMany(s => s?.Reads ?? []).Where(r => r.Asks != null).ToList();
        var keys = asked.Select(r => r.Asks!).ToHashSet();
        if (_askedNow is { } before && Visible && asked.FirstOrDefault(r => !before.Contains(r.Asks!)) is { Words: { Length: > 0 } words }) Spoken.Say(Window, words);
        _askedNow = keys;
    }

    /// How long until the last worker of a run that is gone is back, where its line's workers were on another computer; 0: none fly.
    double Flight(PanelWindow window, PanelRun run)
    {
        var key = run.Machine + "|" + Panel.KeyOf(window);
        return _trips?.GetValueOrDefault(key) is { Out: true, Cores.Count: > 0 } t ? Sky.Flight + (t.Cores.Count - 1) * Sky.Apart : 0;
    }

    /// What has changed about the work on other computers since the last picture, shown as a journey; and every part that stands
    /// elsewhere now glides there.
    void Travel(Scene scene, Look look, bool visible, bool still)
    {
        var before = _trips;
        _trips = scene.Trips;
        var stands = new Dictionary<string, double>();
        foreach (var p in scene.Parts) stands[p.Key] = p.Y;
        if (before == null && !Shown.Settings || !visible || still) (_stood, _glide) = (stands, null);
        else
        {
            var moved = stands.Count != _stood.Count || stands.Any(s => !_stood.TryGetValue(s.Key, out var y) || y != s.Value);
            if (moved && _ease.Moving) (_stood, _glide) = (stands, null); // what unfolds moves the rest itself
            else if (moved)
            {
                var (was, _, ease) = OnTheWay();
                if (_lastParts.Count > 0)
                    foreach (var p in scene.Parts)
                        if (!_stood.ContainsKey(p.Key) && (p.Window == null || _lastParts.All(o => o.Window != p.Window)))
                        {
                            _born[p.Key] = Clock.Steady();
                            Go();
                        }
                var old = _stood.ToDictionary(s => s.Key, s => ease != null && was.TryGetValue(s.Key, out var from) ? s.Value + (from - s.Value) * ease(from - s.Value) : s.Value);
                foreach (var p in _lastParts)
                    if (p.Window != null && old.TryGetValue(p.Key, out var y)) old.TryAdd(p.Window, y);
                (_stood, _glide) = (stands, (old, Clock.Steady()));
                Go();
            }
            foreach (var (key, t) in scene.Trips)
                if (t is { Leg: Leg.There, Cores.Count: > 0, Bar: { } bar } && before != null && before.GetValueOrDefault(key) is not { Out: true })
                {
                    _sky.Fly(bar, t.Cores, look.Cli(t.Cli), false);
                    Go();
                }
            foreach (var (key, was) in before ?? new Dictionary<string, Trip>())
                if (was is { Out: true, Cores.Count: > 0, Bar: { } bar } && scene.Trips.GetValueOrDefault(key) is not { Out: true })
                    _sky.Fly((scene.Trips.TryGetValue(key, out var its) ? its : was).Bar ?? bar, was.Cores, look.Cli(was.Cli), true);
        }
        _lastParts = scene.Parts;
        if (Shown.Settings) _trips = null; // nothing flies to and from what the settings stand in for
    }

    static readonly Dictionary<string, double> Nowhere = [];
    /// Where the parts that glide come from, and how much of a way of `dy` is still to go: a long way takes a little longer.
    (Dictionary<string, double> Was, double Part, Func<double, double>? Ease) OnTheWay()
    {
        if (_glide is not { } g) return (Nowhere, 1, null);
        var ms = (Clock.Steady() - g.Since) * 1000;
        if (ms < 520) return (g.From, 0, dy => 1 - Shiftbar.Motion.Settle(Math.Min(1, ms / Shiftbar.Motion.GlideMs(dy))));
        _glide = null;
        return (Nowhere, 1, null);
    }

    /// Something moves: it is drawn sixty times a second until it has come to rest.
    void Go() => _mover ??= new(1 / 60.0, true, Move);

    void Rest()
    {
        _mover?.End();
        (_mover, _leaves) = (null, null);
    }

    void Move()
    {
        Frames++;
#if PROOF
        Times.Add(Clock.Steady());
#endif
        if (_going is { } g)
        {
            var part = Math.Min(1, (Clock.Steady() - g.Since) / g.Takes);
            ScrollTo(g.From + (g.To - g.From) * Shiftbar.Motion.Settle(part));
            if (part >= 1) _going = null;
        }
        if (_hold is { Upright: true }) Creep();
        Refresh();
    }

    /// The accounts' tiles: at rest, or on their way to where a click or a switch has sent them.
    void PlaceTiles(IReadOnlyList<PanelGroup> groups)
    {
        var visible = Visible;
        var gone = visible && (_told.Count > 0 || Shown.Account != null) && !ObjC.Frame(Window, "frame").Holds(At(Class("NSEvent"), "mouseLocation"));
        if (Shown.Left(gone && !Picking && !Is(Window, "isKeyWindow"), Clock.Steady())) _told = [];
        if (_told.Count > 0 && gone)
        {
            _toldUntil ??= Clock.Steady() + Shown.Stay;
            if (Clock.Steady() > _toldUntil) _told = []; // looked at, and left: the one in use shows again
        }
        else _toldUntil = null;
        if (Shown.Account is { } whose) // it stays told as long as its actions show
        {
            if (groups.Any(g => g.Cli == whose.Cli && g.Accounts.Any(a => a.Number == whose.Number))) _told[whose.Cli] = whose.Number;
            else (Shown.Account, Shown.Tile) = (null, null);
        }
        foreach (var g in groups) // in use now: it is told anyway
            if (_told.TryGetValue(g.Cli, out var n) && g.Accounts.Any(a => a.Active && a.Number == n)) _told.Remove(g.Cli);
        var goal = _layout.Places(groups, _told);
        if (_goal == null || goal.Count != _goal.Count || goal.Any(p => !_goal.TryGetValue(p.Key, out var was) || was != p.Value))
        {
            _leaves = _at == null || !visible || NS.Still ? null : (_at, Clock.Steady());
            _goal = goal;
            if (_leaves != null) Go();
        }
        var part = _leaves is { } l ? Math.Min(1, (Clock.Steady() - l.Since) / 0.34) : 1;
        _at = part >= 1 ? goal : Moves.Between(_leaves!.Value.From, goal, part, Shiftbar.Motion.Spring);
        if (_hold is { Kind: "tile" } h && _at.TryGetValue(h.Whose, out var its)) _at = new Dictionary<Whose, Place>(_at) { [h.Whose] = its with { X = HeldX() } };
        if (part < 1) return;
        _leaves = null;
        var now = Clock.Steady();
        if (_hold == null && _landing == null && _glide == null && _going == null && _opening == null && _born.Count == 0 && !_ease.Moving && !_lights.Moving && !_shades.Moving
            && !_deck.Moving(now) && !_cores.Moving(now)) Rest();
    }

    void LayOut(double height, double head, double foot, double above)
    {
        if (First == 0) return; // no screen now: it keeps its place and size for the one that comes
        _size = (height, head, above > 0 ? above : null);
        const double width = Panel.Wide;
        var old = ObjC.Frame(Window, "frame");
        var button = _item != 0 ? Do(Do(_item, "button"), "window") : 0;
        var room = Screen_();
        double x, top;
        if (_pinned && (Visible || _place is { X: not null, Y: not null }))
        {
            var was = Visible ? Card : new Box(_place!.X!.Value, _place.Y!.Value, width, height);
            var free = Area(was.X + was.W / 2, was.Y + Math.Min(was.H, 200) / 2);
            height = Math.Min(height, free.H);
            var now = was with { Y = _edges.Bottom ? was.Y + was.H - height : was.Y, H = height };
            // Saved before it kept to edges: those it is near.
            var on = Visible ? _edges : _place!.To is { } to ? Edges.Of(to) : Magnet.To(now, free).On;
            Card = Magnet.Put(now, free, on);
            Dress(on);
            Fill(height, head, foot, above);
            return;
        }
        if (_put is { } p) room = Flip(Area(p.X + width / 2, p.Y + 100)); // it may be on another screen than the item
        if (Visible) (x, top) = (old.X + old.W - width, old.Y - _rise + old.H);
        else if (_put is { } at) (x, top) = (at.X, at.On.Bottom ? room.Y + 6 + height : Ceiling - at.Y);
        else if (button != 0)
        {
            var spot = ObjC.Frame(button, "frame");
            (x, top) = (spot.X + spot.W / 2 - width / 2, spot.Y - 6);
        }
        else (x, top) = (room.X + room.W - width - 12, room.Y + room.H - 6);
        height = Math.Min(height, room.H - 12);
        x = Math.Max(room.X + 8, Math.Min(x, room.X + room.W - width - 8));
        _home = new(x, Math.Max(room.Y + 6, top - height));
        Do(Window, "setFrame:display:", new Rect(x, _home.Y + _rise, width, height), true);
        Fill(height, head, foot, above);
    }

    /// What of the menu bar item's screen is free for windows.
    internal Rect Screen_()
    {
        var button = _item != 0 ? Do(Do(_item, "button"), "window") : 0;
        var screen = button != 0 ? Do(button, "screen") : 0;
        if (screen == 0) screen = Do(Class("NSScreen"), "mainScreen");
        return ObjC.Frame(screen, "visibleFrame");
    }

    void Fill(double height, double head, double foot, double above)
    {
        const double width = Panel.Wide;
        _head.Frame = new(0, height - head, width, head);
        _rows.Frame = new(0, height - head - above, width, above);
        var list = new Rect(0, foot, width, height - head - foot - above);
        Do(_scroll, "setFrame:", list);
        _ends.Frame = list;
        _foot.Frame = new(0, 0, width, foot);
    }

    public void Clicked(string what, object? about)
    {
        switch (what)
        {
            case "close": Close(); break;
            case "pin": TurnPin(); break;
            case "keepplace": KeepPlace(); break;
            case "fold": if (!_opened.Remove((string)about!)) _opened.Add((string)about!); break;
            case "tile":
                var whose = (Whose)about!;
                _told[whose.Cli] = whose.Number;
                if (Shown.Account?.Cli == whose.Cli) (Shown.Account, Shown.Tile) = (null, null);
                break;
            case "machine": return; // it can only be dragged
            default:
                var settings = Shown.Settings;
                var asked = Shown.Click(what, about, Typed, Clock.Steady());
                if (Shown.Settings != settings) Swapped();
                if (asked is { } a) _act(a.What, a.About);
                break;
        }
        if (Visible) Refresh();
    }

    /// Whether the head, the list and the foot have something to show, and where the list stands: for the smoke test and the proof.
    internal (bool Body, bool Foot, double At, double End) Look_ => (_body.Scene.Ops.Count > 0, _foot.Scene.Ops.Count > 0, ScrolledTo, _listed == null ? 0 : _deck.End(_listed.Height, _deck.View));
    internal string TypedNow => Typed;
    internal Keys Keys_ => _keys;
    internal (bool On, bool OnTop, Edges Edges, nint Level) Pinned => (_pinned, _onTop, _edges, Do(Window, "level"));
    internal nint ScrollView => _scroll;
    internal (SceneView Head, SceneView Body, SceneView Foot, SceneView Rows, SceneView Ends) Views => (_head, _body, _foot, _rows, _ends);
}
