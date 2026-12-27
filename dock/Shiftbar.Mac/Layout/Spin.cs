using Shiftbar.Fly;

namespace Shiftbar.Mac;

/// How the refresh button turns, as on Windows (Fly/Controls.cs): round and round while a refresh runs, then on to upright.
/// `now`: seconds. The angle is in degrees, clockwise.
public sealed class Spin
{
    /// One turn, in seconds.
    const double Turn = 0.75;
    bool _on;
    double _base, _since, _from, _rest, _takes;

    public double Angle(double now) => _on ? (_base + (now - _since) / Turn * 360) % 360
        : _takes == 0 || now - _since >= _takes ? 0 : (_from + (_rest - _from) * Motion.Settle((now - _since) / _takes)) % 360;

    public bool Moving(double now) => _on || now - _since < _takes;

    public void Set(bool on, double now)
    {
        if (on == _on) return;
        var at = Angle(now);
        (_on, _since) = (on, now);
        if (on) (_base, _takes) = (at, 0);
        else
        {
            var rest = Math.Ceiling(at / 360 + 0.0001) * 360;
            if (rest - at < 120) rest += 360; // never a twitch: at least a third of a turn to settle
            (_from, _rest, _takes) = (at, rest, Math.Clamp((rest - at) / 360 * Turn * 1.8, 0.26, 0.9));
        }
    }
}
