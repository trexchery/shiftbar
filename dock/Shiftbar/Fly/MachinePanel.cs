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
        t.Set(0, Math.Min(520, Motion.Normal + Math.Abs(dy) * 0.45), Motion.Settle, Motion.Now); // a long way takes a little longer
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

    public override bool Heads => true;
    /// Its cores.
    public override double EdgeY => _cores.Visibility == Visibility.Visible ? 38 : 12;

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
    public void Update(Machine m, int working, Places places, IReadOnlyList<CoreStrip.Work> work)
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

    /// Its name, processor, memory and disk, whatever there is room to draw.
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Told(this)
    {
        Type = System.Windows.Automation.Peers.AutomationControlType.Text,
        Heading = System.Windows.Automation.AutomationHeadingLevel.Level2,
        Says = () => _m is not { } m ? ""
            : !m.Up ? Spoken.Join(m.Name, "not reachable", m.Note)
            : Spoken.Join(m.Name, m.Cpu is { } c ? $"processor {c:0}%" : "", _working > 0 ? $"{_working} working" : "",
                RamOf(m, false), Full ? "memory nearly full" : "", DiskOf(m, false), Filled ? "disk nearly full" : ""),
    };

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); // all of it can be taken hold of
        Paint(dc);
    }

    /// With its cores: as it looks in the hand.
    internal void PaintWhole(DrawingContext dc)
    {
        Paint(dc);
        if (_cores.Visibility != Visibility.Visible) return;
        dc.PushTransform(new TranslateTransform(0, GetTop(_cores)));
        _cores.Paint(dc);
        dc.Pop();
    }

    void Paint(DrawingContext dc)
    {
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
/// for each, and in grey what anything else on the computer keeps busy.
internal sealed class CoreStrip : Canvas
{
    const double Gap = 3;
    const int Most = 32; // of a bigger processor, each mark stands for several

    /// What one window has here: `Held`: its cores are kept for it, but nothing runs on them yet; `Full`: all it was given are at
    /// work, whatever the processor's load says; `Lands`: they light as its workers come flying in.
    internal readonly record struct Work(string Key, string Cli, int Cores, bool Held = false, bool Full = false, bool Lands = false);

    struct Cell { public string? Of; public Color From, To, Until; public Tween T; public double At; }
    Cell[] _cells = [];
    double _w, _h;
    int _lit;
    internal int Lit => _lit;

    public CoreStrip() => IsHitTestVisible = false;

    /// The window each core works for (null: none), for tests.
    internal IReadOnlyList<string?> Owners => [.. _cells.Select(c => c.Of)];

    /// The cores a window has; those it had until the last change; and where one of them is.
    internal IReadOnlyList<int> Of(string key) => [.. Enumerable.Range(0, _cells.Length).Where(i => _cells[i].Of == key)];
    internal IReadOnlyList<int> Left(string key) => [.. Enumerable.Range(0, Math.Min(_cells.Length, _before.Length)).Where(i => _before[i] == key)];
    internal Rect Place(int i) => _cells.Length == 0 ? default : new(i * (_w + Gap) / _cells.Length, 0, (_w + Gap) / _cells.Length - Gap, _h);
    string?[] _before = [];

    public void Place(double w, double h)
    {
        if ((_w, _h) == (w, h)) return;
        (Width, Height) = (_w, _h) = (w, h);
        InvalidateVisual();
    }

    public void Update(int cores, double cpu, IReadOnlyList<Work> work)
    {
        var look = Look.Current;
        double now = Motion.Now, each = Math.Max(1, Math.Ceiling(cores / (double)Most));
        var n = (int)Math.Ceiling(cores / each);
        var first = _cells.Length != n;
        if (first) { _cells = new Cell[n]; for (var i = 0; i < n; i++) _cells[i].From = _cells[i].To = look.Core.Color; }
        // In step with the figure over them; only one that wavers between two lights nothing on and off.
        var load = cpu / 100 * n;
        if (first || Math.Abs(load - _lit) > 0.6) _lit = (int)Math.Round(load);

        var given = work.Take(n).Select(x => (int)Math.Ceiling(x.Cores / each)).ToArray();
        bool Whole(int i) => work[i].Held || work[i].Full;
        var has = given.Select((g, i) => Whole(i) ? g : 1).ToArray();
        for (var left = _lit - has.Where((_, i) => !work[i].Held).Sum(); left > 0;)
        {
            var before = left;
            for (var i = 0; i < has.Length && left > 0; i++) if (has[i] < given[i]) { has[i]++; left--; }
            if (left == before) break;
        }
        var owners = has.SelectMany((k, i) => Enumerable.Repeat(work[i], k)).Take(n).ToList();
        bool moving = false, changed = false;
        _before = [.. _cells.Select(c => c.Of)];
        var landed = new Dictionary<string, int>();
        for (var i = 0; i < n; i++)
        {
            ref var c = ref _cells[i];
            c.Of = i < owners.Count ? owners[i].Key : null;
            var to = i < owners.Count ? owners[i].Held ? Look.Lerp(look.Core.Color, look.Cli(owners[i].Cli).Color, 0.3) : look.Cli(owners[i].Cli).Color : (i < _lit ? look.OtherCore : look.Core).Color;
            var lands = -1;
            if (i < owners.Count && owners[i].Lands) landed[owners[i].Key] = (lands = landed.GetValueOrDefault(owners[i].Key)) + 1;
            if (to == c.To) continue;
            changed = true;
            var before = c;
            (c.From, c.To, c.T, c.At) = (At(c, now), to, new Tween(0), 0);
            if (first || !IsVisible || !Motion.Enabled) c.T.Snap(1);
            // The worker is there: a flash, that settles into its colour.
            else if (lands >= 0) { c.From = Look.Lerp(to, Colors.White, 0.35); c.Until = At(before, now); c.At = now + Flights.Ms + lands * Flights.Apart; moving |= c.T.Set(1, 300, Motion.Settle, now, delay: Flights.Ms + lands * Flights.Apart); }
            else moving |= c.T.Set(1, 180, Motion.Settle, now);
        }
        if (moving) Frames.Run(this, t => { InvalidateVisual(); return _cells.Any(c => !c.T.Done(t)); });
        if (changed) InvalidateVisual();
    }

    static Color At(Cell c, double now) => now < c.At ? c.Until : Look.Lerp(c.From, c.To, c.T.Value(now));

    protected override void OnRender(DrawingContext dc) => Paint(dc);

    internal void Paint(DrawingContext dc)
    {
        if (_cells.Length == 0) return;
        double now = Motion.Now, part = (_w + Gap) / _cells.Length;
        for (var i = 0; i < _cells.Length; i++) dc.DrawRoundedRectangle(Look.B(At(_cells[i], now)), null, new Rect(i * part, 0, part - Gap, _h), 3.5, 3.5);
    }

    /// Drawn in the theme's colours at the next picture.
    public void Restyle() { foreach (ref var c in _cells.AsSpan()) c.To = default; }
}
