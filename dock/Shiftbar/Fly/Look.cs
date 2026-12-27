using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// The flyout's palette as frozen WPF brushes (the render thread shares them), the same colours as Palette.
internal sealed class Look
{
    public readonly bool IsDark;
    public readonly Palette Pal;
    public readonly SolidColorBrush Back, Card, Text, Muted, Faint, Track, Live, Border, Hover, Pressed, Ok, Frame, Warn, Critical, Popup, TileEdge, Soft;
    /// The view switch: its track, and the thumb on it.
    public readonly SolidColorBrush Badge;
    /// The one button that matters, and the words on it.
    public readonly SolidColorBrush Act, OnAct;
    /// Amber as a light rather than as words, which must be darker on white to be read.
    public readonly SolidColorBrush Lamp;
    /// A processor core no agent has.
    public readonly SolidColorBrush Core, OtherCore; // and one that something else keeps busy
    /// What waits for the person: the one loud thing on the panel, and the words on it.
    public readonly SolidColorBrush Alarm, OnAlarm;
    /// Under a bar that fills; and the fill of one that does not count.
    public readonly SolidColorBrush Trough, Trough2;
    /// The words on an app's own colour.
    public readonly SolidColorBrush OnSlab;
    /// Small words on a filled bar; and a warning among them.
    public readonly SolidColorBrush OnFill, Hot;
    /// A switch that is on, and the knob of one that is off.
    public readonly SolidColorBrush SwitchOn, KnobOff;
    /// What unfolds under an account stands a step above the accounts; `LiftedOn`: its open tile. A box to type in lies a step below.
    public readonly SolidColorBrush Lifted, LiftedOn, Box, BoxEdge;
    /// Under a question that takes something away; its quiet words, and those on its button.
    public readonly SolidColorBrush LoudGround, LoudSoft, OnLoud;
    /// From nothing to the ground at its foot, over what scrolls on.
    public readonly Brush Foot;
    public readonly Pen BorderPen, FramePen, RingPen, MutedPen, TilePen;
    /// The corners of every panel.

