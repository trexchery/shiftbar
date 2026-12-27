using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// An app's row, an account's tile or a computer can be dragged to another place. Nothing says so: they simply come along. What is in
/// the hand follows the pointer, the others glide out of its way at once, and let go it settles where the gap is.
internal sealed partial class AgentsPane
{
    /// A click may tremble this much.
    internal const double Slack = 5;
    /// How much of a computer's windows shows while its heading is in the hand.
    const double Dimmed = 0.35;

    /// The order that was saved.
    public Arrangement Order { get => _strip.Order; set => _strip.Order = value; }
    /// Something was put elsewhere: `Order` is to be saved.
    public event Action? Arranged;
    /// It lies in its place, which may be out of sight.
    public event Action<FrameworkElement>? Settled;
    /// Which part of the pane is in sight, and what scrolls it: something is dragged along as far as the list goes.
    public Func<(double Top, double Tall)>? Sight { get; set; }
    public Action<double>? Scroll { get; set; }

    /// What the pointer went down on, and where.
    (FrameworkElement Piece, Point At)? _grab;
    /// In the hand: a tile, or a row or heading; `At`: where among `Keys` it was, whose heights are `Tall`.
    sealed record Hold(FrameworkElement Piece, Point From, double Top, int? Tile = null, IReadOnlyList<string>? Keys = null, IReadOnlyList<double>? Tall = null, int At = 0);
    Hold? _hold;
    /// The computers' order while one of them is in the hand.
    List<string>? _machines;
    readonly Lifted _lifted = new();
    internal Lifted InHand => _lifted;

    FrameworkElement? PieceAt(object? from)
    {
        for (var d = from as DependencyObject; d != null && d != this; d = VisualTreeHelper.GetParent(d))
            if (d is AppRow || d is MachineHead && MachineHeads.Count() > 1) return (FrameworkElement)d;
        return null;
    }

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        _grab = PieceAt(e.OriginalSource) is { } piece ? (piece, e.GetPosition(this)) : null;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        if (e.LeftButton != MouseButtonState.Pressed) { LetGo(); return; } // a move can tell of it before the button does
        var p = e.GetPosition(this);
        if (_hold == null)
        {
            if (_grab is not { } g || (p - g.At).Length < Slack) return;
            _grab = null;
            if (!Lift(g.Piece, g.At, p)) return;
            Cursor = g.Piece.Cursor; // the pointer stays as it was
            CaptureMouse(); // and what is under it hears that it has left: this is no click
        }
        CarryTo(p);
        e.Handled = true;
    }

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        e.Handled = _hold != null;
        LetGo();
    }

    /// The button is up, however that was heard. The mouse is always given back: kept, it would swallow every click from then on.
    void LetGo()
    {
        _grab = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Drop();
    }

    /// Let go, or taken away by something else: it stays where the gap is.
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (e.OriginalSource == this) Drop();
    }

    /// Takes hold of `piece`, pressed at `from`, the pointer now being at `now`. False: there is no other place for it.
    internal bool Lift(FrameworkElement piece, Point from, Point now)
    {
        Drop();
        var top = piece.TranslatePoint(default, this).Y;
        if (piece is AppRow row)
        {
            var way = now - from;
            var tile = row.TileAt(TranslatePoint(from, row));
            var rows = _strip.Apps.ToList();
            if (tile is { } n && (Math.Abs(way.X) > Math.Abs(way.Y) || rows.Count < 2))
            {
                row.Take(n);
                _hold = new(row, from, top, Tile: n);
                return true;
            }
            if (rows.Count < 2) return false;
            // A row with what is unfolded under it.
            var ends = rows.Select(r => r.TranslatePoint(default, _strip).Y - r.Shift.Y - r.Tuck.Y).Append(_strip.ActualHeight).ToList();
            _hold = new(row, from, top, Keys: _strip.Providers, Tall: [.. rows.Select((_, i) => ends[i + 1] - ends[i])], At: rows.IndexOf(row));
            row.Opacity = 0;
            _lifted.Take(AppRow.Tall, row.Paint, top, flat: true);
            Creep(from);
            return true;
        }
        if (piece is not MachineHead head) return false;
        var heads = MachineHeads.ToList();
        if (heads.Count < 2) return false;
        _machines = [.. heads.Select(h => h.Machine!.Id)];
        _hold = new(head, from, top, Keys: [.. _machines], Tall: [.. heads.Select(h => _groups["g" + h.Machine!.Id].ActualHeight + 8)], At: heads.IndexOf(head));
        head.Opacity = 0;
        _groups["g" + head.Machine!.Id].Opacity = Dimmed;
        _lifted.Take(head.ActualHeight, head.PaintWhole, top, flat: false);
        Creep(from);
        return true;
    }

    /// Where the pointer is, from the top of what is in sight.
    double _pointer;
    readonly object _creeps = new();

    /// Near an end of the list, and on its way there, it takes the list along: the nearer the faster.
    void Creep(Point from)
    {
        if (Sight == null || Scroll == null) return;
        const double near = 30, most = 900; // a second
        var (start, last) = (_pointer = from.Y - Sight().Top, Motion.Now);
        Frames.Run(_creeps, now =>
        {
            if (_hold is not { } h) return false;
            var (sight, past) = (Sight(), Math.Clamp((now - last) / 1000, 0, 0.05));
            last = now;
            var deep = _pointer < near && _pointer < start - Slack ? _pointer - near : _pointer > sight.Tall - near && _pointer > start + Slack ? _pointer - sight.Tall + near : 0;
            if (deep == 0) return true;
            Scroll(Math.Clamp(deep / near, -1, 1) * most * past);
            if (Sight().Top != sight.Top) CarryTo(new(h.From.X, _pointer + Sight().Top));
            return true;
        });
    }

    internal void CarryTo(Point p)
    {
        if (_hold is not { } h) return;
        if (h.Tile != null) { ((AppRow)h.Piece).Carry(p.X - h.From.X); return; }
        var by = p.Y - h.From.Y;
        var sight = Sight?.Invoke() ?? (double.MinValue / 2, double.MaxValue);
        _pointer = p.Y - sight.Item1;
        _lifted.Y = Math.Clamp(h.Top + by, sight.Item1, Math.Max(sight.Item1, sight.Item1 + sight.Item2 - _lifted.Tall));
        var to = h.At + Arrangement.Steps(by, [.. h.Tall!.Take(h.At).Reverse()], [.. h.Tall!.Skip(h.At + 1)]);
        List<string> keys = [.. h.Keys!];
        keys.RemoveAt(h.At);
        keys.Insert(to, h.Keys![h.At]);
        if (h.Piece is AppRow)
        {
            // An app may have come or gone meanwhile.
            keys = Arrangement.Show(_strip.Providers, k => k, keys);
            _strip.Sort(keys, _live);
        }
        else if (!keys.SequenceEqual(_machines!) && _shown is { } s)
        {
            _machines = keys;
            Update(s.V, s.TextOf, _live);
        }
    }

    internal void Drop()
    {
        if (_hold is not { } h) return;
        _hold = null;
        Cursor = null;
        var moved = false;
        if (h.Tile != null)
        {
            var row = (AppRow)h.Piece;
            if (moved = row.Drop()) Order.Accounts = Arrangement.Keep(row.Accounts.Where(a => !a.Active).Select(Arrangement.Key), Order.Accounts);
        }
        else
        {
            var home = h.Piece is MachineHead m && m.Machine is { } on ? _groups.GetValueOrDefault("g" + on.Id) : null;
            if (h.Piece is AppRow)
            {
                if (moved = !_strip.Providers.SequenceEqual(h.Keys!)) Order.Apps = Arrangement.Keep(_strip.Providers, Order.Apps);
            }
            else
            {
                if (moved = !_machines!.SequenceEqual(h.Keys!)) Order.Machines = Arrangement.Keep(_machines!, Order.Machines);
                _machines = null;
            }
            void Down() { h.Piece.Opacity = 1; if (home != null) home.Opacity = 1; }
            if (!h.Piece.IsDescendantOf(this)) { Down(); _lifted.Clear(); }
            else _lifted.Settle(() => h.Piece.IsDescendantOf(this) ? h.Piece.TranslatePoint(default, this).Y : _lifted.Y, _live, part => { if (home != null) home.Opacity = Dimmed + (1 - Dimmed) * part; }, Down);
        }
        if (moved) Arranged?.Invoke();
        if (h.Tile == null) Settled?.Invoke(h.Piece);
    }
}

