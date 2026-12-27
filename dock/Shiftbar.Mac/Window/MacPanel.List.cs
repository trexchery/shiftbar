using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The list: where it is scrolled to, what lies over its ends, and what is dragged to another place in it.
internal sealed partial class MacPanel
{
    Deck _deck = new();
    /// What the list shows now, on its way or not; and as it was laid out.
    Scene? _listed;
    Scene _whole = new();
    /// Fingers are on the touchpad.
    bool _heldBy;
    /// Where the list is on its way to.
    (double From, double To, double Since, double Takes)? _going;
    NS.Timer? _settle;

    /// What the pointer went down on; what is in the hand; its way to its place once let go; and the order that was just dragged, until
    /// the backend has it too.
    (Hit What, Point At)? _grabbed;
    Hold? _hold;
    (Hold Hold, double From, double Since)? _landing;
    Arrangement? _order;
    /// Where the pointer is and was taken, from the top of the view; when the list last moved for it.
    double _pointer, _started, _crept;

    double ScrolledTo => ObjC.Frame(_clip, "bounds").Y;

    void ScrollTo(double y)
    {
        Do(_clip, "scrollToPoint:", new Point(0, y));
        Do(_scroll, "reflectScrolledClipView:", _clip);
    }

    // ---- Dragged to another place ----

    /// The pointer's place in the list, or among the accounts over it.
    Point Where(nint e) => (OverIt ? _rows : _body).Under(e);

    /// Whether what is taken, held or just let go is an account that stands over the settings.
    bool OverIt => _above != null && (_grabbed is { } g ? g.What.What : (_hold ?? _landing?.Hold)?.Kind) is "tile" or "account" or "unfold" or "row";

    public void Grab(Hit? what, nint e)
    {
        _grabbed = what is { } w ? (w, default) : null;
        if (what is { } it) _grabbed = (it, Where(e)); // `Where` asks what was taken
        _started = _pointer = Where(e).Y - Top;
    }

    double Top => OverIt ? 0 : ScrolledTo;

    /// Near an end of the list, and on its way there, what is in the hand takes the list along: the nearer the faster.
    void Creep()
    {
        double now = Clock.Steady(), view = _deck.View, near = 30;
        var past = Math.Min(0.05, now - _crept);
        _crept = now;
        var deep = _pointer < Math.Min(near, _started - 4) ? _pointer - near : _pointer > Math.Max(view - near, _started + 4) ? _pointer - view + near : 0;
        if (deep == 0 || _listed == null) return;
        ScrollTo(Math.Max(0, Math.Min(_deck.End(_listed.Height, view), Top + Math.Max(-1, Math.Min(1, deep / near)) * 900 * past)));
        _hold!.To(_pointer + Top - _hold.Start.Y);
    }

    public void Drag(nint e)
    {
        var at = Where(e);
        if (_hold == null)
        {
            double dx = at.X - (_grabbed?.At.X ?? 0), dy = at.Y - (_grabbed?.At.Y ?? 0);
            if (_grabbed is not { } g || _listed == null || Math.Sqrt(dx * dx + dy * dy) < Fly.Measures.DragAt) return;
            var scene = OverIt ? _above! : _listed;
            _grabbed = null;
            _landing = null;
            _hold = Hold.Take(Arranged(), scene, g.What.What, g.What.About, (g.At.X, g.At.Y), (at.X, at.Y), _at ?? new Dictionary<Whose, Place>());
            if (_hold == null) return;
            (_going, _crept) = (null, Clock.Steady());
            Go();
        }
        _pointer = at.Y - Top;
        _hold.To(_hold.Upright ? at.Y - _hold.Start.Y : at.X - _hold.Start.X);
        Refresh();
    }

    /// Let go: it settles where the gap is.
    public bool Drop()
    {
        _grabbed = null;
        if (_hold is not { } hold) return false;
        if (hold.Kind == "order")
        {
            _hold = null;
            if (hold.Moved) Clicked("set", new SetTo("providerOrder", string.Join(", ", hold.Now)));
            else Refresh();
            return true;
        }
        var order = Hold.InHand(_order ?? _state().Order ?? new(), hold);
        double x = HeldX(), y = HeldY();
        _hold = null;
        if (hold.Moved)
        {
            _order = order;
            _act("arranged", order);
        }
        if (hold.Kind == "tile")
        {
            if (_at != null && _at.TryGetValue(hold.Whose, out var its))
            {
                _at = new Dictionary<Whose, Place>(_at) { [hold.Whose] = its with { X = x } };
                _leaves = NS.Still ? null : (_at, Clock.Steady());
            }
        }
        else if (!NS.Still) _landing = (hold, y, Clock.Steady());
        Go();
        Refresh();
        if (hold.Kind != "tile" && _listed != null)
        {
            if (_deck.Reach(hold.Piece) is { } to) GlideTo(Math.Min(to, _deck.End(_listed.Height, _deck.View)));
            else Settle();
        }
        return true;
    }

    /// Where the row or heading in the hand is, in the list: never out of sight.
    double HeldY()
    {
        if (_hold is not { Upright: true } hold) return 0;
        var tall = hold.Kind == "row" ? Panel.TileTall : 58;
        return Math.Max(Top, Math.Min(hold.Top + hold.By, Top + (OverIt ? _above!.Height : _deck.View) - tall));
    }

    /// Where the tile in the hand is: within its row, right of the account in use.
    double HeldX()
    {
        if (_hold is not { Kind: "tile" } hold || _goal == null || !_goal.TryGetValue(hold.Whose, out var its)) return 0;
        var first = _goal.Where(p => p.Key.Cli == hold.Cli && hold.Keys.Contains($"{p.Key.Number}")).Min(p => p.Value.X);
        return Math.Max(first, Math.Min(hold.Top + hold.By, Panel.List - its.W));
    }

