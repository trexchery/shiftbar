using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The panel's pin, its place on the screen, and the pointer over it. Loose it hangs under the menu bar item and a click elsewhere
/// closes it; pinned it stays as a normal window does, where it was dragged, or over every other window.
internal sealed unsafe partial class MacPanel
{
    bool _pinned, _onTop;
    /// Where it was left, as the settings have it.
    PanelPin? _place;
    /// The edges of the screen it lies on: it grows and shrinks away from them.
    Edges _edges;
    /// Taken by a place where there is nothing to click: where it and the pointer were.
    (Box Card, Point From)? _carried;

    static nint Screens => Do(Class("NSScreen"), "screens");
    /// AppKit counts up from the foot of the first screen; here y goes down from its top.
    /// 0 while there is none: a screen unplugged, a Mac without one. A message to it answers nothing, where an index would end the app.
    static nint First => Do(Screens, "firstObject");
    static double Ceiling => ObjC.Frame(First, "frame") is var f ? f.Y + f.H : 0;
    static Box Flip(Rect r) => new(r.X, Ceiling - r.Y - r.H, r.W, r.H);
    static Rect Flip(Box b) => new(b.X, Ceiling - b.Y - b.H, b.W, b.H);

    /// What is free of the screen that has this point; of the first one where none has.
    static Box Area(double x, double y)
    {
        var at = new Point(x, Ceiling - y);
        var screen = NS.Each(Screens).FirstOrDefault(s => ObjC.Frame(s, "frame").Holds(at));
        return Flip(ObjC.Frame(screen != 0 ? screen : First, "visibleFrame"));
    }

    Box Card { get => Flip(ObjC.Frame(Window, "frame")); set => Do(Window, "setFrame:display:", Flip(value), true); }

    /// Pinned as it was when it was last seen.
    public void OpenPinned(PanelPin pin)
    {
        if (Visible) return;
        (_pinned, _onTop, _place) = (true, pin.OnTop, pin);
        if (pin is { X: { } x, Y: { } y }) _put = (x, y, Edges.Of(pin.To));
        Stand();
        Open(quietly: true);
    }

    /// The first click keeps it on top, the second behind the other windows, the third puts it away.
    void TurnPin()
    {
        var first = !_pinned || _anew;
        var away = !first && !_onTop;
        (_pinned, _onTop, _anew) = (!away, first, false);
        Stand();
        if (_pinned) Settle(Card);
        else Dress(default);
        _act("pinned", _place = Pin);
        if (away) Close();
    }

    /// Something else was clicked since: whoever comes back to a panel behind the others wants to see it, not to put it away. So the
    /// clicks begin anew.
    internal void TurnedAway() => _anew |= _pinned && !_onTop;
    bool _anew;

    /// It is open and asked for: over the windows it may lie under.
    public void Raise()
    {
        TurnedAway();
        Do(Window, "makeKeyAndOrderFront:", 0);
        Refresh();
    }

    /// Where it was put by hand: it opens there again, pinned or not.
    (double X, double Y, Edges On)? _put;

    /// It was put away, and is asked for again: it opens loose, so that the pin's first click always keeps it on top.
    void Loosen()
    {
        if (!_pinned || Visible) return;
        _pinned = _onTop = _anew = false;
        Stand();
        Dress(default);
        _act("pinned", _place = Pin);
    }

    PanelPin Pin => Card is var c ? new(_pinned, _onTop, (int)Math.Round(c.X), (int)Math.Round(c.Y), _edges.ToString()) : null!;

    void Stand()
    {
        var normal = _pinned && !_onTop;
        Do(Window, "setLevel:", normal ? 0 : 3); // over other windows, under a dialog
        Do(Window, "setCollectionBehavior:", normal ? 1 << 1 : 1 | 1 << 8); // on the space where it is opened; else on every space, also beside a full screen
    }

    /// Onto the edges it is near.
    void Settle(Box c)
    {
        var (at, on) = Magnet.To(c, Area(c.X + c.W / 2, c.Y + c.H / 2));
        Dress(on);
        if (at != c) Card = at;
    }

    /// A screen came, went or changed: back onto the same edges.
    void ScreensChanged()
    {
        if (!Visible || First == 0) return; // it stays where it was for the screen that comes back
        if (_pinned) Card = Magnet.Put(Card, Area(Card.X + Card.W / 2, Card.Y + Card.H / 2), _edges);
        _size = null;
        Refresh();
    }

