#if PROOF
using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The accounts alone with their sessions, and the keys (`--proof app FOLDER keys`): key events are made here and handed to the
/// panel's own window, so nothing is typed into anybody's session.
internal static partial class Proof
{
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    static extern nint SentKey(nint cls, nint sel, nint type, Point at, nint flags, double when, nint window, nint context, nint characters, nint without, byte repeat, ushort code);

    static void Press(MacPanel p, ushort code, string character, bool shift = false) =>
        Do(p.Window, "sendEvent:", SentKey(Class("NSEvent"), Sel("keyEventWithType:location:modifierFlags:timestamp:windowNumber:context:characters:charactersIgnoringModifiers:isARepeat:keyCode:"),
            10, default, shift ? 1 << 17 : 0, NS.Uptime, Do(p.Window, "windowNumber"), 0, NS.Str(character), NS.Str(character), 0, code));

    static async Task Alone(MacPanel p, Action<string> shot, Func<string> words)
    {
        double Tall() => ObjC.Frame(p.Window, "frame").H;
        string Ring() => p.Keys_.Ring is { } r ? $"account {r.Number}" : "none";
        string Focus() => p.Keys_.Focus is { } f ? $"{f.What} {f.About}" : "none";
        Click(p, "settings");
        await Task.Delay(700);
        Click(p, "set", new SetTo("showAgents", false));
        await Task.Delay(1200);
        Click(p, "settings");
        await Task.Delay(1500);
        Say("alone: " + words());
        Say($"tall {Tall()}, the screen's free height {p.Screen_().H}");
        shot("8-sessions");
        Say($"before a key: ring {Ring()}, focus {Focus()}");
        Press(p, 125, "\uF701");
        await Task.Delay(400);
        Say($"down: ring {Ring()}");
        shot("9-ring");
        Press(p, 125, "\uF701");
        await Task.Delay(300);
        Say($"down: ring {Ring()}");
        shot("9-ring-second");
        for (var i = 0; i < 4; i++)
        {
            Press(p, 48, "\t");
            await Task.Delay(250);
            Say($"tab: {Focus()}");
        }
        shot("9-tab");
        Press(p, 48, "\u0019", true);
        await Task.Delay(250);
        Say($"shift tab: {Focus()}");
        // A name being typed keeps its keys.
        Click(p, "unfold", new Whose("claude", 1));
        await Task.Delay(700);
        Click(p, "do", "rename");
        await Task.Delay(900);
        var ring = Ring();
        foreach (var c in "ab") Press(p, 0, c.ToString());
        Press(p, 125, "\uF701");
        await Task.Delay(300);
        Say($"in the box: \"{p.TypedNow}\", ring {ring} -> {Ring()}");
        Press(p, 48, "\t");
        await Task.Delay(300);
        Say($"tab in the box: focus {Focus()}, still \"{p.TypedNow}\"");
        shot("9-rename-tab");
        p.Escape();
        await Task.Delay(700);
        if (p.Views.Body.Scene.Hits.Any(h => h.What == "allsessions"))
        {
            Click(p, "allsessions");
            await Task.Delay(1200);
            Say($"all of them: tall {Tall()} of at most {Math.Floor(p.Screen_().H * 0.8)}, the list ends at {p.Look_.End:0}");
            shot("8-sessions-all");
            for (var i = 0; i < 40; i++) Press(p, 48, "\t");
            await Task.Delay(900);
            Say($"40 tabs further: {Focus()}, the list at {p.Look_.At:0}");
            shot("9-tab-far");
        }
    }
}
#endif
