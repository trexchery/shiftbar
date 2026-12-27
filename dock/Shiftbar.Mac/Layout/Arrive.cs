using Shiftbar.Fly;

namespace Shiftbar.Mac;

/// What comes: a part that is new, and the rows as the panel opens, one after another (Flyout.Motion.cs). Each rises into its place
/// and comes out of the ground's colour.
public static class Arrive
{
    static double Part(double x) => Math.Min(1, Math.Max(0, x));

    /// `rise`: how far below its place; `seen`: 0 to 1.
    static void Place(List<Op> ops, Piece p, double rise, double seen, Tint ground)
    {
        for (var i = Math.Max(0, p.First); i < Math.Min(p.Last, ops.Count); i++) ops[i] = ops[i].Down(rise).Pale(ground, seen);
    }

    /// The rows of the accounts alone, `ms` after the panel opened. With the agents shown it is the panel that comes, as a whole.
    public static Scene Opening(Scene scene, double ms, Look look)
    {
        var style = Motion.Cascade;
        var ops = scene.Ops.ToList();
        var row = 0;
        foreach (var p in scene.Parts.OrderBy(p => p.Y))
        {
            var at = Part((ms - style.FirstDelay - Math.Min(row, style.StaggerRows - 1) * style.Stagger) / style.ItemMs);
            if (at < 1) Place(ops, p, (1 - Motion.Enter(at)) * style.ItemRise, Motion.Fade(Part(at * 1.6)), look["back"]);
            row++;
        }
        return scene with { Ops = ops };
    }

    /// Until when, in ms, something of it is still on its way.
    public static double Takes => Motion.Cascade.SweepAt + (Motion.Cascade.StaggerRows - 1) * Motion.Cascade.Stagger + Motion.Cascade.SweepMs;

    /// How much of its reading the meters of the `row`th account show, `ms` after the panel opened.
    public static double Sweep(double ms, int row)
    {
        var s = Motion.Cascade;
        var at = Part((ms - s.SweepAt - Math.Min(row, s.StaggerRows - 1) * s.Stagger) / s.SweepMs);
        return s.SweepFrom + (1 - s.SweepFrom) * Motion.Settle(at);
    }

    /// Parts that were not there a moment ago (`born`: key: since, in seconds).
    public static Scene Born(Scene scene, IReadOnlyDictionary<string, double> born, double now, Look look)
    {
        if (born.Count == 0) return scene;
        var ops = scene.Ops.ToList();
        foreach (var p in scene.Parts)
        {
            if (!born.TryGetValue(p.Key, out var since)) continue;
            var v = Motion.Settle(Part((now - since) / (Motion.Normal / 1000)));
            if (v < 1) Place(ops, p, 9 * (1 - v), v, look["back"]);
        }
        return scene with { Ops = ops };
    }
}
