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
        FocusVisualStyle = FocusRing;
    }

    /// The click's work, for Space and Enter.
    protected virtual void KeyPress() { }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter && IsEnabled) { KeyPress(); e.Handled = true; }
        base.OnKeyDown(e);
    }

    /// The keyboard focus mark: the accent's outline just outside the element, shown only when Tab put the focus there.
    internal static Style FocusRing => Look.Current.IsDark ? RingDark : RingLight;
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
    /// Of the button that matters, other colours than the panel's own.
    public SolidColorBrush? Ground, Words;
    /// Its page is the one that shows: an icon the other way round.
    public bool Lit { get => _lit; set { if (_lit == value) return; _lit = value; InvalidateVisual(); } }
    bool _lit;
    /// A short line over the icon.
    public bool Capped { get => _capped; set { if (_capped == value) return; _capped = value; InvalidateVisual(); } }
    bool _capped;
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

    /// Its words; of an icon, the name it was given, or what its tip says. One in a line that is on its way out does nothing.
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new Told(this)
    {
        Says = () => System.Windows.Automation.AutomationProperties.GetName(this) is { Length: > 0 } given ? given : Text.Length > 0 ? Text : ToolTip as string ?? "",
        Click = () => () => { if (VisualTreeHelper.GetParent(this) is not LineRow { IsHitTestVisible: false }) PerformClick(); },
    };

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
            var act = (Ground ?? look.Act).Color;
            var live = Color.FromArgb((byte)Math.Round(255 - 30 * hv - 25 * pr), act.R, act.G, act.B);
            if (en < 1) dc.DrawGeometry(look.Track, null, shape);
            if (en > 0) dc.DrawGeometry(Look.B(Look.WithAlpha(live, en)), null, shape);
            fg = Look.Lerp(look.Muted.Color, (Words ?? look.OnAct).Color, en);
        }
        else
        {
            if (_lit) dc.DrawGeometry(look.Act, null, shape);
            else if (Style == PillStyle.Subtle) dc.DrawGeometry(look.Hover, null, shape);
            if (hv > 0 && pr < 1) dc.DrawGeometry(Look.Fade(look.Hover, hv * (1 - pr)), null, shape);
            if (pr > 0) dc.DrawGeometry(Look.Fade(look.Pressed, pr), null, shape);
            fg = Look.Lerp(look.Muted.Color, look.Text.Color, en);
        }

        var ppd = Ppd;
        if (Style == PillStyle.Icon || _text.Length == 0)
        {
            var glyph = Ink.Line(_glyph, 9, false, _lit ? look.OnAct : Look.B(Look.Lerp(look.Muted.Color, look.Text.Color, hv)), ppd, icon: true);
            var angle = Angle(now);
            var turned = _spinning || angle % 360 != 0;
            if (turned) dc.PushTransform(new RotateTransform(angle, w / 2, h / 2));
            Point at = new((w - glyph.Width) / 2, (h - glyph.Height) / 2 + (_capped ? 2 : 0));
            dc.DrawText(glyph, at);
            if (_glyph == Ui.PinFilled) dc.DrawText(Ink.Line(Ui.PinSolid, 9, false, Look.B(Look.Lerp(look.Muted.Color, look.Text.Color, hv)), ppd, icon: true), at); // the font has its outline and its filling apart
            if (turned) dc.Pop();
            if (_capped) dc.DrawRoundedRectangle(Look.B(Look.Lerp(look.Muted.Color, look.Text.Color, hv)), null, new Rect((w - 12) / 2, 6, 12, 1.5), 0.75, 0.75);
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
