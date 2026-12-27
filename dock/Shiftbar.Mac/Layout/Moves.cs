namespace Shiftbar.Mac;

/// Scenes on their way: what glides, what is in the hand, and what stays while the settings scroll.
public static class Moves
{
    /// Quick at first, then ever slower. `part`: 0 to 1.
    public static double Slowing(double part) => 1 - Cube(1 - Math.Min(1, Math.Max(0, part)));
    internal static double Cube(double x) => Math.Pow(x, 3);

    /// The list with a gap where that belongs which is in the hand; of a computer, what runs on it is still there, faintly.
    public static Scene Lifted(Scene scene, Hold? hold, Look look)
    {
        if (hold is not { Upright: true }) return scene;
        var ops = scene.Ops.ToList();
        var inside = false;
        foreach (var p in scene.Parts.OrderBy(p => p.Y))
        {
            inside = p.Key == hold.Piece || inside && hold.Kind == "machine" && "hrw".Contains(p.Key[0]);
            if (!inside) continue;
            for (var i = p.First; i < p.Last; i++) ops[i] = p.Key == hold.Piece ? RectOp.Gone : ops[i].Pale(look["back"], 0.35);
        }
        return scene with { Ops = ops };
    }

    /// What is in the hand, drawn at `y`: on a ground of its own, for it passes over the others.
    public static List<Op> Ghost(Scene scene, Hold? hold, double y, Look look)
    {
        if (hold is not { Upright: true } || scene.Parts.FindIndex(p => p.Key == hold.Piece) is not (>= 0 and var i)) return [];
        var part = scene.Parts[i];
        var tall = scene.Pieces[part.Key].Tall;
        Op ground = hold.Kind == "row" ? new RectOp(Panel.Edge - 3, y - 3, Panel.List + 6, tall + 6, 12, look["back"])
            : new RectOp(Panel.Edge - 9, y - 2, Panel.List + 18, tall + 6, 9, look["trough"], look["still"]);
        return [ground, .. scene.Slice(part.First, part.Last).Select(o => o.Down(y - part.Y))];
    }

    /// A worker's way from its bar to its core: straight up, round the corner, and along.
    public static List<(double X, double Y)> Way((double X, double Y) start, (double X, double Y) end, double turn = 12)
    {
        turn = Math.Min(turn, Math.Min(Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y)));
        double side = end.X >= start.X ? 1 : -1, up = start.Y >= end.Y ? 1 : -1;
        return [start, .. Enumerable.Range(0, 7).Select(i => (start.X + side * turn * Math.Pow(i / 6.0, 2), end.Y + up * turn * Math.Pow(1 - i / 6.0, 2))), end];
    }

    /// The scene on its way: what stood elsewhere (`was`: key or window: y) comes from there, over what stays. `part`: 0 to 1.
    /// `ease`: how much of a way of `dy` is still to go; else by `part`.
    public static Scene Moved(Scene scene, IReadOnlyDictionary<string, double> was, double part, Func<double, double>? ease = null)
    {
        var left = Cube(1 - part);
        List<Op> rest = [], over = [];
        var at = 0;
        var trips = new Dictionary<string, Trip>(scene.Trips);
        List<(Piece P, bool Up, int A, int B)> parts = [];
        foreach (var p in scene.Parts)
        {
            rest.AddRange(scene.Slice(at, p.First));
            at = p.Last;
            var known = was.TryGetValue(p.Key, out var old);
            var comes = known || p.Window != null && was.TryGetValue(p.Window, out old);
            var dy = comes ? (old - p.Y) * (ease?.Invoke(old - p.Y) ?? left) : 0;
            if (trips.GetValueOrDefault(p.Key[1..]) is { Bar: { } bar } trip) trips[p.Key[1..]] = trip with { Bar = bar with { Y = bar.Y + dy } };
            var ops = scene.Slice(p.First, p.Last);
            var up = !known && comes;
            var into = up ? over : rest;
            var first = into.Count;
            into.AddRange(Math.Abs(dy) < 0.5 ? ops : ops.Select(o => o.Down(dy)));
            parts.Add((p, up, first, into.Count));
        }
        rest.AddRange(scene.Slice(at, scene.Ops.Count));
        var under = rest.Count;
        return scene with { Ops = [.. rest, .. over], Trips = trips, Parts = [.. parts.Select(x => x.P with { First = x.A + (x.Up ? under : 0), Last = x.B + (x.Up ? under : 0) })] };
    }

    /// What stays at the top while the settings scroll under it, and the settings, from their own top.
    public static (Scene Above, Scene Settings) Parted(Scene scene)
    {
        var (y, ops, hits, count) = scene.Below!.Value;
        var above = scene.Parts.Take(count).Select(p => p.Key).ToHashSet();
        var (over, below) = (scene.Reads.Where(r => r.Y < y).ToList(), scene.Reads.Where(r => r.Y >= y).Select(r => r with { Y = r.Y - y }).ToList());
        Field? Mine(bool has) => scene.Field is { } f && above.Contains(f.Key) == has ? f : null;
        return (scene with
        {
            Ops = scene.Ops.GetRange(0, ops), Hits = scene.Hits.GetRange(0, hits), Reads = over, Parts = scene.Parts.GetRange(0, count), Height = y, Field = Mine(true),
            Ends = scene.Ends.Where(e => above.Contains(e.Value)).ToDictionary(e => e.Key, e => e.Value),
        }, scene with
        {
            Ops = [.. scene.Ops.Skip(ops).Select(o => o.Down(-y))], Hits = [.. scene.Hits.Skip(hits).Select(h => h with { Y = h.Y - y })], Reads = below, Height = scene.Height - y,
            Parts = [.. scene.Parts.Skip(count).Select(p => p with { Y = p.Y - y, First = p.First - ops, Last = p.Last - ops })],
            Field = Mine(false) is { } f ? f with { Y = f.Y - y } : null,
            Ends = scene.Ends.Where(e => !above.Contains(e.Value)).ToDictionary(e => e.Key, e => e.Value), Trips = [],
        });
    }

    /// On the way from one set of places to the next: quick away, a breath past, then at rest.
    public static Dictionary<Whose, Place> Between(IReadOnlyDictionary<Whose, Place> a, IReadOnlyDictionary<Whose, Place> b, double part, Func<double, double>? ease = null)
    {
        var p = ease?.Invoke(part) ?? 1 + 1.9 * Cube(part - 1) + 0.9 * Math.Pow(part - 1, 2);
        var now = new Dictionary<Whose, Place>();
        foreach (var (k, to) in b)
            now[k] = a.TryGetValue(k, out var from) ? new(from.X + (to.X - from.X) * p, from.W + (to.W - from.W) * p, to.Full != 0 ? to.Full : part < 1 ? from.Full : 0) : to;
        return now;
    }
}
