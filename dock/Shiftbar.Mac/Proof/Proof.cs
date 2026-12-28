#if PROOF
using System.Globalization;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The panel on a real Mac, in recorded states: it is drawn, played and clicked (`-p:Proof=true` only).
///   --proof draw RECORDING FOLDER N…    those recorded scenes as pictures, twice the size, for a comparison with panel_mac.py's
///   --proof layout RECORDING FOLDER N…  every body, head and foot laid out here with the Mac's fonts and held against it; the bodies
///                                       that gave those scenes are drawn under the same numbers
///   --proof play RECORDING FOLDER       opens the panel, unfolds, scrolls and types with made-up events; says what came of it
///   --proof link                        the backend within: started, asked, stopped and started again (an engine that stands in)
///   --proof app FOLDER [first] [light]  the whole app, clicked through (Whole.cs)
///   --proof bench RECORDING SECONDS     the panel closed, open at rest, and moving, so long each; says when each begins
internal static partial class Proof
{
    public static int Run(string[] args)
    {
        if (args[0] == "link") return Link().GetAwaiter().GetResult();
        var recorded = new Recorded(args[1]);
        if (args[0] == "news") return News(recorded, args[2]);
        if (args[0] is "draw" or "layout")
        {
            NS.Load();
            Do(Class("NSApplication"), "sharedApplication");
            var wanted = args[3..].Select(int.Parse).ToHashSet();
            NS.Pool(() =>
            {
                if (args[0] == "layout") Lay(recorded, args[2], wanted);
                else foreach (var n in wanted) Drawn(recorded.Scene(n), Path.Combine(args[2], $"{n}.png"));
            });
            return 0;
        }
        MacPanel? panel = null;
        List<string> acted = [];
        var state = Living(recorded);
        Program.Run(() =>
        {
            panel = new(new PanelLayout(NS.Width), () => state, (what, about) => { acted.Add($"{what} {about}"); if (about is Arrangement to) _order = to; });
            if (args[0] == "play") _ = Play(panel, args[2], acted);
            else if (args[0] == "film") _ = Film(panel, args[2], s => state = s, state);
            else _ = Bench(panel, double.Parse(args[2], CultureInfo.InvariantCulture), phase => state = Flying(state, phase));
        });
        return 0;
    }

    static void Drawn(Scene scene, string path)
    {
        var view = new SceneView((_, _) => { }) { Frame = new(0, 0, Panel.Wide, 900) };
        view.Show(scene);
        Picture(view.Id, path);
    }

    /// Every body, head, foot, place and trip of the recording, laid out here.
    static void Lay(Recorded recorded, string folder, HashSet<int> wanted)
    {
        var layout = new PanelLayout(NS.Width);
        Dictionary<string, (int All, int Off)> count = [];
        foreach (var c in recorded.Cases("body", "header", "footer"))
        {
            var (call, n, gives) = (c.GetProperty("call").GetString()!, c.GetProperty("state").GetInt32(), c.GetProperty("gives").GetInt32());
            var (state, look, now) = (recorded.State(n), Recorded.LookOf(c.GetProperty("look")), c.GetProperty("now").GetDouble());
            string? why;
            try
            {
                var got = call == "body" ? layout.Body(state, look, now, Recorded.HowOf(c))
                    : call == "header" ? layout.Header(state, look, now)
                    : layout.Footer(state, look, now, c.TryGetProperty("pinned", out var p) && p.GetBoolean(), c.TryGetProperty("settings", out var s) && s.GetBoolean());
                why = Recorded.Differs(recorded.Scene(gives), got);
                if (call == "body" && wanted.Remove(gives)) Drawn(got, Path.Combine(folder, $"{gives}.png"));
            }
            catch (Exception e) { why = e.GetType().Name + ": " + e.Message; }
            var (all, off) = count.GetValueOrDefault(call);
            if (why != null && off < 6) Say($"{call} {all}: {why}");
            count[call] = (all + 1, off + (why == null ? 0 : 1));
        }
        foreach (var (call, (all, off)) in count) Say($"{call}: {all} laid out, {off} another");
        foreach (var n in wanted) Say($"no body gave scene {n}");
    }

