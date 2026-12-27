namespace Shiftbar;

/// How things move, the same on both systems.
internal static partial class Motion
{
    public const double Faster = 83, Fast = 167, Normal = 250;

    /// Entering: WinUI "fast out, slow in", cubic-bezier(0, 0, 0, 1).
    public static readonly Func<double, double> Enter = Bezier(0, 0, 0, 1);
    /// A softer decelerate for things settling (meters, knobs): cubic-bezier(0.2, 0, 0, 1).
    public static readonly Func<double, double> Settle = Bezier(0.2, 0, 0, 1);
    /// Leaving: accelerate away, cubic-bezier(0.3, 0, 1, 1) (Windows' (1,0,1,1) idles for half the time at our short lengths).
    public static readonly Func<double, double> Exit = Bezier(0.3, 0, 1, 1);
    /// Colour and opacity fades: symmetric, cubic-bezier(0.33, 0, 0.67, 1).
    public static readonly Func<double, double> Fade = Bezier(0.33, 0, 0.67, 1);

    /// A tile quick away, a breath past its place, then at rest.
    public static readonly Func<double, double> Spring = Bezier(0.3, 1.22, 0.4, 1);
    /// A worker's flight.
    public static readonly Func<double, double> Flying = Bezier(0.45, 0.05, 0.25, 1);

    /// The panel's opening and closing, as numbers. WinMs/WinFadeMs: how fast it appears and comes `WinRise`; each row starts
    /// `Stagger` ms after the one above (rows past `StaggerRows` come with the last of those), rising `ItemRise` over `ItemMs`; the
    /// meters fill over `SweepMs` from `SweepFrom` of their reading, the first row's at `SweepAt`; the footer fades in last, from
    /// `FooterAt`. Closing: `CloseMs`, going back `CloseDrop`.
    internal sealed record OpenStyle(double WinMs, double WinFadeMs, double WinRise, double FirstDelay, double Stagger, int StaggerRows,
        double ItemMs, double ItemRise, double SweepAt, double SweepMs, double SweepFrom, double FooterAt, double FooterMs,
        double CloseMs, double CloseDrop);

    internal static readonly OpenStyle Cascade = new(WinMs: 250, WinFadeMs: 83, WinRise: 16, FirstDelay: 20, Stagger: 30, StaggerRows: 4,
        ItemMs: 167, ItemRise: 6, SweepAt: 90, SweepMs: 200, SweepFrom: 0.15, FooterAt: 120, FooterMs: 120, CloseMs: 120, CloseDrop: 8);

    /// A reopen this soon after closing is a correction, not a new look: it only fades in.
    public const double WarmReopenMs = 2000;

    /// How long something that must go a long way takes to glide there.
    public static double GlideMs(double dy) => Math.Min(520, Normal + Math.Abs(dy) * 0.45);

    /// A CSS cubic-bezier as a function of progress 0..1.
    public static Func<double, double> Bezier(double x1, double y1, double x2, double y2)
    {
        double Ax(double t) => ((1 - 3 * x2 + 3 * x1) * t + (3 * x2 - 6 * x1)) * t * t + 3 * x1 * t;
        double Ay(double t) => ((1 - 3 * y2 + 3 * y1) * t + (3 * y2 - 6 * y1)) * t * t + 3 * y1 * t;
        double Dx(double t) => 3 * (1 - 3 * x2 + 3 * x1) * t * t + 2 * (3 * x2 - 6 * x1) * t + 3 * x1;
        return p =>
        {
            if (p <= 0) return 0;
            if (p >= 1) return 1;
            double t = p;
            for (var i = 0; i < 8; i++)
            {
                var d = Dx(t);
                if (Math.Abs(d) < 1e-6) break;
                var nt = t - (Ax(t) - p) / d;
                if (Math.Abs(nt - t) < 1e-7) { t = nt; break; }
                t = nt;
            }
            if (t < 0 || t > 1 || Math.Abs(Ax(t) - p) > 1e-4)
            {
                double lo = 0, hi = 1; t = p;
                for (var i = 0; i < 30; i++) { var x = Ax(t); if (Math.Abs(x - p) < 1e-6) break; if (x < p) lo = t; else hi = t; t = (lo + hi) / 2; }
            }
            return Ay(t);
        };
    }
}