    Look(Palette p)
    {
        Pal = p;
        IsDark = p.IsDark;
        Back = B(p.Back); Card = B(p.Card); Text = B(p.Text); Muted = B(p.Muted); Faint = B(p.Faint); Track = B(p.Track);
        Live = Text; Border = B(p.Border); Hover = B(p.Hover); Pressed = B(p.Pressed);
        Ok = p.IsDark ? Hex(0x46C98B) : B(p.Ok);
        Frame = p.IsDark ? Hex(0x303034) : Hex(0xD9D9DC);
        Popup = p.IsDark ? Hex(0x242427) : Hex(0xFBFBFC);
        // On paper the amber and red are deepened: they are text too, and must read at 4.5:1.
        Warn = p.IsDark ? Hex(0xF2B344) : Hex(0x945C00);
        Critical = p.IsDark ? Hex(0xFF6B74) : Hex(0xC42B3A);
        Lamp = p.IsDark ? Warn : Hex(0xE09400);
        TileEdge = p.IsDark ? Hex(0x2A2A2D) : Hex(0xE3E3E6);
        Soft = p.IsDark ? Hex(0xC4C4CA) : Hex(0x45454C);
        Badge = p.IsDark ? Hex(0x1F1F22) : Hex(0xE6E6E9);
        Act = Text; OnAct = p.IsDark ? Back : B(Colors.White);
        Core = p.IsDark ? Hex(0x2B2B2F) : Hex(0xE2E2E6); OtherCore = p.IsDark ? Hex(0x55555C) : Hex(0xB4B4BC);
        Alarm = Hex(p.IsDark ? 0xFFC53D : 0xFFC94D); OnAlarm = Hex(0x1A1400);
        Trough = p.IsDark ? Hex(0x202022) : B(Colors.White); Trough2 = p.IsDark ? Hex(0x2E2E31) : Hex(0xE9E9EC);
        OnFill = p.IsDark ? Hex(0xF2F2F4) : Soft;
        Hot = p.IsDark ? Hex(0xFFC53D) : Hex(0x7A4A00);
        OnSlab = p.IsDark ? Hex(0x17110D) : B(Colors.White);
        Lifted = p.IsDark ? Hex(0x27272B) : Card; LiftedOn = p.IsDark ? Hex(0x3A3A40) : Trough2; Box = Hex(p.IsDark ? 0x121213 : 0xF2F2F2); BoxEdge = Hex(p.IsDark ? 0x4A4A50 : 0xC4C4CA);
        SwitchOn = p.IsDark ? Hex(0x1D5A40) : Hex(0x2C8A60); KnobOff = Hex(p.IsDark ? 0x8A8A93 : 0x9A9AA2);
        LoudGround = p.IsDark ? Hex(0x51222A) : Hex(0xFADCDE); LoudSoft = p.IsDark ? Hex(0xE9B6BA) : Hex(0x7C3038); OnLoud = p.IsDark ? Hex(0x1A0507) : B(Colors.White);
        Foot = Down(WithAlpha(Back.Color, 0), Back.Color);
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
    static readonly SolidColorBrush ClaudeDark = Hex(0xE58A66), ClaudeLight = Hex(0xB4532F), CodexDark = Hex(0xF08FC0), CodexLight = Hex(0xB83A80),
        AgyDark = Hex(0x79A8FF), AgyLight = Hex(0x1F5FD0), GrokDark = Hex(0xB79BFF), GrokLight = Hex(0x6E45C9);

    /// An app's colour laid thinly on a row's ground: the slab of one that runs nothing, or how far its work is.
    public SolidColorBrush Tint(string cli, double part) => B(Lerp(Card.Color, Cli(cli).Color, part));

    /// How much of an account is used: green, amber, red; full strength for the one in use, half for one that rests.
    public SolidColorBrush Fill(double pct, bool strong) => (pct >= 95 ? 2 : pct >= Palette.WarnPct ? 1 : 0, strong, IsDark) switch
    {
        (0, true, true) => Hex(0x1D5A40), (1, true, true) => Hex(0x855A0B), (2, true, true) => Hex(0xB3323D),
        (0, false, true) => Hex(0x193428), (1, false, true) => Hex(0x4B360F), (2, false, true) => Hex(0x51222A),
        (0, true, _) => Hex(0xA6E0C2), (1, true, _) => Hex(0xF6D183), (2, true, _) => Hex(0xF4A5AA),
        (0, false, _) => Hex(0xDAF1E5), (1, false, _) => Hex(0xFBEBC8), _ => Hex(0xFADCDE),
    };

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

    /// How far the letters of a piece show that is just opening (`IEdged.Seen`): set around its painting.
    [ThreadStatic] static double _hid;
    public static void Seen(double part, Action paint)
    {
        _hid = 1 - part;
        try { paint(); } finally { _hid = 0; }
    }
    static Brush Shown(Brush b) => _hid > 0 && b is SolidColorBrush s ? Look.Fade(s, s.Color.A / 255.0 * (1 - _hid)) : b;

    /// Points to WPF's device-independent pixels.
    public static double Pt(double pt) => pt * 96.0 / 72.0;

    public static Typeface Face(bool semibold) => semibold ? Semibold : Regular;
    public static Typeface Icon => Icons;

    /// One line of text, cut with an ellipsis at `maxWidth` (0: never cut).
    public static FormattedText Line(string text, double pt, bool semibold, Brush brush, double pixelsPerDip, double maxWidth = 0, bool icon = false)
    {
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, icon ? Icons : Face(semibold), Pt(pt), Shown(brush), null, TextFormattingMode.Ideal, pixelsPerDip)
        {
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        if (maxWidth > 0) ft.MaxTextWidth = maxWidth;
        return ft;
    }

    static readonly Typeface Large = new(DisplayFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    /// A figure that is read first: heavy, in the family's display cut. Its digits are all as wide.
    public static FormattedText Figure(string text, double pt, Brush brush, double pixelsPerDip) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Large, Pt(pt), Shown(brush), null, TextFormattingMode.Ideal, pixelsPerDip);

    /// The same few words are measured again in every frame of a motion: once is enough.
    [ThreadStatic] static Dictionary<(string, double, bool), double>? _widths;

    public static double Width(string text, double pt, bool semibold = false, bool icon = false)
    {
        var known = _widths ??= [];
        if (known.TryGetValue((text, pt, semibold), out var w)) return w;
        if (known.Count > 2000) known.Clear(); // running times and figures come and go
        return known[(text, pt, semibold)] = Line(text, pt, semibold, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
    }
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

    /// Nothing moves.
    internal static bool AtRest => _steps is null or { Count: 0 };

    /// What moves still (tests).
    internal static IEnumerable<object> Moving => _steps?.Keys.ToList() ?? [];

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
            Motion.BeginFrame(r.RenderingTime.TotalMilliseconds);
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
