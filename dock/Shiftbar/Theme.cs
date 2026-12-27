using System.Drawing;
using System.Windows.Forms;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Shiftbar;

/// The one brand indigo: buttons, switches, the active account's dot and toasts read it. Both pass 4.5:1 as text on
/// their theme's background, and with the background as text on them (primary buttons).
public static class Brand
{
    public const string DarkHex = "#8B93FF", LightHex = "#4F5BD5";
    public static readonly Color Dark = ColorTranslator.FromHtml(DarkHex), Light = ColorTranslator.FromHtml(LightHex);
}

/// Status green: meters and the tray dot while a window has room. Never the brand.
public static class Healthy
{
    public static readonly Color Dark = ColorTranslator.FromHtml("#34D399"), Light = ColorTranslator.FromHtml("#0F8A5F");
}

public sealed record Palette(
    bool IsDark, Color Back, Color Card, Color Text, Color Muted, Color Faint, Color Track,
    Color Live, Color Border, Color Hover, Color Pressed, Color Ok)
{
    public static Palette Current => (ForceDark is { } d ? !d : IsLight()) ? Light : Dark;

    /// Tests and screenshots pin a theme instead of reading Windows'.
    internal static bool? ForceDark;

    static int _themeSubscribed;
    static volatile bool _cachedLight = true;
    static long _cachedLightAt;

    // Neutral graphite (or plain paper): one ground, panels a shade off it. Colour is kept for what means something: a CLI's own,
    // and green, amber and red for status. The brand indigo (Live) is for controls that are on.
    // Lines and fills are black at the weight dark's are white (FromArgb's first argument is the alpha).
    static Color Rgb(int rgb) => Color.FromArgb(rgb | 0xFF << 24);
    static readonly Palette Light = new(false,
        Rgb(Tones.Light.Back), Rgb(Tones.Light.Card), Rgb(Tones.Light.Text), Rgb(Tones.Light.Muted), Rgb(Tones.Light.Faint), Color.FromArgb(0x1A, 0, 0, 0), Brand.Light,
        Color.FromArgb(0x16, 0, 0, 0), Color.FromArgb(0x0C, 0, 0, 0), Color.FromArgb(0x12, 0, 0, 0), Healthy.Light);

    static readonly Palette Dark = new(true,
        Rgb(Tones.Dark.Back), Rgb(Tones.Dark.Card), Rgb(Tones.Dark.Text), Rgb(Tones.Dark.Muted), Rgb(Tones.Dark.Faint), Color.FromArgb(0x1A, 255, 255, 255), Brand.Dark,
        Color.FromArgb(0x16, 255, 255, 255), Color.FromArgb(0x0C, 255, 255, 255), Color.FromArgb(0x16, 255, 255, 255), Healthy.Dark);

    // Cached per theme change (plus a 5s fallback TTL) so OnPaint never opens the Registry hundreds of times per second.
    static bool IsLight()
    {
        if (Interlocked.Exchange(ref _themeSubscribed, 1) == 0)
        {
            try { SystemEvents.UserPreferenceChanged += (_, _) => Volatile.Write(ref _cachedLightAt, 0); }
            catch { }
        }
        var now = Environment.TickCount64;
        var at = Volatile.Read(ref _cachedLightAt);
        if (at != 0 && now - at < 5000) return _cachedLight;
        var light = ReadIsLight();
        _cachedLight = light;
        Volatile.Write(ref _cachedLightAt, now == 0 ? 1 : now);
        return light;
    }

    static bool ReadIsLight()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return k?.GetValue("AppsUseLightTheme") is not int v || v != 0;
    }

    public static readonly Color Warn = Color.FromArgb(245, 184, 65), Critical = Color.FromArgb(240, 97, 109);
    internal static readonly SolidBrush WarnBrush = new(Warn), CriticalBrush = new(Critical);

    // Cached UI-thread GDI+ brushes/pens for the two static Palette instances (never disposed by callers).
    SolidBrush? _backBrush, _liveBrush, _mutedBrush, _trackBrush, _hoverBrush, _pressedBrush, _okBrush;
    Pen? _borderPen, _framePen, _ringPen, _mutedPen;
    internal SolidBrush BackBrush => _backBrush ??= new(Back);
    internal SolidBrush LiveBrush => _liveBrush ??= new(Live);
    internal SolidBrush MutedBrush => _mutedBrush ??= new(Muted);
    internal SolidBrush TrackBrush => _trackBrush ??= new(Track);
    internal SolidBrush HoverBrush => _hoverBrush ??= new(Hover);
    internal SolidBrush PressedBrush => _pressedBrush ??= new(Pressed);
    internal SolidBrush OkBrush => _okBrush ??= new(Ok);
    internal Pen BorderPen => _borderPen ??= new(Border);
    internal Pen FramePen => _framePen ??= new(IsDark ? Color.FromArgb(48, 48, 52) : Color.FromArgb(217, 217, 220));
    internal Pen RingPen => _ringPen ??= new(Text, Math.Max(1, Ui.S(1)));
    internal Pen MutedPen => _mutedPen ??= new(Muted, Math.Max(1, Ui.S(1)));
    internal SolidBrush MeterBrush(double pct) => pct >= 95 ? CriticalBrush : pct >= WarnPct ? WarnBrush : OkBrush;

    /// Where meters turn amber; quota notifications use the same line.
    public const double WarnPct = Tones.WarnPct;

    /// Meter fill: status green until a window is nearly spent.
    public Color Meter(double pct) =>
        pct >= 95 ? Critical : pct >= WarnPct ? Warn : Ok;

    /// Tray dot (needs to read on any taskbar).
    public static Color ForPct(double pct) =>
        pct >= 95 ? Critical : pct >= WarnPct ? Warn : Healthy.Dark;
}

