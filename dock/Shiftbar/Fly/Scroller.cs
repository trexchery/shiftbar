using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// A list that is as tall as its content up to the room it is given, then scrolls: the wheel glides (a moved transform,
/// never a re-layout). What lies beyond shows as edges at its end (`Edges`); without them a thin thumb on the right shows where it
/// is and can be dragged.
internal sealed class Scroller : Panel
{
    readonly UIElement _content;
    readonly TranslateTransform _shift = new();
    readonly Border _thumb;
    double _target, _cur, _lastWheel, _lastTick;
    bool _gliding, _dragging;
    double _dragFrom, _dragOffset;

    public Scroller(UIElement content)
    {
        _content = content;
        _content.RenderTransform = _shift;
        ClipToBounds = true;
        Background = Brushes.Transparent;
        _thumb = new Border { Width = 4, CornerRadius = new CornerRadius(2), Opacity = 0, Cursor = Cursors.Arrow, Background = Brushes.Transparent };
        _thumb.MouseLeftButtonDown += ThumbDown;
        _thumb.MouseMove += ThumbMove;
        _thumb.MouseLeftButtonUp += (_, e) => { _dragging = false; _thumb.ReleaseMouseCapture(); e.Handled = true; };
        _thumb.LostMouseCapture += (_, _) => _dragging = false; // Alt+Tab or the Win key mid-drag
        _thumb.MouseEnter += (_, _) => PlaceThumb(RenderSize, Max);
        _thumb.MouseLeave += (_, _) => PlaceThumb(RenderSize, Max);
        Children.Add(_content);
        Children.Add(_more);
        Children.Add(_before);
        Children.Add(_thumb);
    }

    /// Takes the height it is given and never asks for one: what is in it can grow and shrink without moving anything around it.
    public bool Steady { get; init; }
    /// More below shows as a fade at the foot.
    public bool Fades { get; init; }
    /// Fades alone say so, at the top as well: there is no thumb.
    public bool Bare { get; init; }
    readonly Deck? _edges;
    /// What has no room stays as edges, and there is no thumb.
    public Deck? Edges
    {
        get => _edges;
        init
        {
            _edges = value;
            if (value == null) return;
            _content.LayoutUpdated += (_, _) => 
            {
                if (!IsVisible) return;
                value.Place(_cur, ActualHeight);
                if (_target > Max + 0.6) GlideTo(Max); // it has become shorter
            };
            Children.Insert(0, _words); // a window that is still folding lies over them
            value.Changed += () =>
            {
                _words.Says = DeckWords.Of(value.Below);
                var room = Deck.Room(value.Below.Count);
                _words.Arrange(new Rect(_content is FrameworkElement f ? f.Margin.Left + AgentCard.Slab + 14 : 0, Math.Max(0, ActualHeight - room), Math.Max(0, ActualWidth - 110), Math.Max(room, 0)));
            };
        }
    }
    readonly DeckWords _words = new();
    readonly Border _more = new() { IsHitTestVisible = false, Opacity = 0 }, _before = new() { IsHitTestVisible = false, Opacity = 0, RenderTransformOrigin = new(0.5, 0.5), RenderTransform = new ScaleTransform(1, -1) };

    public double Offset => _cur;
    public double Max => Math.Max(0, _content.DesiredSize.Height - ActualHeight) is var max && _edges != null ? _edges.End(max) : max;
    public bool IsScrolling => _gliding;

    protected override Size MeasureOverride(Size available)
    {
        _content.Measure(new Size(available.Width, double.PositiveInfinity));
        _thumb.Measure(available);
        var h = double.IsInfinity(available.Height) ? _content.DesiredSize.Height : Math.Min(_content.DesiredSize.Height, available.Height);
        _more.Measure(available);
        _before.Measure(available);
        return new Size(_content.DesiredSize.Width, Steady ? 0 : h);
    }

    protected override Size ArrangeOverride(Size final)
    {
        _content.Arrange(new Rect(0, 0, final.Width, _content.DesiredSize.Height));
        var max = Math.Max(0, _content.DesiredSize.Height - final.Height);
        if (_edges != null) { _words.Measure(final); max = _edges.End(max); }
        if (_target > max) _target = max;
        if (_cur > max) Set(max);
        _more.Arrange(new Rect(0, Math.Max(0, final.Height - 16), final.Width, 16));
        _before.Arrange(new Rect(0, 0, final.Width, 12));
        PlaceThumb(final, max);
        return final;
    }

    /// Settings: the thumb runs in a 16 px track at the right, as the WinForms list's scrollbar did.
    public bool Gutter { get; init; }

    static readonly SolidColorBrush ThumbLight = Frozen(0x85, 0x85, 0x85);

    static SolidColorBrush Frozen(byte r, byte g, byte b) { var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }

    void PlaceThumb(Size size, double max)
    {
        var look = Look.Current;
        InvalidateVisual();
        _more.Background = _before.Background = look.Foot;
        _before.Opacity = Bare ? Math.Clamp(_cur / 24, 0, 1) : 0;
        _more.Opacity = Fades ? Math.Clamp((max - _cur) / 24, 0, 1) : 0;
        if (max <= 0.5 || size.Height <= 0 || _edges != null || Bare) { _thumb.Opacity = 0; _thumb.IsHitTestVisible = false; _thumb.Arrange(new Rect(0, 0, 0, 0)); return; }
        // Settings: the thumb runs between where the native scrollbar's arrows sat (17 px from each end).
        var inset = Gutter ? 17.0 : 2.0;
        var track = Math.Max(0, size.Height - 2 * inset + 4);
        var h = Math.Max(24, track * size.Height / (size.Height + max));
        var y = inset - 2 + (track - h) * (_cur / max);
        // As the WinForms list's Windows 11 scrollbar: a 2 px line, wider under the pointer.
        _thumb.Background = look.IsDark ? look.Muted : ThumbLight;
        _thumb.Opacity = Steady && !_thumb.IsMouseOver && !_dragging ? 0.4 : 1; // beside cards, a quiet hint
        _thumb.IsHitTestVisible = true;
        var tw = _thumb.IsMouseOver || _dragging ? 4 : 2;
        _thumb.Arrange(new Rect(size.Width - 8 - tw / 2.0, y + 2, tw, Math.Max(0, h - 4)));
    }

