using Shiftbar.Fly;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// How the panel comes and goes (Flyout.Motion.cs), and the shade and the hand over what can be clicked. Loose it comes down out of
/// the menu bar, as the Windows one rises out of the taskbar; its rows follow one after another; closing, it goes back.
internal sealed partial class MacPanel
{
    /// Opening: since when, from what, and whether the rows follow each other.
    (double Since, double Alpha, double Rise, bool Cascade)? _opening;
    NS.Timer? _fader;
    bool _closing;
    double _alpha = 1, _rise;
    /// Where it belongs, from which it is `_rise` away.
    Point _home;

    void SetHost(double alpha, double rise)
    {
        var f = ObjC.Frame(Window, "frame");
        if (rise != _rise) Do(Window, "setFrame:display:", new Rect(_home.X, _home.Y + rise, f.W, f.H), false);
        (_alpha, _rise) = (alpha, rise);
        Do(Window, "setAlphaValue:", alpha);
    }

    /// Called before the panel is shown. `rebound`: it was still going.
    void Come(bool rebound, double moment)
    {
        var style = Motion.Cascade;
        var warm = rebound || moment - _closedAt < Motion.WarmReopenMs / 1000;
        _opening = (moment, rebound ? _alpha : 0, rebound ? _rise : warm ? 0 : style.WinRise, !warm);
    }

    /// Ms since it began to open, while something of that is still on its way.
    double? Opened_(double moment)
    {
        if (_opening is not { } o) return null;
        var ms = (moment - o.Since) * 1000;
        var style = Motion.Cascade;
        var fade = Math.Clamp(ms / style.WinFadeMs, 0, 1); // linear and short: never a ghost of the panel
        SetHost(o.Alpha + (1 - o.Alpha) * fade, o.Rise * (1 - Motion.Enter(Math.Clamp(ms / style.WinMs, 0, 1))));
        if (ms < Math.Max(style.WinMs, o.Cascade ? Arrive.Takes : style.FooterAt + style.FooterMs)) return ms;
        _opening = null;
        return null;
    }

    /// It sinks away, quicker than it came: leaving is never in the way. A click on it now belongs to what lies under it.
    void Leave()
    {
        var f = ObjC.Frame(Window, "frame");
        _home = new(f.X, f.Y - _rise);
        var (since, alpha, rise) = (Clock.Steady(), _alpha, _rise);
        _opening = null;
        _closing = true;
        Do(Window, "setIgnoresMouseEvents:", true);
        _fader = new(1 / 60.0, true, () =>
        {
            var style = Motion.Cascade;
            var p = Math.Clamp((Clock.Steady() - since) * 1000 / style.CloseMs, 0, 1);
            var e = Motion.Exit(p);
            SetHost(alpha * (1 - e), rise + (style.CloseDrop - rise) * e);
            if (p >= 1) Gone_();
        }, tracking: true);
    }

    /// Off the screen: it is put back for next time.
    void Gone_()
    {
        _fader?.End();
        _fader = null;
        if (_closing) Do(Window, "orderOut:", 0);
        _closing = false;
        Do(Window, "setIgnoresMouseEvents:", false);
        SetHost(1, 0);
    }

    // ---- The shade over what the pointer is on ----

    Ease _shades = new() { Curve = Motion.Fade };
    readonly Dictionary<string, (SceneView View, WashOp Wash)> _washes = [];
    string? _hot;
    bool _down, _hand;

    /// What can be clicked under the pointer, and the view it is in.
    (SceneView View, Hit Hit)? Pointed_()
    {
        if (!_inside || !Visible) return null;
        var at = At(Window, "mouseLocationOutsideOfEventStream");
        SceneView? view = _head.Frame.Holds(at) ? _head : _foot.Frame.Holds(at) ? _foot : _rows.Frame.Holds(at) ? _rows
            : ObjC.Frame(_scroll, "frame").Holds(at) && !_deck.Over(ObjC.At(_ends.Id, "convertPoint:fromView:", at, 0).Y) ? _body : null;
        if (view == null || ObjC.At(view.Id, "convertPoint:fromView:", at, 0) is var p && view.Scene.At(p.X, p.Y) is not { } hit || hit.What == "machine") return null;
        return (view, hit);
    }

    static string Key(SceneView view, Hit h) => $"{view.Id}|{h.What}|{(h.About is PanelWindow w ? Panel.KeyOf(w) : h.About)}";

    /// The shade comes up fast and goes out a little slower; held down, it is darker at once.
    void Shade()
    {
        var on = Pointed_();
        Cursor(on != null);
        _hot = on is { } o ? Key(o.View, o.Hit) : null;
        if (_hot == null && _washes.Count == 0) return;
        var look = _back.Look;
        (_shades.Now, _shades.Still) = (Clock.Steady(), NS.Still);
        if (on is { } its && its.Hit.What != "window") // a window's bar has a light of its own
        {
            var h = its.Hit;
            var (box, r, bright) = (new Box(h.X, h.Y, h.W, h.H), 5.0, false);
            foreach (var op in its.View.Scene.Ops)
                if (op is BarOp b && Math.Abs(b.X - h.X) < 1 && Math.Abs(b.Y - h.Y) < 1) (box, r) = (new(b.X, b.Y, b.W, b.H), b.R);
                else if (op is RectOp c && Math.Abs(c.X - h.X) < 1 && Math.Abs(c.Y - h.Y) < 1 && Math.Abs(c.W - h.W) < 5) (box, r, bright) = (new(c.X, c.Y, c.W, c.H), c.R, c.Fill == look["text"]);
            // A bright button grows fainter toward the ground; all else takes a shade of the text's colour.
            var strong = bright ? (_down ? 55 : 30) / 255.0 : (_down ? look.Dark ? Measures.PressedDark : Measures.PressedLight : Measures.HoverShade) / 255.0;
            _washes[_hot!] = (its.View, new(box.X, box.Y, box.W, box.H, r, bright ? look["back"] : new(look.Dark ? 0xFFFFFF : 0), strong));
        }
        Dictionary<SceneView, List<Op>> over = [];
        foreach (var (key, (view, wash)) in _washes.ToList())
        {
            var light = _shades.To(key, key == _hot ? 1 : 0, key == _hot ? Motion.Faster / 1000 : Motion.Fast / 1000, first: 0);
            if (light <= 0 && key != _hot)
            {
                _washes.Remove(key);
                _shades.Ways.Remove(key);
            }
            else (over.TryGetValue(view, out var ops) ? ops : over[view] = []).Add(wash with { Strong = wash.Strong * light });
        }
        foreach (var (view, ops) in over) view.Show(view.Scene with { Ops = [.. view.Scene.Ops.Where(o => o is not WashOp { R: > 0 } w || !IsShade(w)), .. ops] });
        if (_shades.Moving) Go();
    }

    /// The scenes are made anew before each shade is laid on: this only keeps one from lying twice on a scene that was not.
    bool IsShade(WashOp w) => _washes.Values.Any(v => v.Wash.X == w.X && v.Wash.Y == w.Y && v.Wash.W == w.W);

    /// The hand over what can be clicked. Set on every move: AppKit puts the arrow back by itself.
    void Cursor(bool hand)
    {
        if (hand) Do(Do(Class("NSCursor"), "pointingHandCursor"), "set");
        else if (_hand) Do(Do(Class("NSCursor"), "arrowCursor"), "set");
        _hand = hand;
    }

    internal void Press(bool down)
    {
        if (_down == down) return;
        _down = down;
        if (Visible) Refresh();
    }
}
