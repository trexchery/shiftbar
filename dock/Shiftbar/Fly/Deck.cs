using System.Windows;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// A piece of the list that leaves an edge of itself where it has no room.
internal interface IEdged
{
    /// Which slice of it is the edge, counted from its top.
    double EdgeY { get; }
    TranslateTransform Tuck { get; }
    /// Where it is moving to its place from, by itself and with what it stands in.
    double Moving { get; }
    /// How far its words show: none while it is too low for them, so that no figure is ever cut through.
    double Seen { get => 1; set { } }
    /// A heading: it stays at the top as long as what belongs to it scrolls by.
    bool Heads => false;
}

/// The list's ends. What has no room below is an edge of itself, in its own colour, and what they are is said beside them; where
/// there is room for the whole piece it springs open. So no piece is ever cut in half. The computer whose windows are passing stays
/// at the top.
internal sealed class Deck(FrameworkElement content, Func<IEnumerable<FrameworkElement>> pieces)
{
    public const double Edge = 5, Gap = 3, Step = Edge + Gap, EdgeWidth = AgentCard.Slab;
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

    sealed class State { public Tween Open, Wide, Slot, Shown, Seen; public bool Was; }
    readonly Dictionary<FrameworkElement, State> _states = [];
    List<(FrameworkElement E, Item At)> _list = [];
    IReadOnlyList<Item> Items => [.. _list.Select(x => x.At)];
    double _at, _view, _until;

    internal IReadOnlyList<Spot> Spots { get; private set; } = [];
    internal IReadOnlyList<FrameworkElement> Pieces => [.. _list.Select(x => x.E)];
    /// What lies below as edges, the nearest first, and where the middle of them is.
    internal IReadOnlyList<FrameworkElement> Below => [.. _list.Where((_, i) => i > _last && !Spots[i].Open).Select(x => x.E)];
    int _last;
    public event Action? Changed;

    double TopOf(FrameworkElement e)
    {
        double y = 0;
        for (Visual? v = e; v != null && v != content; v = VisualTreeHelper.GetParent(v) as Visual) y += VisualTreeHelper.GetOffset(v).Y;
        return y;
    }

    /// The list is at `at`, in a view this tall; or something in it changed.
    public void Place(double at, double view)
    {
        var list = pieces().Where(e => e.IsVisible && e.ActualHeight > 0.5).Select(e => (E: e, At: new Item(TopOf(e), e.ActualHeight, ((IEdged)e).Heads))).ToList();
        if (at == _at && view == _view && list.SequenceEqual(_list)) return;
        var (now, animate) = (Motion.Now, Motion.Enabled && content.IsVisible && _view == view);
        if (at == _at) _until = now + 560; // something moves to a new place: the edges stay in theirs
        (_list, _at, _view) = (list, at, view);
        foreach (var gone in _states.Keys.Except(list.Select(x => x.E)).ToList()) { Free(gone); _states.Remove(gone); }
        var spots = Lay(Items, at, view, content.DesiredSize.Height);
        Spots = spots;
        _last = Array.FindLastIndex(spots, s => s.Open);
        for (var i = 0; i < list.Count; i++)
        {
            var (s, fresh) = (spots[i], !_states.TryGetValue(list[i].E, out var st));
            if (fresh) _states[list[i].E] = st = new();
            void To(ref Tween t, double to, double ms) { if (fresh || !animate) t.Snap(to); else t.Set(to, ms, Motion.Settle, now); }
            if (!s.Open) { if (st!.Was && !fresh) st.Slot.Snap(s.Slot!.Value); To(ref st.Slot, s.Slot!.Value, 200); } // it folds where it is to lie
            st!.Was = s.Open;
            // Its height comes first, then its words and its width.
            To(ref st.Open, s.Open ? 1 : 0, 90);
            To(ref st.Wide, s.Open ? 1 : 0, s.Open ? 200 : 90);
            if (!s.Open) To(ref st.Seen, 0, 40);
            else if (fresh || !animate) st.Seen.Snap(1);
            To(ref st.Shown, s.Shown ? 1 : 0, 160);
        }
        Draw(now);
        Changed?.Invoke();
        if (animate) Frames.Run(this, Draw);
    }