/// Ref-counted 1ms Windows timer resolution strictly while an animation or smooth scroll is active; 0 idle impact.
internal static class FrameClock
{
    static int _refs;
    public static void Acquire()
    {
        if (Interlocked.Increment(ref _refs) == 1 && OperatingSystem.IsWindows())
            try { timeBeginPeriod(1); } catch { }
    }
    public static void Release()
    {
        var n = Interlocked.Decrement(ref _refs);
        if (n == 0 && OperatingSystem.IsWindows())
            try { timeEndPeriod(1); } catch { }
        else if (n < 0) Interlocked.Exchange(ref _refs, 0);
    }

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
}

/// Double-buffered FlowLayoutPanel with smooth, frame-rate-independent wheel scrolling (zero coarse jumps or flicker).
internal sealed class SmoothFlowPanel : FlowLayoutPanel
{
    readonly System.Windows.Forms.Timer _scrollTimer = new() { Interval = 8 };
    readonly System.Diagnostics.Stopwatch _sw = new();
    double _target, _cur, _lastWheelMs, _lastTickMs;
    bool _animating, _clockHeld;

    public bool IsScrolling => _animating;

    public SmoothFlowPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        _scrollTimer.Tick += (_, _) => StepScroll();
    }

    public void StopScroll()
    {
        if (!_animating) return;
        _animating = false;
        _scrollTimer.Stop();
        if (_clockHeld) { _clockHeld = false; FrameClock.Release(); }
    }

    public void ResetScroll()
    {
        StopScroll();
        _target = _cur = 0;
        if (VerticalScroll.Value != 0) AutoScrollPosition = Point.Empty;
    }

    public void ScrollByWheel(int wheelDelta)
    {
        if (wheelDelta == 0) return;
        var max = Math.Max(0, DisplayRectangle.Height - ClientSize.Height);
        if (max <= 0) { StopScroll(); return; }
        if (!_sw.IsRunning) _sw.Start();
        var now = _sw.Elapsed.TotalMilliseconds;
        var gap = now - _lastWheelMs;
        _lastWheelMs = now;
        var accel = gap > 0 && gap < 85 ? 1.28 : 1.0;
        var step = -(wheelDelta / 120.0) * Ui.S(76) * accel;
        if (!_animating) _cur = _target = VerticalScroll.Value;
        _target = Math.Clamp(_target + step, 0, max);
        if (Math.Abs(_target - _cur) < 0.5) return;
        if (!_animating)
        {
            _animating = true;
            _lastTickMs = now;
            if (!_clockHeld) { _clockHeld = true; FrameClock.Acquire(); }
            _scrollTimer.Start();
        }
    }

    void StepScroll()
    {
        var max = Math.Max(0, DisplayRectangle.Height - ClientSize.Height);
        if (max <= 0) { StopScroll(); return; }
        if (_target > max) _target = max;
        var now = _sw.Elapsed.TotalMilliseconds;
        var dt = Math.Clamp((now - _lastTickMs) / 1000.0, 0.001, 0.05);
        _lastTickMs = now;
        var alpha = 1.0 - Math.Exp(-dt * 24.0);
        _cur += (_target - _cur) * alpha;
        var done = Math.Abs(_target - _cur) < 0.6;
        if (done) _cur = _target;
        var nextY = (int)Math.Round(Math.Clamp(_cur, 0, max));
        if (nextY != VerticalScroll.Value)
            AutoScrollPosition = new Point(-AutoScrollPosition.X, nextY);
        if (done) StopScroll();
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_MOUSEWHEEL = 0x020A, WM_VSCROLL = 0x0115, WM_HSCROLL = 0x0114;
        if (m.Msg == WM_MOUSEWHEEL)
        {
            var keys = (int)(m.WParam.ToInt64() & 0xFFFF);
            if ((keys & 0x0004 /* MK_SHIFT */) == 0 && VerticalScroll.Visible)
            {
                var delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                ScrollByWheel(delta);
                m.Result = IntPtr.Zero;
                return;
            }
        }
        else if (m.Msg is WM_VSCROLL or WM_HSCROLL)
        {
            StopScroll();
        }
        base.WndProc(ref m);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible) StopScroll();
        base.OnVisibleChanged(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { StopScroll(); _scrollTimer.Dispose(); }
        base.Dispose(disposing);
    }
}

