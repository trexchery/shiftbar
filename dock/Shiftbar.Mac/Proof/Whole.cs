#if PROOF
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// The whole app, its controller and backend at work, clicked through with made-up events (`--proof app FOLDER`): an empty home, an engine
/// that stands in, made-up windows. What would open a terminal says so instead.
internal static partial class Proof
{
    public static void Drive(MacFront front, BackendLink link)
    {
        if (Environment.GetCommandLineArgs() is not [_, "--proof", "app", var folder, .. var parts]) return;
        _ = Through(front, link, folder, [.. parts]);
    }

    static async Task Through(MacFront front, BackendLink link, string folder, HashSet<string> parts)
    {
        var began = Clock.Steady();
        try
        {
            var p = front.Shows;
            Directory.CreateDirectory(folder);
            Notices.Quietly = true;
            Do(Do(Class("NSApplication"), "sharedApplication"), "setAppearance:", Do(Class("NSAppearance"), "appearanceNamed:", NS.Const(parts.Contains("light") ? "NSAppearanceNameAqua" : "NSAppearanceNameDarkAqua")));
            var look = parts.Contains("light") ? "light" : "dark";
            void Shot(string name) => Picture(Do(p.Window, "contentView"), Path.Combine(folder, $"{name}-{look}.png"));
            string Words() => string.Join(" | ", new[] { p.Views.Head, p.Views.Rows, p.Views.Body, p.Views.Foot }.SelectMany(v => v.Scene.Ops.OfType<TextOp>()).Select(t => t.Text));
            async Task<bool> Until(Func<bool> so, double most = 15)
            {
                for (var end = Clock.Steady() + most; Clock.Steady() < end; await Task.Delay(50)) if (so()) return true;
                return false;
            }
            await Until(() => p.Visible, 3);
            Say($"opened by itself: {p.Visible} after {Clock.Steady() - began:0.00} s; frame {ObjC.Frame(p.Window, "frame")}, pin {p.Pinned}");
            Shot("0-start");
            await link.Tell(c => c.StandIn((stop, to, dir) => Say($"would open: {stop.Cwd} on {to.Email}")));
            if (parts.Contains("first"))
            {
                await Until(() => Words().Contains("Claude Code") && Words().Contains("Done") && !Words().Contains("looking"));
                await Task.Delay(1200);
                Say("first start: " + Words());
                Shot("1-first");
                foreach (var hit in p.Views.Body.Scene.Hits) Say($"  a button: {hit.What} {hit.About}");
                Click(p, "setup", "flip:start");
                await Task.Delay(800);
                Say("start at login flipped: " + Words());
                Click(p, "settings");
                await Task.Delay(800);
                Shot("1-first-settings");
                Click(p, "settings");
                await Task.Delay(600);
                Click(p, "setup", "done");
                await Task.Delay(1200);
                Say("after Done: " + Words());
                Shot("1-first-done");
            }
            await Until(() => Words().Contains("work@example.com"));
            await Until(() => p.Views.Body.Scene.Hits.Any(h => h.What == "continue"), 8);
            await Task.Delay(500);
            Say("panel: " + Words());
            Shot("2-panel");
            Hit? pin = p.Views.Body.Scene.Hits.Where(h => h.What == "keep").Cast<Hit?>().LastOrDefault();
            if (pin?.About is PanelWindow kept)
            {
                p.Clicked("keep", kept);
                await Task.Delay(1200);
                Say("kept: " + Words());
                Shot("3-kept");
            }
            if (p.Views.Body.Scene.Hits.Any(h => h.What == "continue"))
            {
                Click(p, "continue");
                await Task.Delay(1500);
                Say($"continued: {Words()}; notices the system took: {Notices.Told}");
            }
            Click(p, "tile", new Whose("claude", 2));
            await Task.Delay(500);
            Click(p, "unfold", new Whose("claude", 2));
            await Task.Delay(900);
            Shot("4-account");
            Say("an account: " + Words());
            Click(p, "best");
            await Task.Delay(1500);
            Say("switched: " + Words());
            Shot("5-switched");
            Click(p, "settings");
            await Task.Delay(900);
            Shot("6-settings");
            Say("settings: " + Words());
            foreach (var key in new[] { "autoSwitch", "agents", "browserFollowsAccount" }) if (Unfolds(key)) { Click(p, "more", key); await Task.Delay(500); }
            Shot("6-settings-open");
            var before = (await link.Status()).Config.QuotaNotifications;
            var flip = Views().SelectMany(v => v.Scene.Hits).FirstOrDefault(h => h.What == "set" && h.About?.ToString()?.Contains("quotaNotifications") == true);
            if (flip.What != null) { p.Clicked(flip.What, flip.About); await Task.Delay(800); }
            Say($"a switch in the settings: {before} -> {(await link.Status()).Config.QuotaNotifications} ({flip.About})");
            Click(p, "settings");
            await Task.Delay(600);
            for (var i = 0; i < 3; i++)
            {
                Click(p, "pin");
                await Task.Delay(400);
                var saved = (await link.Status()).Config;
                Say($"pin: {p.Pinned}, behavior {Do(p.Window, "collectionBehavior")}; saved {saved.Pinned} {saved.PinnedOnTop} {saved.PinnedX} {saved.PinnedY} \"{saved.PinnedTo}\"; frame {ObjC.Frame(p.Window, "frame")}");
                Shot($"7-pin{i + 1}");
            }
            foreach (var entry in front.MenuNow()) Say("  menu: " + (entry == null ? "-" : entry.Text + (entry.Inside is { } sub ? " > " + string.Join(", ", sub.Select(e => e?.Text ?? "-")) : "")));
            if (parts.Contains("pinned")) { Click(p, "pin"); await Task.Delay(300); }
            else { Click(p, "close"); p.Close(); await Task.Delay(300); Say($"closed: {!p.Visible}"); }
            Say($"notices the system took: {Notices.Told}");

            IEnumerable<SceneView> Views() => [p.Views.Rows, p.Views.Body, p.Views.Foot, p.Views.Head];
            bool Unfolds(string key) => Views().Any(v => v.Scene.Hits.Any(h => h.What == "more" && Equals(h.About, key)));
        }
        catch (Exception e) { Say(e.ToString()); }
        Console.Out.Flush();
        Do(Do(Class("NSApplication"), "sharedApplication"), "terminate:", 0);
    }
}
#endif
