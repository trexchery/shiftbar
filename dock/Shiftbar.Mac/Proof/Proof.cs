#if PROOF
using System.Globalization;
using System.Text.Json;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The window half on a real Mac, without the layout: recorded scenes are drawn, played and clicked (`-p:Proof=true` only).
///   --proof draw RECORDING FOLDER N…    those scenes as pictures, twice the size, for a comparison with panel_mac.py's
///   --proof play RECORDING FOLDER       opens the panel, unfolds, scrolls and types with made-up events; says what came of it
///   --proof link                        the backend within: started, asked, stopped and started again (an engine that stands in)
///   --proof bench RECORDING SECONDS     the panel closed, open at rest, and moving, so long each; says when each begins
internal static class Proof
{
    public static int Run(string[] args)
    {
        if (args[0] == "link") return Link().GetAwaiter().GetResult();
        var recorded = new Recorded(args[1]);
        if (args[0] == "draw")
        {
            NS.Load();
            Do(Class("NSApplication"), "sharedApplication");
            NS.Pool(() =>
            {
                foreach (var n in args[3..])
                {
                    var view = new SceneView((_, _) => { }) { Frame = new(0, 0, Panel.Wide, 900) };
                    view.Show(recorded.Scene(int.Parse(n)));
                    Picture(view.Id, Path.Combine(args[2], $"{n}.png"));
                }
            });
            return 0;
        }
        var layout = new Played(recorded);
        MacPanel? panel = null;
        List<string> acted = [];
        Program.Run(() =>
        {
            panel = new(layout, () => layout.State, (what, about) => { acted.Add($"{what} {about}"); if (about is Arrangement to) _order = to; });
            if (args[0] == "play") _ = Play(panel, args[2], acted);
            else _ = Bench(panel, double.Parse(args[2], CultureInfo.InvariantCulture));
        });
        return 0;
    }

    /// What a view shows, at two pixels a point.
    internal static void Picture(nint view, string path)
    {
        var b = ObjC.Frame(view, "bounds");
        var rep = Bitmap(b.W, b.H);
        Do(view, "cacheDisplayInRect:toBitmapImageRep:", b, rep, 0);
        Do(Do(rep, "representationUsingType:properties:", 4, Do(Class("NSDictionary"), "dictionary")), "writeToFile:atomically:", NS.Str(path), 1);
        Drop(rep);
    }

    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    static extern nint InitBitmap(nint self, nint sel, nint planes, nint wide, nint high, nint bits, nint samples, byte alpha, byte planar, nint space, nint rowBytes, nint pixelBits);
    static nint Bitmap(double w, double h)
    {
        var rep = InitBitmap(Alloc("NSBitmapImageRep"), Sel("initWithBitmapDataPlanes:pixelsWide:pixelsHigh:bitsPerSample:samplesPerPixel:hasAlpha:isPlanar:colorSpaceName:bytesPerRow:bitsPerPixel:"),
            0, (nint)(w * 2), (nint)(h * 2), 8, 4, 1, 0, NS.Str("NSCalibratedRGBColorSpace"), 0, 0);
        Do(rep, "setSize:", new Size(w, h));
        return rep;
    }

    static Arrangement? _order;

    static async Task<int> Link()
    {
        List<string> heard = [];
        var link = new BackendLink(e => { lock (heard) heard.Add(e.Event); }, act => act());
        for (var i = 0; i < 2; i++)
        {
            link.Start();
            BackendStatus? status = null;
            for (var k = 0; k < 100 && status?.Accounts == null; k++)
            {
                await Task.Delay(50);
                try { status = await link.Status(); } catch (InvalidOperationException) { }
            }
            await link.Tell(c => c.Look(true));
            await Task.Delay(700);
            Say($"{status?.Panel.Sum(g => g.Accounts.Count)} accounts, \"{status?.Headline}\"; saved: {(await link.Ask(c => c.SaveSettings([("quotaNotifications", i == 0)]))).QuotaNotifications}");
            link.Stop();
            await Task.Delay(200);
        }
        lock (heard) Say("heard: " + string.Join(" ", heard));
        return 0;
    }

