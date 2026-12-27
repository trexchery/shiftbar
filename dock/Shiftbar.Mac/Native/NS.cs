using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The few things of AppKit and Foundation that are needed everywhere: strings, lists, colours, fonts, timers, the main thread.
internal static unsafe class NS
{
    static bool _loaded;

    /// The frameworks have to be there before one of their classes is asked for.
    public static void Load()
    {
        if (_loaded) return;
        _loaded = true;
        foreach (var name in new[] { "Foundation", "AppKit", "QuartzCore" }) NativeLibrary.Load($"/System/Library/Frameworks/{name}.framework/{name}");
    }

    // ---- Strings and lists ----

    /// An NSString that is gone when the run loop comes round.
    public static nint Str(string s)
    {
        fixed (char* p = s) return Do(Class("NSString"), "stringWithCharacters:length:", (nint)p, s.Length);
    }

    public static string? Text(nint s) => s == 0 ? null : Marshal.PtrToStringUTF8(Do(s, "UTF8String"));

    public static nint List(params nint[] all)
    {
        fixed (nint* p = all) return Do(Class("NSArray"), "arrayWithObjects:count:", (nint)p, all.Length);
    }

    public static nint Num(double x) => Do(Class("NSNumber"), "numberWithDouble:", x);

    public static IEnumerable<nint> Each(nint list)
    {
        if (list == 0) yield break;
        var n = Do(list, "count");
        for (nint i = 0; i < n; i++) yield return Do(list, "objectAtIndex:", i);
    }

    /// The text of a constant of the system's, such as NSFontAttributeName.
    public static nint Const(string name, string framework = "AppKit")
    {
        if (_consts.TryGetValue(name, out var c)) return c;
        return _consts[name] = *(nint*)NativeLibrary.GetExport(NativeLibrary.Load($"/System/Library/Frameworks/{framework}.framework/{framework}"), name);
    }
    static readonly Dictionary<string, nint> _consts = [];

    // ---- Colours, fonts and symbols ----

    static readonly Dictionary<(Tint, double), nint> _colours = [];
    static readonly Dictionary<(double, Heft), nint> _fonts = [];
    static readonly Dictionary<(string, double, Tint), nint> _icons = [];
    static readonly Dictionary<(string, double, Heft), double> _widths = [];

    public static nint Colour(Tint t, double alpha = 1)
    {
        if (_colours.TryGetValue((t, alpha), out var c)) return c;
        if (_colours.Count > 4000) { foreach (var old in _colours.Values) Do(old, "autorelease"); _colours.Clear(); } // what fades has a new one each time
        return _colours[(t, alpha)] = Keep(Do(Class("NSColor"), "colorWithSRGBRed:green:blue:alpha:", (t.Rgb >> 16 & 255) / 255.0, (t.Rgb >> 8 & 255) / 255.0, (t.Rgb & 255) / 255.0, alpha));
    }

    /// The same as Core Animation takes it.
    public static nint CG(Tint t, double alpha = 1) => Do(Colour(t, alpha), "CGColor");

    /// Figures of one width, so a running clock never moves what stands beside it.
    public static nint Font(double size, Heft bold = Heft.Plain)
    {
        var key = (Math.Round(size, 1), bold);
        if (_fonts.TryGetValue(key, out var f)) return f;
        var weight = *(double*)NativeLibrary.GetExport(NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit"),
            bold switch { Heft.Heavy => "NSFontWeightBold", Heft.Bold => "NSFontWeightSemibold", _ => "NSFontWeightRegular" });
        return _fonts[key] = Keep(Do(Class("NSFont"), "monospacedDigitSystemFontOfSize:weight:", key.Item1, weight));
    }

    /// Letters with their font and colour, ours to let go of.
    public static nint Letters(string text, double size, Heft bold, Tint? tint = null)
    {
        var how = Do(Class("NSMutableDictionary"), "dictionaryWithCapacity:", 2);
        Do(how, "setObject:forKey:", Font(size, bold), Const("NSFontAttributeName"));
        if (tint is { } t) Do(how, "setObject:forKey:", Colour(t), Const("NSForegroundColorAttributeName"));
        return Do(Alloc("NSAttributedString"), "initWithString:attributes:", Str(text), how);
    }

    public static double Width(string text, double size, Heft bold = Heft.Plain)
    {
        var key = (text, Math.Round(size, 1), bold);
        if (_widths.TryGetValue(key, out var w)) return w;
        if (_widths.Count > 4000) _widths.Clear(); // clocks write a new text every second
        var letters = Letters(text, size, bold);
        w = Big(letters, "size").W;
        Drop(letters);
        return _widths[key] = w;
    }

