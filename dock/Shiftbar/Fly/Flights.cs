using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Shiftbar.Fly;

/// The workers of a run on another computer, on their way: one small square for each, from the window's bar to the core it will
/// work on, which lights as it lands; and back again when the work is done. They rise in the gap that every bar has between its time
/// and its name, and spread along the cores: no word is ever covered. It lies over the pane and takes no room; nothing of
/// it is there while nothing flies.
internal sealed class Flights : FrameworkElement
{
    public const double Ms = Measures.Flight, Apart = Measures.Apart;
    const double Small = 9;

    /// `Bar`: where on the pane the window's slab is, `Core`: where the core is and how big; both asked anew in every frame, for
    /// they may be moving themselves.
    sealed record Flight(Func<Point> Bar, Func<Rect> Core, SolidColorBrush Colour, double From, bool Back);
    readonly List<Flight> _flights = [];
    static readonly Func<double, double> Ease = Motion.Bezier(0.45, 0.05, 0.25, 1);

    public Flights() => IsHitTestVisible = false;

    protected override Size MeasureOverride(Size s) => default;

    internal int Count => _flights.Count;

    public void Launch(Func<Point> bar, Func<int, Rect> core, IReadOnlyList<int> cores, SolidColorBrush colour, bool back)
    {
        var now = Motion.Now;
        for (var i = 0; i < cores.Count; i++)
        {
            var at = cores[i];
            _flights.Add(new(bar, () => core(at), colour, now + i * Apart, back));
        }
        Frames.Run(this, t =>
        {
            _flights.RemoveAll(f => t >= f.From + Ms);
            InvalidateVisual();
            return _flights.Count > 0;
        });
    }

    public void Clear() { _flights.Clear(); Frames.Stop(this); InvalidateVisual(); }

    protected override void OnRender(DrawingContext dc)
    {
        var now = Motion.Now;
        foreach (var f in _flights)
        {
            if (now < f.From || now >= f.From + Ms) continue;
            var (bar, core) = (f.Bar(), f.Core());
            // Its trail is itself a moment ago, fainter each time.
            for (var k = f.Back ? 1 : 2; k >= 0; k--)
            {
                var p = (now - f.From - k * 17) / Ms;
                if (p <= 0) continue;
                Draw(dc, f, bar, core, f.Back ? 1 - Ease(p) : Ease(p), k == 0 ? 1 : 0.4 - k * 0.12);
            }
        }
    }

    /// `e`: 0 at the bar, 1 on the core. Straight up, round the corner, and along to its core, whose shape it takes there.
    static void Draw(DrawingContext dc, Flight f, Point bar, Rect core, double e, double strength)
    {
        const double round = 12;
        double tx = core.X + core.Width / 2, ty = core.Y + core.Height / 2, up = Math.Abs(ty - bar.Y), along = Math.Abs(tx - bar.X), gone = e * (up + along);
        // How far past the corner it is; near it, the two ways blend into a bend.
        var past = gone - up;
        var turn = Math.Min(round, Math.Min(up, along));
        double over = turn > 0 && Math.Abs(past) < turn ? (past + turn) * (past + turn) / (4 * turn) : Math.Max(0, past), left = over - past;
        double x = bar.X + Math.Sign(tx - bar.X) * over, y = ty + Math.Sign(bar.Y - ty) * left;
        // Small until it is nearly there, and always among the bars: one is told from the next.
        double grown = Math.Min(Math.Clamp((e - 0.75) / 0.25, 0, 1), Math.Clamp(past / Math.Max(1, Math.Min(along, 40)), 0, 1)), w = Small + (core.Width - Small) * grown, h = Small + (core.Height - Small) * grown;
        dc.DrawRoundedRectangle(Look.Fade(f.Colour, strength * Math.Min(1, e * 8)), null, new Rect(x - w / 2, y - h / 2, w, h), 3, 3);
    }
}

/// Along a bar's foot, while its project goes to another computer: streaks of light that run to the right, and to the left when the
/// results come back. Drawn once; the graphics card alone moves it.
internal sealed class Stream : FrameworkElement
{
    const double Step = Measures.Step, Long = Measures.Streak, Tall = Measures.Thin;
    readonly TranslateTransform _shift = new();
    readonly DrawingVisual _pieces = new();
    (double W, Color C, bool Back)? _is;

    public Stream()
    {
        IsHitTestVisible = false;
        _pieces.Transform = _shift;
        AddVisualChild(_pieces);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _pieces;

    /// `on` false: it stands still, and costs nothing.
    public void Show(double width, SolidColorBrush colour, bool back, bool on)
    {
        if (_is != (width, colour.Color, back))
        {
            _is = (width, colour.Color, back);
            (Width, Height) = (width, Tall);
            // Cut to the bar's round corner, and coming out of nothing at the slab.
            var fade = new LinearGradientBrush(Look.WithAlpha(Colors.Black, 0), Colors.Black, 0) { MappingMode = BrushMappingMode.Absolute, StartPoint = new(0, 0), EndPoint = new(60, 0) };
            fade.Freeze();
            OpacityMask = fade;
            Clip = new RectangleGeometry(new Rect(0, -40, width, 40 + Tall), Bar.Corner, Bar.Corner);
            using var dc = _pieces.RenderOpen();
            // Each a streak of light: bright in front, gone behind.
            var c = Look.WithAlpha(colour.Color, 0.85);
            var streak = new LinearGradientBrush(back ? c : Look.WithAlpha(colour.Color, 0), back ? Look.WithAlpha(colour.Color, 0) : c, 0);
            streak.Freeze();
            for (var x = -Step; x < width + Step; x += Step) dc.DrawRoundedRectangle(streak, null, new Rect(x, 0, Long, Tall), 2, 2);
        }
        if (!on || !Motion.Enabled) { _shift.BeginAnimation(TranslateTransform.XProperty, null); _runs = null; return; }
        if (_runs == back) return;
        _runs = back;
        var a = new DoubleAnimation(back ? Step : 0, back ? 0 : Step, TimeSpan.FromMilliseconds(Measures.StepMs)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(a, 60);
        _shift.BeginAnimation(TranslateTransform.XProperty, a);
    }

    bool? _runs;
    internal bool Runs => _runs != null;
}