    void Set(double y)
    {
        _cur = y;
        Shift();
        _edges?.Place(y, ActualHeight);
        PlaceThumb(RenderSize, Max);
    }

    void Shift() => _shift.Y = -Math.Round(_cur * 2) / 2;

    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        _tap = null;
        if (_edges?.Press(e.GetPosition(this).Y) is not { } to) return;
        // A heading that is held can be dragged as well: only a click on it, once it is over, goes to its beginning.
        if (_edges.OnHeld(e.GetPosition(this).Y)) { _tap = (e.GetPosition(this), to); return; }
        e.Handled = true; // not a click on the window under it
        GlideTo(Math.Clamp(to, 0, Max));
    }

    (Point At, double To)? _tap;

    protected override void OnPreviewMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonUp(e);
        if (_tap is { } t && (e.GetPosition(this) - t.At).Length < AgentsPane.Slack) GlideTo(Math.Clamp(t.To, 0, Max));
        _tap = null;
    }

    /// Scrolls the least way for this piece to be seen whole.
    bool Reveal(DependencyObject piece)
    {
        if (_edges?.Reach(piece) is not { } to) return false;
        GlideTo(Math.Clamp(to, 0, Max));
        return true;
    }

    /// As far as this, at once: something is being dragged along.
    internal void Creep(double by)
    {
        StopScroll();
        _target = Math.Clamp(_cur + by, 0, Max);
        if (_target != _cur) Set(_target);
    }

    /// After that, on a whole piece again, with this one in sight.
    internal void Rest(DependencyObject piece)
    {
        UpdateLayout();
        if (_edges == null) return;
        _edges.Place(_cur, ActualHeight);
        if (!Reveal(piece)) GlideTo(_edges.Settle(_cur, Max));
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (e.NewFocus is DependencyObject d && !Reveal(d) && _edges == null && d is LineRow row) ScrollIntoView(row.TranslatePoint(default, _content).Y, row.ActualHeight);
    }

    public void ResetScroll()
    {
        StopScroll();
        _target = 0;
        Set(0);
    }

    public void StopScroll()
    {
        if (!_gliding) return;
        _gliding = false;
        Frames.Stop(this);
    }

    /// Gliding to there.
    internal void Glide(double to) => GlideTo(Math.Clamp(to, 0, Max));

    /// Brings `y`..`y + h` (content coordinates) into view, gliding.
    public void ScrollIntoView(double y, double h)
    {
        var view = ActualHeight;
        var to = _gliding ? _target : _cur;
        if (y < to) to = y;
        else if (y + h > to + view) to = y + h - view;
        GlideTo(Math.Clamp(to, 0, Max));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (Max <= 0) return;
        var now = Motion.Now;
        var gap = now - _lastWheel;
        _lastWheel = now;
        var accel = gap > 0 && gap < 85 ? 1.28 : 1.0;
        var from = _gliding ? _target : _cur;
        var to = from - e.Delta / 120.0 * 76 * accel;
        to = Math.Clamp(to, 0, Max);
        // A wheel's notch ends on a whole piece at once; a touchpad's many small ones once it has come to rest.
        GlideTo(_edges != null && Math.Abs(e.Delta) >= 120 ? _edges.Settle(to, Max) : to);
        e.Handled = true;
    }

    void GlideTo(double to)
    {
        _target = to;
        if (Math.Abs(_target - _cur) < 0.5) return;
        if (!Motion.Enabled) { Set(_target); return; }
        if (_gliding) return;
        _gliding = true;
        _lastTick = Motion.Now;
        Frames.Run(this, Step);
    }

    bool Step(double now)
    {
        var dt = Math.Clamp((now - _lastTick) / 1000.0, 0.001, 0.05);
        _lastTick = now;
        var max = Max;
        if (_target > max) _target = max;
        var next = _cur + (_target - _cur) * (1 - Math.Exp(-dt * 24.0));
        var done = Math.Abs(_target - next) < 0.6;
        Set(done ? _target : next);
        if (!done) return true;
        if (_edges != null && now - _lastWheel < 130) return true; // more may come
        if (_edges != null && _edges.Settle(_cur, max) is var rest && Math.Abs(rest - _cur) >= 0.6) { _target = rest; return true; }
        return _gliding = false;
    }

    void ThumbDown(object sender, MouseButtonEventArgs e)
    {
        StopScroll();
        _dragging = true;
        _dragFrom = e.GetPosition(this).Y;
        _dragOffset = _cur;
        _thumb.CaptureMouse();
        e.Handled = true;
    }

    void ThumbMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var max = Max;
        var h = ActualHeight;
        var thumb = Math.Max(24, h * h / (h + max));
        var per = (h - thumb) <= 0 ? 0 : max / (h - thumb);
        _target = Math.Clamp(_dragOffset + (e.GetPosition(this).Y - _dragFrom) * per, 0, max);
        Set(_target);
    }
}
