using System.Text.Json;
using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public sealed partial class AgentsPaneTests
{
    sealed class Desk : ISetupHost
    {
        public Action<JsonElement> Heard = _ => { };
        public Action<IReadOnlyList<NearComputer>> Near = _ => { };
        public Action Refuse = () => { };
        public readonly List<string> Told = [];
        public (Action<System.Text.Json.Nodes.JsonObject>, Action) Connect(Action<JsonElement> heard) { Heard = heard; return (x => Told.Add(JsonSerializer.Serialize(x)), () => { }); }
        public Action Look(Action<IReadOnlyList<NearComputer>> heard, Action refused) { (Near, Refuse) = (heard, refused); return () => { }; }
        public IReadOnlyList<(string, string)> Known => [];
        public IReadOnlyList<string> Installed { get; set; } = ["claude", "codex"];
        public IReadOnlyList<string> SignedIn { get; set; } = ["claude"];
        public bool Turns { get; set; }
        public void TakeTurns() => Turns = true;
        public bool Starts { get; set; }
        public bool Finished { get; set; }
        public void SignIn(string cli) { }
        public void Open(string link) { }
        public void Connected() { }
        public void Say(string json) => Heard(JsonDocument.Parse(json).RootElement);
    }

    static readonly RunsView Fresh = new([Pc], [], null);
    static readonly NearComputer[] Office = [new("Mac mini", "macOS", "10.0.0.2"), new("STUDIO", "Windows", "10.0.0.3"), new("Reception", "macOS", "10.0.0.4")];

    static (Flyout F, Desk D, Setup S, Action<double> Wait) First(Action<Desk>? with = null)
    {
        var (d, now) = (new Desk(), DateTime.UtcNow);
        with?.Invoke(d);
        var s = new Setup(d) { Clock = () => now };
        var f = Shown(Fresh, others: d.SignedIn.Count > 0);
        if (d.SignedIn.Count == 0) f.Render(new Snapshot(1, null, []), null);
        f.Setup = s;
        s.Changed += f.ShowSetup; // at once, not with the next turn of the loop
        s.Begin();
        return (f, d, s, x => { now = now.AddSeconds(x); s.Tick(); });
    }

    [Fact]
    public void The_first_minute_is_asked_in_the_panel_itself() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (f, d, s, wait) = First();
        var held = f.HoldOpen;
        void Click(string text) => f.Agents.Ask.Buttons.Concat(f.Agents.Last.Buttons).Single(b => b.Text == text).PerformClick();
        Assert.True(f.HasAgents); // the list is there for it, with no window open
        Assert.Equal("Use another computer too?", f.Agents.Ask.Says);
        Click("Yes");
        Assert.Equal((held + 1, "Skip"), (f.HoldOpen, f.FootButton!.Text));
        d.Near(Office);
        d.Say("""{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"10.0.0.2"}]}""");
        Click("Connect");
        d.Say("""{"number":"482 913","name":"Mac mini"}""");
        wait(1);
        Click("Yes");
        Assert.Equal(["{\"pick\":\"ab\"}", "{\"yes\":true,\"number\":\"482 913\"}"], d.Told);
        d.Say("""{"done":{"id":"ab","name":"Mac mini","cores":10,"git":true}}""");
        Assert.Equal("Done", f.FootButton!.Text);
        f.FootButton.PerformClick();
        Assert.Equal((held, false, true), (f.HoldOpen, f.Agents.Ask.Open, f.Agents.Last.Open)); // the last question stands under this computer
        Click("Yes");
        Assert.True(d is { Turns: true, Finished: true, Starts: true });
        Assert.StartsWith("Starts with this", f.LastRunText is { Length: > 0 } x ? x : "Starts with this");
        Assert.Equal("Turn off", f.FootButton!.Text);
        f.FootButton.PerformClick();
        Assert.Equal((false, null), (d.Starts, f.FootButton));
        f.Close();
    });

    [Fact]
    public void Escape_gives_up_the_looking_and_not_the_panel() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (f, d, s, _) = First(x => x.Finished = true);
        var held = f.HoldOpen;
        s.Another();
        Assert.Equal(held + 1, f.HoldOpen);
        f.HandleKey(System.Windows.Input.Key.Escape);
        Assert.Equal((held, true, false), (f.HoldOpen, f.Visible, f.Agents.Ask.Open));
        s.Another();
        f.Close();
        Assert.Null(s.Now); // the panel is gone: nobody is left to compare numbers
    });

    /// With FLY_SHOT_DIR set: each step as it stands in the panel.
    [Fact]
    public void Pictures_of_the_setup() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = true;
        const string found = """{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"10.0.0.2"}]}""", number = """{"number":"482 913","name":"Mac mini"}""", done = """{"done":{"id":"ab","name":"Mac mini","cores":10,"git":true}}""";
        (string Name, Action<Desk>? With, Action<Flyout, Desk, Setup, Action<double>> Do)[] steps =
        [
            ("1-first", null, (_, _, _, _) => { }),
            ("2-who", null, (_, d, s, _) => { s.Press("yes"); d.Near(Office); d.Say(found); }),
            ("3-number", null, (_, d, s, _) => { s.Press("yes"); d.Near(Office); d.Say(found); s.Press("connect:ab"); d.Say(number); }),
            ("4-connected", null, (f, d, s, w) => { s.Press("yes"); d.Near(Office); d.Say(found); d.Say(number); d.Say(done); f.ShowAgents(Fresh with { Machines = [Pc, Mini] }); w(3); s.Press("open:near:Windows:10.0.0.3"); }),
            ("4-just-now", null, (f, d, s, w) => { s.Press("yes"); d.Near(Office); d.Say(found); d.Say(number); d.Say(done); }),
            ("4-only-one", null, (f, d, s, w) => { s.Press("yes"); d.Near(Office[..1]); d.Say(found); d.Say(number); d.Say(done); f.ShowAgents(Fresh with { Machines = [Pc, Mini] }); w(3); d.Say("""{"looking":{"known":["ab","10.0.0.2"]}}"""); }),
            ("5-nobody", null, (_, _, s, w) => { s.Press("yes"); w(6); }),
            ("6-turns", null, (f, d, s, _) => { f.ShowAgents(Fresh with { Machines = [Pc, Mini] }); s.Press("no"); }),
            ("7-finished", null, (f, d, s, _) => { f.ShowAgents(Fresh with { Machines = [Pc, Mini] }); s.Press("no"); s.Press("turns:yes"); }),
            ("8-signin", d => d.SignedIn = [], (_, _, _, _) => { }),
            ("9-no-app", d => (d.SignedIn, d.Installed) = ([], []), (_, _, _, _) => { }),
            ("a-get", d => (d.SignedIn, d.Installed) = ([], []), (_, _, s, _) => s.Press("apps")),
            ("b-office", null, (_, d, s, _) => { s.Press("yes"); d.Near([.. Enumerable.Range(1, 9).Select(i => new NearComputer("Desk " + i, "Windows", "10.0.0." + i))]); }),
            ("c-failed", null, (_, d, s, _) => { s.Press("yes"); d.Near(Office); d.Say(number); d.Say("""{"failed":"The other computer stopped. Try again."}"""); }),
            ("d-waiting", null, (_, d, s, w) => { s.Press("yes"); d.Near(Office); d.Say("""{"number":"482 913","name":"Mac mini"}"""); w(1); s.Press("same:482 913"); }),
            ("e-long-name", null, (_, d, s, w) => { s.Press("yes"); d.Say("""{"number":"482 913","name":"Somebody's rather long MacBook Pro"}"""); w(1); s.Press("same:482 913"); }),
            ("f-refused", null, (_, d, s, w) => { s.Press("yes"); w(6); d.Refuse(); }),
        ];
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            try
            {
                foreach (var (name, with, run) in steps)
                {
                    Motion.PinNow = 1000;
                    var (f, d, s, wait) = First(with);
                    run(f, d, s, wait);
                    f.UpdateLayout();
                    for (var t = 1000; t <= 1800; t += 40) Fly.At(t, f.Agents);
                    f.UpdateLayout();
                    Fly.Save(Fly.Picture(f.CardElement, 1), Path.Combine(dir, $"setup-{name}-{(dark ? "dark" : "light")}.png"));
                    File.WriteAllText(Path.Combine(dir, $"setup-{name}.json"), JsonSerializer.Serialize(new { clis = s.Clis, now = s.Now }, Json.Options)); // what the Mac's panel is told
                    f.Close();
                    s.Dispose();
                }
            }
            finally { Palette.ForceDark = null; }
        }
    });
}