    /// A symbol of the system's in one colour; 0: this macOS has none of that name.
    public static nint Icon(string name, double size, Tint tint)
    {
        if (_icons.TryGetValue((name, size, tint), out var i)) return i;
        if (_icons.Count > 600) { foreach (var old in _icons.Values) Do(old, "autorelease"); _icons.Clear(); }
        var image = Do(Class("NSImage"), "imageWithSystemSymbolName:accessibilityDescription:", Str(name), 0);
        if (image != 0)
        {
            var regular = *(double*)NativeLibrary.GetExport(NativeLibrary.Load("/System/Library/Frameworks/AppKit.framework/AppKit"), "NSFontWeightRegular");
            var how = Do(Class("NSImageSymbolConfiguration"), "configurationWithPointSize:weight:", size, regular);
            var palette = Do(Class("NSImageSymbolConfiguration"), "configurationWithPaletteColors:", List(Colour(tint)));
            image = Keep(Do(image, "imageWithSymbolConfiguration:", Do(how, "configurationByApplyingConfiguration:", palette)));
        }
        return _icons[(name, size, tint)] = image;
    }

    // ---- Told later: timers, targets and the main thread ----

    /// An object that does something when it is told "go:": the target of a timer, a menu item or a button.
    public static nint Target(Action<nint> act)
    {
        if (_target == 0) _target = Make("ShiftbarTarget", "NSObject", ("go:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Go, "v@:@"));
        var o = New("ShiftbarTarget");
        Tie(o, act);
        return o;
    }
    static nint _target;
    [UnmanagedCallersOnly] static void Go(nint self, nint _, nint sender) => Safely(() => Mine<Action<nint>>(self)?.Invoke(sender));

    /// Tells `act` after so many seconds, or every so many. `modes`: also while a menu or a scroll bar is held.
    public sealed class Timer
    {
        nint _timer, _target;
        public Timer(double seconds, bool again, Action act, bool tracking = false)
        {
            _target = Target(_ => { if (!again) End(); act(); });
            _timer = Keep(Do(Class("NSTimer"), "scheduledTimerWithTimeInterval:target:selector:userInfo:repeats:", seconds, _target, Sel("go:"), 0, again));
            if (tracking) Do(Do(Class("NSRunLoop"), "currentRunLoop"), "addTimer:forMode:", _timer, Const("NSEventTrackingRunLoopMode"));
        }

        public void End()
        {
            if (_timer == 0) return;
            Do(_timer, "invalidate");
            Drop(_timer);
            Untie(_target);
            Drop(_target);
            (_timer, _target) = (0, 0);
        }
    }

    [DllImport("/usr/lib/libSystem.B.dylib")] static extern void dispatch_async_f(nint queue, nint context, delegate* unmanaged<nint, void> work);
    static readonly nint _mainQueue = OperatingSystem.IsMacOS() ? NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_dispatch_main_q") : 0;

    /// Does it on the main thread, which alone may touch the window; from any thread, in the order asked for.
    public static void OnMain(Action act) => dispatch_async_f(_mainQueue, GCHandle.ToIntPtr(GCHandle.Alloc(act)), &Later);
    [UnmanagedCallersOnly]
    static void Later(nint context)
    {
        var handle = GCHandle.FromIntPtr(context);
        var act = (Action)handle.Target!;
        handle.Free();
        Safely(act);
    }

    /// Asks something on the main thread, from another one.
    public static Task<T> AskMain<T>(Func<T> ask)
    {
        var said = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        OnMain(() => { try { said.SetResult(ask()); } catch (Exception e) { said.SetException(e); } });
        return said.Task;
    }

    /// After an `await` on the main thread the rest goes on there.
    public sealed class MainContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => OnMain(() => d(state));
    }

    // ---- Blocks: a function as Objective-C hands it on ----

    [StructLayout(LayoutKind.Sequential)] struct Block { public nint Isa; public int Flags, Reserved; public nint Code; public nint* About; }

    /// A block that is there for good, around a function of ours that is told the block first.
    public static nint ForGood(nint code)
    {
        var about = (nint*)NativeMemory.Alloc(2, (nuint)sizeof(nint));
        (about[0], about[1]) = (0, sizeof(Block));
        var b = (Block*)NativeMemory.Alloc((nuint)sizeof(Block));
        *b = new() { Isa = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.B.dylib"), "_NSConcreteGlobalBlock"), Flags = 1 << 28, Code = code, About = about };
        return (nint)b;
    }

    /// The function in a block that was handed to us; it is told the block first.
    public static nint CodeOf(nint block) => ((Block*)block)->Code;

    /// What is made meanwhile is gone afterwards: for work outside the run loop.
    public static void Pool(Action act)
    {
        var pool = objc_autoreleasePoolPush();
        try { act(); }
        finally { objc_autoreleasePoolPop(pool); }
    }

    public static bool Still => Is(Do(Class("NSWorkspace"), "sharedWorkspace"), "accessibilityDisplayShouldReduceMotion");
    public static double Uptime => ObjC.Num(Do(Class("NSProcessInfo"), "processInfo"), "systemUptime");
}