    /// What to show, in the order it was dragged into.
    PanelState Arranged()
    {
        var state = _state();
        var saved = state.Order ?? new();
        static bool Has(List<string> dragged, List<string> now) => dragged.Count == 0 || dragged.SequenceEqual(now);
        if (_order is { } mine && Has(mine.Apps, saved.Apps) && Has(mine.Accounts, saved.Accounts) && Has(mine.Machines, saved.Machines)) _order = null; // the backend has it now
        var order = Hold.InHand(_order ?? saved, _hold);
        var there = state.View != null;
        // With the settings open the accounts are one row whatever the agents do, as on Windows.
        return state with { Accounts = Panel.AccountsIn(state.Accounts, order), View = state.View is { } v ? v with { Order = order.Machines } : null, Strip = Shown.Settings || there };
    }

    /// What is in the hand or just out of it, drawn over the others.
    List<Op> Hovering()
    {
        if ((_hold ?? _landing?.Hold) is not { Upright: true } hold) return [];
        var scene = OverIt ? _above! : _whole;
        double y;
        if (_hold != null) y = HeldY();
        else
        {
            var (_, start, since) = _landing!.Value;
            var i = scene.Parts.FindIndex(p => p.Key == hold.Piece);
            y = start + ((i < 0 ? start : scene.Parts[i].Y) - start) * Shiftbar.Motion.Settle(Math.Min(1, (Clock.Steady() - since) / 0.2));
        }
        return Moves.Ghost(scene, hold, y - Top, _back.Look);
    }

    // ---- The list and its end ----

    /// The wheel, or fingers on a touchpad: once they are gone and the list is still, it settles on a whole piece.
    void Turned(nint phase)
    {
        _going = null;
        if ((phase & (8 | 16)) != 0) _heldBy = false; // ended, cancelled
        else if ((phase & (1 | 2 | 4)) != 0) _heldBy = true; // began, stationary, changed
        _settle?.End();
        _settle = new(0.13, false, Settle);
    }

    void Settle()
    {
        if (_listed != null && !_heldBy && Visible) GlideTo(_deck.Settle(ScrolledTo, _deck.End(_listed.Height, _deck.View)), 0.16);
    }

    void GlideTo(double y, double takes = 0.22)
    {
        var at = ScrolledTo;
        if (Math.Abs(y - at) < 0.6) return;
        if (NS.Still) ScrollTo(y);
        else
        {
            _going = (at, y, Clock.Steady(), takes);
            Go();
        }
    }

    void Pressed(double y)
    {
        if (_deck.Press(y) is { } to) GlideTo(Math.Min(to, _deck.End(_listed!.Height, _deck.View)));
    }

    /// The list as it lies now, and over it what has no room.
    void ShowList()
    {
        var (now, seen, look) = (Clock.Steady(), ObjC.Frame(_clip, "bounds"), _back.Look);
        _deck.Place(_listed!, seen.Y, seen.H, now, NS.Still || !Visible);
        var (body, over) = _deck.Split(_listed!, now, Panel.List);
        var (says, late) = _deck.Says(_listed!);
        List<Op> ops = [];
        if (says.Length > 0)
        {
            var beyond = Deck.Room(_deck.Items.Count - 1 - _deck.Last);
            double x = Panel.Edge + Panel.Slab + 14, at = Panel.Middle(seen.H - beyond / 2, 12);
            ops = [new TextOp(x, at, says, 12, Heft.Plain, look["soft"]), new TextOp(x + NS.Width(says, 12), at, late, 12, Heft.Bold, look["warn"])];
        }
        ops.AddRange(over.Ops);
        if (_deck.Plain) // it fades where it goes on, as on Windows
        {
            var more = _deck.End(_listed!.Height, _deck.View) - _deck.At;
            if (Shown.Settings && _deck.At > 0) ops.Add(new FadeOp(0, 0, Panel.Wide, 12, look["back"], Math.Min(1, _deck.At / 24)) { Up = false });
            if (more > 0) ops.Add(new FadeOp(0, seen.H - 16, Panel.Wide, 16, look["back"], Math.Min(1, more / 24)) { Up = true });
        }
        if (!OverIt) ops.AddRange(Hovering());
        _body.Show(_keys.Ringed(body, BodyView, look, _alone ? Keys.Accounts(_listed!) : null));
        _ends.Show(over with { Ops = ops });
        _sky.Flow(body.Trips, look.Cli);
        if (_deck.Moving(now)) Go();
    }

    /// Over the list: the heading that is held, the edges of what lies below and how many those are. The rest of it is not there.
    sealed class Ends(MacPanel owner) : SceneView((_, _) => { })
    {
        double? _tapped;

        protected override bool? Takes(Point p)
        {
            var at = At(Id, "convertPoint:fromView:", p, Do(Id, "superview"));
            return Bounds.Holds(at) && owner._deck.Over(at.Y);
        }

        protected override void Down(nint e)
        {
            var y = Under(e).Y;
            var head = owner._deck.Head(y);
            _tapped = head != null ? y : null;
            if (head != null) owner.Grab(head[0] == 'm' ? new Hit(0, 0, 0, 0, "machine", head[1..]) : null, e); // it can be dragged as well: only a click, once it is over, goes to its beginning
            else owner.Pressed(y);
        }

        protected override void Dragged(nint e) => owner.Drag(e);

        protected override void Up(nint e)
        {
            if (!owner.Drop() && _tapped is { } y) owner.Pressed(y);
            _tapped = null;
        }

        protected override bool Wheel(nint e)
        {
            Do(owner._scroll, "scrollWheel:", e);
            return true;
        }
    }
}
