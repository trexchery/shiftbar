using Places = Shiftbar.Fly.Deck;

namespace Shiftbar.Mac;

/// What has no room below is an edge of itself, in its own colour, and beside the edges stands how many they are; where there is
/// room for the whole piece it opens. So none is ever cut in half, and the computer whose windows are passing stays at the top.
/// Where each piece lies is reckoned as on Windows (Fly/Deck.Places.cs); what is drawn of it on its way is said here.
public sealed class Deck
{
    /// An edge, and from one to the next.
    public const double EdgeTall = Places.Edge, Step = Places.Step;

    public enum How { Open, Held, Edge, Gone }
    public readonly record struct Item(string Key, double Y, double Tall, bool Heads);
    public readonly record struct Spot(How How, double? Slot);
    sealed record Move(bool Open, double Since, double Slot, double? Goal = null);

    /// The pieces, from the top of the list, and where each lies.
    public IReadOnlyList<Item> Items { get; private set; } = [];
    Places.Item[] _list = [];
    public IReadOnlyList<Spot> Spots { get; private set; } = [];
    /// The last one that shows whole.
    public int Last { get; private set; } = -1;
    public double At { get; private set; }
    public double View { get; private set; }
    Dictionary<string, Move> _moves = [];
    /// An ordinary list, as the Windows panel's settings and its accounts alone are: no edges, and no resting on a whole piece.
    public bool Plain { get; set; }

    /// What so many pieces take as edges.
    public static double Room(int beyond) => Places.Room(beyond);
    /// Where the list stands with this piece the first one whole.
    public double Stop(int i) => Places.Stop(_list, i);
    /// The last stop: all of the end shows, and a whole piece is first.
    public double End(double tall, double view) => Plain ? Math.Max(0, tall - view) : Places.End(_list, tall - view);
    /// The nearest stop.
    public double Settle(double to, double end) => Plain ? Math.Clamp(to, 0, Math.Max(0, end)) : Places.Settle(_list, to, end);

    /// The list is at `at`, in a view this tall. `now`: seconds.
    public void Place(Scene scene, double at, double view, double now, bool still = false)
    {
        var fresh = view != View;
        Items = [.. scene.Parts.Select(p => new Item(p.Key, p.Y, scene.Pieces[p.Key].Tall, scene.Pieces[p.Key].Heads))];
        (At, View) = (Math.Max(0, at), view);
        _list = [.. Items.Select(it => new Places.Item(it.Y, it.Tall, it.Heads))];
        Spots = Plain ? [.. Items.Select(_ => new Spot(How.Open, null))]
            : [.. Places.Lay(_list, At, view, scene.Height).Select(s => new Spot(s.Open ? s.Slot == null ? How.Open : How.Held : s.Shown ? How.Edge : How.Gone, s.Slot))];
        Last = Spots.ToList().FindLastIndex(s => s.How is How.Open or How.Held);
        var moves = new Dictionary<string, Move>();
        for (var i = 0; i < Items.Count; i++)
        {
            var (key, (how, slot)) = (Items[i].Key, Spots[i]);
            var opens = how is How.Open or How.Held;
            if (!_moves.TryGetValue(key, out var was) || still || fresh) moves[key] = new(opens, now - 9, slot ?? 0);
            else if (was.Open != opens) moves[key] = new(opens, now, opens ? was.Slot : slot!.Value);
            else moves[key] = opens ? was : was with { Slot = Math.Abs(slot!.Value - was.Slot) > 0.4 ? was.Slot + (slot.Value - was.Slot) * 0.45 : slot.Value, Goal = slot };
        }
        _moves = moves;
    }

    public bool Moving(double now) => _moves.Values.Any(m => now - m.Since < 0.22 || (m.Goal ?? m.Slot) != m.Slot);

