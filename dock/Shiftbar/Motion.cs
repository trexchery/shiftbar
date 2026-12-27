using System.Drawing;
using System.Windows.Forms;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Shiftbar;

/// One frame clock for every animation on a UI thread: a single timer that runs only while something moves (no CPU at
/// rest), at 1ms timer resolution only while it runs. Durations and curves follow Windows' own (WinUI 83/167/250ms,
/// "fast out, slow in" for entering, "slow out, fast in" for leaving). Windows' "Animation effects" off: everything snaps.
internal static class Motion
{
    public const double Faster = 83, Fast = 167, Normal = 250;

    [ThreadStatic] static FrameLoop? _loop;
    static readonly Stopwatch Clock = Stopwatch.StartNew();

    /// Tests pin the clock to render a frame at an exact time; null in the app. Per thread: each test has its own UI thread.
    [ThreadStatic] internal static double? PinNow;
    /// Tests pin Windows' animation setting; null in the app. Per thread, as PinNow.
    [ThreadStatic] internal static bool? PinEnabled;

    /// While a frame is being made, its own time, which goes on evenly from frame to frame: what moves then moves evenly too,
    /// however late the frame was begun. Else the clock.
    public static double Now
    {
        get
        {
            if (PinNow is { } pin) return pin;
            var now = Clock.Elapsed.TotalMilliseconds;
            return now - _frameAt < 5 ? _frame : now;
        }
    }

    [ThreadStatic] static double _frame, _frameAt, _ahead;

    /// A frame begins, for `rendering` (the display's own steady count, in ms).
    public static void BeginFrame(double rendering)
    {
        var now = Clock.Elapsed.TotalMilliseconds;
        // The two clocks differ by a fixed amount; found anew when a frame was missed, or after a rest.
        if (Math.Abs(rendering - _ahead - now) > 12) _ahead = rendering - now;
        (_frame, _frameAt) = (Math.Max(rendering - _ahead, _frame), now);
    }

    static bool _enabledCache = true;
    static long _enabledAt = long.MinValue;

    /// Windows' "Animation effects" (Settings › Accessibility › Visual effects), read at most once a second.
    public static bool Enabled
    {
        get
        {
            if (PinEnabled is { } pin) return pin;
            var now = Environment.TickCount64;
            if (now - _enabledAt < 1000) return _enabledCache;
            _enabledAt = now;
            var on = 1;
            try { if (!SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, ref on, 0)) on = 1; } catch { on = 1; }
            return _enabledCache = on != 0;
        }
    }

    /// Calls `step(now)` every frame until it returns false or `owner` is disposed. One step per owner: a new one replaces it.
    public static void Run(object owner, Func<double, bool> step) => (_loop ??= new FrameLoop()).Add(owner, step);

    /// Stops the owner's step (no final call).
    public static void Stop(object owner) => _loop?.Remove(owner);

    public static bool IsRunning(object owner) => _loop?.Has(owner) == true;

    // ---- Curves ----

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

    public static Color Lerp(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromArgb(
            (int)Math.Round(a.A + (b.A - a.A) * t), (int)Math.Round(a.R + (b.R - a.R) * t),
            (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
    }

    /// `over` (possibly translucent) painted on opaque `under`.
    public static Color Over(Color under, Color over)
    {
        var a = over.A / 255.0;
        return Color.FromArgb(255, (int)Math.Round(under.R + (over.R - under.R) * a),
            (int)Math.Round(under.G + (over.G - under.G) * a), (int)Math.Round(under.B + (over.B - under.B) * a));
    }

    public static Color WithAlpha(Color c, double scale) => Color.FromArgb((int)Math.Round(c.A * Math.Clamp(scale, 0, 1)), c);

    sealed class FrameLoop
    {
        readonly System.Windows.Forms.Timer _timer = new() { Interval = 8 };
        readonly Dictionary<object, Func<double, bool>> _steps = new(ReferenceEqualityComparer.Instance);
        readonly List<KeyValuePair<object, Func<double, bool>>> _scratch = [];
        bool _held;

        public FrameLoop() => _timer.Tick += (_, _) => Tick();

        public bool Has(object owner) => _steps.ContainsKey(owner);

        public void Add(object owner, Func<double, bool> step)
        {
            _steps[owner] = step;
            if (_timer.Enabled) return;
            if (!_held) { _held = true; FrameClock.Acquire(); }
            _timer.Start();
        }

        public void Remove(object owner)
        {
            _steps.Remove(owner);
            if (_steps.Count == 0) Idle();
        }

        void Idle()
        {
            _timer.Stop();
            if (_held) { _held = false; FrameClock.Release(); }
        }

        void Tick()
        {
            var now = Now;
            _scratch.Clear();
            _scratch.AddRange(_steps);
            foreach (var (owner, step) in _scratch)
            {
                if (!_steps.TryGetValue(owner, out var live) || live != step) continue; // replaced or removed by an earlier step
                bool more;
                if (owner is Control { IsDisposed: true }) more = false;
                else
                {
                    try { more = step(now); }
                    catch { more = false; }
                }
                if (!more && _steps.TryGetValue(owner, out var cur) && cur == step) _steps.Remove(owner);
            }
            _scratch.Clear();
            if (_steps.Count == 0) Idle();
        }
    }

    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint winIni);
}

/// A value easing from where it is to a target over a fixed time. Retargeting mid-flight starts from the current value,
/// so a hover that ends halfway fades back from halfway.
internal struct Tween
{
    double _from, _to, _start, _dur;
    Func<double, double>? _ease;

    public Tween(double value) { _from = _to = value; _start = 0; _dur = 0; _ease = null; }

    public readonly double Target => _to;

    public readonly double Value(double now)
    {
        if (_dur <= 0 || now >= _start + _dur) return _to;
        if (now <= _start) return _from;
        var p = (now - _start) / _dur;
        return _from + (_to - _from) * (_ease ?? Motion.Fade)(p);
    }

    public readonly bool Done(double now) => _dur <= 0 || now >= _start + _dur;

    /// Eases to `to`; true when that started an animation (false: already there, or animations are off).
    public bool Set(double to, double durMs, Func<double, double>? ease = null, double? now = null, double delay = 0)
    {
        var t = now ?? Motion.Now;
        var cur = Value(t);
        if (to == _to && (Done(t) || cur == to)) return !Done(t);
        if (!Motion.Enabled || durMs <= 0) { _from = _to = to; _dur = 0; return false; }
        _from = cur; _to = to; _start = t + delay; _dur = durMs; _ease = ease;
        return true;
    }

    /// Jump to a value now.
    public void Snap(double to) { _from = _to = to; _dur = 0; }

    /// Animate from `from` to `to` regardless of the current value.
    public bool From(double from, double to, double durMs, Func<double, double>? ease = null, double? now = null, double delay = 0)
    {
        if (!Motion.Enabled || durMs <= 0) { Snap(to); return false; }
        _from = from; _to = to; _start = (now ?? Motion.Now) + delay; _dur = durMs; _ease = ease;
        return true;
    }
}
