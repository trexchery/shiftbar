using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// One panel of the agents' side: a ground with its pieces on it, one under the other. It glides as a whole.
internal sealed class PaneGroup : Decorator
{
    public readonly TranslateTransform Shift = new();
    public readonly StackPanel Items = new() { Margin = new Thickness(0, 0, 0, 7) };

    public PaneGroup()
    {
        RenderTransform = Shift;
        Margin = new Thickness(0, 0, 0, 8);
        Child = Items;
    }

    public void Glide(double dy) => Slide.Glide(Shift, dy);
    public void Appear() => Slide.Appear(this, Shift);

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 2 || ActualHeight < 2) return;
        var ground = new RectangleGeometry(new Rect(0.5, 0.5, ActualWidth - 1, ActualHeight - 1), Look.Corner, Look.Corner);
        ground.Freeze();
        Look.Current.Raise(dc, ground);
    }
}

/// Moving to a new place instead of jumping there.
internal static class Slide
{
    /// From `dy` away to its place.
    public static void Glide(TranslateTransform shift, double dy)
    {
        if (Math.Abs(dy) < 0.5) return;
        if (!Motion.Enabled) { shift.Y = 0; return; }
        var t = new Tween(dy);
        t.Set(0, Motion.Normal, Motion.Settle, Motion.Now);
        shift.Y = dy;
        Frames.Run(shift, now => { shift.Y = t.Value(now); return !t.Done(now); });
    }

    const double Rise = 9;

    public static void Appear(UIElement e, TranslateTransform shift)
    {
        if (!Motion.Enabled) return;
        var t = new Tween(0);
        t.Set(1, Motion.Normal, Motion.Settle, Motion.Now);
        (e.Opacity, shift.Y) = (0, Rise);
        Frames.Run(e, now => { e.Opacity = t.Value(now); if (!Frames.IsRunning(shift)) shift.Y = Rise * (1 - e.Opacity); return !t.Done(now); });
    }
}

/// One computer: its name, how busy it is, and its processor's cores, lit in the colour of the window that has them at work. Its
/// memory and disk speak up when they run out; a click shows all three loads.
internal sealed class MachineHead : PaneItem
{
    const double Pad = 14, Figures = 40;
    readonly bool _slim;
    readonly CoreStrip _cores = new();
    Machine? _m;
    bool _open, _down;
    Tween _x;

    public MachineHead(bool slim)
    {
        _slim = slim;
        Background = Brushes.Transparent;
        Cursor = System.Windows.Input.Cursors.Hand;
        Children.Add(_cores);
    }

    public Machine? Machine => _m;
    internal CoreStrip Cores => _cores;
    internal bool Open => _open;
    /// What is running out, if anything.
    internal string? Short => _m is not { Up: true } m ? null : m.RamPct >= 92 ? "memory almost full" : m.DiskPct >= 96 ? $"{Free(m.DiskFree)} of disk left" : null;

    /// `work`: the windows at work here, in the order shown, and how many cores each was given.
    public void Update(Machine m, IReadOnlyList<(string Key, string Cli, int Cores)> work)
    {
        var same = _m is { } o && (o with { Cpu = m.Cpu } == m) && $"{o.Cpu:0}" == $"{m.Cpu:0}";
        _m = m;
        _cores.Visibility = Strip ? Visibility.Visible : Visibility.Collapsed;
        if (Strip)
        {
            _cores.Place(Width - 2 * Pad, _slim ? 8 : 10);
            SetLeft(_cores, Pad);
            SetTop(_cores, Top);
            _cores.Update(m.Cores, m.Cpu ?? 0, work);
        }
        Fit(Motion.Now);
        if (!same) InvalidateVisual();
    }

    bool Strip => _m is { Up: true, Cores: > 0 };
    double Top => _slim ? 32 : 39;
    double Closed => Strip ? Top + (_slim ? 14 : 17) : Top;

    void Fit(double now) => Height = Closed + (_m!.Up ? Figures * _x.Value(now) : 0);