    /// What scrolls, and what lies over it: the held heading, the edges and what is just opening or folding, from the view's top.
    public (Scene Body, Scene Over) Split(Scene scene, double now, double w)
    {
        List<Op> rest = [], over = [], soft = [];
        var at = 0;
        var foot = HeldFoot();
        for (var i = 0; i < Math.Min(scene.Parts.Count, Spots.Count); i++)
        {
            var (p, (how, slot)) = (scene.Parts[i], Spots[i]);
            var m = _moves[p.Key];
            var piece = scene.Pieces[p.Key];
            rest.AddRange(scene.Slice(at, p.First));
            at = p.Last;
            var ago = now - m.Since;
            var ops = scene.Slice(p.First, p.Last);
            if (m.Open && ago >= 0.2)
            {
                if (how == How.Held) over.AddRange(ops.Select(o => o.Down(slot!.Value - p.Y)));
                else rest.AddRange(ops);
                continue;
            }
            var open = m.Open ? Moves.Slowing(ago / 0.09) : 1 - Moves.Slowing(ago / 0.09);
            var wide = m.Open ? Moves.Slowing(ago / 0.2) : open;
            if (how == How.Gone && open <= 0.001) continue;
            double low = how == How.Gone ? 0 : EdgeTall;
            double top = m.Slot + (p.Y - At - m.Slot) * open, high = low + (piece.Tall - low) * open;
            if (m.Slot < View / 2) // at the top it goes under the heading, never over it
            {
                top = Math.Max(top, foot);
                high = Math.Min(high, p.Y + piece.Tall - At - top);
            }
            if (high < 0.5) continue;
            var start = piece.Edge * (1 - open);
            // Its words come once there is height for them, and go first: no figure is cut through.
            var seen = m.Open && open > 0.85;
            soft.Add(new ClipOp(Panel.Edge, top, Panel.Slab + (w - Panel.Slab) * wide, high, 2.5 + 6.5 * open,
                [.. ops.Where(o => seen || o is RectOp or BarOp).Select(o => o.Down(top - start - p.Y))]));
        }
        rest.AddRange(scene.Slice(at, scene.Ops.Count));
        return (Seen(scene with { Ops = rest }), new() { Ops = [.. over, .. soft] });
    }

    /// Its lights and flights, where the pieces they belong to now show; none for a piece that is folded.
    public Scene Seen(Scene scene)
    {
        var shift = new Dictionary<string, double?>();
        for (var i = 0; i < Items.Count; i++)
            shift[Items[i].Key] = Spots[i].How switch { How.Held => Spots[i].Slot - (Items[i].Y - At), How.Open => 0, _ => null };
        double? By(double y)
        {
            foreach (var it in Items) if (it.Y <= y && y < it.Y + it.Tall) return shift[it.Key];
            return 0;
        }
        var trips = new Dictionary<string, Trip>();
        foreach (var (key, was) in scene.Trips)
        {
            var t = was;
            if (shift.TryGetValue("h" + key, out var there) && there == null) t = t with { Bar = null };
            if (t.Cores.Count > 0) t = t with { Cores = By(t.Cores[0].Y) is { } move ? [.. t.Cores.Select(c => c with { Y = c.Y + move })] : [] };
            trips[key] = t;
        }
        return scene with { Trips = trips };
    }

    /// Beside the edges: how many windows they are, and how many of them are late or else how many work.
    public (string Says, string Late) Says(Scene scene)
    {
        var below = Items.Skip(Last + 1).Select(it => scene.Pieces[it.Key].Is).Where(s => s != null).ToList();
        var (says, late) = Places.Says(below.Count, below.Count(s => s != "idle"), below.Count(s => s == "late"));
        return (says, late > 0 ? $"{late} late" : "");
    }

    int HeldAt()
    {
        for (var i = 0; i < Spots.Count; i++) if (Spots[i].How == How.Held) return i;
        return -1;
    }

    /// Where the held heading ends.
    double HeldFoot() => HeldAt() is >= 0 and var i ? Spots[i].Slot!.Value + Items[i].Tall : 0;

    /// The heading that is held at the top, if `y` of the view is on it.
    public string? Head(double y) => HeldAt() is >= 0 and var i && y < HeldFoot() ? Items[i].Key : null;

    /// Where to scroll, the least way, for this piece to be open; null: it is.
    public double? Reach(string key)
    {
        for (var i = 0; i < Items.Count; i++)
            if (Items[i].Key == key)
            {
                if (Plain) return Items[i].Y >= At - 0.6 && Items[i].Y + Items[i].Tall <= At + View + 0.6 ? null : Math.Max(Math.Min(At, Items[i].Y), Items[i].Y + Items[i].Tall - View);
                return Spots[i].How == How.Open ? null : Places.Show(_list, i, At, View);
            }
        return null;
    }

    /// The nearest stop from which this piece is open; null: it is.
    public double? Shows(string key, double end) =>
        Reach(key) is { } to ? Plain ? Math.Min(to, end) : Enumerable.Range(0, Items.Count).Select(Stop).Where(s => to <= s && s <= end).Prepend(end).Min() : null;

    /// Whether a point of the view is no place of the list that scrolls: on the held heading, or beyond the last whole piece.
    public bool Over(double y) => y < HeldFoot() || y >= (Last + 1 < Items.Count ? Items[Last].Y + Items[Last].Tall - At : View);

    /// A click at `y` of the view: the edges bring the first of what lies below to the top, a held heading its own beginning.
    public double? Press(double y)
    {
        var beyond = Items.Count - 1 - Last;
        if (beyond > 0 && y >= View - Room(beyond)) return Math.Max(0, Stop(Last + 1));
        return Over(y) && HeldAt() is >= 0 and var i && y < HeldFoot() ? Math.Max(0, Stop(i)) : null;
    }
}