/// Test pins for what Ui reads from the display; always null in the app. The tests set them before Ui is first touched
/// (its statics run once) to prove layouts hold on other scales and when Segoe UI is missing.
internal static class UiPins
{
    internal static float? Scale;
    internal static string? Family;
}

/// Fonts, DPI scaling, glyphs and Win32 cosmetics shared by every surface.
public static class Ui
{
    // ponytail: one scale from the primary monitor at start-up; per-monitor
    // re-layout on WM_DPICHANGED if people drag the flyout across monitors.
    public static readonly float Scale = UiPins.Scale ?? Real();
    static readonly float FontPin = Scale / Real(); // 1 in the app; a pinned scale grows the fonts with the layout, as a real display does

    static float Real()
    {
        using var g = Graphics.FromHwnd(IntPtr.Zero);
        return g.DpiX / 96f;
    }

    public static int S(int px) => (int)Math.Round(px * Scale);

    internal static readonly string TextFamily = UiPins.Family ?? Installed("Segoe UI Variable Text") ?? "Segoe UI";
    internal static readonly string DisplayFamily = Installed("Segoe UI Variable Display") ?? "Segoe UI";
    internal static readonly string IconFamily = Installed("Segoe Fluent Icons") ?? "Segoe MDL2 Assets";

    static string? Installed(string name) =>
        FontFamily.Families.Any(f => f.Name == name) ? name : null;

    static readonly Dictionary<(float, bool), Font> FontCache = [];
    static readonly Dictionary<float, Font> IconCache = [];

