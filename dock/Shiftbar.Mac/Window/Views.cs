using System.Runtime.InteropServices;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// A view of ours. AppKit asks the class of these here; what a view does about it stands in the ones derived from it.
internal abstract unsafe class View
{
    public nint Id { get; protected init; }

    /// `flipped`: y goes down in it.
    protected View(string cls = "ShiftbarView")
    {
        Classes();
        Id = Do(Alloc(cls), "initWithFrame:", new Rect(0, 0, 10, 10));
        Tie(Id, this);
    }

    public Rect Frame { get => ObjC.Frame(Id, "frame"); set => Do(Id, "setFrame:", value); }
    public Rect Bounds => ObjC.Frame(Id, "bounds");
    public void Paint() => Do(Id, "setNeedsDisplay:", true);
    public void Hold(View inner) => Do(Id, "addSubview:", inner.Id);
    /// Where the pointer is in this view.
    public Point Under(nint e) => At(Id, "convertPoint:fromView:", At(e, "locationInWindow"), 0);

    protected virtual void Draw(Rect dirty) { }
    /// Whether the pointer at this point of the view above is this view's: null, as always.
    protected virtual bool? Takes(Point at) => null;
    protected virtual void Down(nint e) { }
    protected virtual void Dragged(nint e) { }
    protected virtual void Up(nint e) { }
    protected virtual void Right(nint e) { }
    /// False: the wheel is the scroll view's own matter.
    protected virtual bool Wheel(nint e) => false;
    protected virtual nint Children() => 0;

    static bool _made;
    static void Classes()
    {
        if (_made) return;
        _made = true;
        const string mouse = "v@:@", rect = "v@:{CGRect={CGPoint=dd}{CGSize=dd}}";
        Make("ShiftbarView", "NSView", ("isFlipped", (nint)(delegate* unmanaged<nint, nint, byte>)&Yes, "B@:"), ("acceptsFirstMouse:", (nint)(delegate* unmanaged<nint, nint, nint, byte>)&YesTo, "B@:@"),
            ("drawRect:", (nint)(delegate* unmanaged<nint, nint, Rect, void>)&DrawRect, rect), ("hitTest:", (nint)(delegate* unmanaged<nint, nint, Point, nint>)&HitTest, "@@:{CGPoint=dd}"),
            ("mouseDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&MouseDown, mouse), ("mouseDragged:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&MouseDragged, mouse),
            ("mouseUp:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&MouseUp, mouse), ("rightMouseDown:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&RightDown, mouse),
            ("scrollWheel:", (nint)(delegate* unmanaged<nint, nint, nint, void>)&ScrollWheel, mouse), ("accessibilityChildren", (nint)(delegate* unmanaged<nint, nint, nint>)&Parts, "@@:"));
        Make("ShiftbarBack", "NSView", ("drawRect:", (nint)(delegate* unmanaged<nint, nint, Rect, void>)&DrawRect, rect));
    }

    [UnmanagedCallersOnly] static byte Yes(nint self, nint _) => 1;
    [UnmanagedCallersOnly] static byte YesTo(nint self, nint _, nint e) => 1;
    [UnmanagedCallersOnly] static void DrawRect(nint self, nint _, Rect dirty) => Safely(() => Mine<View>(self)?.Draw(dirty));
    [UnmanagedCallersOnly]
    static nint HitTest(nint self, nint sel, Point at) => Mine<View>(self) is { } v && Safely(() => v.Takes(at), null) is { } mine ? mine ? self : 0 : Above(self, at);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSendSuper")] static extern nint SuperHit(nint* s, nint sel, Point at);
    static nint Above(nint self, Point at)
    {
        var s = stackalloc nint[2] { self, Class("NSView") };
        return SuperHit(s, Sel("hitTest:"), at);
    }
    [UnmanagedCallersOnly] static void MouseDown(nint self, nint _, nint e) => Safely(() => Mine<View>(self)?.Down(e));
    [UnmanagedCallersOnly] static void MouseDragged(nint self, nint _, nint e) => Safely(() => Mine<View>(self)?.Dragged(e));
    [UnmanagedCallersOnly] static void MouseUp(nint self, nint _, nint e) => Safely(() => Mine<View>(self)?.Up(e));
    [UnmanagedCallersOnly] static void RightDown(nint self, nint _, nint e) => Safely(() => Mine<View>(self)?.Right(e));
    [UnmanagedCallersOnly]
    static void ScrollWheel(nint self, nint _, nint e)
    {
        if (!Safely(() => Mine<View>(self)?.Wheel(e) ?? false, false)) Up(self, "ShiftbarView", "scrollWheel:", e);
    }
    [UnmanagedCallersOnly] static nint Parts(nint self, nint _) => Safely(() => Mine<View>(self)?.Children() ?? 0, 0) is not 0 and var mine ? mine : Up(self, "ShiftbarView", "accessibilityChildren");
    static nint Up(nint self, string cls, string m, nint e) => ObjC.Up(self, cls, m, e);
    static nint Up(nint self, string cls, string m) => ObjC.Up(self, cls, m);
}