    bool Draw(double now)
    {
        var more = now < _until;
        var foot = Spots.Zip(_list).Where(x => x.First is { Open: true, Slot: not null }).Select(x => x.First.Slot!.Value + x.Second.At.H).FirstOrDefault();
        for (var i = 0; i < _list.Count; i++)
        {
            var (e, at) = _list[i];
            var st = _states[e];
            double open = st.Open.Value(now), wide = st.Wide.Value(now), shown = st.Shown.Value(now);
            if (Spots[i].Open && open > 0.85 && st.Seen.Target < 1) st.Seen.Set(1, 60, Motion.Settle, now);
            more |= !st.Open.Done(now) || !st.Wide.Done(now) || !st.Slot.Done(now) || !st.Shown.Done(now) || !st.Seen.Done(now);
            ((IEdged)e).Seen = Math.Round(st.Seen.Value(now) * 8) / 8;
            if (Spots[i].Open && open > 0.999 && wide > 0.999)
            {
                Free(e);
                if (Spots[i] is { Open: true, Slot: { } held }) ((IEdged)e).Tuck.Y = held - (at.Y - _at);
                continue;
            }
            var p = (IEdged)e;
            double low = Edge * shown, tall = low + (at.H - low) * open, from = p.EdgeY * (1 - open), round = Edge / 2 + (Bar.Corner - Edge / 2) * open;
            var top = st.Slot.Value(now) + (Edge - low) / 2;
            top += (at.Y - _at - top) * open;
            if (st.Slot.Value(now) < _view / 2)
            {
                // At the top it goes under the heading, never over it.
                top = Math.Max(top, foot);
                tall = Math.Clamp(at.End - _at - top, 0, tall);
            }
            p.Tuck.Y = top - from - (at.Y - _at) - p.Moving * (1 - open);
            var clip = tall < 0.2 ? Geometry.Empty : new RectangleGeometry(new Rect(0, from, EdgeWidth + (e.ActualWidth - EdgeWidth) * wide, tall), round, round);
            if (clip.CanFreeze) clip.Freeze();
            e.Clip = clip;
        }
        return more;
    }

    /// What lies over the heading that is held, for tests.
    internal string? Covered()
    {
        var k = Spots.ToList().FindIndex(s => s is { Open: true, Slot: not null });
        if (k < 0) return null;
        var foot = Spots[k].Slot!.Value + _list[k].At.H;
        for (var i = 0; i < _list.Count; i++)
        {
            var (e, at) = _list[i];
            if (i == k || e.Clip is { } c && c.Bounds.IsEmpty) continue;
            var top = at.Y - _at + ((IEdged)e).Tuck.Y + (e.Clip?.Bounds.Y ?? 0);
            if (top < foot - 1.3 && top + (e.Clip?.Bounds.Height ?? at.H) > Math.Max(0, Spots[k].Slot!.Value) + 1.3) return $"piece {i} at {top:0.#}, heading to {foot:0.#}";
        }
        return null;
    }

    static void Free(FrameworkElement e)
    {
        if (e.Clip != null) e.Clip = null;
        ((IEdged)e).Seen = 1;
        if (((IEdged)e).Tuck is { Y: not 0 } t) t.Y = 0;
    }

    public double Settle(double to, double end) => Settle(Items, to, end);
    public double End(double max) => End(Items, max);

    /// A click at `y` of the view: the edges bring the first of what lies below to the top, a held heading its own beginning.
    public double? Press(double y)
    {
        if (_last + 1 < _list.Count && y >= _view - Room(_list.Count - 1 - _last)) return Math.Max(0, Stop(Items, _last + 1));
        for (var i = 0; i < Spots.Count; i++) if (Spots[i] is { Open: true, Slot: { } held } && y < held + _list[i].At.H) return Math.Max(0, Stop(Items, i));
        return null;
    }

    /// Whether `y` of the view is on the heading that is held at the top.
    public bool OnHeld(double y) => !(_last + 1 < _list.Count && y >= _view - Room(_list.Count - 1 - _last)) && Spots.Zip(_list).Any(x => x.First is { Open: true, Slot: { } held } && y < held + x.Second.At.H);

    /// Where to scroll for this piece, or what it holds, to be open; null: it is.
    public double? Reach(DependencyObject inside)
    {
        for (var i = 0; i < _list.Count; i++) if (!Spots[i].Open && inside is Visual v && (v == _list[i].E || _list[i].E.IsAncestorOf(v))) return Show(Items, i, _at, _view);
        return null;
    }
}

/// Beside the edges: how many windows they are, and how many of them take longer than they should, or else how many work.
internal sealed class DeckWords : Drawn
{
    (string Text, int Late) _says = ("", 0);
    public (string Text, int Late) Says { get => _says; set { if (_says == value) return; _says = value; InvalidateVisual(); } }
    public DeckWords() => IsHitTestVisible = false;

    protected override void OnRender(DrawingContext dc)
    {
        if (_says.Text.Length == 0) return;
        var t = Ink.Line(_says.Text, 9, false, Look.Current.Soft, Ppd);
        var y = Math.Round((ActualHeight - t.Height) / 2);
        dc.DrawText(t, new Point(0, y));
        if (_says.Late > 0) dc.DrawText(Ink.Line($"{_says.Late} late", 9, true, Look.Current.Warn, Ppd), new Point(t.WidthIncludingTrailingWhitespace, y));
    }

    /// Of these pieces.
    internal static (string Text, int Late) Of(IEnumerable<FrameworkElement> below)
    {
        var cards = below.OfType<AgentCard>().Where(c => c.Kind != CardKind.Run).ToList();
        var working = cards.Count(c => c.Kind == CardKind.Window || c.Kind == CardKind.Quiet && c.Window?.Window.Status == AgentWindow.Busy);
        if (cards.Count(c => c.Late) is > 0 and var late) return ($"{cards.Count} more, ", late);
        return (cards.Count == 0 ? "" : working == 0 ? $"{cards.Count} more" : working == cards.Count ? $"{cards.Count} more working" : $"{cards.Count} more, {working} working", 0);
    }
}