    // ---- Made-up events ----

    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    static extern nint MouseEvent(nint self, nint sel, nint type, Point at, nint flags, double time, nint window, nint context, nint number, nint clicks, float pressure);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    static extern nint KeyEvent(nint self, nint sel, nint type, Point at, nint flags, double time, nint window, nint context, nint chars, nint bare, byte again, ushort code);
    [System.Runtime.InteropServices.DllImport("/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics")] static extern nint CGEventCreateScrollWheelEvent2(nint source, uint units, uint wheels, int y, int x, int z);

    static void Mouse(MacPanel p, nint type, Point at) => Do(p.Window, "sendEvent:", MouseEvent(Class("NSEvent"), Sel("mouseEventWithType:location:modifierFlags:timestamp:windowNumber:context:eventNumber:clickCount:pressure:"),
        type, at, 0, NS.Uptime, Do(p.Window, "windowNumber"), 0, 0, 1, 1f));

    static void Key(MacPanel p, string text, nint flags = 0, ushort code = 0)
    {
        foreach (var type in new nint[] { 10, 11 })
        {
            var e = KeyEvent(Class("NSEvent"), Sel("keyEventWithType:location:modifierFlags:timestamp:windowNumber:context:characters:charactersIgnoringModifiers:isARepeat:keyCode:"),
                type, default, flags, NS.Uptime, Do(p.Window, "windowNumber"), 0, NS.Str(text), NS.Str(text), 0, code);
            if (type == 10 && flags != 0 && Is(p.Window, "performKeyEquivalent:", e)) continue;
            Do(p.Window, "sendEvent:", e);
        }
    }

    static Point In(View view, double x, double y) => ObjC.At(view.Id, "convertPoint:toView:", new Point(x, y), 0);

    static bool Click(MacPanel p, string what, object? about = null)
    {
        foreach (var view in new[] { p.Views.Rows, p.Views.Body, p.Views.Foot, p.Views.Head })
        {
            var hit = view.Scene.Hits.LastOrDefault(h => h.What == what && (about == null || Equals(h.About, about)));
            if (hit.What != what) continue;
            var at = In(view, hit.X + Math.Min(hit.W / 2, 60), hit.Y + hit.H / 2);
            Mouse(p, 1, at);
            Mouse(p, 2, at);
            return true;
        }
        Console.WriteLine($"  nothing to click: {what} {about}");
        return false;
    }

    static void Say(string text) => Console.WriteLine(text);