    public static Font Font(float pt, bool semibold = false) =>
        new(semibold ? (TextFamily == "Segoe UI" ? "Segoe UI Semibold" : TextFamily) : TextFamily, pt * FontPin,
            semibold && TextFamily != "Segoe UI" ? FontStyle.Bold : FontStyle.Regular);

    /// Shared immutable UI font (never dispose).
    internal static Font CachedFont(float pt, bool semibold = false) =>
        FontCache.TryGetValue((pt, semibold), out var f) ? f : FontCache[(pt, semibold)] = Font(pt, semibold);

    public static Font Display(float pt) => new(DisplayFamily, pt, FontStyle.Bold);
    public static Font Icons(float pt) => new(IconFamily, pt);

    /// Shared immutable icon font (never dispose).
    internal static Font CachedIcon(float pt) =>
        IconCache.TryGetValue(pt, out var f) ? f : IconCache[pt] = Icons(pt);

    public const string Refresh = "\uE72C", Settings = "\uE713", More = "\uE712", Terminal = "\uE756",
        Add = "\uE710", People = "\uE716", Back = "\uE72B", Check = "\uE73E", Pin = "\uE718", PinFilled = "\uE840", PinSolid = "\uE841", Close = "\uE711", Chat = "\uE8BD", Switch = "\uE8AB",
        Up = "\uE70E", Down = "\uE70D", Next = "\uE76C";

    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// Dark scrollbars and title bars where Windows supports them; no-ops elsewhere.
    public static void ThemeWindow(Control c, Palette pal)
    {
        _ = SetWindowTheme(c.Handle, pal.IsDark ? "DarkMode_Explorer" : "Explorer", null);
        int dark = pal.IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(c.Handle, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
    }

    public static void RoundCorners(IntPtr hwnd)
    {
        int round = 2; // DWMWCP_ROUND
        _ = DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
    }

    /// Recolours a plain dialog's standard controls to the palette.
    public static void ThemeDialog(Control root, Palette pal)
    {
        root.BackColor = pal.Back;
        root.ForeColor = pal.Text;
        foreach (Control c in root.Controls)
        {
            switch (c)
            {
                case TextBox or NumericUpDown or ComboBox:
                    c.BackColor = pal.Card;
                    c.ForeColor = pal.Text;
                    if (c is TextBox t) t.BorderStyle = BorderStyle.FixedSingle;
                    if (c is NumericUpDown n) n.BorderStyle = BorderStyle.FixedSingle;
                    if (c is ComboBox cb) cb.FlatStyle = FlatStyle.Flat;
                    break;
                case Label l when l.Tag as string == "muted":
                    l.ForeColor = pal.Muted;
                    break;
                case Pill or Toggle:
                    break;
                default:
                    ThemeDialog(c, pal);
                    break;
            }
        }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr hwnd, string? app, string? idList);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}

public enum PillStyle { Primary, Subtle, Icon }

/// Rounded flat button with hover/press states; text, a Fluent glyph, or both.
public sealed class Pill : Control, IButtonControl
{
    public PillStyle Style { get; set; }
    public string Glyph { get; set; } = "";
    /// A small state dot at the pill's top right (null: none).
    public Color? Badge { get; set; }
    /// A highlight sweeping across the icon and label, 0 to 1 left to right (below 0: none).
    public float Shine { get; set; } = -1;
    public DialogResult DialogResult { get; set; }
    bool _hover, _down;
    Tween _hv, _pr, _en = new(1);
    int _cachedTextW = -1;

