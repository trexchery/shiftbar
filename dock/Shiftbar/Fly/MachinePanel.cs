using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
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

/// One computer: its name, its three loads, and its processor's cores, each lit in the colour of the window that has it at work.
internal sealed class MachineHead : PaneItem
{
    readonly bool _slim;
    Machine? _m;
    readonly Tween[] _bars = new Tween[3];
    readonly CoreStrip _cores = new();

    public MachineHead(bool slim)
    {
        _slim = slim;
        Children.Add(_cores);
    }

    public Machine? Machine => _m;
    internal CoreStrip Cores => _cores;
    public bool Live { set => _cores.Live = value; }

    const double Pad = 14;

    /// `work`: what runs here, in the order shown: whose it is, and how many cores it was given.
    public void Update(Machine m, IReadOnlyList<(string Run, string Cli, int Cores)> work)
    {
        var now = Motion.Now;
        var first = _m == null;
        var moved = false;
        var next = new[] { m.Cpu ?? 0, m.RamPct ?? 0, m.DiskPct ?? 0 };
        for (var i = 0; i < 3; i++)
            if (first || !IsVisible || !Motion.Enabled) _bars[i].Snap(next[i]);
            else moved |= _bars[i].Set(next[i], 600, Motion.Settle, now);
        var same = !first && _m! with { Cpu = m.Cpu } == m && $"{_m.Cpu:0}" == $"{m.Cpu:0}";
        _m = m;
        var strip = m.Up && m.Cores > 0;
        _cores.Visibility = strip ? Visibility.Visible : Visibility.Collapsed;
        var top = _slim ? 30.0 : 45;
        Height = strip ? top + (_slim ? 10 : 16) + (_slim ? 4 : 6) : top - 4;
        if (strip)
        {
            _cores.Place(Width - 2 * Pad, _slim ? 10 : 16);
            SetLeft(_cores, Pad);
            SetTop(_cores, top);
            _cores.Update(m.Cores, m.Cpu ?? 0, work);
        }
        if (moved) Frames.Run(_bars, t => { InvalidateVisual(); return !_bars[0].Done(t) || !_bars[1].Done(t) || !_bars[2].Done(t); });
        if (!same) InvalidateVisual();
    }

    static string G(double bytes) => $"{bytes / (1 << 30):0}";
    static string Free(double bytes) => bytes >= 1000.0 * (1 << 30) ? $"{bytes / (1L << 40):0.0}T" : G(bytes) + "G";

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_m is not { } m) return;
        var look = Look.Current;
        double w = ActualWidth, now = Motion.Now, ppd = Ppd;
        double gap = 14, top = _slim ? 7 : 11, x = w - Pad - 2 * gap - (_slim ? 52 + 80 + 82 : 3 * 82);
        var name = Ink.Line(m.Name, _slim ? 9.25 : 10.5, true, m.Up ? look.Text : look.Muted, ppd, x - Pad - 10);
        dc.DrawText(name, new Point(Pad, top));
        if (!m.Up)
        {
            var off = Ink.Line("not reachable" + (m.Note != null ? " · " + char.ToLower(m.Note[0]) + m.Note[1..] : ""), 8, false, look.Warn, ppd);
            dc.DrawText(off, new Point(w - Pad - off.Width, top + name.Baseline - off.Baseline));
            return;
        }
        (string, string)[] figures = [("CPU", m.Cpu != null ? $"{_bars[0].Value(now):0}%" : "–"), // the figure moves with its bar
            ("RAM", m.RamTotal > 0 ? $"{G(m.RamUsed)} of {G(m.RamTotal)}G" : "–"), ("Disk", m.DiskTotal > 0 ? Free(m.DiskFree) + " free" : "–")];
        for (var i = 0; i < 3; i++)
        {
            var part = !_slim || i == 2 ? 82.0 : i == 0 ? 52 : 80;
            var figure = Ink.Line(figures[i].Item2, 8, true, look.Text, ppd);
            var y = top + name.Baseline - figure.Baseline - (_slim ? 0 : 2);
            dc.DrawText(Ink.Line(figures[i].Item1, 8, false, look.Muted, ppd), new Point(x, y));
            dc.DrawText(figure, new Point(x + part - figure.Width, y));
            if (!_slim) Bar(dc, look, x, 30, part, _bars[i].Value(now), i);
            x += part + gap;
        }
    }

    /// Green, amber from 75%, red from 90%. A busy processor is what it is for: its bar never turns red. A disk is meant to
    /// fill: amber from 85%, red at its last twentieth.
    static void Bar(DrawingContext dc, Look look, double x, double y, double width, double pct, int kind)
    {
        dc.DrawRoundedRectangle(look.Track, null, new Rect(x, y, width, 4), 2, 2);
        if (pct <= 0.5) return;
        var fill = kind != 0 && pct >= (kind == 2 ? 95 : 90) ? look.Critical : pct >= (kind switch { 0 => 90, 1 => 75, _ => 85 }) ? look.Lamp : look.Ok;
        dc.DrawRoundedRectangle(fill, null, new Rect(x, y, Math.Max(4, width * Math.Min(pct, 100) / 100), 4), 2, 2);
    }
}

