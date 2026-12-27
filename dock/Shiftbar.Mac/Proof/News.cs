#if PROOF
using Shiftbar.Fly;
using static Shiftbar.Mac.ObjC;

namespace Shiftbar.Mac;

/// Pictures of the line of a newer version and of a report, dark and light, drawn without any window (`--proof news panel.json.gz FOLDER`).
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
        var report = Report.Build("0.10.1", "macOS 15.5.0", [("Claude Code", "2.1.340 (Claude Code)"), ("Codex", "codex-cli 0.50.0"), ("Grok", null)],
            ["Auto-switch near a limit", "Show what every agent runs", "Start at login"],
            ["2026-12-27T10:14:02.0000000+00:00 Switched to sam@example.com", "2026-12-27T10:15:40.0000000+00:00 Could not read /Users/sam/projects/api/.claude/settings.json",
             "System.IO.IOException: The process cannot access the file '/Users/sam/x'.", "   at Shiftbar.Mac.Controller.RefreshNow() + 0x1a4",
             "2026-12-27T10:16:00.0000000+00:00 Update: The new version did not start, so this one is back."], ["sam"]);
        (string Name, PanelState State, bool Settings)[] all =
        [
            ("newer", living with { Newer = new("0.11", "0.10.1") }, true),
            ("downloading", living with { Newer = new("0.11", "0.10.1") { Percent = 40 } }, true),
            ("download-page", living with { Newer = new("0.11", "0.10.1") { Installs = false, Says = "Shiftbar's folder cannot be written to." } }, true),
            ("report", living with { Problem = new(report, true) }, false),
        ];
        NS.Pool(() =>
        {
            foreach (var (name, state, settings) in all)
                foreach (var (tone, look) in new[] { ("dark", Look.Night), ("light", Look.Day) })
                {
                    var now = Clock.Wall();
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
                    Part(layout.Body(state, look, now, new() { Shown = new() { Settings = settings }, Ease = new(still: true) }), head, height - head - foot);
                    var actions = layout.Footer(state, look, now, false, settings);
                    actions.Ops.Insert(0, new RectOp(1, 0, Panel.Wide - 2, foot - 1, 0, look["back"])); // the list's own view ends here
                    Part(actions, height - foot, foot);
                    Picture(card.Id, Path.Combine(folder, $"{name}-{tone}.png"));
                }
        });
        return 0;
    }
}
#endif