    public Pill(string text, PillStyle style = PillStyle.Subtle, string glyph = "")
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardDoubleClick, false); // a quick second click is a click, not a lost double-click
        Text = text;
        Style = style;
        Glyph = glyph;
        Cursor = Cursors.Hand;
        Font = Ui.CachedFont(9f, semibold: style == PillStyle.Primary);
        Height = Ui.S(style == PillStyle.Icon ? 28 : 30);
        Width = style == PillStyle.Icon ? Ui.S(28) : MeasureWidth();
        BackColor = Color.Transparent;
    }

    int MeasureWidth()
    {
        var w = TextRenderer.MeasureText(Text, Font).Width + Ui.S(20);
        return Glyph.Length > 0 ? w + Ui.S(20) : w;
    }

    protected override void OnTextChanged(EventArgs e) { _cachedTextW = -1; base.OnTextChanged(e); }
    protected override void OnFontChanged(EventArgs e) { _cachedTextW = -1; base.OnFontChanged(e); }

    public void NotifyDefault(bool value) { }
    public void PerformClick() => OnClick(EventArgs.Empty);

    protected override void OnClick(EventArgs e)
    {
        if (DialogResult != DialogResult.None && FindForm() is { } f) f.DialogResult = DialogResult;
        base.OnClick(e);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Ease(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = _down = false; Ease(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e) { _down = true; Ease(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { _down = false; Ease(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnEnabledChanged(EventArgs e) { Ease(); base.OnEnabledChanged(e); }

    /// Hover and press fade in fast and out a little slower (WinUI's 83ms / 167ms); the press lands at once.
    void Ease()
    {
        var now = Motion.Now;
        var a = _hv.Set(_hover && Enabled ? 1 : 0, _hover ? Motion.Faster : Motion.Fast, Motion.Fade, now);
        var b = _pr.Set(_down ? 1 : 0, _down ? 40 : Motion.Fast, Motion.Fade, now);
        var c = _en.Set(Enabled ? 1 : 0, Motion.Fast, Motion.Fade, now);
        Invalidate();
        if (a || b || c) Animate();
    }

    // A hidden button stops its frames (a refresh runs every minute with the flyout closed); shown again, it resumes.
    void Animate() => Motion.Run(this, now =>
    {
        if (FindForm() is { Visible: false }) return false;
        Invalidate();
        return !_hv.Done(now) || !_pr.Done(now) || !_en.Done(now) || _spinning || !_spinOut.Done(now);
    });

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && (_spinning || !_spinOut.Done(Motion.Now))) Animate();
    }

    /// The glyph turns while true (the refresh button while a refresh runs) and, set false, eases on to upright.
    public bool Spinning
    {
        get => _spinning;
        set
        {
            if (_spinning == value) return;
            var now = Motion.Now;
            if (value)
            {
                if (!Motion.Enabled) return;
                _spinBase = Angle(now);
                _spinFrom = now;
                _spinning = true;
                Animate();
                return;
            }
            var a = Angle(now);
            _spinning = false;
            var rest = Math.Ceiling(a / 360 + 0.0001) * 360;
            if (rest - a < 120) rest += 360; // never a twitch: at least a third of a turn to settle
            _spinOut.From(a, rest, Math.Clamp((rest - a) / 360 * SpinMs * 1.8, 260, 900), Motion.Settle, now);
            Animate();
        }
    }

    const double SpinMs = 750; // one turn
    bool _spinning;
    double _spinBase, _spinFrom;
    Tween _spinOut;

    double Angle(double now) => _spinning ? _spinBase + (now - _spinFrom) / SpinMs * 360 : _spinOut.Value(now) % 360;

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Space or Keys.Enter) PerformClick();
        base.OnKeyUp(e);
    }

    /// The glyph as a path turned about the pill's centre (GDI text cannot rotate); placed as PaintShine places it.
    void PaintTurned(Graphics g, Color color, float angle)
    {
        var icon = Ui.CachedIcon(9f);
        using var path = new GraphicsPath();
        using var fmt = new StringFormat(StringFormat.GenericDefault) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        path.AddString(Glyph, icon.FontFamily, (int)icon.Style, icon.SizeInPoints * g.DpiY / 72f, new RectangleF(0, 0, Width, Height), fmt);
        var box = path.GetBounds();
        using var m = new Matrix();
        m.RotateAt(angle, new PointF(box.X + box.Width / 2, box.Y + box.Height / 2));
        path.Transform(m);
        using var b = new SolidBrush(color);
        var mode = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.FillPath(b, path);
        g.SmoothingMode = mode;
    }

    /// White band over the glyph (and the label, when there is one), drawn as paths so the gradient can fade, same spot as the text.
    void PaintShine(Graphics g, Palette pal, bool label = false, int glyphX = 0, int textX = 0)
    {
        var icon = Ui.CachedIcon(9f);
        using var path = new GraphicsPath();
        // Typographic for the label: the default format pads the left edge, which would sit the glint's text a pixel or two off the drawn text.
        using var fmt = new StringFormat(label ? StringFormat.GenericTypographic : StringFormat.GenericDefault) { Alignment = label ? StringAlignment.Near : StringAlignment.Center, LineAlignment = StringAlignment.Center };
        var glyphBox = label ? new RectangleF(glyphX, 0, Ui.S(14), Height) : new RectangleF(0, 0, Width, Height);
        path.AddString(Glyph, icon.FontFamily, (int)icon.Style, icon.SizeInPoints * g.DpiY / 72f, glyphBox, fmt);
        if (label) path.AddString(Text, Font.FontFamily, (int)Font.Style, Font.SizeInPoints * g.DpiY / 72f, new RectangleF(textX, 0, Width - textX, Height), fmt);
        float w = Width * 0.7f, x = -w + Shine * (Width + w);
        using var br = new LinearGradientBrush(new RectangleF(x, 0, w, Height), Color.Transparent, Color.Transparent, 20f)
        {
            InterpolationColors = new ColorBlend
            {
                // Light: white alone vanishes on the pale card, so the glint is flanked by the text colour.
                Positions = [0f, 0.3f, 0.5f, 0.7f, 1f],
                Colors = pal.IsDark
                    ? [Color.Transparent, Color.FromArgb(120, 255, 255, 255), Color.White, Color.FromArgb(120, 255, 255, 255), Color.Transparent]
                    : [Color.Transparent, Color.FromArgb(200, pal.Text), Color.White, Color.FromArgb(200, pal.Text), Color.Transparent],
            },
        };
        g.FillPath(br, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var pal = Palette.Current;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
        using var path = Ui.Round(r, Ui.S(5));

        var now = Motion.Now;
        double hv = _hv.Value(now), pr = _pr.Value(now), en = _en.Value(now);
        Color fg;
        if (Style == PillStyle.Primary)
        {
            // Rest 255, hover 225, pressed 200 (as before), crossfading to the disabled track.
            var live = Color.FromArgb((int)Math.Round(255 - 30 * hv - 25 * pr), pal.Live);
            if (en >= 1) { if (hv == 0 && pr == 0) g.FillPath(pal.LiveBrush, path); else { using var b = new SolidBrush(live); g.FillPath(b, path); } }
            else
            {
                g.FillPath(pal.TrackBrush, path);
                if (en > 0) { using var b = new SolidBrush(Motion.WithAlpha(live, en)); g.FillPath(b, path); }
            }
            fg = Motion.Lerp(pal.Muted, pal.Back, en);
        }
        else
        {
            if (Style == PillStyle.Subtle) g.FillPath(pal.HoverBrush, path);
            if (hv > 0 && pr < 1) { using var b = new SolidBrush(Motion.WithAlpha(pal.Hover, hv * (1 - pr))); g.FillPath(b, path); }
            if (pr > 0) { using var b = new SolidBrush(Motion.WithAlpha(pal.Pressed, pr)); g.FillPath(b, path); }
            fg = Motion.Lerp(pal.Muted, pal.Text, en);
        }
        if (Focused && ShowFocusCues)
            g.DrawPath(pal.RingPen, path);

        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding;
        if (Style == PillStyle.Icon || Text.Length == 0)
        {
            var glyphColor = Motion.Lerp(pal.Muted, pal.Text, hv);
            var angle = Angle(now);
            if (_spinning || angle % 360 != 0) PaintTurned(g, glyphColor, (float)angle);
            else TextRenderer.DrawText(g, Glyph, Ui.CachedIcon(9f), ClientRectangle, glyphColor, flags | TextFormatFlags.HorizontalCenter);
            if (Shine >= 0) PaintShine(g, pal);
            if (Badge is { } dot)
            {
                using var b = new SolidBrush(dot);
                float d = Ui.S(6);
                g.FillEllipse(b, Width - d - Ui.S(4), Ui.S(4), d, d);
            }
            return;
        }
        if (Glyph.Length > 0)
        {
            var textW = _cachedTextW >= 0 ? _cachedTextW : _cachedTextW = TextRenderer.MeasureText(g, Text, Font, Size.Empty, TextFormatFlags.NoPadding).Width;
            var x = (Width - textW - Ui.S(18)) / 2;
            TextRenderer.DrawText(g, Glyph, Ui.CachedIcon(9f), new Rectangle(x, 0, Ui.S(14), Height), fg, flags);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(x + Ui.S(18), 0, textW + Ui.S(2), Height), fg, flags);
            if (Shine >= 0) PaintShine(g, pal, label: true, glyphX: x, textX: x + Ui.S(18));
            if (Badge is { } dot)
            {
                using var b = new SolidBrush(dot);
                float d = Ui.S(6);
                g.FillEllipse(b, Width - d - Ui.S(6), Ui.S(6), d, d);
            }
            return;
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, fg, flags | TextFormatFlags.HorizontalCenter);
    }
}

/// Windows 11–style on/off switch with an optional caption to its right.
public sealed class Toggle : Control
{
    bool _checked;
    public event EventHandler? CheckedChanged;

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            // The knob glides and the track crossfades; set before the switch is on screen, it simply is.
            // The colour flips first and fast (83ms, linear); the knob glides after it on Windows' entering curve (167ms).
            if (IsHandleCreated && Visible)
            {
                var a = _k.Set(value ? 1 : 0, Motion.Fast, Motion.Enter);
                var b = _c.Set(value ? 1 : 0, Motion.Faster, Linear);
                if (a || b) Motion.Run(this, now => { Invalidate(); return !_k.Done(now) || !_c.Done(now); });
            }
            else { _k.Snap(value ? 1 : 0); _c.Snap(value ? 1 : 0); }
            Invalidate();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    Tween _k, _c;
    static readonly Func<double, double> Linear = p => p;

    public Toggle(string text)
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardDoubleClick, false); // a quick second click is a click, not a lost double-click
        Text = text;
        Font = Ui.CachedFont(8.5f);
        Cursor = Cursors.Hand;
        BackColor = Color.Transparent;
        Height = Ui.S(22);
        Width = Ui.S(42) + TextRenderer.MeasureText(text, Font).Width;
    }

    protected override void OnClick(EventArgs e) { Focus(); Checked = !Checked; base.OnClick(e); }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space) Checked = !Checked;
        base.OnKeyUp(e);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var pal = Palette.Current;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = Ui.S(32), h = Ui.S(16), y = (Height - h) / 2f;
        using var track = Ui.Round(new RectangleF(1, y, w, h), h / 2);
        var now = Motion.Now;
        var t = _k.Value(now);
        var tc = _c.Value(now);
        if (tc < 1) { if (tc <= 0) g.DrawPath(pal.MutedPen, track); else { using var p = new Pen(Motion.WithAlpha(pal.Muted, 1 - tc), Math.Max(1, Ui.S(1))); g.DrawPath(p, track); } }
        if (tc >= 1) g.FillPath(pal.LiveBrush, track);
        else if (tc > 0) { using var b = new SolidBrush(Motion.WithAlpha(pal.Live, tc)); g.FillPath(b, track); }
        if (Focused && ShowFocusCues)
        {
            using var focus = new Pen(pal.Text, Math.Max(1, Ui.S(1))) { DashStyle = DashStyle.Dot };
            g.DrawPath(focus, track);
        }
        float k = h - Ui.S(7);
        float x0 = 1 + Ui.S(4), x1 = 1 + w - k - Ui.S(4);
        var kx = x0 + (x1 - x0) * (float)t;
        if (tc <= 0) g.FillEllipse(pal.MutedBrush, kx, y + (h - k) / 2, k, k);
        else if (tc >= 1) g.FillEllipse(pal.BackBrush, kx, y + (h - k) / 2, k, k);
        else { using var kb = new SolidBrush(Motion.Lerp(pal.Muted, pal.Back, tc)); g.FillEllipse(kb, kx, y + (h - k) / 2, k, k); }
        TextRenderer.DrawText(g, Text, Font, new Point((int)w + Ui.S(8), (Height - Font.Height) / 2), pal.Muted, TextFormatFlags.NoPadding);
    }
}

