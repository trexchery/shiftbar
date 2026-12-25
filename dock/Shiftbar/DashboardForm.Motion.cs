using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Shiftbar;

/// The flyout's motion. Opening: the window rises in while its rows follow one after another and their meters fill;
/// closing: it sinks away; settings: the panel reshapes while the accounts hand over to the settings. All three run on
/// a separate layered overlay that holds pictures of the flyout, so the flyout itself never becomes a layered window
/// (that blinks and makes scrolling slow) and is put back, painted, under the overlay before the overlay goes.
public sealed partial class DashboardForm
{
    /// The opening's feel, as numbers. WinFade/WinMs: how fast the window appears and rises `WinRise` px (at 96 dpi);
    /// then each row starts `Stagger` ms after the one above (rows past `StaggerRows` come with the last of those), rising
    /// `ItemRise` px over `ItemMs`; `Sweep`: the meters fill over `SweepMs` from `SweepFrom` of their reading, the first
    /// row's at `SweepAt`; the footer fades in last, from `FooterAt`; `WinScale`: the window grows from this size (1: none).
    internal sealed record OpenStyle(double WinMs, double WinFadeMs, int WinRise, double WinScale, double FirstDelay,
        double Stagger, int StaggerRows, double ItemMs, int ItemRise, bool Sweep, double SweepAt = 90, double SweepMs = 240,
        double SweepFrom = 0.15, double FooterAt = -1, double FooterMs = 120, double CloseMs = 120, int CloseDrop = 8);

    /// Chosen on the design board and tightened by its critics: the window is there at once and rises on Windows'
    /// entering curve, the rows follow 30 ms apart, the meters fill, all settled by about 350 ms.
    internal static readonly OpenStyle Cascade = new(WinMs: 250, WinFadeMs: 83, WinRise: 16, WinScale: 1, FirstDelay: 20,
        Stagger: 30, StaggerRows: 4, ItemMs: 167, ItemRise: 6, Sweep: true, SweepAt: 90, SweepMs: 200, SweepFrom: 0.15,
        FooterAt: 120, FooterMs: 120);

    /// A reopen this soon after closing is a correction, not a new look: it only fades in.
    const double WarmReopenMs = 2000;
    double _closedAt = double.MinValue;

    /// Per thread so a test can try another (the design board renders several); the app keeps the default.
    [ThreadStatic] static OpenStyle? _style;
    internal static OpenStyle Style { get => _style ?? Cascade; set => _style = value; }

    protected override bool ShowWithoutActivation => _suppressActivate;
    internal int GlideY => _flyOpening || _flyClosing ? _flyLastY : Top;
    public bool IsClosing => _flyClosing;
    public bool HasContent => _list.Controls.Count > 0;

    GlideOverlay? _overlay;
    bool _flyOpening, _flyClosing, _suppressActivate, _hidingForGlide, _cascade;
    int _flyX, _flyY, _flyLastY, _openFromY, _closeFromY;
    byte _flyLastAlpha = 255, _openFromAlpha, _closeFromAlpha;
    double _flyT0, _openEnd;
    Bitmap? _chrome, _frame;
    Rectangle _listView;
    readonly List<IntroItem> _intro = [];
    Morphing? _morph;
    int? _screenHeightHold;
    Action? _afterOpen;
    (Snapshot? Snap, string? Error, IReadOnlyList<ProjectMapping>? Projects, IReadOnlyList<LiveSession>? Sessions, double Line)? _pendingRender;

    sealed class IntroItem(Control c, Rectangle r, double delay, double ms, int rise, bool clipToList = true)
    {
        public readonly Control C = c;
        public readonly Rectangle R = r;
        public readonly double Delay = delay, Ms = Math.Max(1, ms);
        public readonly int Rise = rise;
        public readonly bool ClipToList = clipToList;
        public Bitmap? Bmp;
    }

    sealed record Morphing(Bitmap From, Bitmap To, Rectangle A, Rectangle B, double T0, int Dir, int FromFoot, int ToFoot, int Head,
        int FromIcons, int ToIcons, int IconRow) : IDisposable
    {
        /// A row opening or closing: each item of the list in both pictures (top, height), and the list's edges.
        public Slice[]? Rows;
        public int ListTop, ListBottomA, ListBottomB;
        public double Ms = MorphMs;
        /// Where the last frame was drawn (screen) and how far along it was: a press on it is mapped into the landed flyout.
        public Rectangle Shown;
        public double E;

        public void Dispose() { From.Dispose(); To.Dispose(); }
    }

    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    /// The shadow margin around the panel on the overlay.
    static int Shade => Ui.S(14);
    /// The flyout's pictures carry no alpha: GDI text (TextRenderer) writes alpha 0 into a 32-bit ARGB bitmap, which
    /// turned light-theme row text black-fringed. Only the overlay's own surface has alpha (for the corners and shadow).
    const PixelFormat Opaque32 = PixelFormat.Format32bppRgb;
    const double MorphMs = 300;
    const double RowMorphMs = 240;

    readonly record struct Slice(int Ay, int Ah, int By, int Bh);

    /// The list's items where they are now, in flyout coordinates.
    Dictionary<Control, (int Y, int H)> ListItems()
    {
        var d = new Dictionary<Control, (int, int)>();
        for (var i = 0; i < _list.Controls.Count; i++)
            if (_list.Controls[i] is { Visible: true } c) d[c] = (c.Top + _list.Top, c.Height);
        return d;
    }
    static readonly Func<double, double> ExitOut = Motion.Bezier(0.4, 0, 1, 1);

