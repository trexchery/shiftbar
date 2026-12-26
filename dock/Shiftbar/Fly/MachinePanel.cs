using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Shiftbar.Runs;

namespace Shiftbar.Fly;

/// One computer with the work on it, one piece under the other. It glides as a whole.
internal sealed class PaneGroup : Decorator
{
    public readonly TranslateTransform Shift = new();
    public readonly StackPanel Items = new();

    public PaneGroup()
    {
        RenderTransform = Shift;
        Margin = new Thickness(0, 0, 0, 8);
        Child = Items;
    }

    public void Glide(double dy) => Slide.Glide(Shift, dy);
    public void Appear() => Slide.Appear(this, Shift);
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

/// One computer: how busy it is, its name, how many windows work on it, its memory and disk; and its processor's cores, lit in the colour of the window that
/// has them at work.
internal sealed class MachineHead : PaneItem
{
    readonly CoreStrip _cores = new();
    Machine? _m;
    int _working;
    /// How many windows are at work on it.
    internal int Working => _working;

    public MachineHead() => Children.Add(_cores);

    public Machine? Machine => _m;
    internal CoreStrip Cores => _cores;
    bool Full => _m!.RamPct >= 92;
    bool Filled => _m!.DiskPct >= 96;
    /// What is running out, if anything.
    internal string? Short => _m is not { Up: true } ? null : Full ? "memory" : Filled ? "disk" : null;

    /// Where memory and disk end, counted from the right, so that they stand under each other on every computer; 0: left out.
    /// `Tight`: "RAM 47.3/64 GB" and "181.4 GB free", where "RAM 47.3 of 64 GB" and "disk 181.4 GB free" have no room.
    internal readonly record struct Places(double Disk, double Ram, bool Tight = false);

    const double Between = 13;

    /// For these computers together: a part that has no room beside a whole name is left out of all of them.
    internal static Places Lay(IEnumerable<(Machine M, int Working)> all, double width)
    {
        var up = all.Where(x => x.M.Up).ToList();
        double Widest(Func<Machine, string?> says) => up.Select(x => says(x.M) is { } s ? Ink.Width(s, 9) + Between : 0).DefaultIfEmpty(0).Max();
        double disk = Widest(m => DiskOf(m, false)), ram = Widest(m => RamOf(m, false));
        var tight = false;
        var rest = up.Select(x => 1 + (x.M.Cpu is { } c ? Ink.Figure($"{c:0}%", 15, Brushes.Black, 1).Width + 9 : 0) + Ink.Width(x.M.Name, 11.25, true) + (x.Working > 0 ? Between + Ink.Width($"{x.Working} working", 9) : 0) + Between).DefaultIfEmpty(0).Max();
        if (rest + disk + ram - Between > width) (tight, ram, disk) = (true, Widest(m => RamOf(m, true)), Widest(m => DiskOf(m, true)));
        if (rest + disk + ram - Between > width) disk = 0;
        if (rest + disk + ram - Between > width) ram = 0;
        return new(disk, ram, tight);
    }

    static string? DiskOf(Machine m, bool tight) => m.DiskTotal > 0 ? $"{(tight ? "" : "disk ")}{Free(m.DiskFree)} free" : null;
    static string? RamOf(Machine m, bool tight) => m.RamTotal > 0 ? $"RAM {Tenths(m.RamUsed)}{(tight ? "/" : " of ")}{G(m.RamTotal)} GB" : null;

    Places _places;
    /// What stands at the right, for tests.
    internal Places At => _places;

    /// `work`: the windows at work here, in the order shown, and how many cores each was given.
    public void Update(Machine m, int working, Places places, IReadOnlyList<(string Key, string Cli, int Cores)> work)
    {
        var same = _m is { } o && (o with { Cpu = m.Cpu } == m) && $"{o.Cpu:0}" == $"{m.Cpu:0}" && (_working, _places) == (working, places);
        (_m, _working, _places) = (m, working, places);
        var strip = m is { Up: true, Cores: > 0 };
        const double tall = 20, top = 31;
        _cores.Visibility = strip ? Visibility.Visible : Visibility.Collapsed;
        if (strip)
        {
            _cores.Place(Width, tall);
            SetTop(_cores, top);
            _cores.Update(m.Cores, m.Cpu ?? 0, work);
        }
        Height = strip ? top + tall + 7 : top + 3;
        if (!same) InvalidateVisual();
    }

    static string G(double bytes) => $"{bytes / (1 << 30):0}";
    static string Tenths(double bytes) => (bytes / (1 << 30)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
    static string Free(double bytes) => bytes >= 1000.0 * (1 << 30) ? (bytes / (1L << 40)).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " TB" : Tenths(bytes) + " GB";

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (_m is not { } m) return;
        var look = Look.Current;
        double ppd = Ppd, x = 1, right = ActualWidth;
        const double baseline = 21;
        if (m is { Up: true, Cpu: { } cpu })
        {
            var busy = Ink.Figure($"{cpu:0}%", 15, look.Text, ppd);
            dc.DrawText(busy, new Point(x, baseline - busy.Baseline));
            x += busy.Width + 9;
        }
        void Say(string? text, SolidColorBrush c, double end)
        {
            if (text == null) return;
            var t = Ink.Line(text, 9, false, c, ppd, Math.Max(1, end - x - 60));
            dc.DrawText(t, new Point(end - t.Width, baseline - t.Baseline));
            right = Math.Min(right, end - t.Width - Between);
        }
        if (!m.Up) Say("not reachable" + (m.Note != null ? " · " + char.ToLower(m.Note[0]) + m.Note[1..] : ""), look.Warn, right);
        else
        {
            var end = right;
            if (_places.Disk > 0 || Filled) Say(DiskOf(m, _places.Tight), Filled ? look.Warn : look.Muted, end);
            end = Math.Min(end - _places.Disk, Filled ? right : end);
            if (_places.Ram > 0 || Full) Say(RamOf(m, _places.Tight), Full ? look.Warn : look.Muted, end);
            end = Math.Min(end - _places.Ram, Full ? right : end);
            if (_working > 0) Say($"{_working} working", look.Soft, end);
        }
        var name = Ink.Line(m.Name, 11.25, true, m.Up ? look.Text : look.Muted, ppd, Math.Max(20, right - x));
        dc.DrawText(name, new Point(x, baseline - name.Baseline));
    }
}

/// A processor as its cores. As many are lit as it is busy: side by side in each window's colour those it was given, one at least
/// for each, and in grey what anything else on the computer keeps busy. They light one after the other.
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
            var to = i < owners.Count ? look.Cli(owners[i].Cli).Color : (i < _lit ? look.OtherCore : look.Core).Color;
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
        for (var i = 0; i < _cells.Length; i++) dc.DrawRoundedRectangle(Look.B(At(_cells[i], now)), null, new Rect(i * part, 0, part - Gap, _h), 3.5, 3.5);
    }

    /// Drawn in the theme's colours at the next picture.
    public void Restyle() { foreach (ref var c in _cells.AsSpan()) c.To = default; }
}
