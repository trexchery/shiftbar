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
internal sealed partial class Deck(FrameworkElement content, Func<IEnumerable<FrameworkElement>> pieces)
{
    public const double EdgeWidth = AgentCard.Slab;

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
        return Deck.Says(cards.Count, working, cards.Count(c => c.Late));
    }
}