    GlideOverlay EnsureOverlay()
    {
        if (_overlay != null) return _overlay;
        _overlay = new GlideOverlay();
        // A click on a picture of the flyout finishes the motion at once, hands over to the real one, and the click goes on
        // to whatever is under it there: a press during a glide is a press, not lost.
        _overlay.Clicked += msg => PressThrough(msg, Cursor.Position);
        return _overlay;
    }

    /// A press on the moving picture: the motion ends, and the press goes to what was under it in the picture, where that
    /// is in the landed flyout (a row mid-glide is higher or lower than where it lands).
    internal void PressThrough(int msg, Point at)
    {
        if (_morph is { } m)
        {
            var r = m.Shown;
            var local = r.Width > 0 ? new Point(at.X - r.X, at.Y - r.Y) : PointToClient(at);
            if (r.Width > 0 && m.Rows != null) local.Y = MapRowY(m, local.Y);
            else if (r.Width > 0) local.X = m.B.Width - (r.Width - local.X); // the header's icons ride the right edge
            FinishMorph();
            at = new Point(Left + local.X, Top + local.Y);
        }
        else if (_flyOpening)
        {
            var dy = _flyY - _flyLastY;
            SnapOpen();
            at.Y += dy;
        }
        else return;
        // The flyout's own control under the point (not whatever window is on top there on the desktop).
        Control target = this;
        var p = PointToClient(at);
        if (!ClientRectangle.Contains(p)) return;
        while (target.GetChildAtPoint(p, GetChildAtPointSkip.Invisible | GetChildAtPointSkip.Disabled) is { } child)
        {
            p = child.PointToClient(target.PointToScreen(p));
            target = child;
        }
        SendMessage(target.Handle, msg, (IntPtr)(msg == 0x0201 ? 1 : 2), (IntPtr)((p.Y << 16) | (p.X & 0xFFFF)));
    }

    /// A height in a row-glide frame, as the same spot in the landed list.
    static int MapRowY(Morphing m, int y)
    {
        int L(int a, int b) => a + (int)Math.Round((b - a) * m.E);
        if (y < m.ListTop) return y;
        var listBottom = L(m.ListBottomA, m.ListBottomB);
        if (y >= listBottom) return m.ListBottomB + (y - listBottom);
        foreach (var s in m.Rows!)
        {
            int yi = L(s.Ay, s.By), hi = L(s.Ah, s.Bh);
            if (y >= yi && y < yi + hi) return s.By + (y - yi);
        }
        return y;
    }

    Bitmap CaptureRaw()
    {
        var raw = new Bitmap(Width, Height, Opaque32);
        DrawToBitmap(raw, new Rectangle(0, 0, Width, Height));
        return raw;
    }

    // ---- Opening ----

    public void ShowNearTray() => ShowNearTray(null);

    /// Opens at the tray: the window rises and fades in, its rows follow top to bottom and their meters fill. Then the
    /// real flyout, painted, takes the overlay's place. Windows' animations off: it simply appears.
    public void ShowNearTray(Action? afterOpen)
    {
        _afterOpen = afterOpen;
        FinishMorph();
        FitHeight();
        var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
        _flyX = wa.Right - Width - Ui.S(12);
        _flyY = wa.Bottom - Height - Ui.S(12);
        if (!IsHandleCreated) _ = Handle;
        if (Visible && !_flyClosing && !_flyOpening)
        {
            Location = new Point(_flyX, _flyY);
            Activate();
            FlushAfterOpen();
            return;
        }
        if (!Motion.Enabled)
        {
            CancelGlide();
            Location = new Point(_flyX, _flyY);
            Show();
            Activate();
            FlushAfterOpen();
            return;
        }
        var rebound = _flyClosing && _overlay is { IsShowing: true };
        var warm = rebound || Motion.Now - _closedAt < WarmReopenMs;
        BeginOpen(rebound ? _flyLastAlpha : (byte)0, rebound ? _flyLastY : warm ? _flyY : _flyY + Ui.S(Style.WinRise), cascade: !warm);
        _overlay!.PassThrough(false);
        _overlay.Present(_flyX - Shade, _flyLastY - Shade, _flyLastAlpha);
        // Focus now, inside the tray click (where Windows allows it), not when the motion lands: a click elsewhere
        // during the opening then deactivates the flyout, which reverses the opening.
        Activate();
        Motion.Run(_overlay, StepOpen);
    }

