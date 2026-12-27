using System.Runtime.InteropServices;

namespace Shiftbar.Mac;

[StructLayout(LayoutKind.Sequential)] public record struct Point(double X, double Y);
[StructLayout(LayoutKind.Sequential)] public record struct Size(double W, double H);
[StructLayout(LayoutKind.Sequential)]
public record struct Rect(double X, double Y, double W, double H)
{
    public bool Holds(Point p) => p.X >= X && p.X < X + W && p.Y >= Y && p.Y < Y + H;
}

/// Objective-C as this app speaks it: messages, classes of our own, and what holds on to an object. All of macOS that the app uses
/// goes through here and NS.cs; nothing in Layout/ or Backend/ does. Objects are bare pointers (0: nil). Messages without an
/// overload for their kind of arguments get one here, never a cast at the call.
internal static unsafe partial class ObjC
{
    const string Lib = "/usr/lib/libobjc.A.dylib", Msg = "objc_msgSend";

    [DllImport(Lib)] static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] static extern nint sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Lib)] static extern nint objc_allocateClassPair(nint super, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, nint extra);
    [DllImport(Lib)] static extern void objc_registerClassPair(nint cls);
    [DllImport(Lib)] static extern byte class_addMethod(nint cls, nint sel, nint code, [MarshalAs(UnmanagedType.LPUTF8Str)] string types);
    [DllImport(Lib)] static extern nint object_getClass(nint self);
    [DllImport(Lib)] internal static extern nint objc_autoreleasePoolPush();
    [DllImport(Lib)] internal static extern void objc_autoreleasePoolPop(nint pool);

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, nint> _sels = [], _classes = [];

    /// A message's name. The app talks to AppKit on its main thread alone; only the answers about notifications come on others.
    public static nint Sel(string name) => _sels.TryGetValue(name, out var s) ? s : _sels[name] = sel_registerName(name);
    public static nint Class(string name) => _classes.TryGetValue(name, out var c) ? c : _classes[name] = objc_getClass(name) is not 0 and var found ? found : throw new InvalidOperationException("no class " + name);

    // What a message may carry, by what it answers.
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, nint a);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, nint a, nint b);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, nint a, nint b, nint c);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, nint a, nint b, nint c, nint d);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, double a);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, double a, double b);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, double a, double b, double c, double d);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, float a, float b, float c, float d);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, float a);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a, double b);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a, double b, double c);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a, nint b);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a, nint b, nint c, byte d);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a, nint b, nint c);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a, nint b, nint c, nint d);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Rect a, Rect b, nint c, double d, byte e, nint f);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Point a);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, Size a);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, nint a, Point b, nint c);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, nint a, double b);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, double a, nint b);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, double a, nint b, nint c, nint d, byte e);
    [DllImport(Lib, EntryPoint = Msg)] static extern nint Id(nint self, nint sel, double* a, nint b, double c);
    [DllImport(Lib, EntryPoint = Msg)] static extern double Real(nint self, nint sel);
    [DllImport(Lib, EntryPoint = Msg)] static extern Rect Area(nint self, nint sel);
    [DllImport(Lib, EntryPoint = Msg)] static extern Rect Area(nint self, nint sel, Rect a, nint b);
    [DllImport(Lib, EntryPoint = Msg)] static extern Rect Area(nint self, nint sel, Rect a);
    [DllImport(Lib, EntryPoint = Msg)] static extern Point Spot(nint self, nint sel);
    [DllImport(Lib, EntryPoint = Msg)] static extern Point Spot(nint self, nint sel, Point a, nint b);
    [DllImport(Lib, EntryPoint = Msg)] static extern Size Extent(nint self, nint sel);

    public static nint Do(nint o, string m) => Id(o, Sel(m));
    public static nint Do(nint o, string m, nint a) => Id(o, Sel(m), a);
    public static nint Do(nint o, string m, bool a) => Id(o, Sel(m), a ? 1 : 0);
    public static nint Do(nint o, string m, nint a, nint b) => Id(o, Sel(m), a, b);
    public static nint Do(nint o, string m, nint a, nint b, nint c) => Id(o, Sel(m), a, b, c);
    public static nint Do(nint o, string m, nint a, nint b, nint c, nint d) => Id(o, Sel(m), a, b, c, d);
    public static nint Do(nint o, string m, double a) => Id(o, Sel(m), a);
    public static nint Do(nint o, string m, double a, double b) => Id(o, Sel(m), a, b);
    public static nint Do(nint o, string m, double a, double b, double c, double d) => Id(o, Sel(m), a, b, c, d);
    public static nint Do(nint o, string m, float a, float b, float c, float d) => Id(o, Sel(m), a, b, c, d);
    public static nint Do(nint o, string m, float a) => Id(o, Sel(m), a);
    public static nint Do(nint o, string m, Rect a) => Id(o, Sel(m), a);
    public static nint Do(nint o, string m, Rect a, double b) => Id(o, Sel(m), a, b);
    public static nint Do(nint o, string m, Rect a, double b, double c) => Id(o, Sel(m), a, b, c);
    public static nint Do(nint o, string m, Rect a, bool b) => Id(o, Sel(m), a, b ? 1 : 0);
    public static nint Do(nint o, string m, Rect a, nint b, nint c) => Id(o, Sel(m), a, b, c);
    public static nint Do(nint o, string m, Rect a, nint b, nint c, nint d) => Id(o, Sel(m), a, b, c, d);
    public static nint Do(nint o, string m, Rect a, nint b, nint c, bool d) => Id(o, Sel(m), a, b, c, d ? (byte)1 : (byte)0);
    public static nint Do(nint o, string m, Rect a, Rect b, nint c, double d, bool e, nint f) => Id(o, Sel(m), a, b, c, d, e ? (byte)1 : (byte)0, f);
    public static nint Do(nint o, string m, Point a) => Id(o, Sel(m), a);
    public static nint Do(nint o, string m, Size a) => Id(o, Sel(m), a);
    public static nint Do(nint o, string m, nint a, Point b, nint c) => Id(o, Sel(m), a, b, c);
    public static nint Do(nint o, string m, nint a, double b) => Id(o, Sel(m), a, b);
    public static nint Do(nint o, string m, double a, nint b) => Id(o, Sel(m), a, b);
    public static nint Do(nint o, string m, double a, nint b, nint c, nint d, bool e) => Id(o, Sel(m), a, b, c, d, e ? (byte)1 : (byte)0);
    public static nint Do(nint o, string m, double* a, nint b, double c) => Id(o, Sel(m), a, b, c);
    public static bool Is(nint o, string m) => (byte)Id(o, Sel(m)) != 0;
    public static bool Is(nint o, string m, nint a) => (byte)Id(o, Sel(m), a) != 0;
    public static bool Is(nint o, string m, nint a, nint b) => (byte)Id(o, Sel(m), a, b) != 0;
    public static double Num(nint o, string m) => Real(o, Sel(m));
    public static Rect Frame(nint o, string m) => Area(o, Sel(m));
    public static Rect Frame(nint o, string m, Rect a, nint b) => Area(o, Sel(m), a, b);
    public static Rect Frame(nint o, string m, Rect a) => Area(o, Sel(m), a);
    public static Point At(nint o, string m) => Spot(o, Sel(m));
    public static Point At(nint o, string m, Point a, nint b) => Spot(o, Sel(m), a, b);
    public static Size Big(nint o, string m) => Extent(o, Sel(m));

    /// `[[name alloc] init…]` is one of ours to let go of; most others are not, and are gone when the run loop comes round.
    public static nint New(string cls) => Do(Do(Class(cls), "alloc"), "init");
    public static nint Alloc(string cls) => Do(Class(cls), "alloc");
    /// Holds on to it.
    public static nint Keep(nint o) => Do(o, "retain");
    public static void Drop(nint o) { if (o != 0) Do(o, "release"); }

    // ---- What its class would have done ----

    [StructLayout(LayoutKind.Sequential)] struct Super { public nint Self, Class; }
    [DllImport(Lib)] static extern nint class_getSuperclass(nint cls);
    [DllImport(Lib, EntryPoint = "objc_msgSendSuper")] static extern nint Above(Super* s, nint sel);
    [DllImport(Lib, EntryPoint = "objc_msgSendSuper")] static extern nint Above(Super* s, nint sel, nint a);
    static Super Upper(nint self, string cls) => new() { Self = self, Class = class_getSuperclass(Class(cls)) };
    /// `cls`: the class of ours whose method this is.
    public static nint Up(nint self, string cls, string m, nint a) { var s = Upper(self, cls); return Above(&s, Sel(m), a); }
    public static nint Up(nint self, string cls, string m) { var s = Upper(self, cls); return Above(&s, Sel(m)); }

    // ---- Classes of our own ----

    /// Makes a class out of plain functions: each is told the object first. Their types as Objective-C writes them ("v@:@").
    public static nint Make(string name, string super, params (string Sel, nint Code, string Types)[] methods)
    {
        var cls = objc_allocateClassPair(Class(super), name, 0);
        if (cls == 0) return Class(name);
        foreach (var (sel, code, types) in methods)
            if (sel[0] == '+') class_addMethod(object_getClass(cls), Sel(sel[1..]), code, types);
            else class_addMethod(cls, Sel(sel), code, types);
        objc_registerClassPair(cls);
        return _classes[name] = cls;
    }

    /// What our own objects are in C#, by their pointer.
    static readonly Dictionary<nint, object> _ours = [];
    public static void Tie(nint o, object mine) => _ours[o] = mine;
    public static void Untie(nint o) => _ours.Remove(o);
    public static T? Mine<T>(nint o) where T : class => _ours.GetValueOrDefault(o) as T;

    /// Nothing may be thrown into AppKit: it is written down, and the app goes on.
    public static void Safely(Action act)
    {
        try { act(); }
        catch (Exception e) { Program.Log(e); }
    }

    public static T Safely<T>(Func<T> act, T otherwise)
    {
        try { return act(); }
        catch (Exception e) { Program.Log(e); return otherwise; }
    }
}