    internal void Press()
    {
        _open = !_open;
        if (IsVisible && Motion.Enabled) { _x.Set(_open ? 1 : 0, Motion.Normal, Motion.Settle, Motion.Now); Frames.Run(this, now => { Fit(now); InvalidateVisual(); return !_x.Done(now); }); }
        else { _x.Snap(_open ? 1 : 0); Fit(Motion.Now); InvalidateVisual(); }
    }

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e) { _down = e.Handled = true; base.OnMouseLeftButtonDown(e); }
    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e) { e.Handled = true; base.OnMouseLeftButtonUp(e); if (_down) Press(); _down = false; }

    static string G(double bytes) => $"{bytes / (1 << 30):0}";
    static string Free(double bytes) => bytes >= 1000.0 * (1 << 30) ? $"{bytes / (1L << 40):0.0}T" : G(bytes) + "G";

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_m is not { } m) return;
        var look = Look.Current;
        double w = ActualWidth, ppd = Ppd, top = _slim ? 7 : 11;
        var name = Ink.Line(m.Name, _slim ? 10.25 : 11.25, true, m.Up ? look.Text : look.Muted, ppd, w - 230);
        dc.DrawText(name, new Point(Pad, top));
        // How it does follows its name.
        var next = Pad + name.Width + 11;
        void Say(string text, SolidColorBrush c) { var t = Ink.Line(text, 9.75, false, c, ppd, Math.Max(1, w - Pad - next)); dc.DrawText(t, new Point(next, top + name.Baseline - t.Baseline)); next += t.Width + 14; }
        if (!m.Up) { Say("not reachable" + (m.Note != null ? " · " + char.ToLower(m.Note[0]) + m.Note[1..] : ""), look.Warn); return; }
        if (m.Cpu != null) Say($"{m.Cpu:0}% busy", look.Soft);
        if (Short is { } low) Say(low, look.Warn);

        if (_x.Value(Motion.Now) is not (> 0.02 and var shown)) return;
        dc.PushOpacity(shown);
        const double gap = 20;
        double part = (w - 2 * Pad - 2 * gap) / 3, x = Pad, y = Closed + 4;
        foreach (var (kind, label, figure, pct) in new[] { (0, "CPU", m.Cpu != null ? $"{m.Cpu:0}%" : "–", m.Cpu ?? 0),
            (1, "Memory", m.RamTotal > 0 ? $"{G(m.RamUsed)} of {G(m.RamTotal)}G" : "–", m.RamPct ?? 0), (2, "Disk", m.DiskTotal > 0 ? Free(m.DiskFree) + " free" : "–", m.DiskPct ?? 0) })
        {
            var said = Ink.Line(figure, 9, true, look.Text, ppd);
            dc.DrawText(said, new Point(x, y));
            dc.DrawText(Ink.Line(label, 9, false, look.Muted, ppd), new Point(x + said.Width + 7, y));
            Bar(dc, look, x, y + 20, part, pct, kind);
            x += part + gap;
        }
        dc.Pop();
    }

    /// Green, amber from 75%, red from 90%. A busy processor is what it is for: its bar never turns red. A disk is meant to
    /// fill: amber from 85%, red at its last twentieth.
    static void Bar(DrawingContext dc, Look look, double x, double y, double width, double pct, int kind)
    {
        dc.DrawRoundedRectangle(look.Track, null, new Rect(x, y, width, 5), 2.5, 2.5);
        if (pct <= 0.5) return;
        var fill = kind != 0 && pct >= (kind == 2 ? 95 : 90) ? look.Critical : pct >= (kind switch { 0 => 90, 1 => 75, _ => 85 }) ? look.Lamp : look.Ok;
        dc.DrawRoundedRectangle(fill, null, new Rect(x, y, Math.Max(5, width * Math.Min(pct, 100) / 100), 5), 2.5, 2.5);
    }
}

/// A processor as its cores. As many are lit as the windows really keep busy, side by side in each one's colour: never more than
/// the processor's own load says, never more than they were given, and one at least for each. They light one after the other.
internal sealed class CoreStrip : Canvas
{
    const double Gap = 3;
    const int Most = 32; // of a bigger processor, each mark stands for several

    struct Cell { public string? Of; public Color From, To; public Tween T; }
    Cell[] _cells = [];
    double _w, _h, _load = -1;
    int _lit;

    public CoreStrip() => IsHitTestVisible = false;

    /// The window each core works for (null: none), for tests.
    internal IReadOnlyList<string?> Work => [.. _cells.Select(c => c.Of)];

    public void Place(double w, double h)
    {
        if ((_w, _h) == (w, h)) return;
        (Width, Height) = (_w, _h) = (w, h);
        InvalidateVisual();
    }

    public void Update(int cores, double cpu, IReadOnlyList<(string Key, string Cli, int Cores)> work)
    {
        var look = Look.Current;
        double now = Motion.Now, each = Math.Max(1, Math.Ceiling(cores / (double)Most));
        var n = (int)Math.Ceiling(cores / each);
        var first = _cells.Length != n;
        if (first) { _cells = new Cell[n]; for (var i = 0; i < n; i++) _cells[i].From = _cells[i].To = look.Core.Color; }
        // A load that wavers around one figure lights nothing on and off.
        var load = cpu / 100 * n;
        _load = first || Math.Abs(load - _load) > 4 ? load : _load + (load - _load) * 0.4;
        if (first || Math.Abs(_load - _lit) > 0.8) _lit = (int)Math.Round(_load);

        var given = work.Take(n).Select(x => (int)Math.Ceiling(x.Cores / each)).ToArray();
        var has = given.Select(_ => 1).ToArray();
        for (var left = _lit - has.Length; left > 0;)
        {
            var before = left;
            for (var i = 0; i < has.Length && left > 0; i++) if (has[i] < given[i]) { has[i]++; left--; }
            if (left == before) break;
        }
        var owners = has.SelectMany((k, i) => Enumerable.Repeat(work[i], k)).Take(n).ToList();
        bool moving = false, changed = false;
        for (int i = 0, fresh = 0; i < n; i++)
        {
            ref var c = ref _cells[i];
            c.Of = i < owners.Count ? owners[i].Key : null;
            var to = i < owners.Count ? look.Cli(owners[i].Cli).Color : look.Core.Color;
            if (to == c.To) continue;
            changed = true;
            (c.From, c.To, c.T) = (At(c, now), to, new Tween(0));
            if (first || !IsVisible || !Motion.Enabled) c.T.Snap(1);
            else moving |= c.T.Set(1, 400, Motion.Settle, now, delay: (c.Of != null ? fresh++ : 0) * 45);
        }
        if (moving) Frames.Run(this, t => { InvalidateVisual(); return _cells.Any(c => !c.T.Done(t)); });
        if (changed) InvalidateVisual();
    }

    static Color At(Cell c, double now) => Look.Lerp(c.From, c.To, c.T.Value(now));

    protected override void OnRender(DrawingContext dc)
    {
        if (_cells.Length == 0) return;
        double now = Motion.Now, part = (_w + Gap) / _cells.Length;
        for (var i = 0; i < _cells.Length; i++) dc.DrawRoundedRectangle(Look.B(At(_cells[i], now)), null, new Rect(i * part, 0, part - Gap, _h), 2.5, 2.5);
    }

    /// Drawn in the theme's colours at the next picture.
    public void Restyle() { foreach (ref var c in _cells.AsSpan()) c.To = default; }
}
