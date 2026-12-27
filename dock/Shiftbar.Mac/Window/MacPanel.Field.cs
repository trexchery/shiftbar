using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// What is typed in the panel: a text field of the system's own, over its place in the view.
internal sealed partial class MacPanel
{
    (string Key, nint Box)? _typed;
    nint _typing;

    string Typed => _typed is { } t ? NS.Text(Do(t.Box, "stringValue")) ?? "" : "";

    void TypeNothing()
    {
        if (_typed is not { } t) return;
        _typed = null;
        Do(t.Box, "setDelegate:", 0);
        Do(t.Box, "removeFromSuperview");
        Do(t.Box, "release");
        Do(Window, "makeFirstResponder:", 0);
    }

    void TypeHere(Field? field, Look look, View home)
    {
        if (field == null || _typed is { } was && was.Key != field.Key) TypeNothing();
        if (field == null) return;
        // Where its part lies at the list's end it is not to be seen; a part the list does not know is.
        bool Shows()
        {
            for (var i = 0; home == _body && i < _deck.Items.Count; i++)
                if (_deck.Items[i].Key == field.Key) return _deck.Spots[i].How == Deck.How.Open;
            return true;
        }
        var shows = Shows();
        if (_typed == null)
        {
            if (_ease.Moving) return;
            if (_typing == 0)
            {
                _typing = New("ShiftbarTyping");
                Tie(_typing, this);
            }
            var made = Do(Alloc("NSTextField"), "initWithFrame:", new Rect(field.X, field.Y, field.W, field.H));
            Do(made, "setBordered:", false);
            Do(made, "setDrawsBackground:", false);
            Do(made, "setFocusRingType:", 1); // none
            Do(made, "setFont:", NS.Font(field.Size, field.Size > 13 ? Heft.Bold : Heft.Plain));
            Do(made, "setTextColor:", NS.Colour(look["text"]));
            var hint = NS.Letters(field.Hint, field.Size, Heft.Plain, look["faint"]);
            Do(made, "setPlaceholderAttributedString:", hint);
            ObjC.Drop(hint);
            Do(made, "setStringValue:", NS.Str(field.Text));
            Do(Do(made, "cell"), "setScrollable:", true);
            Do(Do(made, "cell"), "setUsesSingleLineMode:", true);
            Do(made, "setAccessibilityLabel:", NS.Str(field.Hint));
            Do(made, "setDelegate:", _typing);
            _typed = (field.Key, made);
            Do(home.Id, "addSubview:", made);
            Do(Window, "makeFirstResponder:", made);
            if (field.Key == "c+ssh") // what it lists is to be seen too
            {
                shows = true;
                if (_deck.Shows(_whole.Ends.GetValueOrDefault("more computers", field.Key), _deck.End(_whole.Height, _deck.View)) is { } to) GlideTo(to);
            }
        }
        var box = _typed!.Value.Box;
        if (Do(box, "superview") != home.Id) // the settings have come or gone meanwhile
        {
            Do(home.Id, "addSubview:", box);
            Do(Window, "makeFirstResponder:", box);
        }
        var tall = Big(Do(box, "cell"), "cellSize").H;
        Do(box, "setFrame:", new Rect(field.X - 2, field.Y + (field.H - tall) / 2, field.W + 4, tall)); // the system keeps two points beside the letters
        Do(box, "setHidden:", !shows);
    }

    /// Enter and Esc in it.
    [UnmanagedCallersOnly]
    static byte Command(nint self, nint _, nint box, nint view, nint what)
    {
        // Tab leaves the box for the next button, as on Windows; what was typed stays in it.
        var back = what == Sel("insertBacktab:");
        if (back || what == Sel("insertTab:")) { Safely(() => Mine<MacPanel>(self)?.LeaveBox(back)); return 1; }
        var enter = what == Sel("insertNewline:");
        if (!enter && what != Sel("cancelOperation:")) return 0;
        Safely(() => { if (enter) Mine<MacPanel>(self)?.Clicked("save", null); else Mine<MacPanel>(self)?.Escape(); });
        return 1;
    }
}