    /// Lays the flyout out off-screen, takes its picture and its rows' pictures. Shared with the design board's renders.
    void BeginOpen(byte fromAlpha, int fromY, bool cascade)
    {
        Motion.Stop(_overlay ?? (object)this);
        _flyClosing = false;
        _flyOpening = true;
        _openFromAlpha = _flyLastAlpha = fromAlpha;
        _openFromY = _flyLastY = fromY;
        _cascade = cascade;
        var s = Style;
        _flyT0 = Motion.Now;
        // Off-screen, shown without focus: the rows lay out and paint so their pictures are exact.
        Location = new Point(-20000, -20000);
        if (!Visible)
        {
            _suppressActivate = true;
            try { Show(); }
            finally { _suppressActivate = false; }
        }
        ClearIntro();
        _listView = _list.Visible ? RectangleToClient(_list.RectangleToScreen(_list.ClientRectangle)) : Rectangle.Empty;
        var shown = new List<Control>();
        if (cascade && !_listView.IsEmpty)
            foreach (Control c in _list.Controls)
                if (c.Visible && RectangleToClient(c.RectangleToScreen(c.ClientRectangle)) is var r && r.IntersectsWith(_listView)) shown.Add(c);
        var rowIndex = 0;
        for (var i = 0; i < shown.Count; i++)
        {
            var c = shown[i];
            // A section label comes with the row under it; rows past the cap arrive together with the last capped one.
            var slot = Math.Min(rowIndex, Math.Max(0, s.StaggerRows - 1));
            var item = new IntroItem(c, RectangleToClient(c.RectangleToScreen(c.ClientRectangle)), s.FirstDelay + slot * s.Stagger, s.ItemMs, s.ItemRise);
            _intro.Add(item);
            if (c.Tag as string != "section") rowIndex++;
            if (s.Sweep && c is AccountRow row) row.BeginIntro(s.SweepAt + slot * s.Stagger - 0, _flyT0, s.SweepMs, s.SweepFrom);
        }
        if (cascade && s.FooterAt >= 0 && _footer.Visible)
            _intro.Add(new IntroItem(_footer, RectangleToClient(_footer.RectangleToScreen(_footer.ClientRectangle)), s.FooterAt, s.FooterMs, 0, clipToList: false));
        _openEnd = s.WinMs;
        foreach (var it in _intro) _openEnd = Math.Max(_openEnd, it.Delay + it.Ms);
        RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0080 | 0x0100);
        _chrome = CaptureRaw();
        foreach (var item in _intro)
        {
            item.Bmp = new Bitmap(item.R.Width, item.R.Height, PixelFormat.Format24bppRgb); // GDI text is clean only without an alpha byte
            item.C.DrawToBitmap(item.Bmp, new Rectangle(0, 0, item.R.Width, item.R.Height));
        }
        ComposeOpen(_flyT0);
    }

    bool StepOpen(double now)
    {
        if (!_flyOpening || _overlay == null) return false;
        ComposeOpen(now);
        _overlay.Present(_flyX - Shade, _flyLastY - Shade, _flyLastAlpha);
        if (now - _flyT0 < _openEnd) return true;
        LandOpen();
        return false;
    }

    /// One frame of the opening, drawn on the overlay's surface; sets the window's alpha and top for it.
    void ComposeOpen(double now)
    {
        var s = Style;
        var t = now - _flyT0;
        var fade = Math.Clamp(t / s.WinFadeMs, 0, 1); // linear and short: never a ghost of the panel
        var rise = Motion.Enter(Math.Clamp(t / s.WinMs, 0, 1));
        _flyLastAlpha = (byte)Math.Round(_openFromAlpha + (255 - _openFromAlpha) * fade);
        _flyLastY = _openFromY + (int)Math.Round((_flyY - _openFromY) * rise);
        if (_chrome == null) return;
        _frame ??= new Bitmap(Width, Height, Opaque32);
        if (_frame.Width != Width || _frame.Height != Height) { _frame.Dispose(); _frame = new Bitmap(Width, Height, Opaque32); }
        using (var g = Graphics.FromImage(_frame))
        {
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(_chrome, 0, 0);
            g.CompositingMode = CompositingMode.SourceOver;
            if (_intro.Count > 0)
            {
                var back = Palette.Current.BackBrush;
                foreach (var it in _intro)
                {
                    if (it.ClipToList) g.SetClip(_listView); else g.ResetClip();
                    g.FillRectangle(back, it.R);
                }
                foreach (var it in _intro)
                {
                    var p = Math.Clamp((t - it.Delay) / it.Ms, 0, 1);
                    if (p <= 0 || it.Bmp == null) continue;
                    if (it.ClipToList) g.SetClip(_listView); else g.ResetClip();
                    // A row whose meters are still filling is drawn afresh each frame; the rest keep their picture.
                    if (it.C is AccountRow row && Motion.IsRunning(row) && !row.IsDisposed)
                        using (var rg = Graphics.FromImage(it.Bmp)) row.PaintInto(rg);
                    var e = Motion.Enter(p);
                    var a = Motion.Fade(Math.Clamp(p * 1.6, 0, 1));
                    var dy = (int)Math.Round((1 - e) * Ui.S(it.Rise));
                    // Over the plain panel a fade is the row drawn whole, then washed with the panel colour: no per-pixel alpha.
                    var dest = new Rectangle(it.R.X, it.R.Y + dy, it.R.Width, it.R.Height);
                    g.DrawImageUnscaled(it.Bmp, dest.X, dest.Y);
                    if (a < 0.999) { using var wash = new SolidBrush(Motion.WithAlpha(Palette.Current.Back, 1 - a)); g.FillRectangle(wash, dest); }
                }
                g.ResetClip();
            }
        }
        var scale = s.WinScale >= 1 ? 1 : s.WinScale + (1 - s.WinScale) * rise;
        Stamp(_overlay ??= EnsureOverlay(), _frame, Width, Height, (float)scale);
    }

    /// The real flyout takes the overlay's place: under it, at its spot, painted; then the overlay goes.
    void LandOpen()
    {
        _flyOpening = false;
        var overlay = _overlay;
        _flyLastAlpha = 255;
        _flyLastY = _flyY;
        if (overlay != null)
        {
            ComposeOpen(_flyT0 + _openEnd);
            overlay.Present(_flyX - Shade, _flyY - Shade, 255);
            SetWindowPos(Handle, overlay.Handle, _flyX, _flyY, 0, 0, 0x0001 | 0x0010 /* SWP_NOSIZE | SWP_NOACTIVATE */);
        }
        else Location = new Point(_flyX, _flyY);
        if (!Visible)
        {
            _suppressActivate = true;
            try { Show(); }
            finally { _suppressActivate = false; }
        }
        RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0080 | 0x0100);
        try { DwmFlush(); } catch { }
        overlay?.HideOverlay();
        ClearIntro();
        Activate();
        FlushAfterOpen();
    }

    void SnapOpen()
    {
        if (_flyOpening) { Motion.Stop(_overlay!); LandOpen(); return; }
        if (!_flyClosing) return;
        CancelGlide();
        Location = new Point(_flyX, _flyY);
        if (!Visible) Show();
        Activate();
        FlushAfterOpen();
    }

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

    void ClearIntro()
    {
        foreach (var it in _intro) it.Bmp?.Dispose();
        _intro.Clear();
        _chrome?.Dispose();
        _chrome = null;
    }

    // ---- Closing ----

    /// Sinks and fades away (quicker than it came: leaving should never be in the way). Pinned or with animations off: hides.
    public void Dismiss()
    {
        if (!Visible || _flyClosing) return;
        DismissStarted?.Invoke();
        FinishMorph();
        if (!IsHandleCreated || Pinned || !Motion.Enabled) { CancelGlide(); Hide(); return; }
        _afterOpen = null;
        var pending = _pendingRender;
        _pendingRender = null;
        var overlay = EnsureOverlay();
        overlay.PassThrough(true); // a click on the fading picture belongs to whatever is under it
        if (_flyOpening && overlay.IsShowing)
        {
            Motion.Stop(overlay); // reverse from where the opening is; the overlay keeps its last frame
            _flyOpening = false;
        }
        else
        {
            CancelGlide();
            _flyX = Left;
            _flyLastY = Top;
            _flyLastAlpha = 255;
            using (var raw = CaptureRaw()) Stamp(overlay, raw, Width, Height, 1);
            overlay.Present(_flyX - Shade, _flyLastY - Shade, 255);
            try { DwmFlush(); } catch { }
        }
        ClearIntro();
        _closeFromY = _flyLastY;
        _closeFromAlpha = _flyLastAlpha;
        _flyClosing = true;
        _flyT0 = Motion.Now;
        _hidingForGlide = true;
        try { Hide(); }
        finally { _hidingForGlide = false; }
        Motion.Run(overlay, StepClose);
        if (pending is { } p) Render(p.Snap, p.Error, p.Projects, p.Sessions, p.Line); // hidden: ready for next time
    }

    bool StepClose(double now)
    {
        if (!_flyClosing || _overlay == null) return false;
        var s = Style;
        var p = Math.Clamp((now - _flyT0) / s.CloseMs, 0, 1);
        var e = Motion.Exit(p);
        _flyLastAlpha = (byte)Math.Round(_closeFromAlpha * (1 - e));
        _flyLastY = _closeFromY + (int)Math.Round(Ui.S(s.CloseDrop) * e);
        _overlay.Present(_flyX - Shade, _flyLastY - Shade, _flyLastAlpha);
        if (p < 1) return true;
        _flyClosing = false;
        _closedAt = now;
        _overlay.HideOverlay();
        ResetHiddenState();
        return false;
    }

    /// Stops any opening or closing where it is and takes the overlay away.
    void CancelGlide()
    {
        if (_overlay != null) Motion.Stop(_overlay);
        _flyOpening = _flyClosing = false;
        _overlay?.HideOverlay();
        ClearIntro();
    }

    void ResetHiddenState()
    {
        StopRowAnim();
        _list.StopScroll();
        _afterOpen = null;
        _pendingRender = null;
        _ring = null;
        foreach (var r in Rows()) r.Ring = false;
        _allSessions = false;
    }

    // ---- Accounts ⇄ settings ----

    /// Runs `change` (which swaps the flyout's content and size) as one motion: the panel reshapes from the old size to the
    /// new while the old content slides out and the new slides in (`dir` 1: forward into settings, -1: back). The real
    /// flyout does the change off-screen and comes back, painted, when the motion ends; it keeps the keyboard throughout.
    void Morph(Action change, int dir, bool rows = false)
    {
        FinishMorph();
        var before = rows ? ListItems() : null;
        var listBottomA = _list.Bottom;
        if (!Motion.Enabled || !IsHandleCreated || !Visible || _flyOpening || _flyClosing || Width <= 0 || Height <= 0) { change(); return; }
        var overlay = EnsureOverlay();
        overlay.PassThrough(false);
        int Foot() => (_settings is { } sp ? sp.FooterHeight : _footer.Visible ? _footer.Height : 0) + Padding.Bottom;
        var fromFoot = Foot();
        var fromIcons = IconsLeft();
        var from = CaptureRaw();
        var a = Bounds;
        Stamp(overlay, from, a.Width, a.Height, 1);
        overlay.Present(a.X - Shade, a.Y - Shade, 255);
        try { DwmFlush(); } catch { }
        // The change runs off-screen; the edge the flyout grows from (bottom right at the tray, top left pinned) is kept.
        Point Anchor() => Pinned ? new Point(Left, Top) : new Point(Right, Bottom);
        var anchor = Anchor();
        _screenHeightHold = WorkAreaHeight ?? Screen.FromRectangle(a).WorkingArea.Height;
        SetWindowPos(Handle, IntPtr.Zero, -20000, -20000, 0, 0, 0x0001 | 0x0004 | 0x0010 /* NOSIZE | NOZORDER | NOACTIVATE */);
        try { change(); }
        catch
        {
            // Never leave the flyout parked off-screen.
            _screenHeightHold = null;
            Motion.Stop(overlay);
            SetWindowPos(Handle, IntPtr.Zero, a.X, a.Y, 0, 0, 0x0001 | 0x0004 | 0x0010);
            overlay.HideOverlay();
            from.Dispose();
            throw;
        }
        // The screen stays the one the flyout came from until it lands: parked off-screen, a layout pass would measure
        // against whatever monitor -20000,-20000 falls nearest to. FinishMorph lets it go.
        // From the anchor itself, not from Top: Windows may have clamped the new height (a screen smaller than it asked for).
        var b = Pinned ? new Rectangle(anchor.X, anchor.Y, Width, Height)
            : new Rectangle(anchor.X - Width, anchor.Y - Height, Width, Height);
        var to = CaptureRaw(); // prints every control itself: no separate repaint first (it cost the click 40-60 ms)
        _morph = new Morphing(from, to, a, b, Motion.Now, dir, fromFoot, Foot(), _header.Height + Padding.Top,
            fromIcons, IconsLeft(), _status.Top + Padding.Top);
        if (before != null)
        {
            var after = ListItems();
            _morph.Rows = [.. after.Where(kv => before.ContainsKey(kv.Key))
                .Select(kv => new Slice(before[kv.Key].Y, before[kv.Key].H, kv.Value.Y, kv.Value.H))];
            _morph.ListTop = _list.Top;
            _morph.ListBottomA = listBottomA;
            _morph.ListBottomB = _list.Bottom;
            _morph.Ms = RowMorphMs;
        }
        Motion.Run(overlay, StepMorph);
    }

    /// Where the header's icon group starts, in flyout coordinates.
    int IconsLeft()
    {
        var x = Width;
        foreach (var c in new Control[] { _best, _settingsIcon, _add, _pin, _close }) if (c.Visible) x = Math.Min(x, c.Left + _header.Left);
        return x - Ui.S(4);
    }

    bool StepMorph(double now)
    {
        if (_morph is not { } m || _overlay == null) return false;
        if (m.Rows != null) return StepRowMorph(m, now);
        var p = Math.Clamp((now - m.T0) / MorphMs, 0, 1);
        var e = Motion.Settle(p);
        int L(int x, int y) => x + (int)Math.Round((y - x) * e);
        var r = new Rectangle(L(m.A.X, m.B.X), L(m.A.Y, m.B.Y), L(m.A.Width, m.B.Width), L(m.A.Height, m.B.Height));
        using (var frame = new Bitmap(r.Width, r.Height, Opaque32))
        {
            using (var g = Graphics.FromImage(frame))
            {
                var pal = Palette.Current;
                g.Clear(pal.Back);
                var inner = new Rectangle(1, 1, r.Width - 2, r.Height - 2);
                g.SetClip(inner);
                // The old view goes (0-90ms), then the new one comes (90-270ms): never both at once. Each slides 12px the
                // same way; the header holds still and only its title changes, in 83ms at the handover.
                var ms = now - m.T0;
                var slide = Ui.S(12);
                var outP = Math.Clamp(ms / 90, 0, 1);
                var inP = Math.Clamp((ms - 90) / 180, 0, 1);
                var head = m.Head;
                g.SetClip(new Rectangle(1, head, r.Width - 2, r.Height - head - 1), CombineMode.Intersect);
                if (outP < 1) DrawSplit(g, m.From, m.FromFoot, (int)Math.Round(-m.Dir * slide * ExitOut(outP)), r.Height, 1 - ExitOut(outP), pal.Back, head);
                else if (inP > 0) DrawSplit(g, m.To, m.ToFoot, (int)Math.Round(m.Dir * slide * (1 - Motion.Enter(inP))), r.Height, Motion.Enter(inP), pal.Back, head);
                g.SetClip(inner);
                // Header: the icon group rides the right edge, the summary line stays put, the title crossfades.
                var hp = Math.Clamp((ms - 90) / Motion.Faster, 0, 1);
                int row = m.IconRow;
                DrawPart(g, m.To, new Rectangle(1, row, m.To.Width - 2, head - row), 1, row, 1);
                DrawPart(g, m.From, new Rectangle(1, 1, m.FromIcons - 1, row - 1), 1, 1, 1);
                if (hp > 0) DrawPart(g, m.To, new Rectangle(1, 1, m.ToIcons - 1, row - 1), 1, 1, hp);
                var iw = m.To.Width - m.ToIcons - 1;
                DrawPart(g, m.To, new Rectangle(m.ToIcons, 1, iw, row - 1), r.Width - 1 - iw, 1, 1);
                g.ResetClip();
                g.DrawRectangle(pal.FramePen, 0, 0, r.Width - 1, r.Height - 1);
            }
            Stamp(_overlay, frame, r.Width, r.Height, 1);
        }
        m.Shown = r;
        m.E = e;
        _overlay.Present(r.X - Shade, r.Y - Shade, 255);
        if (p < 1) return true;
        FinishMorph();
        return false;
    }

    /// A row opening or closing, drawn from two pictures: every item of the list glides from where it was to where it
    /// goes, a growing row uncovering its details from the new picture, a shrinking one covering them in the old; the
    /// footer rides the bottom edge. The window itself was resized once, off-screen, before the first frame.
    bool StepRowMorph(Morphing m, double now)
    {
        var p = Math.Clamp((now - m.T0) / m.Ms, 0, 1);
        var e = Motion.Settle(p);
        int L(int x, int y) => x + (int)Math.Round((y - x) * e);
        var r = new Rectangle(L(m.A.X, m.B.X), L(m.A.Y, m.B.Y), L(m.A.Width, m.B.Width), L(m.A.Height, m.B.Height));
        var pal = Palette.Current;
        using (var frame = new Bitmap(r.Width, r.Height, Opaque32))
        {
            using (var g = Graphics.FromImage(frame))
            {
                g.Clear(pal.Back);
                var w = r.Width - 2;
                DrawPart(g, m.To, new Rectangle(1, 1, w, m.ListTop - 1), 1, 1, 1);
                var listBottom = L(m.ListBottomA, m.ListBottomB);
                g.SetClip(new Rectangle(1, m.ListTop, w, Math.Max(0, listBottom - m.ListTop)));
                foreach (var s in m.Rows!)
                {
                    var y = L(s.Ay, s.By);
                    var h = L(s.Ah, s.Bh);
                    if (h <= 0) continue;
                    // From the picture where the item was in view: a long list shows only part of itself in each.
                    var fromOld = s.Bh < s.Ah || (s.Bh == s.Ah && m.ListTop <= s.Ay && s.Ay + s.Ah <= m.ListBottomA);
                    var (src, sy, bandEnd) = fromOld ? (m.From, s.Ay, m.ListBottomA) : (m.To, s.By, m.ListBottomB);
                    var top = Math.Max(sy, m.ListTop);
                    var hh = Math.Min(sy + h, Math.Min(bandEnd, src.Height)) - top;
                    if (hh <= 0) continue;
                    DrawPart(g, src, new Rectangle(1, top, w, hh), 1, y + top - sy, 1);
                }
                g.ResetClip();
                var foot = m.To.Height - m.ListBottomB;
                if (foot > 0) DrawPart(g, m.To, new Rectangle(1, m.ListBottomB, w, foot - 1), 1, listBottom, 1);
                g.DrawRectangle(pal.FramePen, 0, 0, r.Width - 1, r.Height - 1);
            }
            Stamp(_overlay!, frame, r.Width, r.Height, 1);
        }
        m.Shown = r;
        m.E = e;
        _overlay!.Present(r.X - Shade, r.Y - Shade, 255);
        if (p < 1) return true;
        FinishMorph();
        return false;
    }

    /// Ends a settings handoff now: the real flyout back in place, painted, then the overlay gone.
    void FinishMorph()
    {
        if (_morph is not { } m) return;
        _morph = null;
        if (_overlay != null) Motion.Stop(_overlay);
        // Lands on the edge it grows from, even if a layout pass changed the height after the last picture was taken.
        var at = Pinned ? m.B.Location : new Point(m.B.Right - Width, m.B.Bottom - Height);
        if (_overlay is { IsShowing: true } o)
            SetWindowPos(Handle, o.Handle, at.X, at.Y, 0, 0, 0x0001 | 0x0010);
        else Location = at;
        _screenHeightHold = null;
        RedrawWindow(Handle, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0080 | 0x0100);
        try { DwmFlush(); } catch { }
        _overlay?.HideOverlay();
        m.Dispose();
        if (_pendingRender is { } p) { _pendingRender = null; Render(p.Snap, p.Error, p.Projects, p.Sessions, p.Line); }
    }

    // ---- Drawing helpers ----

    /// A view's picture into a frame `h` tall: all but its bottom `foot` px from the top, the footer bar on the bottom edge.
    static void DrawSplit(Graphics g, Bitmap bmp, int foot, int dx, int h, double alpha, Color back, int head)
    {
        foot = Math.Clamp(foot, 0, bmp.Height - head - 1);
        var bodyH = bmp.Height - foot;
        var clip = g.Clip;
        g.SetClip(new Rectangle(1, head, bmp.Width + Math.Abs(dx) + 2, Math.Max(0, h - foot - head)), CombineMode.Intersect);
        DrawPart(g, bmp, new Rectangle(1, head, bmp.Width - 2, bodyH - head), dx + 1, head, 1);
        g.Clip = clip;
        if (foot > 0) DrawPart(g, bmp, new Rectangle(1, bodyH, bmp.Width - 2, foot - 1), dx + 1, h - foot, 1);
        clip.Dispose();
        // Alone on the plain panel, a view fades by a wash of the panel colour: no per-pixel alpha.
        if (alpha < 0.999)
        {
            using var wash = new SolidBrush(Motion.WithAlpha(back, 1 - alpha));
            g.FillRectangle(wash, 0, head, bmp.Width + Math.Abs(dx) + 2, h - head);
        }
    }

    static void DrawPart(Graphics g, Bitmap bmp, Rectangle src, int x, int y, double alpha)
    {
        var dest = new Rectangle(x, y, src.Width, src.Height);
        if (alpha >= 0.999) { g.DrawImage(bmp, dest, src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel, Opaque); return; }
        using var ia = new ImageAttributes();
        ia.SetColorMatrix(new ColorMatrix { Matrix33 = (float)alpha });
        g.DrawImage(bmp, dest, src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel, ia);
    }

    static readonly ImageAttributes Opaque = new();

    /// The panel's picture on the overlay: a soft shadow, then the panel with Windows 11's rounded corners (anti-aliased).
    static void Stamp(GlideOverlay o, Bitmap content, int w, int h, float scale)
    {
        var m = Shade;
        var g = o.Begin(w + 2 * m, h + 2 * m);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        var radius = Ui.S(8);
        if (scale < 1)
        {
            // Grows from its bottom edge, the side the tray is on.
            g.TranslateTransform(m + w / 2f, m + h);
            g.ScaleTransform(scale, scale);
            g.TranslateTransform(-(m + w / 2f), -(m + h));
        }
        DrawShadow(g, m, w, h, radius);
        if (scale < 1)
        {
            using var panel = Ui.Round(new RectangleF(m, m, w, h), radius);
            using var brush = new TextureBrush(content, WrapMode.Clamp, new Rectangle(0, 0, content.Width, content.Height));
            brush.TranslateTransform(m, m);
            g.FillPath(brush, panel);
            g.Flush();
            return;
        }
        // The panel is a straight copy but for its four corners, which alone are filled through the rounded outline.
        var r = radius + 1;
        // One copy clipped to the panel less its corner squares (strips left 1px seams at their joins).
        using (var body = new Region(new Rectangle(m, m, w, h)))
        {
            body.Exclude(new Rectangle(m, m, r, r));
            body.Exclude(new Rectangle(m + w - r, m, r, r));
            body.Exclude(new Rectangle(m, m + h - r, r, r));
            body.Exclude(new Rectangle(m + w - r, m + h - r, r, r));
            g.SetClip(body, CombineMode.Replace);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.PixelOffsetMode = PixelOffsetMode.None;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImageUnscaled(content, m, m);
            g.CompositingMode = CompositingMode.SourceOver;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.ResetClip();
        }
        using (var corners = new Region(new Rectangle(m, m, r, r)))
        {
            corners.Union(new Rectangle(m + w - r, m, r, r));
            corners.Union(new Rectangle(m, m + h - r, r, r));
            corners.Union(new Rectangle(m + w - r, m + h - r, r, r));
            g.SetClip(corners, CombineMode.Replace);
            using var panel = Ui.Round(new RectangleF(m, m, w, h), radius);
            using var brush = new TextureBrush(content, WrapMode.Clamp, new Rectangle(0, 0, content.Width, content.Height));
            brush.TranslateTransform(m, m);
            g.FillPath(brush, panel);
            g.ResetClip();
        }
        // The window's 1px frame, rounded the way Windows rounds the real one: on pixel centres, all four sides alike.
        g.PixelOffsetMode = PixelOffsetMode.Half; // pixel i spans [i, i+1]: a line at i + 0.5 fills exactly pixel i
        using (var edge = Ui.Round(new RectangleF(m + 0.5f, m + 0.5f, w - 1, h - 1), radius))
            g.DrawPath(Palette.Current.FramePen, edge);
        g.Flush();
    }

    // The shadow: stacked, widening rounded rings, faint, a little below the panel (as Windows' popup shadow sits),
    // drawn once per theme into a small nine-slice picture and stretched to any panel size (a frame costs a few blits).
    [ThreadStatic] static Bitmap? _shadowTile;
    [ThreadStatic] static bool _shadowDark;

    static Bitmap ShadowTile(int m, int radius)
    {
        var dark = Palette.Current.IsDark;
        var c = m + radius + 2;
        if (_shadowTile != null && _shadowDark == dark && _shadowTile.Width == 2 * c + 1) return _shadowTile;
        _shadowTile?.Dispose();
        _shadowDark = dark;
        var size = 2 * c + 1;
        var tile = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(tile))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            float w = size - 2 * m, h = size - 2 * m;
            for (var i = m; i >= 1; i--)
            {
                var a = (int)Math.Round((dark ? 34.0 : 20.0) * Math.Pow(1 - i / (double)(m + 1), 2.2));
                if (a <= 0) continue;
                using var path = Ui.Round(new RectangleF(m - i, m - i + Ui.S(3) * (1 - i / (float)m), w + 2 * i, h + 2 * i), radius + i);
                using var b = new SolidBrush(Color.FromArgb(a / 3 + 1, 0, 0, 0));
                g.FillPath(b, path);
            }
        }
        return _shadowTile = tile;
    }

    static void DrawShadow(Graphics g, int m, int w, int h, int radius)
    {
        var tile = ShadowTile(m, radius);
        var c = (tile.Width - 1) / 2;
        int W = w + 2 * m, H = h + 2 * m;
        var mode = g.InterpolationMode;
        var off = g.PixelOffsetMode;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        void Part(int sx, int sy, int sw, int sh, int dx, int dy, int dw, int dh)
        {
            if (dw > 0 && dh > 0) g.DrawImage(tile, new Rectangle(dx, dy, dw, dh), sx, sy, sw, sh, GraphicsUnit.Pixel);
        }
        int mw = W - 2 * c, mh = H - 2 * c;
        Part(0, 0, c, c, 0, 0, c, c);
        Part(c + 1, 0, c, c, W - c, 0, c, c);
        Part(0, c + 1, c, c, 0, H - c, c, c);
        Part(c + 1, c + 1, c, c, W - c, H - c, c, c);
        Part(c, 0, 1, c, c, 0, mw, c);
        Part(c, c + 1, 1, c, c, H - c, mw, c);
        Part(0, c, c, 1, 0, c, c, mh);
        Part(c + 1, c, c, 1, W - c, c, c, mh);
        g.InterpolationMode = mode;
        g.PixelOffsetMode = off;
    }

    void DisposeMotion()
    {
        CancelGlide();
        _morph?.Dispose();
        _morph = null;
        _frame?.Dispose();
        _overlay?.Dispose();
        _overlay = null;
    }

    // ---- Test and design-board hooks ----

    /// Starts an opening without an overlay window on screen and returns its picture at `ms` after the start, with the
    /// window's alpha and how far below its spot it is. For the design board and the motion tests.
    internal (Bitmap Surface, byte Alpha, int Below) OpenFrameAt(double ms, bool start)
    {
        if (start)
        {
            var wa = Screen.PrimaryScreen!.WorkingArea;
            FitHeight();
            _flyX = wa.Right - Width - Ui.S(12);
            _flyY = wa.Bottom - Height - Ui.S(12);
            EnsureOverlay();
            BeginOpen(0, _flyY + Ui.S(Style.WinRise), cascade: true);
        }
        Motion.PinNow = _flyT0 + ms;
        try { ComposeOpen(_flyT0 + ms); }
        finally { Motion.PinNow = null; }
        return (_overlay!.Snapshot(), _flyLastAlpha, _flyLastY - _flyY);
    }

    internal double OpenLengthMs => _openEnd;

    /// Ends a test-started opening without landing on screen.
    internal void EndOpenForTest()
    {
        _flyOpening = false;
        ClearIntro();
        Location = new Point(-10000, -10000);
    }

    internal bool IsMorphing => _morph != null;

    /// The settings handoff's picture `ms` after it began (the overlay's surface), for the design board.
    internal Rectangle GlideShownForTest => _morph?.Shown ?? Rectangle.Empty;
    internal int ListTopForTest => _list.Top;

    internal Bitmap? MorphFrameAt(double ms)
    {
        if (_morph is not { } m || _overlay == null) return null;
        Motion.PinNow = m.T0 + ms;
        try { StepMorph(m.T0 + ms); }
        finally { Motion.PinNow = null; }
        return _overlay.Snapshot();
    }

    sealed class BufferedPanel : Panel
    {
        public BufferedPanel() => DoubleBuffered = true;
    }

    /// A childless layered window showing one premultiplied picture (a DIB section it draws into), never activated.
    /// A click on it is passed on as `Clicked` and goes no further, so nothing under a passing picture gets it.
    sealed class GlideOverlay : Form
    {
        IntPtr _memDc, _dib, _oldBmp, _bits;
        int _w, _h;
        Bitmap? _surface;
        Graphics? _g;
        public event Action<int>? Clicked;
        public bool IsShowing { get; private set; }
        protected override bool ShowWithoutActivation => true;

        public GlideOverlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x00080000 | 0x00000080 | 0x08000000 | 0x00000008; // LAYERED | TOOLWINDOW | NOACTIVATE | TOPMOST
                return cp;
            }
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x0021: m.Result = 3; return; // WM_MOUSEACTIVATE: MA_NOACTIVATE
                case 0x0201 or 0x0204: Clicked?.Invoke(m.Msg); return; // WM_LBUTTONDOWN, WM_RBUTTONDOWN
            }
            base.WndProc(ref m);
        }

        /// A cleared surface of this size to draw the next frame on.
        public Graphics Begin(int w, int h)
        {
            if (w != _w || h != _h || _surface == null) Allocate(Math.Max(1, w), Math.Max(1, h));
            _g!.ResetTransform();
            _g.ResetClip();
            _g.CompositingMode = CompositingMode.SourceCopy;
            _g.Clear(Color.Transparent);
            _g.CompositingMode = CompositingMode.SourceOver;
            return _g;
        }

        /// A copy with its own memory (a Clone would still point into the DIB, freed when the surface is reallocated).
        public Bitmap Snapshot()
        {
            if (_surface == null) return new Bitmap(1, 1);
            _g?.Flush(FlushIntention.Sync);
            var copy = new Bitmap(_w, _h, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(copy);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImageUnscaled(_surface, 0, 0);
            return copy;
        }

        void Allocate(int w, int h)
        {
            FreeGdi();
            _w = w;
            _h = h;
            var bi = new BITMAPINFOHEADER { biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var screenDc = GetDC(IntPtr.Zero);
            try
            {
                _memDc = CreateCompatibleDC(screenDc);
                _dib = CreateDIBSection(screenDc, ref bi, 0, out _bits, IntPtr.Zero, 0);
                _oldBmp = SelectObject(_memDc, _dib);
            }
            finally { ReleaseDC(IntPtr.Zero, screenDc); }
            _surface = new Bitmap(w, h, w * 4, PixelFormat.Format32bppPArgb, _bits);
            _g = Graphics.FromImage(_surface);
        }

        public void Present(int x, int y, byte alpha)
        {
            if (_memDc == IntPtr.Zero) return;
            if (!IsHandleCreated) _ = Handle;
            _g?.Flush(FlushIntention.Sync);
            var screenDc = GetDC(IntPtr.Zero);
            try
            {
                var ptDst = new POINT { X = x, Y = y };
                var sz = new SIZE { CX = _w, CY = _h };
                var ptSrc = new POINT();
                var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = alpha, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
                UpdateLayeredWindow(Handle, screenDc, ref ptDst, ref sz, _memDc, ref ptSrc, 0, ref blend, 2 /* ULW_ALPHA */);
            }
            finally { ReleaseDC(IntPtr.Zero, screenDc); }
            if (!IsShowing)
            {
                ShowWindow(Handle, 8 /* SW_SHOWNA */);
                IsShowing = true;
            }
        }

        /// Clicks go through to the window underneath (closing) or are taken to finish the motion (opening, settings).
        public void PassThrough(bool on)
        {
            if (!IsHandleCreated) _ = Handle;
            var ex = GetWindowLong(Handle, -20);
            var want = on ? ex | 0x20 : ex & ~0x20;
            if (want != ex) SetWindowLong(Handle, -20, want);
        }

        public void HideOverlay()
        {
            if (IsShowing && IsHandleCreated) ShowWindow(Handle, 0 /* SW_HIDE */);
            IsShowing = false;
        }

        void FreeGdi()
        {
            _g?.Dispose();
            _g = null;
            _surface?.Dispose();
            _surface = null;
            if (_memDc != IntPtr.Zero)
            {
                if (_oldBmp != IntPtr.Zero) SelectObject(_memDc, _oldBmp);
                DeleteDC(_memDc);
                _memDc = _oldBmp = IntPtr.Zero;
            }
            if (_dib != IntPtr.Zero) { DeleteObject(_dib); _dib = IntPtr.Zero; }
            _bits = IntPtr.Zero;
        }

        protected override void Dispose(bool disposing)
        {
            FreeGdi();
            base.Dispose(disposing);
        }

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int CX, CY; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight;
            public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int index);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hWnd, int index, int value);
    }
}
