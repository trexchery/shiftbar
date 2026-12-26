using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// The flyout's motion, all of it on the card's own layers (opacity and moves the GPU composes): opening, the card rises
/// in while its rows follow one after another and their meters fill; closing, it sinks away; settings, the card reshapes
/// while the accounts hand over to the settings. Every control stays live throughout: a click lands where it looks.
internal sealed partial class Flyout
{
    /// The opening's feel, as numbers (kept from the approved WinForms motion). WinFade/WinMs: how fast the card appears
    /// and rises `WinRise`; each row starts `Stagger` ms after the one above (rows past `StaggerRows` come with the last of
    /// those), rising `ItemRise` over `ItemMs`; the meters fill over `SweepMs` from `SweepFrom` of their reading, the first
    /// row's at `SweepAt`; the footer fades in last, from `FooterAt`. Closing: `CloseMs`, sinking `CloseDrop`.
    internal sealed record OpenStyle(double WinMs, double WinFadeMs, double WinRise, double FirstDelay, double Stagger, int StaggerRows,
        double ItemMs, double ItemRise, double SweepAt, double SweepMs, double SweepFrom, double FooterAt, double FooterMs,
        double CloseMs, double CloseDrop, double SettingsMs);

    internal static readonly OpenStyle Cascade = new(WinMs: 250, WinFadeMs: 83, WinRise: 16, FirstDelay: 20, Stagger: 30, StaggerRows: 4,
        ItemMs: 167, ItemRise: 6, SweepAt: 90, SweepMs: 200, SweepFrom: 0.15, FooterAt: 120, FooterMs: 120, CloseMs: 120, CloseDrop: 8,
        SettingsMs: 260);

    [ThreadStatic] static OpenStyle? _style;
    internal static OpenStyle Style { get => _style ?? Cascade; set => _style = value; }

    /// A reopen this soon after closing is a correction, not a new look: it only fades in.
    const double WarmReopenMs = 2000;
    double _closedAt = double.MinValue;

    bool _opening, _closing;
    double _t0, _openEnd, _fromAlpha, _fromRise;
    readonly List<(UIElement El, TranslateTransform Shift, double Delay, double Ms, double Rise)> _intro = [];
    Action? _afterOpen;
    (Snapshot? Snap, string? Error, IReadOnlyList<ProjectMapping>? Projects, IReadOnlyList<LiveSession>? Sessions, double Line)? _pendingRender;

    internal bool IsOpening => _opening;
    internal bool IsMorphing => _morph != null;
    internal double CardOpacity => _host.Opacity;
    internal double CardRise => _rise.Y;
    internal double CardHeight => _card.ActualHeight;
    internal double CardWidth => _card.ActualWidth;

    void SetHost(double alpha, double rise)
    {
        _host.Opacity = alpha;
        _rise.Y = rise;
    }

    void StopMotion()
    {
        Frames.Stop(this);
        EndIntro();
        FinishMorph();
        _opening = false;
        if (_closing) { _closing = false; PassThrough(false); }
    }

    // ---- Opening ----

    public void ShowNearTray() => ShowNearTray(null);

    /// Opens at the tray: the card rises and fades in, its rows follow top to bottom and their meters fill.
    /// Windows' animations off: it simply appears.
    public void ShowNearTray(Action? afterOpen)
    {
        if (_warming) { _warming = false; if (IsVisible) Hide(); ShowActivated = TestCorner == null; }
        _afterOpen = afterOpen;
        FinishMorph();
        if (Visible && !_opening)
        {
            PlaceAtTray();
            if (TestCorner == null) Activate();
            FlushAfterOpen();
            return;
        }
        if (_opening) { if (TestCorner == null) Activate(); return; }
        var rebound = _closing;
        if (!rebound) PlaceAtTray();
        if (!Motion.Enabled)
        {
            StopMotion();
            SetHost(1, 0);
            ShowNow();
            FlushAfterOpen();
            return;
        }
        var warm = rebound || Motion.Now - _closedAt < WarmReopenMs;
        var fromAlpha = rebound ? _host.Opacity : 0;
        var fromRise = rebound ? _rise.Y : warm ? 0 : Style.WinRise;
        Frames.Stop(this);
        if (_closing) { _closing = false; PassThrough(false); }
        BeginOpen(fromAlpha, fromRise, cascade: !warm);
        ShowNow();
    }

