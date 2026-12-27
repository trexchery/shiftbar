using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// Word from another copy of this program, through the system's own notices between processes: nothing waits or looks for it.
internal static class Signals
{
    static nint Center => Do(Class("NSDistributedNotificationCenter"), "defaultCenter");

    public static void On(string name, Action act) =>
        Do(Center, "addObserver:selector:name:object:", NS.Target(_ => act()), Sel("go:"), NS.Str(name), 0);

    public static void Post(string name) => Do(Center, "postNotificationName:object:userInfo:deliverImmediately:", NS.Str(name), 0, 0, 1); // at once, also to an app that is not in front
}
