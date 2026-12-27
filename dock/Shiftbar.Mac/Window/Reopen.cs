using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// Opening the app while it runs (Finder, Spotlight) starts no second one: the system tells the first, which shows its panel.
internal static unsafe class Reopen
{
    static Action? _show;

    public static void On(Action show)
    {
        _show = show;
        Make("ShiftbarApp", "NSObject", ("applicationShouldHandleReopen:hasVisibleWindows:", (nint)(delegate* unmanaged<nint, nint, nint, byte, byte>)&Again, "B@:@B"));
        Do(Do(Class("NSApplication"), "sharedApplication"), "setDelegate:", New("ShiftbarApp"));
    }

    [UnmanagedCallersOnly]
    static byte Again(nint self, nint _, nint app, byte visible)
    {
        Safely(() => _show?.Invoke());
        return 0;
    }
}
