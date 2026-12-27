using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The keys (`Keys` says what they do): where the ring stands is brought into sight, and Enter clicks as the pointer would.
internal sealed partial class MacPanel
{
    const int HeadView = 0, RowsView = 1, BodyView = 2, FootView = 3;
    readonly Keys _keys = new();
    /// The accounts stand alone, without the agents or the settings: Up and Down move over them.
    bool _alone;

    List<Keys.Target> Buttons() => Keys.Buttons([(HeadView, _head.Scene), (RowsView, _rows.Scene), (BodyView, _listed ?? new()), (FootView, _foot.Scene)]);

    /// False: a key the panel has no use for.
    bool Typed_(nint e)
    {
        if ((Do(e, "modifierFlags") & (1 << 20 | 1 << 18 | 1 << 19)) != 0) return false; // Command, Control, Option
        var shift = (Do(e, "modifierFlags") & 1 << 17) != 0;
        var code = (int)Do(e, "keyCode");
        switch (code)
        {
            case 125 or 126: // down, up
                if (!_alone || _listed == null || _keys.Step(Keys.Accounts(_listed), code == 125) is not { } row) return false;
                Reveal(row);
                break;
            case 48: // Tab
                if (_keys.Tab(Buttons(), shift) is not { } next) return false;
                if (next.View == BodyView) Reveal(next.Hit);
                break;
            case 36 or 76 or 49: // Enter, the keypad's, Space
                if (_keys.Pressed(Buttons(), code == 49) is not { } pressed) return false;
                // The ringed account in use: Enter does nothing, as on Windows.
                if (_keys.Focus != null || pressed.Hit.What == "account") Clicked(pressed.Hit.What, pressed.Hit.About);
                return true;
            default: return false;
        }
        Refresh();
        return true;
    }

    /// The list goes the least way for the piece this stands in to be open.
    void Reveal(Hit hit)
    {
        if (_listed == null) return;
        if (_deck.Plain) // an ordinary list: the least way for all of the button to be in sight
        {
            double at = _going?.To ?? ScrolledTo, view = _deck.View, end = _deck.End(_listed.Height, view);
            if (hit.Y < at) GlideTo(Math.Max(0, hit.Y < 48 ? 0 : hit.Y - 8));
            else if (hit.Y + hit.H > at + view) GlideTo(Math.Min(end, hit.Y + hit.H - view + 8));
            return;
        }
        var middle = hit.Y + hit.H / 2;
        foreach (var piece in _deck.Items)
            if (piece.Y <= middle && middle < piece.Y + piece.Tall)
            {
                if (_deck.Shows(piece.Key, _deck.End(_listed.Height, _deck.View)) is { } to) GlideTo(to);
                return;
            }
    }

    /// Tab in a box: on from the button that takes what was typed.
    internal void LeaveBox(bool back)
    {
        Do(Window, "makeFirstResponder:", 0);
        var buttons = Buttons();
        if (buttons.FirstOrDefault(b => b.Hit.What == "save") is { Hit.What: not null } save)
        {
            _keys.On(save);
            if (back) _keys.Tab(buttons, true);
        }
        else _keys.Tab(buttons, back);
        Refresh();
    }

    internal void MouseUsed() => _keys.Clicked();
}
