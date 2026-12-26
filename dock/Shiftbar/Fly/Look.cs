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
    /// The accounts' side, set back from the runs; the ground of a computer's card, of a small figure, and of what needs the person.
    /// `Rail`: the accounts' side; `Ground`: the agents', a shade lighter.
    public readonly SolidColorBrush Rail, Ground, Well, Badge, Chosen, Thumb;
    /// Amber as a light rather than as words, which must be darker on white to be read.
    public readonly SolidColorBrush Lamp;
    /// A meter's fill, brighter towards its end.
    public readonly Brush OkBar, WarnBar, CriticalBar;
    /// From nothing to the card's own ground at its foot.
    public readonly Brush Foot;
    public readonly Pen BorderPen, FramePen, RingPen, MutedPen, TilePen, AlertPen, ThumbPen;

    /// Light from above on every card: a sheen that is gone a third of the way down, and an edge brightest at its top. Drawn from
    /// a card's own top, so the rows of one card take it only on the first.
    public readonly Brush Sheen;
    public readonly Pen LitPen;
    /// What a card stands on.
    public readonly SolidColorBrush Under;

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
        Tile = p.IsDark ? B(Color.FromArgb(0x13, 255, 255, 255)) : B(Colors.White);
        TileEdge = p.IsDark ? B(Color.FromArgb(0x18, 255, 255, 255)) : B(Color.FromArgb(0x1C, 20, 30, 50));
        Soft = p.IsDark ? B(Color.FromRgb(184, 194, 208)) : B(Color.FromRgb(66, 75, 92));
        Surface = p.IsDark ? Down(Color.FromRgb(12, 15, 21), Color.FromRgb(17, 21, 31)) : Back;
        Well = B(p.IsDark ? Color.FromArgb(0x0E, 255, 255, 255) : Color.FromRgb(250, 251, 253));
        Rail = B(p.IsDark ? Color.FromArgb(0x73, 0, 0, 0) : Color.FromRgb(230, 233, 241));
        Thumb = B(p.IsDark ? Color.FromRgb(52, 60, 78) : Colors.White);
        ThumbPen = P(p.IsDark ? Text : Live, 1.2);
        Badge = B(p.IsDark ? Color.FromArgb(0x1A, 255, 255, 255) : Color.FromRgb(233, 236, 243));
        Lamp = p.IsDark ? Warn : B(Color.FromRgb(0xE0, 0x94, 0x00));
        AlertPen = P(Fade(Lamp, p.IsDark ? 0.42 : 0.75), 1);
        Chosen = B(p.IsDark ? Color.FromArgb(0x1E, 122, 150, 210) : Color.FromRgb(238, 240, 255));
        Ground = B(p.IsDark ? Color.FromArgb(0x08, 190, 205, 255) : Colors.Transparent);
        (OkBar, WarnBar, CriticalBar) = p.IsDark
            ? (Along(0x1EB980, 0x5CE0AE), Along(0xE09A22, 0xFCCB4D), Along(0xDD4B59, 0xFA838C))
            : (Along(0x0B8A5F, 0x1BA877), Along(0xE09400, 0xF2AC1C), Along(0xC42B3A, 0xDB4B58));
        var ground = p.IsDark ? Color.FromRgb(21, 26, 37) : C(p.Back);
        Foot = Down(Color.FromArgb(0, ground.R, ground.G, ground.B), ground);
        TilePen = P(TileEdge, 1);
        static LinearGradientBrush Fall(byte a, byte b, double to) { var g = new LinearGradientBrush(Color.FromArgb(a, 255, 255, 255), Color.FromArgb(b, 255, 255, 255), new Point(0, 0), new Point(0, to)) { MappingMode = BrushMappingMode.Absolute }; g.Freeze(); return g; }
        Sheen = p.IsDark ? Fall(0x12, 0, 34) : Brushes.Transparent;
        LitPen = p.IsDark ? P(Fall(0x3A, 0x16, 16), 1) : TilePen;
        Under = B(Color.FromArgb(p.IsDark ? (byte)0x50 : (byte)0x0E, 0, 0, 0));
        BorderPen = P(Border, 1); FramePen = P(Frame, 1); RingPen = P(Text, 1); MutedPen = P(Muted, 1);
    }

    static LinearGradientBrush Along(int from, int to) { var g = new LinearGradientBrush(Hex(from).Color, Hex(to).Color, 0); g.Freeze(); return g; }
    public Brush MeterBar(double pct) => pct >= 95 ? CriticalBar : pct >= Palette.WarnPct ? WarnBar : OkBar;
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
    /// A CLI's colour running out over the account it has in use.
    public Brush Wash(string cli)
    {
        if (_washes.TryGetValue(cli, out var b)) return b;
        var c = Cli(cli).Color;
        var g = new LinearGradientBrush(new GradientStopCollection { new(WithAlpha(c, IsDark ? 0.17 : 0.11), 0), new(WithAlpha(c, IsDark ? 0.06 : 0.04), 0.28), new(WithAlpha(c, 0), 0.55) }, 0);
        g.Freeze();
        return _washes[cli] = g;
    }
    readonly Dictionary<string, Brush> _washes = [];

    /// A card's body: what it stands on, its ground, and the light on it.
    public void Raise(DrawingContext dc, Geometry shape, bool top = true, Pen? edge = null, Brush? ground = null)
    {
        if (top && shape.Bounds is var b) dc.DrawRectangle(Under, null, new Rect(b.X + 8, b.Bottom + 0.5, Math.Max(0, b.Width - 16), 1));
        dc.DrawGeometry(ground ?? Tile, edge ?? (top ? LitPen : TilePen), shape);
        if (top) dc.DrawGeometry(Sheen, null, shape);
    }

    /// A meter's filled part with a little of its light around it.
    public void Fill(DrawingContext dc, double pct, Rect r, Brush? fill = null)
    {
        fill ??= MeterBar(pct);
        if (IsDark)
        {
            dc.PushOpacity(0.16);
            dc.DrawRoundedRectangle(fill, null, new Rect(r.X - 1.5, r.Y - 1.5, r.Width + 3, r.Height + 3), r.Height / 2 + 1.5, r.Height / 2 + 1.5);
            dc.Pop();
        }
        dc.DrawRoundedRectangle(fill, null, r, r.Height / 2, r.Height / 2);
    }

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
    static readonly Typeface Mono = new(new FontFamily("Cascadia Mono, Consolas"), FontStyles.Normal, FontWeights.Medium, FontStretches.Normal);
    /// A running time: every digit as wide as the next, so it never jitters.
    public static FormattedText Time(string text, double pt, Brush brush, double pixelsPerDip) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Mono, Pt(pt), brush, null, TextFormattingMode.Ideal, pixelsPerDip);
    /// Letters keep their drawn shapes and spacing (Ideal): snapped to whole pixels they turn thin and tight at 100% scale.
    public static readonly FontWeight Strong = FontWeights.SemiBold;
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
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, icon ? Icons : Face(semibold), Pt(pt), brush, null, TextFormattingMode.Ideal, pixelsPerDip)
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