    void ShowNow()
    {
        _refresh.Resume(); // a refresh that began while hidden spins from the first frame
        if (TestCorner != null) ShowActivated = false;
        if (!IsVisible) Show();
        NotifyVisible();
        if (TestCorner == null) Activate();
    }

    /// The card at its first frame, its rows (those in view) placed for their entrance.
    void BeginOpen(double fromAlpha, double fromRise, bool cascade)
    {
        var s = Style;
        _opening = true;
        _t0 = Motion.Now;
        _fromAlpha = fromAlpha;
        _fromRise = fromRise;
        EndIntro();
        if (cascade && _settings == null)
        {
            UpdateLayout();
            var view = _scroll.ActualHeight > 0 ? _scroll.ActualHeight : CardCap;
            var rowIndex = 0;
            foreach (UIElement c in _list.Children)
            {
                if (c.Visibility != Visibility.Visible) continue;
                var y = c.TranslatePoint(new Point(0, 0), _list).Y - _scroll.Offset;
                if (y >= view) break;
                // A section label comes with the row under it; rows past the cap arrive together with the last capped one.
                var slot = Math.Min(rowIndex, Math.Max(0, s.StaggerRows - 1));
                AddIntro(c, s.FirstDelay + slot * s.Stagger, s.ItemMs, s.ItemRise);
                if (c is not System.Windows.Controls.TextBlock { Tag: "section" }) rowIndex++;
                if (c is AccountRow row) row.BeginIntro(s.SweepAt + slot * s.Stagger, _t0, s.SweepMs, s.SweepFrom);
            }
            if (s.FooterAt >= 0) AddIntro(_footer, s.FooterAt, s.FooterMs, 0);
        }
        _openEnd = s.WinMs;
        foreach (var it in _intro) _openEnd = Math.Max(_openEnd, it.Delay + it.Ms);
        StepOpen(_t0);
        Frames.Run(this, now => { try { return StepOpen(now); } catch { LandOpen(); throw; } }); // a failed frame still lands it
    }

    void AddIntro(UIElement el, double delay, double ms, double rise)
    {
        var shift = new TranslateTransform();
        el.RenderTransform = shift;
        el.Opacity = 0;
        _intro.Add((el, shift, delay, Math.Max(1, ms), rise));
    }

    void EndIntro()
    {
        foreach (var it in _intro)
        {
            it.El.Opacity = 1;
            if (it.El.RenderTransform == it.Shift) it.El.RenderTransform = Transform.Identity;
        }
        _intro.Clear();
    }

    bool StepOpen(double now)
    {
        if (!_opening) return false;
        var s = Style;
        var t = now - _t0;
        var fade = Math.Clamp(t / s.WinFadeMs, 0, 1); // linear and short: never a ghost of the panel
        var rise = Motion.Enter(Math.Clamp(t / s.WinMs, 0, 1));
        SetHost(_fromAlpha + (1 - _fromAlpha) * fade, _fromRise * (1 - rise));
        foreach (var it in _intro)
        {
            var p = Math.Clamp((t - it.Delay) / it.Ms, 0, 1);
            it.El.Opacity = Motion.Fade(Math.Clamp(p * 1.6, 0, 1));
            it.Shift.Y = (1 - Motion.Enter(p)) * it.Rise;
        }
        if (t < _openEnd) return true;
        LandOpen();
        return false;
    }

    void LandOpen()
    {
        _opening = false;
        EndIntro();
        SetHost(1, 0);
        FlushAfterOpen();
    }

    /// Ends an opening at once (a click on a row while it comes in).
    void SnapOpen()
    {
        if (!_opening) return;
        Frames.Stop(this);
        LandOpen();
    }

    internal void EndOpenForTest() => SnapOpen();

    void FlushAfterOpen()
    {
        if (_pendingRender is { } p)
        {
            _pendingRender = null;
            Render(p.Snap, p.Error, p.Projects, p.Sessions, p.Line);
        }
        var cb = _afterOpen;
        _afterOpen = null;
        cb?.Invoke();
    }

    // ---- Closing ----

    double _closeFromAlpha, _closeFromRise;

    /// Sinks and fades away (quicker than it came: leaving should never be in the way). Pinned or with animations off: hides.
    public void Dismiss()
    {
        if (!Visible) return;
        DismissStarted?.Invoke();
        FinishMorph();
        if (Pinned || !Motion.Enabled) { HideNow(); return; }
        _afterOpen = null;
        if (_opening) { Frames.Stop(this); _opening = false; } // reverse from where the opening is
        _closeFromAlpha = _host.Opacity;
        _closeFromRise = _rise.Y;
        _closing = true;
        PassThrough(true); // a click on the fading card belongs to whatever is under it
        _t0 = Motion.Now;
        NotifyVisible();
        Frames.Run(this, now => { try { return StepClose(now); } catch { HideNow(); throw; } });
    }