/// Palette-aware context menus (the default renderer is always light).
public sealed class MenuRenderer(Palette pal) : ToolStripProfessionalRenderer(new MenuColors(pal))
{
    public static void Apply(ToolStrip menu)
    {
        var pal = Palette.Current;
        menu.Renderer = new MenuRenderer(pal);
        menu.Font = Ui.CachedFont(9f);
        menu.ForeColor = pal.Text;
        menu.Padding = new Padding(Ui.S(4));
        foreach (ToolStripItem item in menu.Items)
        {
            item.Padding = new Padding(Ui.S(4), Ui.S(4), Ui.S(4), Ui.S(4));
            if (item is ToolStripMenuItem { HasDropDownItems: true } m) Apply(m.DropDown);
        }
    }

    /// One-shot menu: disposed after it closes and the clicked item's handler has run. Queued on
    /// the menu itself (it has a handle once shown): the control that opened it may be gone by
    /// then, since a dashboard refresh disposes every row.
    public static void DisposeOnClose(ContextMenuStrip menu) => menu.Closed += (_, _) =>
    {
        if (!menu.IsDisposed && menu.IsHandleCreated) menu.BeginInvoke(menu.Dispose);
    };

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? pal.Text : pal.Muted;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = pal.Muted;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        TextRenderer.DrawText(e.Graphics, Ui.Check, Ui.CachedIcon(9f), e.ImageRectangle, pal.Text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    sealed class MenuColors(Palette p) : ProfessionalColorTable
    {
        Color Popup => p.IsDark ? Color.FromArgb(0x1C, 0x1C, 0x1E) : Color.FromArgb(0xFB, 0xFB, 0xFC);
        Color Sel => p.IsDark ? Color.FromArgb(0x2E, 0x2E, 0x31) : Color.FromArgb(0xE9, 0xE9, 0xEC);
        public override Color ToolStripDropDownBackground => Popup;
        public override Color ImageMarginGradientBegin => Popup;
        public override Color ImageMarginGradientMiddle => Popup;
        public override Color ImageMarginGradientEnd => Popup;
        public override Color MenuBorder => p.Border;
        public override Color MenuItemBorder => Sel;
        public override Color MenuItemSelected => Sel;
        public override Color MenuItemSelectedGradientBegin => Sel;
        public override Color MenuItemSelectedGradientEnd => Sel;
        public override Color MenuItemPressedGradientBegin => Sel;
        public override Color MenuItemPressedGradientEnd => Sel;
        public override Color CheckBackground => Popup;
        public override Color CheckSelectedBackground => Sel;
        public override Color CheckPressedBackground => Sel;
        public override Color SeparatorDark => p.Border;
        public override Color SeparatorLight => p.Border;
    }
}
