using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// The flyout's palette as frozen WPF brushes (the render thread shares them), the same colours as Palette.
internal sealed class Look
{
    public readonly bool IsDark;
    public readonly Palette Pal;
    public readonly SolidColorBrush Back, Card, Text, Muted, Faint, Track, Live, Border, Hover, Pressed, Ok, Frame, Warn, Critical, Popup;
    public readonly Pen BorderPen, FramePen, RingPen, MutedPen;

    Look(Palette p)
    {
        Pal = p;
        IsDark = p.IsDark;
        Back = B(p.Back); Card = B(p.Card); Text = B(p.Text); Muted = B(p.Muted); Faint = B(p.Faint); Track = B(p.Track);
        Live = B(p.Live); Border = B(p.Border); Hover = B(p.Hover); Pressed = B(p.Pressed); Ok = B(p.Ok);
        Frame = B(p.IsDark ? Color.FromRgb(56, 56, 56) : Color.FromRgb(220, 220, 220));
        Popup = B(p.IsDark ? Color.FromRgb(44, 44, 44) : Color.FromRgb(249, 249, 249));
        Warn = B(Palette.Warn); Critical = B(Palette.Critical);
        BorderPen = P(Border, 1); FramePen = P(Frame, 1); RingPen = P(Text, 1); MutedPen = P(Muted, 1);
    }

    static Look? _dark, _light;
    public static Look Current => Palette.Current.IsDark ? _dark ??= new(Palette.Current) : _light ??= new(Palette.Current);

    public SolidColorBrush Meter(double pct) => pct >= 95 ? Critical : pct >= Palette.WarnPct ? Warn : Ok;

    public static Color C(System.Drawing.Color c) => Color.FromArgb(c.A, c.R, c.G, c.B);
    public static SolidColorBrush B(System.Drawing.Color c) => B(C(c));
    public static SolidColorBrush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    public static Pen P(Brush b, double w) { var p = new Pen(b, w); p.Freeze(); return p; }

    public static Color WithAlpha(Color c, double scale) => Color.FromArgb((byte)Math.Round(c.A * Math.Clamp(scale, 0, 1)), c.R, c.G, c.B);

    public static Color Lerp(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        static byte L(byte x, byte y, double t) => (byte)Math.Round(x + (y - x) * t);
        return Color.FromArgb(L(a.A, b.A, t), L(a.R, b.R, t), L(a.G, b.G, t), L(a.B, b.B, t));
    }

    /// `over` (possibly translucent) on opaque `under`.
    public static Color Over(Color under, Color over)
    {
        var a = over.A / 255.0;
        return Color.FromRgb((byte)Math.Round(under.R + (over.R - under.R) * a), (byte)Math.Round(under.G + (over.G - under.G) * a),
            (byte)Math.Round(under.B + (over.B - under.B) * a));
    }

    /// A brush of `c` at `alpha` of its own alpha; the frozen one itself when nothing changes.
    public static Brush Fade(SolidColorBrush b, double alpha) => alpha >= 1 ? b : alpha <= 0 ? Brushes.Transparent : B(WithAlpha(b.Color, alpha));
}

/// The flyout's type, as WinForms' Ui has it: Segoe UI Variable where installed, sizes in points.
internal static class Ink
{
    public static readonly FontFamily TextFamily = new(Ui.TextFamily), DisplayFamily = new(Ui.DisplayFamily), IconFamily = new(Ui.IconFamily);
    /// The "semibold" weight as the WinForms flyout drew it: Segoe UI's Semibold face, or Segoe UI Variable at bold.
    // GDI drew "semibold" in Segoe UI Variable as its Bold face (WinForms asked for FontStyle.Bold); Segoe UI has a true Semibold.
    public static readonly FontWeight Strong = Ui.TextFamily == "Segoe UI" ? FontWeights.SemiBold : FontWeights.Bold;
    static readonly Typeface Regular = new(TextFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
        Semibold = new(TextFamily, FontStyles.Normal, Strong, FontStretches.Normal),
        Icons = new(IconFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    /// Points to WPF's device-independent pixels.
    public static double Pt(double pt) => pt * 96.0 / 72.0;

    public static Typeface Face(bool semibold) => semibold ? Semibold : Regular;
    public static Typeface Icon => Icons;

    /// One line of text, cut with an ellipsis at `maxWidth` (0: never cut).
    public static FormattedText Line(string text, double pt, bool semibold, Brush brush, double pixelsPerDip, double maxWidth = 0, bool icon = false)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, icon ? Icons : Face(semibold), Pt(pt), brush, null, TextFormattingMode.Display, pixelsPerDip)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        if (maxWidth > 0) ft.MaxTextWidth = maxWidth;
        return ft;
    }

    public static double Width(string text, double pt, bool semibold = false, bool icon = false) =>
        Line(text, pt, semibold, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
}

/// Calls each step once per displayed frame (CompositionTarget.Rendering: in step with the screen) while it returns true;
/// nothing runs at rest. One step per owner: a new one replaces it.
internal static class Frames
{
    [ThreadStatic] static Dictionary<object, Func<double, bool>>? _steps;
    [ThreadStatic] static List<KeyValuePair<object, Func<double, bool>>>? _scratch;
    [ThreadStatic] static bool _hooked;
    [ThreadStatic] static TimeSpan _lastFrame;

    public static void Run(object owner, Func<double, bool> step)
    {
        (_steps ??= new(ReferenceEqualityComparer.Instance))[owner] = step;
        if (_hooked) return;
        _hooked = true;
        System.Windows.Media.CompositionTarget.Rendering += Tick;
    }

    public static void Stop(object owner)
    {
        if (_steps == null || !_steps.Remove(owner) || _steps.Count > 0) return;
        Unhook();
    }

    public static bool IsRunning(object owner) => _steps?.ContainsKey(owner) == true;

    /// Runs every step once now (tests, and the frame a change must show at once).
    internal static void TickNow() => Step();

    static void Unhook()
    {
        if (!_hooked) return;
        _hooked = false;
        System.Windows.Media.CompositionTarget.Rendering -= Tick;
    }

    static void Tick(object? sender, EventArgs e)
    {
        // Rendering can fire more than once for one frame; one step per frame.
        if (e is RenderingEventArgs r)
        {
            if (r.RenderingTime == _lastFrame) return;
            _lastFrame = r.RenderingTime;
        }
        Step();
    }

    static void Step()
    {
        if (_steps is not { Count: > 0 } steps) { Unhook(); return; }
        var now = Motion.Now;
        var scratch = _scratch ??= [];
        scratch.Clear();
        scratch.AddRange(steps);
        foreach (var (owner, step) in scratch)
        {
            if (!steps.TryGetValue(owner, out var live) || live != step) continue;
            bool more;
            try { more = step(now); }
            catch (Exception e) { more = false; Program.Log(e); } // logged (redacted), the loop goes on for the rest
            if (!more && steps.TryGetValue(owner, out var cur) && cur == step) steps.Remove(owner);
        }
        scratch.Clear();
        if (steps.Count == 0) Unhook();
    }
}
