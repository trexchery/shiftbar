using Shiftbar.Fly;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// Over the list: the light along the foot of a bar whose project is on its way, and the workers that fly to their cores and back.
/// Layers with animations of the system's own: the app draws nothing while they move.
internal sealed class Sky : View
{
    /// How long a worker flies, and how long after the one before it sets out.
    public const double Flight = Measures.Flight / 1000, Apart = Measures.Apart / 1000;
    readonly Dictionary<string, (Leg Leg, Tint Tint, nint Layer)> _streams = [];

    public Sky() => Do(Id, "setWantsLayer:", true);
    nint Layer => Do(Id, "layer");
    protected override bool? Takes(Point at) => false;

    public void Clear()
    {
        foreach (var layer in NS.Each(Do(Do(Layer, "sublayers"), "copy")).ToList()) Do(layer, "removeFromSuperlayer");
        _streams.Clear();
    }

    /// The light runs to the right on the way there, to the left on the way back; `tint(cli)`: the colour.
    public void Flow(IReadOnlyDictionary<string, Trip> trips, Func<string?, Tint> tint)
    {
        if (_streams.Count == 0 && trips.Count == 0) return;
        var want = trips.Where(t => t.Value is { Leg: Leg.Going or Leg.Returning, Bar: not null }).ToList();
        foreach (var (key, s) in _streams.ToList())
            if (!want.Any(t => t.Key == key && t.Value.Leg == s.Leg && tint(t.Value.Cli) == s.Tint))
            {
                Do(s.Layer, "removeFromSuperlayer");
                _streams.Remove(key);
            }
        if (want.Count == 0) return;
        Do(Class("CATransaction"), "begin");
        Do(Class("CATransaction"), "setDisableActions:", true);
        foreach (var (key, t) in want)
        {
            var b = t.Bar!.Value;
            if (!_streams.TryGetValue(key, out var s)) _streams[key] = s = (t.Leg!.Value, tint(t.Cli), Stream(b.W - Panel.Slab, tint(t.Cli), t.Leg == Leg.Returning));
            Do(s.Layer, "setFrame:", new Rect(b.X + Panel.Slab, b.Y + b.H - Room, b.W - Panel.Slab, Room));
        }
        Do(Class("CATransaction"), "commit");
    }

    nint Stream(double w, Tint tint, bool back)
    {
        const double step = Measures.Step, length = Measures.Streak;
        // Cut to the bar's round corner, and coming out of nothing at the slab.
        var clip = Do(Class("CALayer"), "layer");
        Do(clip, "setMasksToBounds:", true);
        Do(clip, "setCornerRadius:", Measures.Corner);
        var fade = Do(Class("CAGradientLayer"), "layer");
        Do(fade, "setColors:", NS.List(NS.CG(new(0), 0), NS.CG(new(0))));
        Do(fade, "setStartPoint:", new Point(0, 0.5));
        Do(fade, "setEndPoint:", new Point(Math.Min(1, 60 / Math.Max(1, w)), 0.5));
        Do(fade, "setFrame:", new Rect(0, 0, w, Room));
        Do(clip, "setMask:", fade);
        var run = Do(Class("CAReplicatorLayer"), "layer");
        Do(run, "setInstanceCount:", (nint)Math.Floor(w / step) + 3);
        Do(run, "setValue:forKeyPath:", NS.Num(step), NS.Str("instanceTransform.translation.x"));
        var streak = Do(Class("CAGradientLayer"), "layer");
        nint none = NS.CG(tint, 0), most = NS.CG(tint, 0.85);
        Do(streak, "setColors:", back ? NS.List(most, none) : NS.List(none, most));
        Do(streak, "setStartPoint:", new Point(0, 0.5));
        Do(streak, "setEndPoint:", new Point(1, 0.5));
        Do(streak, "setFrame:", new Rect(-step, Room - Measures.Thin, length, Measures.Thin));
        Do(streak, "setCornerRadius:", 2.0);
        Do(run, "addSublayer:", streak);
        Do(clip, "addSublayer:", run);
        var move = Do(Class("CABasicAnimation"), "animationWithKeyPath:", NS.Str("position.x"));
        Do(move, "setFromValue:", NS.Num(back ? step : 0));
        Do(move, "setToValue:", NS.Num(back ? 0 : step));
        Do(move, "setDuration:", Measures.StepMs / 1000);
        Do(move, "setRepeatCount:", float.PositiveInfinity);
        if (!NS.Still) Do(run, "addAnimation:forKey:", move, NS.Str("run"));
        Do(Layer, "addSublayer:", clip);
        return clip;
    }