/// What is in the hand, over everything else. It lies over the pane and takes no room.
internal sealed class Lifted : FrameworkElement
{
    Action<DrawingContext>? _paint;
    Action? _down;
    double _tall, _y;
    bool _flat;

    public Lifted() => IsHitTestVisible = false;

    protected override Size MeasureOverride(Size s) => default;

    /// Something is in the hand, or on its way out of it.
    public bool Holds => _paint != null;
    public double Tall => _tall;
    public double Y { get => _y; set { if (_y == value) return; _y = value; InvalidateVisual(); } }

    /// `flat`: it has a ground of its own.
    public void Take(double tall, Action<DrawingContext> paint, double y, bool flat)
    {
        Clear();
        (_tall, _paint, _y, _flat) = (tall, paint, y, flat);
        InvalidateVisual();
    }

    /// Glides to `place`, which may be moving itself; `down` once it is there.
    public void Settle(Func<double> place, bool animate, Action<double> way, Action down)
    {
        _down = down;
        if (!animate) { Clear(); return; }
        var (from, t) = (_y, new Tween(0));
        t.Set(1, 200, Motion.Settle, Motion.Now);
        Frames.Run(this, now =>
        {
            var part = t.Value(now);
            way(part);
            Y = from + (place() - from) * part;
            if (!t.Done(now)) return true;
            Clear();
            return false;
        });
    }

    public void Clear()
    {
        Frames.Stop(this);
        _paint = null;
        InvalidateVisual();
        (var down, _down) = (_down, null);
        down?.Invoke();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_paint == null) return;
        var look = Look.Current;
        const double wide = AgentsPane.BaseWidth;
        dc.PushTransform(new TranslateTransform(0, _y));
        if (_flat) dc.DrawRoundedRectangle(look.Back, null, new Rect(-3, -3, wide + 6, _tall + 6), Bar.Corner + 3, Bar.Corner + 3);
        else dc.DrawRoundedRectangle(look.Trough, new Pen(look.Trough2, 1), new Rect(-8.5, -1.5, wide + 17, _tall + 5), Bar.Corner, Bar.Corner);
        _paint(dc);
        dc.Pop();
    }
}