/// Who is told of a drag in the list.
internal interface IHand
{
    void Grab(Hit? what, nint e);
    void Drag(nint e);
    /// False: nothing was in the hand.
    bool Drop();
}

/// One scene. `clicked`: told what stands under a click.
internal class SceneView(Action<string, object?> clicked) : View
{
    public Scene Scene { get; private set; } = new();
    public IHand? Hand { get; set; }
    (Hit? What, Point Origin)? _pressed;

    protected override void Draw(Rect dirty) => Mac.Draw.Ops(Scene.Ops, dirty.Y, dirty.Y + dirty.H);

    Hit? Over(nint e) => Under(e) is var at ? Scene.At(at.X, at.Y) : null;
    Point Origin { get { var f = ObjC.Frame(Do(Id, "window"), "frame"); return new(f.X, f.Y); } }

    protected override void Down(nint e)
    {
        Mine<MacPanel>(Do(Id, "window"))?.MouseUsed();
        _pressed = (Over(e), Origin);
        if (_pressed.Value.What == null) Mine<MacPanel>(Do(Id, "window"))?.Take();
        else Mine<MacPanel>(Do(Id, "window"))?.Press(true);
        Hand?.Grab(_pressed?.What, e);
    }

    protected override void Dragged(nint e)
    {
        Mine<MacPanel>(Do(Id, "window"))?.Carry();
        Hand?.Drag(e);
    }

    /// On an account or a window: what can be done with it.
    protected override void Right(nint e)
    {
        if (Over(e) is { What: "tile" or "account" or "unfold" } hit) clicked("unfold", hit.About);
        else if (Over(e) is { About: PanelWindow w }) clicked("menu", w);
    }

    /// A click: pressed and let go on the same thing, with the window where it was; unless something was dragged.
    protected override void Up(nint e)
    {
        var pressed = _pressed;
        _pressed = null;
        Mine<MacPanel>(Do(Id, "window"))?.LetGo();
        Mine<MacPanel>(Do(Id, "window"))?.Press(false);
        if (Hand?.Drop() == true) return;
        if (pressed is { What: { } what } p && p.Origin == Origin && Over(e) is { } now && now.What == what.What && Same(now.About, what.About)) clicked(what.What, what.About);
    }

    /// A window is a new reading each second, and still the same window.
    internal static bool Same(object? a, object? b) => a is PanelWindow x && b is PanelWindow y ? Panel.KeyOf(x) == Panel.KeyOf(y) : Equals(a, b);

    public void Show(Scene scene)
    {
        var same = scene.Ops.Count == Scene.Ops.Count && scene.Ops.SequenceEqual(Scene.Ops);
        Scene = scene;
        if (!same) Paint(); // nothing is painted anew for a second in which nothing moved
    }

    /// For VoiceOver: a button for each thing that can be clicked, named by the words on it, and among them what is only words,
    /// in the order they stand.
    protected override nint Children() => NS.List([.. Scene.Hits.Where(h => h.What != "machine" && h.W > 0).DistinctBy(h => (h.What, h.About)).Select(h => (h.Y, 1, h.X, Make: (Func<nint>)(() => Spoken.Button(this, h, Scene, clicked))))
        .Concat(Scene.Reads.Select(r => (r.Y, 0, r.X, Make: (Func<nint>)(() => Spoken.Words(this, r)))))
        .OrderBy(e => e.Item1).ThenBy(e => e.Item2).ThenBy(e => e.Item3).Select(e => e.Make())]);
}

/// The panel's ground and its frame.
internal sealed class Back() : View("ShiftbarBack")
{
    public Look Look { get; set; } = Look.Night;
    /// The screen's edges it lies on: there it goes on past them, so that it ends square and without a frame.
    public Edges On { get; set; }
    protected override void Draw(Rect dirty)
    {
        var b = Bounds;
        const double r = 12;
        double l = On.Left ? r : 0, t = On.Top ? r : 0, right = On.Right ? r : 0, bottom = On.Bottom ? r : 0; // this view counts up
        Mac.Draw.Ops([new RectOp(-l, -bottom, b.W + l + right, b.H + t + bottom, r, Look["back"], Look["frame"])]);
    }
}