    /// Lying on an edge, it meets it square.
    void Dress(Edges on)
    {
        if (_edges == on) return;
        _back.On = _edges = on;
        // The layer counts up: the lower left, the lower right, the upper left, the upper right.
        Do(Do(_back.Id, "layer"), "setMaskedCorners:", (nint)((on.Left || on.Bottom ? 0 : 1) | (on.Right || on.Bottom ? 0 : 2) | (on.Left || on.Top ? 0 : 4) | (on.Right || on.Top ? 0 : 8)));
        _back.Paint();
        Do(Window, "invalidateShadow");
    }

    internal void Take() => _carried = _pinned ? (Card, At(Class("NSEvent"), "mouseLocation")) : null;

    /// Along with the pointer, and pulled in by the edges it comes near.
    internal void Carry()
    {
        if (_carried is not { } h) return;
        var p = At(Class("NSEvent"), "mouseLocation");
        var c = h.Card with { X = h.Card.X + p.X - h.From.X, Y = h.Card.Y - p.Y + h.From.Y };
        Settle(c);
        if (Card != c && _edges == default) Card = c;
    }

    void Put()
    {
        _put = (Card.X, Card.Y, _edges);
        _act("pinned", _place = Pin);
    }

#if PROOF
    internal string PutAt(double x, double y)
    {
        Card = Card with { X = x, Y = y };
        Settle(Card);
        Put();
        return $"{Card}";
    }
#endif

    internal void LetGo()
    {
        if (_carried == null) return;
        Carry();
        _carried = null;
        Put();
    }

    // ---- The pointer ----

    readonly Ease _lights = new() { Curve = Shiftbar.Motion.Fade };
    string? _under;
    bool _inside;

    /// Asked of AppKit once: it tells of every move over the panel, and nothing of any other.
    void Watch()
    {
        Make("ShiftbarPointer", "NSObject", ("mouseEntered:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Pointed, "v@:@"), ("mouseMoved:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Pointed, "v@:@"),
            ("mouseExited:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Gone, "v@:@"));
        var pointer = New("ShiftbarPointer");
        Tie(pointer, this);
        var area = Do(Alloc("NSTrackingArea"), "initWithRect:options:owner:userInfo:", default(Rect), 1 | 2 | 0x80 | 0x200, pointer, 0); // in and out, moves; always; whatever is visible
        Do(_back.Id, "addTrackingArea:", area);
        ObjC.Drop(area);
        Do(Do(Class("NSNotificationCenter"), "defaultCenter"), "addObserver:selector:name:object:", NS.Target(_ => ScreensChanged()), Sel("go:"),
            NS.Const("NSApplicationDidChangeScreenParametersNotification"), 0);
    }

    [UnmanagedCallersOnly] static void Pointed(nint self, nint _, nint e) => Safely(() => Mine<MacPanel>(self)?.Over(true));
    [UnmanagedCallersOnly] static void Gone(nint self, nint _, nint e) => Safely(() => Mine<MacPanel>(self)?.Over(false));

    void Over(bool inside)
    {
        _inside = inside;
        if (!Visible || _hold != null || _carried != null) return;
        var on = Pointed_();
        Cursor(on != null); // at every move: AppKit sets its own
        if (Beneath() != _under || (on is { } o ? Key(o.View, o.Hit) : null) != _hot) Refresh();
    }

    /// The key of the window whose bar is under the pointer.
    string? Beneath()
    {
        if (!_inside) return null;
        var at = At(Window, "mouseLocationOutsideOfEventStream");
        Hit? hit = null;
        if (_rows.Frame.Holds(at)) hit = On(_rows);
        else if (ObjC.Frame(_scroll, "frame").Holds(at) && !_deck.Over(ObjC.At(_ends.Id, "convertPoint:fromView:", at, 0).Y)) hit = On(_body);
        return hit switch { { About: PanelWindow w } => Panel.KeyOf(w), { What: "fold", About: string line } => line[(line.IndexOf('|') + 1)..], _ => null };
        Hit? On(SceneView view) => ObjC.At(view.Id, "convertPoint:fromView:", at, 0) is var p ? view.Scene.At(p.X, p.Y) : null;
    }

    static readonly Dictionary<string, double> Dark = [];
    /// The light on the window under the pointer comes up, and that on the one it left goes out, a little slower.
    IReadOnlyDictionary<string, double> Lights()
    {
        _under = Visible ? Beneath() : null;
        if (_under == null && _lights.Ways.Count == 0) return Dark;
        (_lights.Now, _lights.Still) = (Clock.Steady(), NS.Still);
        Dictionary<string, double> all = [];
        foreach (var key in _lights.Ways.Keys.Append(_under).OfType<string>().Distinct().ToList())
        {
            var light = _lights.To(key, key == _under ? 1 : 0, key == _under ? 0.083 : 0.167, first: 0);
            if (light > 0 || key == _under) all[key] = light;
            else _lights.Ways.Remove(key);
        }
        if (_lights.Moving) Go();
        return all;
    }
}
