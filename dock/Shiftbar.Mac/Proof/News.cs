#if PROOF
using Shiftbar.Fly;
using Shiftbar.Runs;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// Pictures of the line of a newer version, of a report, of what keeps the browser from following, of the first start's browser line
/// and of the refresh button turning, dark and light, drawn without any window (`--proof news panel.json.gz FOLDER`).
internal static partial class Proof
{
    static int News(Recorded recorded, string folder)
    {
        NS.Load();
        Do(Class("NSApplication"), "sharedApplication");
        Directory.CreateDirectory(folder);
        var layout = new PanelLayout(NS.Width);
        var living = Living(recorded);
        living = living with { Config = living.Config with { CheckForUpdates = true } };
        var report = global::Shiftbar.Report.Build("0.10.1", "macOS 15.5.0", [("Claude Code", "2.1.340 (Claude Code)"), ("Codex", "codex-cli 0.50.0"), ("Grok", null)],
            ["Auto-switch near a limit", "Show what every agent runs", "Start at login"],
            ["2026-12-27T10:14:02.0000000+00:00 Switched to sam@example.com", "2026-12-27T10:15:40.0000000+00:00 Could not read /Users/sam/projects/api/.claude/settings.json",
             "System.IO.IOException: The process cannot access the file '/Users/sam/x'.", "   at Shiftbar.Mac.Controller.RefreshNow() + 0x1a4",
             "2026-12-27T10:16:00.0000000+00:00 Update: The new version did not start, so this one is back."], ["sam"]);
        var chromes = living with
        {
            Config = living.Config with { BrowserFollowsAccount = true },
            Browser = new() { Browser = "canary", Installed = [new("chrome", "Google Chrome"), new("canary", "Google Chrome Canary"), new("edge", "Microsoft Edge")], Says = "No Chrome Canary profile is signed in as home@example.com, so the browser stays as it is for that account." },
        };
        var first = living with
        {
            Setup = new(new("On this Mac", "", [new("claude", "ok", "Claude Code") { Note = "work@example.com, home@example.com" }, new("codex", "app", "Codex", new SetupButton("Sign in", true, "signin:codex")) { Note = "not signed in" }]),
                new("", "", [new("browser", "", "Switch the browser too", new SetupButton("Turn off", false, "flip:browser")) { On = true, Note = "opens each account's own profile" },
                    new("which", "", "Browser", new SetupButton("Chrome", false, "which:chrome"), new SetupButton("Canary", true, "which:canary"), new SetupButton("Edge", false, "which:edge")) { Strip = true },
                    new("browsersays", "", "") { Note = chromes.Browser!.Says },
                    new("start", "", "Start at login", new SetupButton("Turn on", false, "flip:start")) { On = false, Note = "opens in the menu bar" }],
                    Foot: new("Done", false, "done"))) { Welcome = true },
        };
        (string Name, PanelState State, bool Settings)[] all =
        [
            ("browser-line", chromes, true),
            ("browser-unfolded", chromes, true),
            ("first-browser", first, false),
            ("newer", living with { Newer = new("0.11", "0.10.1") }, true),
            ("downloading", living with { Newer = new("0.11", "0.10.1") { Percent = 40 } }, true),
            ("download-page", living with { Newer = new("0.11", "0.10.1") { Installs = false, Says = "Shiftbar's folder cannot be written to." } }, true),
            ("report", living with { Problem = new(report, true) }, false),
            ("account claude", living, false), ("account claude folders", living, false), ("account claude remove", living, false), ("account codex", living, false),
        ];
        NS.Pool(() =>
        {
            foreach (var (name, state, settings) in all)
                foreach (var (tone, look) in new[] { ("dark", Look.Night), ("light", Look.Day) })
                {
                    var now = Clock.Wall();
                    var shown = new Shown() { Settings = settings, More = name == "browser-unfolded" ? ["browserFollowsAccount"] : [] };
                    if (name.Split(' ') is ["account", var cli, .. var what])
                    {
                        shown.Click("unfold", new Whose(cli, state.Accounts.First(g => g.Cli == cli).Accounts.First(a => a.Active).Number));
                        if (what.Length > 0) shown.Click("do", what[0]);
                    }
                    double height = Panel.Height, head = state.Problem == null && state.Strips ? Panel.Head : Panel.Title, foot = Panel.Foot;
                    var card = new SceneView((_, _) => { }) { Frame = new(0, 0, Panel.Wide, height) };
                    card.Show(new() { Ops = [new RectOp(0, 0, Panel.Wide, height, 12, look["back"], look["frame"])] });
                    void Part(Scene scene, double y, double tall)
                    {
                        var view = new SceneView((_, _) => { }) { Frame = new(0, y, Panel.Wide, tall) };
                        view.Show(scene);
                        Do(card.Id, "addSubview:", view.Id);
                    }
                    Part(layout.Header(state, look, now), 0, head);
                    Part(layout.Body(state, look, now, new() { Shown = shown, Ease = new(still: true) }), head, height - head - foot);
                    var actions = layout.Footer(state, look, now, false, settings);
                    actions.Ops.Insert(0, new RectOp(1, 0, Panel.Wide - 2, foot - 1, 0, look["back"])); // the list's own view ends here
                    Part(actions, height - foot, foot);
                    Picture(card.Id, Path.Combine(folder, $"{name}-{tone}.png"));
                }
            // The refresh button at rest and on its way round: it is to turn about its own middle.
            foreach (var (tone, look) in new[] { ("dark", Look.Night), ("light", Look.Day) })
            {
                var strip = new SceneView((_, _) => { }) { Frame = new(0, 0, 40 * 8, 40) };
                List<Op> ops = [new RectOp(0, 0, 40 * 8, 40, 0, look["back"])];
                for (var i = 0; i < 8; i++) ops.Add(new IconOp(40 * i + 20, 20, 13, "arrow.clockwise", look["muted"]) { Turn = 45 * i });
                strip.Show(new() { Ops = ops });
                Picture(strip.Id, Path.Combine(folder, $"refresh-turns-{tone}.png"));
            }
        });
        return 0;
    }
}
#endif
