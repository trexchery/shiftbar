using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// A drawn element: its picture is recorded once per change and composed on the GPU; animations re-record only it.
internal abstract class Drawn : FrameworkElement
{
    protected double Ppd => VisualTreeHelper.GetDpi(this).PixelsPerDip;

    /// Re-records the picture every frame while `more` says something still moves.
    protected void Animate(Func<double, bool> more) => Frames.Run(this, now =>
    {
        InvalidateVisual();
        return more(now);
    });

    /// Tab reaches it, as it reached the WinForms controls; Space or Enter does what a click does.
    protected void Keyboardable()
    {
        Focusable = true;
        FocusVisualStyle = Look.Current.IsDark ? RingDark : RingLight;
    }

    /// The click's work, for Space and Enter.
    protected virtual void KeyPress() { }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter && IsEnabled) { KeyPress(); e.Handled = true; }
        base.OnKeyDown(e);
    }

    /// The keyboard focus mark: the accent's outline just outside the element, shown only when Tab put the focus there.
    static Style? _ringDark, _ringLight;
    static Style RingDark => _ringDark ??= MakeRing(Look.Current.Live);
    static Style RingLight => _ringLight ??= MakeRing(Look.Current.Live);

    static Style MakeRing(Brush accent)
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        border.SetValue(Border.BorderBrushProperty, accent);
        border.SetValue(MarginProperty, new Thickness(-2));
        var style = new Style();
        style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate { VisualTree = border }));
        style.Seal();
        return style;
    }

    protected static Geometry Round(Rect r, double radius)
    {
        var g = new RectangleGeometry(r, radius, radius);
        g.Freeze();
        return g;
    }
}

/// Rounded flat button with hover/press states; text, a Fluent glyph, or both. The flyout's version of the WinForms Pill.
internal sealed class Pill : Drawn
{
    public PillStyle Style { get; }
    string _glyph, _text;
    public string Glyph { get => _glyph; set { _glyph = value; InvalidateVisual(); } }
    public string Text { get => _text; set { _text = value; _textW = -1; InvalidateVisual(); } }
    /// A small state dot at the pill's top right (null: none).
    public Color? Badge { get; set; }
    /// Its page is the one that shows (an icon in full colour, on a quiet ground).
    public bool Lit { get => _lit; set { if (_lit == value) return; _lit = value; InvalidateVisual(); } }
    bool _lit;
    public event Action? Click;

    readonly double _pt;
    readonly bool _semibold;
    bool _hover, _down;
    Tween _hv, _pr, _en = new(1);
    double _textW = -1;

    public Pill(string text, PillStyle style = PillStyle.Subtle, string glyph = "", double pt = 9, bool? semibold = null, double? height = null)
    {
        _text = text;
        _glyph = glyph;
        Style = style;
        _pt = pt;
        _semibold = semibold ?? style == PillStyle.Primary;
        Cursor = Cursors.Hand;
        Keyboardable();
        Height = height ?? (style == PillStyle.Icon ? 28 : 30);
        Width = style == PillStyle.Icon ? 28 : PreferredWidth;
        ToolTipService.SetShowOnDisabled(this, true);
        ToolTipService.SetInitialShowDelay(this, 500);
        IsEnabledChanged += (_, _) => Ease();
    }

    public double PreferredWidth => TextW + 20 + (_glyph.Length > 0 ? 20 : 0);
    double TextW => _textW >= 0 ? _textW : _textW = Ink.Width(_text, _pt, _semibold);

    public void PerformClick() => Click?.Invoke();
    protected override void KeyPress() => PerformClick();

