using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// A click elsewhere takes the list back to its top, unless the settings say it stays. The first time ever the foot says so, with a
/// button that turns it off and gives the place back.
internal sealed partial class MacPanel
{
    Hint _hint;
    bool _hintTold;
    double _placeWas;
    /// Since when the pointer has been on the panel while it asks, and until when it says that the list stays.
    double? _hintSeen, _hintUntil;

    bool ToTop => _state().Config.BackToTop ?? true;
    bool MayGoUp => _state().View != null && !Shown.Settings && !Picking && !Held && _hold == null && ScrolledTo > 0.5 && ToTop;

    /// Something else was clicked while the panel stays.
    internal void TurnedToTop()
    {
        if (!_pinned || !Visible || !MayGoUp) return;
        Told();
        GlideTo(0);
        Refresh();
    }

    void Told()
    {
        if (_hintTold || _state().Config.BackToTopTold == true) return;
        (_hint, _placeWas, _hintSeen) = (Hint.Asks, ScrolledTo, null);
    }

    /// What the foot is to say. It asks until somebody has had the pointer on the panel for a moment, and has left it.
    Hint HintNow(double now)
    {
        if (_hint == Hint.Stays && now > _hintUntil) _hint = Hint.None;
        if (_hint != Hint.Asks || !Visible) return _hint;
        if (ObjC.Frame(Window, "frame").Holds(At(Class("NSEvent"), "mouseLocation"))) _hintSeen ??= now;
        else if (_hintSeen is { } since)
        {
            _hintSeen = null;
            if (now - since >= 1.5) TellNoMore(Hint.None);
        }
        return _hint;
    }

    void TellNoMore(Hint then)
    {
        (_hint, _hintTold) = (then, true);
        _act("toptold", null);
    }

    void KeepPlace()
    {
        TellNoMore(Hint.Stays);
        _hintUntil = Clock.Steady() + 5;
        _act("set", new SetTo("backToTop", false));
        if (_listed != null) GlideTo(Math.Min(_placeWas, _deck.End(_listed.Height, _deck.View)));
    }
}
