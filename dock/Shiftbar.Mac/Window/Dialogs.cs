using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The system's own windows: something is said, asked or picked; and its notifications.
internal static unsafe class Dialogs
{
    static nint App => Do(Class("NSApplication"), "sharedApplication");

    /// In front of the other apps: this one has no icon in the Dock to click.
    public static void Front() => Do(App, "activateIgnoringOtherApps:", true);

    static nint Made(string title, string message, string? ok, string? cancel)
    {
        var alert = New("NSAlert");
        Do(alert, "setMessageText:", NS.Str(title));
        Do(alert, "setInformativeText:", NS.Str(message));
        Do(alert, "setAlertStyle:", 0);
        Do(alert, "addButtonWithTitle:", NS.Str(ok ?? "OK"));
        if (cancel != null) Do(alert, "addButtonWithTitle:", NS.Str(cancel));
        if (NS.Text(Do(Do(Class("NSUserDefaults"), "standardUserDefaults"), "stringForKey:", NS.Str("AppleInterfaceStyle"))) == "Dark")
            Do(Do(alert, "window"), "setAppearance:", Do(Class("NSAppearance"), "appearanceNamed:", NS.Str("NSAppearanceNameVibrantDark")));
        return alert;
    }

    const nint First = 1000;

    /// True: the first button.
    public static bool Alert(string title, string message, string? ok = null, string? cancel = null)
    {
        var alert = Made(title, message, ok, cancel);
        var said = Do(alert, "runModal");
        Do(alert, "autorelease");
        return said == First;
    }

    static nint _box;

    /// Asks for a line of text; null: given up.
    public static string? Ask(string title, string message, string ok, string cancel = "Cancel", string text = "")
    {
        if (_box == 0) _box = Make("ShiftbarBox", "NSTextField", ("performKeyEquivalent:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&Keys, "B@:@"));
        var alert = Made(title, message, ok, cancel);
        var box = Do(Alloc("ShiftbarBox"), "initWithFrame:", new Rect(0, 0, 320, 24));
        Do(box, "setStringValue:", NS.Str(text));
        Do(alert, "setAccessoryView:", box);
        Do(Do(alert, "window"), "setInitialFirstResponder:", box);
        var said = Do(alert, "runModal");
        Do(box, "validateEditing");
        var typed = NS.Text(Do(box, "stringValue")) ?? "";
        Drop(box);
        Do(alert, "autorelease");
        return said == First ? typed : null;
    }

    [UnmanagedCallersOnly]
    static byte Keys(nint self, nint _, nint e) => Safely(() => MacPanel.Edit(e, Do(Do(self, "window"), "firstResponder")), false) ? (byte)1 : (byte)Up(self, "ShiftbarBox", "performKeyEquivalent:", e);

    /// The folder that was picked; null: none. `at`: where to begin.
    public static string? Folder(string? at, string message = "Choose a folder")
    {
        Front();
        var panel = Do(Class("NSOpenPanel"), "openPanel");
        Do(panel, "setCanChooseFiles:", false);
        Do(panel, "setCanChooseDirectories:", true);
        Do(panel, "setAllowsMultipleSelection:", false);
        Do(panel, "setMessage:", NS.Str(message));
        if (at is { Length: > 0 } && Directory.Exists(at)) Do(panel, "setDirectoryURL:", Do(Class("NSURL"), "fileURLWithPath:", NS.Str(at)));
        return Do(panel, "runModal") == 1 ? NS.Text(Do(Do(panel, "URL"), "path")) : null;
    }

    /// A notification of the system's, with its sound. Nothing where the program is no app bundle: the system takes none from it.
    public static void Notify(string title, string subtitle, string body)
    {
        var center = Do(Class("NSUserNotificationCenter"), "defaultUserNotificationCenter");
        if (center == 0) return;
        var note = New("NSUserNotification");
        Do(note, "setTitle:", NS.Str(title));
        Do(note, "setSubtitle:", NS.Str(subtitle));
        Do(note, "setInformativeText:", NS.Str(body));
        Do(note, "setSoundName:", NS.Str("NSUserNotificationDefaultSoundName"));
        Do(center, "deliverNotification:", note);
        Do(note, "autorelease");
    }
}
