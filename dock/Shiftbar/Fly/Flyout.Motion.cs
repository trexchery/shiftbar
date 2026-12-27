using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Shiftbar.Fly;

/// The flyout's motion, all of it on the card's own layers (opacity and moves the GPU composes): opening, the card rises
/// in while its rows follow one after another and their meters fill; closing, it sinks away; the settings come in under the
/// accounts. Every control stays live throughout: a click lands where it looks.
internal sealed partial class Flyout
{
    /// The opening's feel, as numbers (kept from the approved WinForms motion). WinFade/WinMs: how fast the card appears
    /// and rises `WinRise`; each row starts `Stagger` ms after the one above (rows past `StaggerRows` come with the last of
    /// those), rising `ItemRise` over `ItemMs`; the meters fill over `SweepMs` from `SweepFrom` of their reading, the first
    /// row's at `SweepAt`; the footer fades in last, from `FooterAt`. Closing: `CloseMs`, sinking `CloseDrop`.
    internal sealed record OpenStyle(double WinMs, double WinFadeMs, double WinRise, double FirstDelay, double Stagger, int StaggerRows,
        double ItemMs, double ItemRise, double SweepAt, double SweepMs, double SweepFrom, double FooterAt, double FooterMs,
        double CloseMs, double CloseDrop);

    internal static readonly OpenStyle Cascade = new(WinMs: 250, WinFadeMs: 83, WinRise: 16, FirstDelay: 20, Stagger: 30, StaggerRows: 4,
        ItemMs: 167, ItemRise: 6, SweepAt: 90, SweepMs: 200, SweepFrom: 0.15, FooterAt: 120, FooterMs: 120, CloseMs: 120, CloseDrop: 8);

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
        if (cascade && !SettingsOpen)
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

    // ---- The settings ----

    /// The settings in the place of what the agents do, under the accounts; the gear that opened them, or Escape, closes them.
    public void ShowSettings()
    {
        SnapOpen();
        if (SettingsOpen) return;
        Settings.Reset();
        Swap(true);
    }

    public void CloseSettings() { if (SettingsOpen) Swap(false); }

    void Swap(bool on)
    {
        var was = _card.ActualHeight;
        var animate = Visible && Motion.Enabled && !_opening && !_closing;
        _growing = false;
        Frames.Stop(_columns);
        _agents.ShowSettings(on, animate);
        _settingsIcon.Lit = on;
        if (!on && _agentScroll.IsKeyboardFocusWithin) Keyboard.ClearFocus();
        Split();
        if (_view != null) return;
        // The accounts alone are as tall as they need; the panel grows to where the settings have room, and back.
        if (!on) { _shown = null; if (HasContent) Render(_last.Snap, _last.Error, _last.Projects, _last.Sessions, _last.Line); }
        if (!animate || was <= 0) return;
        var frame = _header.Height + _footer.Height + 2;
        double to = _columns.MinHeight;
        if (!on)
        {
            _scroll.Measure(new Size(ListWidth - 2, double.PositiveInfinity));
            to = Math.Min(_scroll.DesiredSize.Height, CardCap - frame);
        }
        var tall = new Tween(Math.Max(0, was - frame));
        tall.Set(to, Motion.Normal, Motion.Settle);
        _growing = true;
        bool Step(double now)
        {
            _columns.MinHeight = _columns.MaxHeight = tall.Value(now);
            if (!tall.Done(now)) return true;
            _growing = false;
            KeepHeight();
            return false;
        }
        Step(Motion.Now);
        Frames.Run(_columns, Step);
    }

    bool _growing;
}