    protected override void OnMouseEnter(MouseEventArgs e) { _hover = true; Ease(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(MouseEventArgs e) { _hover = false; if (!IsMouseCaptured) _down = false; Ease(); base.OnMouseLeave(e); }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        _down = true;
        CaptureMouse();
        Ease();
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var was = _down && IsMouseCaptured;
        _down = false;
        ReleaseMouseCapture();
        Ease();
        e.Handled = true;
        var p = e.GetPosition(this);
        if (was && p.X >= 0 && p.Y >= 0 && p.X < ActualWidth && p.Y < ActualHeight) Click?.Invoke();
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { if (_down) { _down = false; Ease(); } base.OnLostMouseCapture(e); }

    /// Hover and press fade in fast and out a little slower (WinUI's 83ms / 167ms); the press lands at once.
    void Ease()
    {
        var now = Motion.Now;
        var a = _hv.Set(_hover && IsEnabled ? 1 : 0, _hover ? Motion.Faster : Motion.Fast, Motion.Fade, now);
        var b = _pr.Set(_down ? 1 : 0, _down ? 40 : Motion.Fast, Motion.Fade, now);
        var c = _en.Set(IsEnabled ? 1 : 0, Motion.Fast, Motion.Fade, now);
        InvalidateVisual();
        if (a || b || c) Run();
    }

    void Run() => Animate(now => !_hv.Done(now) || !_pr.Done(now) || !_en.Done(now) || _spinning || !_spinOut.Done(now));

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
                if (IsVisible) Run();
                return;
            }
            var a = Angle(now);
            _spinning = false;
            var rest = Math.Ceiling(a / 360 + 0.0001) * 360;
            if (rest - a < 120) rest += 360; // never a twitch: at least a third of a turn to settle
            _spinOut.From(a, rest, Math.Clamp((rest - a) / 360 * SpinMs * 1.8, 260, 900), Motion.Settle, now);
            if (IsVisible) Run();
        }
    }

    /// Shown again (a refresh runs with the flyout closed): a spin still going picks its frames back up.
    internal void Resume() { if (_spinning || !_spinOut.Done(Motion.Now)) Run(); }

    const double SpinMs = 750;
    bool _spinning;
    double _spinBase, _spinFrom;
    Tween _spinOut;

    double Angle(double now) => _spinning ? _spinBase + (now - _spinFrom) / SpinMs * 360 : _spinOut.Value(now) % 360;

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        double w = ActualWidth, h = ActualHeight;
        var shape = Round(new Rect(0.5, 0.5, Math.Max(0, w - 1), Math.Max(0, h - 1)), 5);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // the whole pill takes the pointer
        var now = Motion.Now;
        double hv = _hv.Value(now), pr = _pr.Value(now), en = _en.Value(now);
        Color fg;
        if (Style == PillStyle.Primary)
        {
            // Rest 255, hover 225, pressed 200, crossfading to the disabled track.
            var live = Color.FromArgb((byte)Math.Round(255 - 30 * hv - 25 * pr), look.Act.Color.R, look.Act.Color.G, look.Act.Color.B);
            if (en < 1) dc.DrawGeometry(look.Track, null, shape);
            if (en > 0) dc.DrawGeometry(Look.B(Look.WithAlpha(live, en)), null, shape);
            fg = Look.Lerp(look.Muted.Color, look.OnAct.Color, en);
        }
        else
        {
            if (Style == PillStyle.Subtle || _lit) dc.DrawGeometry(look.Hover, null, shape);
            if (hv > 0 && pr < 1) dc.DrawGeometry(Look.Fade(look.Hover, hv * (1 - pr)), null, shape);
            if (pr > 0) dc.DrawGeometry(Look.Fade(look.Pressed, pr), null, shape);
            fg = Look.Lerp(look.Muted.Color, look.Text.Color, en);
        }

        var ppd = Ppd;
        if (Style == PillStyle.Icon || _text.Length == 0)
        {
            var glyph = Ink.Line(_glyph, 9, false, Look.B(Look.Lerp(look.Muted.Color, look.Text.Color, _lit ? 1 : hv)), ppd, icon: true);
            var angle = Angle(now);
            var turned = _spinning || angle % 360 != 0;
            if (turned) dc.PushTransform(new RotateTransform(angle, w / 2, h / 2));
            dc.DrawText(glyph, new Point((w - glyph.Width) / 2, (h - glyph.Height) / 2));
            if (turned) dc.Pop();
            if (Badge is { } dot) dc.DrawEllipse(Look.B(dot), null, new Point(w - 4 - 3, 4 + 3), 3, 3);
            return;
        }
        var fgBrush = Look.B(fg);
        var text = Ink.Line(_text, _pt, _semibold, fgBrush, ppd);
        if (_glyph.Length > 0)
        {
            var x = (w - TextW - 18) / 2;
            var g = Ink.Line(_glyph, 9, false, fgBrush, ppd, icon: true);
            dc.DrawText(g, new Point(x + (14 - g.Width) / 2, (h - g.Height) / 2));
            dc.DrawText(text, new Point(x + 18, (h - text.Height) / 2));
            if (Badge is { } dot) dc.DrawEllipse(Look.B(dot), null, new Point(w - 6 - 3, 6 + 3), 3, 3);
            return;
        }
        dc.DrawText(text, new Point((w - text.Width) / 2, (h - text.Height) / 2));
    }
}