    static async Task Play(MacPanel p, string folder, List<string> acted)
    {
        try
        {
            void Shot(string name) => Picture(Do(p.Window, "contentView"), Path.Combine(folder, name + ".png"));
            p.Open();
            await Task.Delay(500);
            var tall = p.Views.Body.Frame.H;
            Shot("1-open");
            Say($"opened: {p.Visible}, draws {p.Views.Body.Scene.Ops.Count} things, frames while still {p.Frames}");

            var frames = p.Frames;
            Click(p, "unfold", new Whose("claude", 1));
            await Task.Delay(60);
            Shot("2-unfolding");
            await Task.Delay(500);
            Say($"an account unfolds: {p.Shown.Account}, {p.Frames - frames} frames");
            frames = p.Frames;
            await Task.Delay(1500);
            Say($"frames in 1.5 s at rest afterwards: {p.Frames - frames}");
            Shot("3-unfolded");

            Click(p, "do", "rename");
            await Task.Delay(700);
            Key(p, "a", 1 << 20); // all of it
            foreach (var c in "Studio two") Key(p, c.ToString());
            Key(p, "\u007f", 0, 51); // backspace
            await Task.Delay(100);
            Shot("4-typed");
            Say($"typed: \"{p.TypedNow}\"");
            Key(p, "\r", 0, 36);
            await Task.Delay(300);
            Say($"asked for: {string.Join(", ", acted.Where(a => !a.StartsWith("open")))}");

            Click(p, "unfold", new Whose("claude", 1)); // folded again
            await Task.Delay(400);
            Click(p, "settings");
            await Task.Delay(700);
            foreach (var key in new[] { "autoSwitch", "browserFollowsAccount", "computers" })
            {
                Click(p, "more", key);
                await Task.Delay(600);
            }
            Say($"settings: {p.Shown.Settings}, unfolded {string.Join(" ", p.Shown.More.Order())}; list at {p.Look_.At:0.#} of {p.Look_.End:0.#}");
            Shot("5-settings");
            var from = p.Look_.At;
            for (var i = 0; i < 12; i++)
            {
                var e = CGEventCreateScrollWheelEvent2(0, 0, 1, from > 100 ? 14 : -14, 0, 0); // by pixels
                Do(p.ScrollView, "scrollWheel:", Do(Class("NSEvent"), "eventWithCGEvent:", e));
                await Task.Delay(16);
            }
            Shot("6-scrolling");
            var let = p.Look_.At;
            await Task.Delay(800);
            Say($"scrolled from {from:0.#} to {let:0.#}, and came to rest at {p.Look_.At:0.#}");
            Shot("7-settled");

            Do(p.Window, "cancelOperation:", 0); // what Esc sends to a key window, which one opened over ssh is not
            await Task.Delay(500);
            Say($"key window: {Is(p.Window, "isKeyWindow")}, first responder: {NS.Text(Do(Do(Do(p.Window, "firstResponder"), "class"), "description"))}");
            Say($"Esc once: settings {p.Shown.Settings}, open {p.Visible}");
            Do(p.Window, "cancelOperation:", 0);
            await Task.Delay(300);
            Say($"Esc twice: open {p.Visible}");
            if (p.Visible) p.Close();

            p.Open();
            await Task.Delay(300);
            var named = NS.Each(Do(p.Views.Body.Id, "accessibilityChildren")).Concat(NS.Each(Do(p.Views.Foot.Id, "accessibilityChildren"))).Select(o => NS.Text(Do(o, "accessibilityLabel"))).ToList();
            Say($"for a screen reader: {string.Join(" | ", named)}");
            // An app's row, taken by its middle and let go under the next one.
            var row = p.Views.Body.Scene.Hits.First(h => h.About is Whose { Cli: "claude" });
            var at = In(p.Views.Body, row.X + 80, row.Y + 20);
            Mouse(p, 1, at);
            for (var i = 1; i <= 12; i++) { Mouse(p, 6, at with { Y = at.Y - i * 4 }); await Task.Delay(16); }
            Shot("8-dragged");
            Mouse(p, 2, at with { Y = at.Y - 48 });
            await Task.Delay(500);
            Say($"dragged: {string.Join(", ", acted.Where(a => a.StartsWith("arranged")))} {string.Join(" ", _order?.Apps ?? [])}");
            Do(p.Window, "setAppearance:", Do(Class("NSAppearance"), "appearanceNamed:", NS.Const("NSAppearanceNameDarkAqua")));
            Click(p, "settings");
            await Task.Delay(700);
            Shot("9-dark");
            Click(p, "pin");
            await Task.Delay(100);
            Say($"pinned: {p.Pinned}");
            p.Close();
        }
        catch (Exception e) { Say(e.ToString()); }
        Environment.Exit(0);
    }

