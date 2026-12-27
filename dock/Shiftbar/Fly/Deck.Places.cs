namespace Shiftbar.Fly;

/// Where everything in the list lies: figures alone, the same in the Windows panel and the Mac's.
internal sealed partial class Deck
{
    public const double Edge = 5, Gap = 3, Step = Edge + Gap;
    /// The words beside the edges need this much.
    const double Least = 16;
    /// The air over a heading's words goes under the end of the panel.
    const double Over = 6;
    /// Of more than these, the nearest show.
    public const int Most = 6;

    /// Where a piece is: open in its own place, or, a heading, held at `Slot`; else an edge at `Slot`, from the top of the view;
    /// not `Shown`: beyond the last edge.
    internal readonly record struct Spot(bool Open, bool Shown, double? Slot = null);
    internal readonly record struct Item(double Y, double H, bool Heads = false) { public double End => Y + H; }

    /// Each piece's place, the list being `at` from its start; `all`: how tall the list is.
    internal static Spot[] Lay(IReadOnlyList<Item> list, double at, double view, double all)
    {
        var n = list.Count;
        var spots = new Spot[n];
        Array.Fill(spots, new(true, true));
        if (at < Near && all <= view + Near || n == 0) return spots;
        bool Fits(int i) => list[i].Y - at >= Top(list, i, at) - Near && list[i].End - at <= view - Room(n - 1 - i) + Near;
        int first = 0, last = n - 1;
        while (first < n && !Fits(first)) first++;
        while (last > first && !Fits(last)) last--;
        // Not one fits whole: the one in the middle shows, as far as it goes.
        if (first == n) first = last = Enumerable.Range(0, n).MinBy(i => Math.Abs(list[i].Y + list[i].H / 2 - at - view / 2));
        var held = Head(list, at);
        for (var i = 0; i < first; i++) spots[i] = i == held ? new(true, true, Held(list, i, at)) : new(false, false, held >= 0 ? list[held].H - Over : 0);
        var beyond = n - 1 - last;
        var from = view - Room(beyond) + (Room(beyond) - Math.Min(beyond, Most) * Step) / 2 + Gap;
        for (var i = last + 1; i < n; i++) spots[i] = new(false, i - last <= Most, from + Math.Min(i - last - 1, Most - 1) * Step);
        return spots;
    }

    const double Near = 0.6;

    /// The heading whose windows are at the top; -1: none.
    static int Head(IReadOnlyList<Item> list, double at)
    {
        var held = -1;
        for (var i = 0; i < list.Count && list[i].Y - at < -Over; i++) if (list[i].Heads) held = i;
        return held;
    }

    /// It stays until the next one pushes it out.
    static double Held(IReadOnlyList<Item> list, int i, double at)
    {
        for (var k = i + 1; k < list.Count; k++) if (list[k].Heads) return Math.Min(-Over, list[k].Y - at - list[i].H);
        return -Over;
    }

    /// Where the room for a piece begins: under its heading, once that is held.
    static double Top(IReadOnlyList<Item> list, int i, double at)
    {
        if (list[i].Heads) return -Over;
        for (var k = i - 1; k >= 0; k--) if (list[k].Heads) return list[k].Y - at < -Over ? list[k].H - Over : 0;
        return 0;
    }

    /// What `beyond` pieces take as edges.
    internal static double Room(int beyond) => beyond == 0 ? 0 : Math.Max(Least, Math.Min(beyond, Most) * Step);

    /// Where the list stands with this piece the first one whole.
    internal static double Stop(IReadOnlyList<Item> list, int i)
    {
        if (list[i].Heads) return list[i].Y + (i == 0 ? 0 : Over);
        for (var k = i - 1; k >= 0; k--) if (list[k].Heads) return list[i].Y - list[k].H + Over;
        return list[i].Y;
    }

    /// The nearest of these stops to `to`.
    internal static double Settle(IReadOnlyList<Item> list, double to, double end)
    {
        var best = Math.Abs(end - to) < Math.Abs(to) ? end : 0;
        for (var i = 0; i < list.Count; i++) if (Stop(list, i) is var s && s >= 0 && s <= end && Math.Abs(s - to) < Math.Abs(best - to)) best = s;
        return best;
    }

    /// The last stop: all of the end shows, and a whole piece is first.
    internal static double End(IReadOnlyList<Item> list, double max) =>
        max <= Near ? 0 : Enumerable.Range(0, list.Count).Select(i => Stop(list, i)).Where(s => s >= max - Near).DefaultIfEmpty(max).Min();

    /// The least way to go, from `at`, for the piece to be open.
    internal static double Show(IReadOnlyList<Item> list, int i, double at, double view) =>
        Math.Max(Math.Min(at, Math.Max(0, Stop(list, i))), list[i].End - view + Room(list.Count - 1 - i));

    /// Beside the edges: how many windows they are, and how many of them take longer than they should, or else how many work.
    internal static (string Text, int Late) Says(int count, int working, int late) =>
        late > 0 ? ($"{count} more, ", late) : (count == 0 ? "" : working == 0 ? $"{count} more" : working == count ? $"{count} more working" : $"{count} more, {working} working", 0);
}