/// What a screen reader is told of a thing that is only drawn.
internal static unsafe class Spoken
{
    static bool _made;
    /// What the signs without words are called.
    static string? Name(string what, object? about) => (what, about) switch
    {
        ("keep", PanelWindow w) => $"Keep {Plan.NameOf(w)} on its account", ("continue", PanelWindow w) => "Continue " + Plan.NameOf(w), ("reconnect", PanelWindow w) => "Reconnect Remote Control in " + Plan.NameOf(w),
        ("part", string host) => "Disconnect " + host, ("unmap", string folder) => "Take away " + folder, ("more", _) => "More", _ => null,
    };

    /// Words that are only drawn: a heading (of level 2, as on Windows) or plain text.
    public static nint Words(View view, Read r)
    {
        var o = Do(Class("NSAccessibilityElement"), "alloc");
        o = Do(o, "init");
        Do(o, "setAccessibilityRole:", r.Heading ? NS.Str("AXHeading") : NS.Const("NSAccessibilityStaticTextRole"));
        Do(o, "setAccessibilityValue:", r.Heading ? NS.Num(2) : NS.Str(r.Words));
        Do(o, "setAccessibilityLabel:", NS.Str(r.Words));
        Do(o, "setAccessibilityFrame:", ObjC.Frame(Do(view.Id, "window"), "convertRectToScreen:", ObjC.Frame(view.Id, "convertRect:toView:", new Rect(r.X, r.Y, r.W, r.H), 0)));
        Do(o, "setAccessibilityParent:", view.Id);
        return Do(o, "autorelease");
    }

    [DllImport("/System/Library/Frameworks/AppKit.framework/AppKit")] static extern void NSAccessibilityPostNotificationWithUserInfo(nint element, nint notification, nint info);
#if PROOF
    /// What was asked to be said, for the proof.
    internal static List<string> Said = [];
#endif

    /// Says this now, without taking the reader's place away (NSAccessibilityAnnouncementRequested).
    public static void Say(nint window, string words)
    {
#if PROOF
        Said.Add(words);
#endif
        var info = Do(Class("NSDictionary"), "dictionaryWithObject:forKey:", NS.Str(words), NS.Const("NSAccessibilityAnnouncementKey"));
        NSAccessibilityPostNotificationWithUserInfo(window, NS.Const("NSAccessibilityAnnouncementRequestedNotification"), info);
    }

    public static nint Button(View view, Hit h, Scene scene, Action<string, object?> clicked)
    {
        if (!_made)
        {
            _made = true;
            Make("ShiftbarSpoken", "NSAccessibilityElement", ("accessibilityPerformPress", (nint)(delegate* unmanaged<nint, nint, byte>)&Press, "B@:"), ("dealloc", (nint)(delegate* unmanaged<nint, nint, void>)&Gone, "v@:"));
        }
        var words = string.Join(" ", scene.Ops.OfType<TextOp>().Where(t => t.X >= h.X && t.X < h.X + h.W && t.Base >= h.Y && t.Base <= h.Y + h.H).OrderBy(t => t.Base).ThenBy(t => t.X).Select(t => t.Text));
        var told = scene.Told.GetValueOrDefault((h.What, h.About));
        var name = told?.Name ?? Name(h.What, h.About) ?? (words.Length > 0 ? words : h.About is Whose w ? $"{Panel.Titles[w.Cli]} account {w.Number}" : h.What);
        var area = ObjC.Frame(Do(view.Id, "window"), "convertRectToScreen:", ObjC.Frame(view.Id, "convertRect:toView:", new Rect(h.X, h.Y, h.W, h.H), 0));
        var o = New("ShiftbarSpoken");
        // A switch and one of several say how they stand.
        var on = told?.On ?? told?.Chosen;
        Do(o, "setAccessibilityRole:", NS.Const(told?.On != null ? "NSAccessibilityCheckBoxRole" : told?.Chosen != null ? "NSAccessibilityRadioButtonRole" : "NSAccessibilityButtonRole"));
        if (told?.On != null) Do(o, "setAccessibilitySubrole:", NS.Const("NSAccessibilitySwitchSubrole"));
        if (on != null) Do(o, "setAccessibilityValue:", NS.Num(on == true ? 1 : 0));
        if (told?.Open is { } open) Do(o, "setAccessibilityExpanded:", open);
        Do(o, "setAccessibilityLabel:", NS.Str(name));
        Do(o, "setAccessibilityFrame:", area);
        Do(o, "setAccessibilityParent:", view.Id);
        Tie(o, () => clicked(h.What, h.About));
        return Do(o, "autorelease");
    }

    [UnmanagedCallersOnly] static byte Press(nint self, nint _) { Safely(() => Mine<Action>(self)?.Invoke()); return 1; }
    [UnmanagedCallersOnly] static void Gone(nint self, nint _) { Untie(self); Up(self, "ShiftbarSpoken", "dealloc"); }
}