    static async Task Bench(MacPanel p, double seconds)
    {
        void Mark(string name) { Say($"{name} {Clock.Wall():0.000} {p.Frames}"); Console.Out.Flush(); }
        Mark("ready");
        await Task.Delay(1500);
        Mark("closed");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        p.Open();
        Do(p.Window, "displayIfNeeded");
        Mark("drawn");
        await Task.Delay(1500);
        Mark("rest");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        Mark("moving");
        for (var until = Clock.Steady() + seconds; Clock.Steady() < until; await Task.Delay(260)) p.Clicked("unfold", new Whose("claude", 1));
        Mark("end");
        await Task.Delay(1500);
        p.Close();
        Environment.Exit(0);
    }

    /// Plays what was recorded: each place that a click leads to, frame by frame from the moment it was reached.
    sealed class Played : ILayout
    {
        readonly Recorded _all;
        readonly Dictionary<string, List<JsonElement>> _bodies = [];
        readonly int _state;
        string _now = "";
        double _since;
        public PanelState State { get; }

        public Played(Recorded all)
        {
            _all = all;
            var bodies = all.Cases("body").ToList();
            _state = bodies.First(b => all.State(b.GetProperty("state").GetInt32()).View != null).GetProperty("state").GetInt32();
            State = all.State(_state) with { Strip = true };
            foreach (var b in bodies.Where(b => b.GetProperty("state").GetInt32() == _state && b.TryGetProperty("ease", out _)))
            {
                var key = Key(b.GetProperty("look").GetString()!, Recorded.ShownOf(b.GetProperty("shown")));
                if (!_bodies.TryGetValue(key, out var frames)) _bodies[key] = frames = [];
                if (frames.Count == 0 || Now(b) > Now(frames[^1])) frames.Add(b);
            }
        }

        static double Now(JsonElement b) => b.GetProperty("ease").GetProperty("now").GetDouble();
        static string Key(string look, Shown s) => $"{look} {s.Account} {s.Tile} {s.Asking} {s.Settings} {s.Typing} {string.Join(",", s.More.Order())}";

        public Scene Body(PanelState state, Look look, double now, BodyHow how)
        {
            var key = Key(look.Dark ? "dark" : "light", how.Shown);
            if (!_bodies.TryGetValue(key, out var frames)) return new() { Height = 40, Ops = [new TextOp(20, 20, "not recorded: " + key, 12, Heft.Plain, look["bad"])] };
            if (key != _now) (_now, _since) = (key, how.Ease.Now);
            var first = Now(frames[0]);
            var b = how.Ease.Still ? frames[^1] : frames.Last(f => Now(f) - first <= how.Ease.Now - _since + 0.001);
            how.Ease.Ways.Clear();
            foreach (var (k, w) in Recorded.WaysOf(b.GetProperty("ways"))) how.Ease.Ways[k] = w with { Since = w.Since - first + _since };
            return _all.Scene(b.GetProperty("gives").GetInt32());
        }

        Scene Of(string call, Look look) => _all.Scene(_all.Cases(call).First(c => c.GetProperty("state").GetInt32() == _state && Recorded.LookOf(c.GetProperty("look")) == look).GetProperty("gives").GetInt32());
        readonly Dictionary<(string, bool), Scene> _ends = [];
        Scene End(string call, Look look) => _ends.TryGetValue((call, look.Dark), out var s) ? s : _ends[(call, look.Dark)] = Of(call, look);
        public Scene Header(PanelState state, Look look, double now) => new() { Height = Panel.Head };
        public Scene Footer(PanelState state, Look look, double now, bool pinned, bool settings) => End("footer", look);
        public IReadOnlyDictionary<Whose, Place> Places(IReadOnlyList<PanelGroup> groups, IReadOnlyDictionary<string, int> told) => new Dictionary<Whose, Place>();
        public IReadOnlyDictionary<string, Leg> Trips(PanelView view, double now) => new Dictionary<string, Leg>();
        public IReadOnlyDictionary<string, WorkLine> Out(PanelView view, double now) => new Dictionary<string, WorkLine>();
        public PanelView Homing(PanelView view, IEnumerable<WorkLine> lines) => view;
    }
}
#endif
