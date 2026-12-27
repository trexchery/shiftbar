using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The system's notifications (UNUserNotificationCenter; the older kind shows nothing on a new macOS). macOS asks the person once,
/// at the first one; what is told meanwhile waits for the answer. A click on one opens the panel.
internal static unsafe class Notices
{
    static nint _center;
    static bool? _may;
    static bool _asked, _said;
    static readonly List<(string Title, string Under, string Body, (string Label, Action Run)? Offer)> _waiting = [];
    /// What the buttons of the notifications do, by the request's name; and the buttons there are, one kind of notification each.
    static readonly Dictionary<string, Action> _offers = [];
    static readonly Dictionary<string, nint> _kinds = [];
    const string Act = "act";
    /// `quietly`: straight into the list and without a question, for a test.
    internal static bool Quietly;
    public static Action? Clicked;

    /// Nothing where the program is no app bundle: the system takes none from it, and ends one that tries.
    static bool Ready()
    {
        if (_center != 0) return true;
        if (Do(Do(Class("NSBundle"), "mainBundle"), "bundleIdentifier") == 0 || !(Environment.ProcessPath ?? "").Contains(".app/Contents/MacOS/")) return false;
        NativeLibrary.Load("/System/Library/Frameworks/UserNotifications.framework/UserNotifications");
        _center = Keep(Do(Class("UNUserNotificationCenter"), "currentNotificationCenter"));
        if (_center == 0) return false;
        Make("ShiftbarNotices", "NSObject", ("userNotificationCenter:willPresentNotification:withCompletionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&Shows, "v@:@@@?"),
            ("userNotificationCenter:didReceiveNotificationResponse:withCompletionHandler:", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&Answered, "v@:@@@?"));
        Do(_center, "setDelegate:", New("ShiftbarNotices"));
        return true;
    }

    /// On the main thread.
    public static void Tell(string title, string under, string body, (string Label, Action Run)? offer = null)
    {
        if (!Ready()) return;
        _waiting.Add((title, under, body, offer));
        if (_waiting.Count > 20) _waiting.RemoveAt(0); // nobody has answered yet
        if (_may != null) Send();
        else if (!_asked)
        {
            _asked = true;
            Do(_center, "requestAuthorizationWithOptions:completionHandler:", 2 | 4 | (Quietly ? 1 << 6 : 0), NS.ForGood((nint)(delegate* unmanaged<nint, byte, nint, void>)&Allowed)); // sound, alert
        }
    }

    /// Whether the person lets it, from any thread. What was refused may be allowed later, in the System Settings.
    [UnmanagedCallersOnly]
    static void Allowed(nint block, byte may, nint error)
    {
        var why = error != 0 ? NS.Text(Do(error, "localizedDescription")) : null;
        NS.OnMain(() =>
        {
            _may = may != 0;
            if (why != null) Program.Log("notifications: " + why);
            Send();
        });
    }

    static void Send()
    {
        foreach (var (title, under, body, offer) in _waiting)
        {
            var id = Guid.NewGuid().ToString();
            var note = New("UNMutableNotificationContent");
            Do(note, "setTitle:", NS.Str(title));
            Do(note, "setSubtitle:", NS.Str(under));
            Do(note, "setBody:", NS.Str(body));
            Do(note, "setSound:", Do(Class("UNNotificationSound"), "defaultSound"));
            if (offer is { } o)
            {
                Do(note, "setCategoryIdentifier:", NS.Str(Kind(o.Label)));
                _offers[id] = o.Run;
            }
            var ask = Do(Class("UNNotificationRequest"), "requestWithIdentifier:content:trigger:", NS.Str(id), note, 0);
            Do(_center, "addNotificationRequest:withCompletionHandler:", ask, _added != 0 ? _added : _added = NS.ForGood((nint)(delegate* unmanaged<nint, nint, void>)&Added));
            Do(note, "autorelease");
        }
        _waiting.Clear();
    }

    /// The kind of notification that has this button (UNNotificationCategory).
    static string Kind(string label)
    {
        var name = "button: " + label;
        if (_kinds.ContainsKey(name)) return name;
        var button = Do(Class("UNNotificationAction"), "actionWithIdentifier:title:options:", NS.Str(Act), NS.Str(label), 0);
        _kinds[name] = Keep(Do(Class("UNNotificationCategory"), "categoryWithIdentifier:actions:intentIdentifiers:options:", NS.Str(name), NS.List(button), NS.List(), 0));
        Do(_center, "setNotificationCategories:", Do(Class("NSSet"), "setWithArray:", NS.List([.. _kinds.Values])));
        return name;
    }

    static nint _added;
    [UnmanagedCallersOnly]
    static void Added(nint block, nint error)
    {
        if (error == 0) { Told++; return; }
        if (_said) return; // refused: once is enough in the log
        _said = true;
        var why = NS.Text(Do(error, "localizedDescription"));
        NS.OnMain(() => Program.Log("notifications: " + why));
    }

    /// How many the system took, for a test.
    internal static volatile int Told;

    /// Also while this app is in front.
    [UnmanagedCallersOnly] static void Shows(nint self, nint _, nint center, nint note, nint then) => ((delegate* unmanaged<nint, nint, void>)NS.CodeOf(then))(then, 1 << 1 | 1 << 3 | 1 << 4); // sound, list, banner

    [UnmanagedCallersOnly]
    static void Answered(nint self, nint _, nint center, nint response, nint then)
    {
        // Its button does its own thing; a click on the notification itself opens the panel.
        var pressed = NS.Text(Do(response, "actionIdentifier")) == Act;
        var id = NS.Text(Do(Do(Do(response, "notification"), "request"), "identifier")) ?? "";
        NS.OnMain(() =>
        {
            if (!pressed) Clicked?.Invoke();
            else if (_offers.Remove(id, out var run)) run();
        });
        ((delegate* unmanaged<nint, void>)NS.CodeOf(then))(then);
    }
}
