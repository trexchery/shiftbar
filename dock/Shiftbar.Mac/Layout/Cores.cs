using Shiftbar.Fly;

namespace Shiftbar.Mac;

/// The cores' colours on their way (CoreStrip in MachinePanel.cs): a change takes its time, and a core lights as its worker lands.
public sealed class CoreFades
{
    const double Takes = 0.18, Flash = 0.3;
    readonly record struct Cell(Tint From, Tint To, double Since);
    readonly Dictionary<(string Machine, int Core), Cell> _cells = [];
    readonly Dictionary<string, int> _lit = [];
    /// When the workers of a line set out, by the steady clock.
    public Dictionary<string, double> Launched { get; } = [];
    double _until;

    public bool Moving(double now) => now < _until;
    public void Clear() { _cells.Clear(); _lit.Clear(); Launched.Clear(); _until = 0; }

    /// How many are lit, in step with the figure over them; only a load that wavers between two lights nothing on and off.
    public int Lit(string machine, double load)
    {
        if (!_lit.TryGetValue(machine, out var lit) || Math.Abs(load - lit) > 0.6) _lit[machine] = lit = (int)Math.Round(load);
        return lit;
    }

    static double Over(double x) => Math.Min(1, Math.Max(0, x));

    /// The colour now of a core that is to be `to`.
    public Tint Of(string machine, int core, Tint to, double now)
    {
        var key = (machine, core);
        if (!_cells.TryGetValue(key, out var c)) c = new(to, to, now - 9);
        else if (c.To != to) c = new(At(c, now), to, now);
        _cells[key] = c;
        if (now < c.Since + Takes) _until = Math.Max(_until, c.Since + Takes);
        return At(c, now);
    }

    static Tint At(Cell c, double now) => c.To.Mix(c.From, Motion.Settle(Over((now - c.Since) / Takes)));

    /// The `k`th core of a line whose workers set out: `waits` until that one lands, then a flash that settles into `to`. Null:
    /// none are on their way.
    public Tint? Landing(string line, int k, Tint waits, Tint to, double now)
    {
        if (!Launched.TryGetValue(line, out var at)) return null;
        var lands = at + (Measures.Flight + k * Measures.Apart) / 1000;
        _until = Math.Max(_until, lands + Flash);
        if (now < lands) return waits;
        return now >= lands + Flash ? null : new Tint(0xFFFFFF).Mix(to, 0.35 * (1 - Motion.Settle((now - lands) / Flash)));
    }
}