/// A processor as its cores. A run takes as many as it was given and lights them one after the other in its window's colour;
/// they go out when it ends. As many shine as the processor is really busy with: a core given but not used stays dim.
internal sealed class CoreStrip : Canvas
{
    const double Gap = 3;
    const int Most = 32; // of a bigger processor, each mark stands for several

    struct Cell { public string? Run; public bool Busy; public Color From, To; public Tween T; }
    Cell[] _cells = [];
    readonly Shine _shine = new();
    double _w, _h;
    bool _live;

    public CoreStrip() { IsHitTestVisible = false; Children.Add(_shine); }

    /// The run each core was given to (null: none), and whether it is at work, for tests.
    internal IReadOnlyList<(string? Run, bool Busy)> Work => [.. _cells.Select(c => (c.Run, c.Busy))];

    public bool Live { get => _live; set { if (_live == value) return; _live = value; Light(); } }

    public void Place(double w, double h)
    {
        if ((_w, _h) == (w, h)) return;
        (Width, Height) = (_w, _h) = (w, h);
        InvalidateVisual();
    }

    double Part => _cells.Length == 0 ? 0 : (_w + Gap) / _cells.Length;

    public void Update(int cores, double cpu, IReadOnlyList<(string Run, string Cli, int Cores)> work)
    {
        var look = Look.Current;
        double now = Motion.Now, each = Math.Max(1, Math.Ceiling(cores / (double)Most));
        var n = (int)Math.Ceiling(cores / each);
        var first = _cells.Length != n;
        if (first) { _cells = new Cell[n]; for (var i = 0; i < n; i++) _cells[i].From = _cells[i].To = look.Core.Color; }
        var before = _cells.Select(c => (c.Run, c.To)).ToArray();
        var wants = work.ToDictionary(x => x.Run, x => (x.Cli, Left: (int)Math.Ceiling(x.Cores / each)));
        // A core that has work keeps it; what is not at work any more is free.
        for (var i = 0; i < n; i++)
            if (_cells[i].Run is { } r && wants.TryGetValue(r, out var x) && x.Left > 0) wants[r] = (x.Cli, x.Left - 1);
            else _cells[i].Run = null;
        var lit = new List<int>();
        void Give(string run)
        {
            var free = Array.FindIndex(_cells, c => c.Run == null);
            if (free < 0)
            {
                // None left: a run without any takes one from the run with the most.
                if (_cells.Any(c => c.Run == run)) return;
                var most = _cells.GroupBy(c => c.Run).MaxBy(g => g.Count())!;
                if (most.Count() < 2) return;
                free = Array.FindLastIndex(_cells, c => c.Run == most.Key);
            }
            _cells[free].Run = run;
            lit.Add(free);
        }
        // One for each before anyone's second; and those of one run side by side.
        var share = work.ToDictionary(x => x.Run, x => Math.Min(1, wants[x.Run].Left));
        var spare = _cells.Count(c => c.Run == null) - share.Values.Sum();
        foreach (var x in work)
        {
            var more = Math.Clamp(spare, 0, wants[x.Run].Left - share[x.Run]);
            spare -= more;
            for (var i = share[x.Run] + more; i > 0; i--) Give(x.Run);
        }
        // The load goes round the runs, one core each at a time, so that each shows it is at work.
        var load = (int)Math.Ceiling(cpu / 100 * n - 0.01);
        for (var i = 0; i < n; i++) _cells[i].Busy = false;
        var turns = work.Select(x => Enumerable.Range(0, n).Where(i => _cells[i].Run == x.Run).ToList()).ToList();
        for (var round = 0; round < n; round++)
            foreach (var t in turns)
                if (round < t.Count && (load-- > 0 || round == 0)) _cells[t[round]].Busy = true;
        var cli = work.ToDictionary(x => x.Run, x => x.Cli);
        var moving = false;
        for (var i = 0; i < n; i++)
        {
            ref var c = ref _cells[i];
            var to = c.Run is { } r ? Look.Lerp(look.Core.Color, look.Cli(cli[r]).Color, c.Busy ? 1 : 0.42) : look.Core.Color;
            if (to == before[i].To) continue;
            c.From = At(c, now);
            c.To = to;
            c.T = new Tween(0);
            if (first || !IsVisible || !Motion.Enabled) c.T.Snap(1);
            else moving |= c.T.Set(1, 400, Motion.Settle, now, delay: Math.Max(0, lit.IndexOf(i)) * 45);
        }
        if (moving) Frames.Run(this, t => { InvalidateVisual(); return _cells.Any(c => !c.T.Done(t)); });
        InvalidateVisual();
        Light();
    }