/// Windows 11–style on/off switch with an optional caption to its right.
internal sealed class Toggle : Drawn
{
    bool _checked;
    public event EventHandler? CheckedChanged;
    readonly string _text;
    Tween _k, _c;
    static readonly Func<double, double> Linear = p => p;

    public Toggle(string text = "")
    {
        _text = text;
        Cursor = Cursors.Hand;
        Keyboardable();
        Height = 22;
        Width = 42 + (text.Length > 0 ? Ink.Width(text, 8.5) : 0);
    }

    public bool Checked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            // The colour flips first and fast (83ms, linear); the knob glides after it on Windows' entering curve (167ms).
            if (IsVisible)
            {
                var a = _k.Set(value ? 1 : 0, Motion.Fast, Motion.Enter);
                var b = _c.Set(value ? 1 : 0, Motion.Faster, Linear);
                if (a || b) Animate(now => !_k.Done(now) || !_c.Done(now));
            }
            else { _k.Snap(value ? 1 : 0); _c.Snap(value ? 1 : 0); }
            InvalidateVisual();
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    bool _down;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { _down = true; CaptureMouse(); e.Handled = true; base.OnMouseLeftButtonDown(e); }

    protected override void KeyPress() => Checked = !Checked;

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var was = _down && IsMouseCaptured;
        _down = false;
        ReleaseMouseCapture();
        e.Handled = true;
        var p = e.GetPosition(this);
        if (was && p.X >= 0 && p.Y >= 0 && p.X < ActualWidth && p.Y < ActualHeight) Checked = !Checked;
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var look = Look.Current;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        // GDI+ filled and outlined 32 x 16 as 33 x 17 on whole pixels: the same here, on and off alike.
        double w = 33, h = 17, y = Math.Floor((ActualHeight - h) / 2 + 1); // GDI+'s 16 px track, half a pixel fuller each way
        var track = Round(new Rect(1, y, w, h), h / 2);
        var now = Motion.Now;
        var t = _k.Value(now);
        var tc = _c.Value(now);
        if (tc < 1) dc.DrawGeometry(null, tc <= 0 ? look.MutedPen : Look.P(Look.Fade(look.Muted, 1 - tc), 1), Round(new Rect(1.5, y + 0.5, w - 1, h - 1), (h - 1) / 2));
        if (tc > 0) dc.DrawGeometry(Look.Fade(look.Live, tc), null, track);
        double k = 9, x0 = 1 + 4, x1 = 1 + w - k - 4;
        var kx = x0 + (x1 - x0) * t;
        dc.DrawEllipse(Look.B(Look.Lerp(look.Muted.Color, look.Back.Color, tc)), null, new Point(kx + k / 2, y + h / 2), k / 2, k / 2);
        if (_text.Length > 0)
        {
            var ft = Ink.Line(_text, 8.5, false, look.Muted, Ppd);
            dc.DrawText(ft, new Point(40, (ActualHeight - ft.Height) / 2));
        }
    }
}