    bool StepClose(double now)
    {
        if (!_closing) return false;
        var s = Style;
        var p = Math.Clamp((now - _t0) / s.CloseMs, 0, 1);
        var e = Motion.Exit(p);
        SetHost(_closeFromAlpha * (1 - e), _closeFromRise + (s.CloseDrop - _closeFromRise) * e);
        if (p < 1) return true;
        HideNow();
        return false;
    }

    /// Off the screen now: the motion ends, the card is put back for next time.
    void HideNow()
    {
        Frames.Stop(this);
        var wasClosing = _closing;
        _closing = false;
        _opening = false;
        EndIntro();
        FinishMorph();
        PassThrough(false);
        if (IsVisible) Hide();
        if (wasClosing || Motion.Enabled) _closedAt = Motion.Now;
        SetHost(0, 0);
        NotifyVisible();
        ResetHiddenState();
        if (_pendingRender is { } p) { _pendingRender = null; Render(p.Snap, p.Error, p.Projects, p.Sessions, p.Line); } // hidden: ready for next time
    }

    void PassThrough(bool on)
    {
        if (!IsHandleCreated) return;
        const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20;
        var h = Handle;
        var ex = GetWindowLong(h, GWL_EXSTYLE);
        var want = on ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
        if (want != ex) SetWindowLong(h, GWL_EXSTYLE, want);
    }

    // ---- Accounts ⇄ settings ----

    sealed class Morphing(UIElement from, UIElement to, double w0, double w1, double h0, double h1, int dir)
    {
        public readonly UIElement From = from, To = to;
        public readonly double W0 = w0, W1 = w1, H0 = h0, H1 = h1;
        public readonly int Dir = dir;
        public readonly TranslateTransform FromShift = new(), ToShift = new();
        public double T0;
        public string? Title; // the header's new name, put up when the new content starts to show
    }

    Morphing? _morph;

    /// Settings built ahead, while the flyout is idle: in the card, collapsed, laid out, so opening them is a show.
    public void WarmSettings(SettingsPanel panel)
    {
        if (_warm == panel || _disposed) return;
        if (_warm is { } old && old != _settings) _content.Children.Remove(old);
        _warm = panel;
        if (panel.Parent == _content) return;
        panel.Visibility = Visibility.Collapsed;
        _content.Children.Add(panel);
    }

    /// Settings in place of the accounts, the card widened to fit them; Cancel, Save or Escape bring the accounts back.
    public void ShowSettings(SettingsPanel panel)
    {
        SnapOpen();
        FinishMorph();
        FinishReshape();
        if (_settings == panel) return;
        var from = (UIElement?)_settings ?? _accounts;
        if (_settings != null) CloseSettingsNow(); // another panel: straight across
        if (panel.Parent != _content) { if (panel.Parent is System.Windows.Controls.Panel p) p.Children.Remove(panel); _content.Children.Add(panel); }
        _settings = panel;
        _status.Visibility = Visibility.Hidden;
        System.Windows.Controls.Canvas.SetTop(_title, 17); // the summary is about what settings cover
        Swap(from, panel, SettingsPanel.BaseWidth + 2, 1, "Settings");
        if (_morph == null) Split();
        panel.FocusSearch();
    }

    public void CloseSettings()
    {
        if (_settings is not { } panel) return;
        FinishMorph();
        _settings = null;
        _status.Visibility = Visibility.Visible;
        System.Windows.Controls.Canvas.SetTop(_title, 8);
        Split();
        Swap(panel, _accounts, HomeWidth, -1, "Shiftbar");
        if (_morph != null) _rail.Opacity = _pills.Opacity = 0; // they come with the accounts
        if (panel.IsKeyboardFocusWithin) Keyboard.ClearFocus();
    }

    void CloseSettingsNow()
    {
        if (_settings is not { } panel) return;
        _settings = null;
        panel.Visibility = Visibility.Collapsed;
        if (panel != _warm) _content.Children.Remove(panel);
        _accounts.Visibility = Visibility.Visible;
        _status.Visibility = Visibility.Visible;
        System.Windows.Controls.Canvas.SetTop(_title, 8);
        _card.Width = HomeWidth;
        _title.Text = "Shiftbar";
        Split();
    }