    /// How tall the stream's layer is: its streaks at the foot, and above them what keeps the corners' curve.
    const double Room = 44;

    static nint Many(params double[] all) => NS.List([.. all.Select(NS.Num)]);
    static nint Path(string key, nint values)
    {
        var a = Do(Class("CAKeyframeAnimation"), "animationWithKeyPath:", NS.Str(key));
        Do(a, "setValues:", values);
        return a;
    }

    /// One small square for each worker: up the gap between the bars' times and names, round the corner and along to its core, whose
    /// shape it takes there.
    public void Fly(Box bar, IReadOnlyList<Box> cores, Tint tint, bool back)
    {
        (double X, double Y) start = (bar.X + Panel.Slab + 7, bar.Y + bar.H / 2);
        var now = NS.Uptime;
        nint value = Class("NSValue");
        for (var i = 0; i < cores.Count; i++)
        {
            var c = cores[i];
            (double X, double Y) end = (c.X + c.W / 2, c.Y + c.H / 2);
            double up = Math.Abs(end.Y - start.Y), along = Math.Abs(end.X - start.X);
            var turn = Math.Max(0.75, up / Math.Max(1, up + along)); // where the bars end and the cores begin
            // Its trail is itself a moment ago, fainter each time.
            for (var k = back ? 1 : 2; k >= 0; k--)
            {
                var strong = k == 0 ? 1 : 0.4 - k * 0.12;
                var layer = Do(Class("CALayer"), "layer");
                Do(layer, "setBackgroundColor:", NS.CG(tint));
                Do(layer, "setCornerRadius:", 3.0);
                Do(layer, "setOpacity:", 0f);
                // Coming home is the way out, played from its end.
                var way = Moves.Way(start, end).Select(p => Do(value, "valueWithPoint:", new Point(p.X, p.Y))).ToList();
                nint small = Do(value, "valueWithSize:", new Size(9, 9)), whole = Do(value, "valueWithSize:", new Size(c.W, c.H));
                if (back) way.Reverse();
                var position = Path("position", NS.List([.. way]));
                Do(position, "setCalculationMode:", NS.Str("paced"));
                var size = Path("bounds.size", back ? NS.List(whole, small, small) : NS.List(small, small, whole));
                Do(size, "setKeyTimes:", back ? Many(0, 1 - turn, 1) : Many(0, turn, 1));
                var seen = Path("opacity", back ? Many(strong, strong, 0) : Many(0, strong, strong));
                Do(seen, "setKeyTimes:", back ? Many(0, 0.88, 1) : Many(0, 0.12, 1));
                var flight = Do(Class("CAAnimationGroup"), "animation");
                Do(flight, "setAnimations:", NS.List(position, size, seen));
                Do(flight, "setDuration:", Flight);
                Do(flight, "setBeginTime:", now + i * Apart + k * Measures.Echo / 1000);
                Do(flight, "setTimingFunction:", Do(Class("CAMediaTimingFunction"), "functionWithControlPoints::::", 0.45f, 0.05f, 0.25f, 1f));
                Do(Layer, "addSublayer:", layer);
                Do(layer, "addAnimation:forKey:", flight, NS.Str("flight"));
                _ = new NS.Timer(i * Apart + k * Measures.Echo / 1000 + Flight + 0.05, false, () => Do(layer, "removeFromSuperlayer"));
            }
        }
    }
}