    /// A state of the recording with accounts, windows, computers and settings, its clock moved to now.
    static PanelState Living(Recorded recorded)
    {
        var bodies = recorded.Cases("body").Select(c => (Case: c, State: recorded.State(c.GetProperty("state").GetInt32()))).ToList();
        var (body, state) = bodies.FirstOrDefault(b => b.State is { View: not null, Computers: not null, Browser: not null }, bodies.First(b => b.State.View != null));
        var by = Clock.Wall() - body.GetProperty("now").GetDouble();
        return state with
        {
            Strip = true,
            View = state.View! with { Windows = [.. state.View!.Windows.Select(w => w with { Since = w.Since + by, Runs = [.. w.Runs.Select(r => r with { Started = r.Started + by })] })] },
        };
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
            foreach (var key in new[] { "autoSwitch", "browserFollowsAccount", "takeTurns" })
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

    /// Work of one window on another computer: on its way there (`phase` "Sending"), at work there (null), or none.
    static PanelState Flying(PanelState state, string? phase)
    {
        var now = Clock.Wall();
        PanelMachine M(string id, string name) => new() { Id = id, Name = name, Up = true, Cores = 12, Cpu = 40, RamUsed = 8.0 * (1L << 30), RamTotal = 16.0 * (1L << 30), DiskFree = 90.0 * (1L << 30), DiskTotal = 200.0 * (1L << 30) };
        var here = new PanelWindow { Cli = "claude", Pid = 100, Session = "a", Name = "Docs", Folder = "/x/docs", Status = "idle", Since = now - 300 };
        var away = here with { Pid = 101, Session = "b", Name = "Harbor", Status = "busy", Runs = phase == "none" ? [] : [new PanelRun { Id = "r1", Label = "build and test", Machine = "mini", Started = now - 60, Workers = 6, Estimate = 120, Phase = phase }] };
        return state with { View = new() { Machines = [M(Panel.Here, "This Mac"), M("mini", "Studio mini")], Windows = [here, away], Ended = new Dictionary<string, bool> { ["r1"] = true } } };
    }

    /// How far apart the frames came that were drawn while something moved; pauses between motions left out.
    static void Report(MacPanel p, string what)
    {
        var gaps = p.Times.Zip(p.Times.Skip(1), (a, b) => (b - a) * 1000).Where(g => g < 100).Order().ToList();
        if (gaps.Count > 0) Say($"frames-{what}: {gaps.Count}, median {gaps[gaps.Count / 2]:0.0} ms, 95th {gaps[gaps.Count * 95 / 100]:0.0} ms, over 20 ms {gaps.Count(g => g > 20)}");
    }

    /// What the screen shows of the panel's layers now, those on their way where they are now.
    static void Frame(MacPanel p, string path)
    {
        var view = Do(p.Window, "contentView");
        var b = ObjC.Frame(view, "bounds");
        var rep = Bitmap(b.W, b.H);
        var context = Do(Class("NSGraphicsContext"), "graphicsContextWithBitmapImageRep:", rep);
        var layer = Do(view, "layer");
        if (Do(layer, "presentationLayer") is not 0 and var now) layer = now;
        Do(layer, "renderInContext:", Do(context, "CGContext"));
        Do(Do(rep, "representationUsingType:properties:", 4, Do(Class("NSDictionary"), "dictionary")), "writeToFile:atomically:", NS.Str(path), 1);
        Drop(rep);
    }

    /// Each motion of the panel as pictures, so many ms after it began; the window's own alpha and place are said beside them.
    static async Task Film(MacPanel p, string folder, Action<PanelState> show, PanelState living)
    {
        try
        {
            async Task Strip(string name, params int[] at)
            {
                var began = Clock.Steady();
                foreach (var ms in at)
                {
                    var wait = began + ms / 1000.0 - Clock.Steady();
                    if (wait > 0) await Task.Delay(TimeSpan.FromSeconds(wait));
                    Frame(p, Path.Combine(folder, $"{name}-{ms:0000}.png"));
                    var f = ObjC.Frame(p.Window, "frame");
                    Say($"{name} {(Clock.Steady() - began) * 1000:0} ms: alpha {ObjC.Num(p.Window, "alphaValue"):0.00}, foot at {f.Y:0.0}, on screen {Is(p.Window, "isVisible")}");
                }
            }
            void Dark(bool on) => Do(Do(Class("NSApplication"), "sharedApplication"), "setAppearance:", Do(Class("NSAppearance"), "appearanceNamed:", NS.Const(on ? "NSAppearanceNameDarkAqua" : "NSAppearanceNameAqua")));
            foreach (var dark in new[] { true, false })
            {
                var tone = dark ? "dark" : "light";
                Dark(dark);
                show(Flying(living, "Sending"));
                await Task.Delay(2200);
                p.Open();
                await Strip(tone + "-open", 0, 40, 90, 160, 260, 450);
                Frame(p, Path.Combine(folder, tone + "-rest.png"));
                await Task.Delay(300);
                show(Flying(living, null));
                p.Refresh();
                await Strip(tone + "-fly", 60, 180, 300, 420, 560, 700, 900, 1500);
                show(Flying(living, "Bringing results back"));
                p.Refresh();
                await Strip(tone + "-stream", 100, 450);
                show(Flying(living, "none"));
                p.Refresh();
                await Strip(tone + "-end", 30, 200, 330, 460, 600, 700, 800, 880, 1100);
                await Task.Delay(600);
                var frames = p.Frames;
                await Task.Delay(1500);
                Say($"frames in 1.5 s at rest: {p.Frames - frames}");
                p.Close();
                await Strip(tone + "-close", 0, 40, 80, 200);
                await Task.Delay(2200);
                show(living with { View = null, Strip = false });
                p.Open();
                await Strip(tone + "-rows", 0, 60, 120, 180, 260, 340, 600);
                p.Close();
                await Task.Delay(400);
            }
            show(Flying(living, "Sending"));
            p.Open();
            await Task.Delay(700);
            var named = new[] { p.Views.Body, p.Views.Foot }.SelectMany(v => NS.Each(Do(v.Id, "accessibilityChildren")))
                .Select(o => $"{NS.Text(Do(o, "accessibilityRole"))?.Replace("AX", "")} \"{NS.Text(Do(o, "accessibilityLabel"))}\"{(Do(o, "accessibilityValue") is not 0 and var v ? " = " + ObjC.Num(v, "doubleValue") : "")}");
            Say("for a screen reader: " + string.Join(" | ", named));
            Click(p, "settings");
            await Task.Delay(700);
            Frame(p, Path.Combine(folder, "light-settings.png"));
            named = NS.Each(Do(p.Views.Body.Id, "accessibilityChildren")).Select(o => $"{NS.Text(Do(o, "accessibilityRole"))?.Replace("AX", "")} \"{NS.Text(Do(o, "accessibilityLabel"))}\"{(Do(o, "accessibilityValue") is not 0 and var v ? " = " + ObjC.Num(v, "doubleValue") : "")}");
            Say("settings, for a screen reader: " + string.Join(" | ", named));
            // The shade and the hand, as if the pointer were there: the pointer itself is nobody's to move.
            p.Close();
        }
        catch (Exception e) { Say(e.ToString()); }
        Environment.Exit(0);
    }

    static async Task Bench(MacPanel p, double seconds, Action<string?> fly)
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
        p.Times.Clear();
        for (var until = Clock.Steady() + seconds; Clock.Steady() < until; await Task.Delay(260)) p.Clicked("unfold", new Whose("claude", 1));
        Mark("unfolded");
        Report(p, "unfolding");
        fly("Sending");
        p.Refresh();
        await Task.Delay(1000);
        p.Times.Clear();
        Mark("flying");
        for (var until = Clock.Steady() + seconds; Clock.Steady() < until;)
        {
            foreach (var (phase, wait) in new (string?, int)[] { (null, 1200), ("Bringing results back", 500), ("none", 1200), ("Sending", 500) })
            {
                fly(phase);
                p.Refresh();
                await Task.Delay(wait);
            }
        }
        Mark("end");
        Report(p, "flying");
        await Task.Delay(1500);
        p.Close();
        Environment.Exit(0);
    }
}
#endif