    /// One content for the other: the card reshapes on the settling curve while the old content slides out and the new
    /// slides in (`dir` 1: forward into settings, -1: back). The card's right and bottom stay put (the tray's corner).
    void Swap(UIElement from, UIElement to, double width, int dir, string title)
    {
        var h0 = _card.ActualHeight;
        var w0 = _card.ActualWidth;
        to.Visibility = Visibility.Visible;
        if (!Motion.Enabled || !IsVisible || _closing || w0 <= 0)
        {
            _title.Text = title;
            from.Visibility = Visibility.Collapsed;
            if (from is SettingsPanel gone && gone != _warm) _content.Children.Remove(gone);
            _card.Width = width;
            _card.Height = double.NaN;
            return;
        }
        // The new size, measured with the new content alone.
        from.Visibility = Visibility.Collapsed;
        _card.Width = width;
        _card.Height = double.NaN;
        _card.Measure(new Size(width, CardCap));
        var h1 = Math.Min(_card.DesiredSize.Height, CardCap);
        from.Visibility = Visibility.Visible;
        var m = new Morphing(from, to, w0, width, h0, h1, dir) { T0 = Motion.Now, Title = title };
        from.RenderTransform = m.FromShift;
        to.RenderTransform = m.ToShift;
        // The outgoing content keeps its size while the card changes under it; the incoming one is laid out at its final size.
        // The outgoing content stays under the header; the incoming one keeps its bottom bar (Cancel and Save) on the card's bottom edge.
        if (from is FrameworkElement ff) { ff.Width = ff.ActualWidth; ff.Height = ff.ActualHeight; ff.HorizontalAlignment = HorizontalAlignment.Right; ff.VerticalAlignment = VerticalAlignment.Top; }
        if (to is FrameworkElement tf) { tf.Width = width - 2; tf.Height = h1 - 2 - _header.Height; tf.HorizontalAlignment = HorizontalAlignment.Right; tf.VerticalAlignment = VerticalAlignment.Bottom; } // both on the fixed right edge: nothing cut while the width glides
        _morph = m;
        StepMorph(m.T0);
        Frames.Run(_card, StepMorph);
    }

    bool StepMorph(double now)
    {
        if (_morph is not { } m) return false;
        var p = Math.Clamp((now - m.T0) / Style.SettingsMs, 0, 1);
        var e = Motion.Settle(p);
        _card.Width = m.W0 + (m.W1 - m.W0) * e;
        _card.Height = m.H0 + (m.H1 - m.H0) * e;
        // The old content fades out by 30%, the new one in from 15% (with its title): a short cross, never an empty card.
        var outP = Math.Clamp(p / 0.3, 0, 1);
        var inP = Math.Clamp((p - 0.15) / 0.6, 0, 1);
        if (outP >= 1 && m.Title != null) { _title.Text = m.Title; m.Title = null; } // once the old content is gone
        m.From.Opacity = 1 - Motion.Fade(outP);
        m.FromShift.X = -m.Dir * 24 * Motion.Exit(outP);
        m.To.Opacity = Motion.Fade(inP);
        _rail.Opacity = _pills.Opacity = m.Dir > 0 ? m.From.Opacity : m.To.Opacity;
        m.ToShift.X = m.Dir * 24 * (1 - Motion.Enter(inP));
        if (p < 1) return true;
        FinishMorph();
        return false;
    }

    /// Lands a settings handoff at once: the new content in place, the card at its own size again.
    void FinishMorph()
    {
        if (_morph is not { } m) return;
        _morph = null;
        Frames.Stop(_card);
        if (m.Title != null) _title.Text = m.Title;
        m.From.Visibility = Visibility.Collapsed;
        foreach (var el in new[] { m.From, m.To })
        {
            el.Opacity = 1;
            el.RenderTransform = Transform.Identity;
            if (el is FrameworkElement f)
            {
                f.Width = f.Height = double.NaN;
                f.HorizontalAlignment = HorizontalAlignment.Stretch;
                f.VerticalAlignment = VerticalAlignment.Stretch;
            }
        }
        _card.Width = m.W1;
        _card.Height = double.NaN;
        if (m.From is SettingsPanel old && old != _warm) _content.Children.Remove(old);
        Split();
    }

    internal void FinishMorphForTest() => FinishMorph();
}