    static Color At(Cell c, double now) => Look.Lerp(c.From, c.To, c.T.Value(now));

    /// A soft light runs over the cores at work.
    void Light()
    {
        var at = Enumerable.Range(0, _cells.Length).Where(i => _cells[i].Busy).ToList();
        if (!_live || at.Count == 0) { _shine.Show(null, 0); return; }
        var g = new GeometryGroup();
        foreach (var i in at) g.Children.Add(new RectangleGeometry(Spot(i), Round, Round));
        g.Freeze();
        _shine.Show(g, _w);
        (_shine.Width, _shine.Height) = (_w, _h);
    }

    double Round => _h > 12 ? 3 : 2.5;
    Rect Spot(int i) => new(i * Part, 0, Part - Gap, _h);

    protected override void OnRender(DrawingContext dc)
    {
        var now = Motion.Now;
        for (var i = 0; i < _cells.Length; i++) dc.DrawRoundedRectangle(Look.B(At(_cells[i], now)), null, Spot(i), Round, Round);
    }

    /// Redrawn in the theme's colours.
    public void Restyle() { foreach (ref var c in _cells.AsSpan()) (c.Run, c.To) = (null, default); }

    sealed class Shine : Canvas
    {
        const double Beam = 110;
        readonly TranslateTransform _at = new(-Beam, 0);
        readonly System.Windows.Shapes.Rectangle _beam;
        double _span;

        public Shine()
        {
            var g = new LinearGradientBrush(new GradientStopCollection { new(Color.FromArgb(0, 255, 255, 255), 0), new(Color.FromArgb(0x4C, 255, 255, 255), 0.5), new(Color.FromArgb(0, 255, 255, 255), 1) }, 0);
            g.Freeze();
            _beam = new() { Width = Beam, Height = 20, Fill = g, RenderTransform = _at };
            Children.Add(_beam);
            Visibility = Visibility.Collapsed;
        }

        public void Show(Geometry? where, double span)
        {
            Visibility = where != null ? Visibility.Visible : Visibility.Collapsed;
            Clip = where;
            if (where == null) span = 0;
            if (_span == span) return;
            _span = span;
            if (span <= 0) { _at.BeginAnimation(TranslateTransform.XProperty, null); return; }
            var a = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, Duration = TimeSpan.FromSeconds(4.5) };
            a.KeyFrames.Add(new DiscreteDoubleKeyFrame(-Beam, KeyTime.FromPercent(0)));
            a.KeyFrames.Add(new EasingDoubleKeyFrame(span, KeyTime.FromPercent(0.55), new SineEase { EasingMode = EasingMode.EaseInOut }));
            Timeline.SetDesiredFrameRate(a, LiveLight.Calm);
            _at.BeginAnimation(TranslateTransform.XProperty, a);
        }
    }
}
