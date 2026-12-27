namespace Shiftbar;

/// How things move, the same on both systems.
internal static partial class Motion
{
    /// Entering: WinUI "fast out, slow in", cubic-bezier(0, 0, 0, 1).
    public static readonly Func<double, double> Enter = Bezier(0, 0, 0, 1);
    /// A softer decelerate for things settling (meters, knobs): cubic-bezier(0.2, 0, 0, 1).
    public static readonly Func<double, double> Settle = Bezier(0.2, 0, 0, 1);
    /// Leaving: accelerate away, cubic-bezier(0.3, 0, 1, 1) (Windows' (1,0,1,1) idles for half the time at our short lengths).
    public static readonly Func<double, double> Exit = Bezier(0.3, 0, 1, 1);
    /// Colour and opacity fades: symmetric, cubic-bezier(0.33, 0, 0.67, 1).
    public static readonly Func<double, double> Fade = Bezier(0.33, 0, 0.67, 1);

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
