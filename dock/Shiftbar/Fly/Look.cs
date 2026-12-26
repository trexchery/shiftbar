using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// The flyout's palette as frozen WPF brushes (the render thread shares them), the same colours as Palette.
internal sealed class Look
{
    public readonly bool IsDark;
    public readonly Palette Pal;
    public readonly SolidColorBrush Back, Card, Text, Muted, Faint, Track, Live, Border, Hover, Pressed, Ok, Frame, Warn, Critical, Popup, Tile, TileEdge, Soft;
    /// The card behind everything: a barely moving gradient on dark, flat paper on light.
    public readonly Brush Surface;
    public readonly Pen BorderPen, FramePen, RingPen, MutedPen, TilePen;

    Look(Palette p)
    {
        Pal = p;
        IsDark = p.IsDark;
        Back = B(p.Back); Card = B(p.Card); Text = B(p.Text); Muted = B(p.Muted); Faint = B(p.Faint); Track = B(p.Track);
        Live = B(p.Live); Border = B(p.Border); Hover = B(p.Hover); Pressed = B(p.Pressed); Ok = B(p.Ok);
        Frame = B(p.IsDark ? Color.FromRgb(44, 50, 62) : Color.FromRgb(214, 219, 228));
        Popup = B(p.IsDark ? Color.FromRgb(27, 32, 42) : Color.FromRgb(250, 251, 253));
        // On paper the amber and red are deepened: they are text too, and must read at 4.5:1.
        Warn = p.IsDark ? B(Palette.Warn) : B(Color.FromRgb(148, 92, 0)); Critical = p.IsDark ? B(Palette.Critical) : B(Color.FromRgb(196, 43, 58));
        Tile = p.IsDark ? B(Color.FromArgb(0x0B, 255, 255, 255)) : B(Colors.White);
        TileEdge = p.IsDark ? B(Color.FromArgb(0x12, 255, 255, 255)) : B(Color.FromArgb(0x16, 20, 30, 50));
        Soft = p.IsDark ? B(Color.FromRgb(184, 194, 208)) : B(Color.FromRgb(66, 75, 92));
        Surface = p.IsDark ? Down(Color.FromRgb(12, 15, 21), Color.FromRgb(17, 21, 31)) : Back;
        TilePen = P(TileEdge, 1);
        BorderPen = P(Border, 1); FramePen = P(Frame, 1); RingPen = P(Text, 1); MutedPen = P(Muted, 1);
    }

    static LinearGradientBrush Down(Color top, Color bottom) { var g = new LinearGradientBrush(top, bottom, 90); g.Freeze(); return g; }

    /// Each CLI's own colour: a window's name wears it, as its tab's logo does. Deepened on paper.
    public SolidColorBrush Cli(string cli) => (cli, IsDark) switch
    {
        ("codex", true) => CodexDark, ("codex", _) => CodexLight,
        ("agy", true) => AgyDark, ("agy", _) => AgyLight,
        ("grok", true) => GrokDark, ("grok", _) => GrokLight,
        (ProviderSwitch.Claude, true) => ClaudeDark, (ProviderSwitch.Claude, _) => ClaudeLight,
        _ => Soft,
    };
    static readonly SolidColorBrush ClaudeDark = Hex(0xE0805E), ClaudeLight = Hex(0xB4532F), CodexDark = Hex(0xF48FC4), CodexLight = Hex(0xB83A80),
        AgyDark = Hex(0x6BA1FF), AgyLight = Hex(0x1F5FD0), GrokDark = Hex(0xB28CFF), GrokLight = Hex(0x6E45C9);
    static SolidColorBrush Hex(int rgb) => B(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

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
    static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    /// A running time: every digit as wide as the next, so it never jitters.
    public static FormattedText Time(string text, double pt, Brush brush, double pixelsPerDip) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, Pt(pt), brush, null, TextFormattingMode.Display, pixelsPerDip);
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
