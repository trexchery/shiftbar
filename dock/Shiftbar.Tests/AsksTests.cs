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
        public IReadOnlyList<SetupAccount>? Accounts { get; set; } = [new("claude", "work@example.com")];
        public string? Failed { get; set; }
        public void Retry() { }
        public readonly HashSet<string> On = [];
        public BrowserRow Web { get; set; } = BrowserRow.None;
        public BrowserRow Browser(IReadOnlyList<string> emails) => Web;
        public void Pick(string browser) => Web = Web with { Id = browser };
        public bool IsOn(string key) => On.Contains(key);
        public void Turn(string key, bool on) { if (on) On.Add(key); else On.Remove(key); }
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
        var f = Shown(Fresh, others: d.Accounts is not { Count: 0 });
        if (d.Accounts is { Count: 0 }) f.Render(new Snapshot(1, null, []), null);
        f.Setup = s;
        s.Changed += f.ShowSetup; // at once, not with the next turn of the loop
        s.Begin();
        return (f, d, s, x => { now = now.AddSeconds(x); s.Tick(); });
    }

    [Fact]
    public void The_first_start_stands_in_the_panel_until_one_press_ends_it() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (f, d, s, wait) = First();
        var held = f.HoldOpen;
        void Spot(string key) => f.Agents.Choices[key]!.Press(0);
        Assert.True(f.HasAgents); // the list is there for it, with no window open
        Assert.Equal(System.Windows.Visibility.Collapsed, f.Agents.Strip.Visibility); // what was found is told once
        Assert.Equal(["claude", "codex", "second"], f.Agents.Clis.Rows.Select(r => r.Key));
        Assert.Equal(["auto", "turns", "computers", "start"], f.Agents.Choices.Rows.Select(r => r.Is.Key));
        Spot("turns");
        Assert.Empty(d.On);
        f.Agents.Choices["yesturns"]!.Since = 0; // not the second click of a double click
        f.Agents.Choices["yesturns"]!.Buttons.Single().PerformClick();
        Spot("start");
        Assert.Equal(["start", "turns"], d.On.Order());
        Spot("computers");
        Assert.Equal((held + 1, "Back"), (f.HoldOpen, f.FootButton!.Text));
        Assert.False(f.Agents.Choices.Open);
        d.Near(Office);
        d.Say("""{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"10.0.0.2"}]}""");
        void Click(string text) => f.Agents.Ask.Buttons.Single(b => b.Text == text).PerformClick();
        Click("Connect");
        d.Say("""{"number":"482 913","name":"Mac mini"}""");
        wait(1);
        Click("Yes");
        Assert.Equal(["{\"pick\":\"ab\"}", "{\"yes\":true,\"number\":\"482 913\"}"], d.Told);
        d.Say("""{"done":{"id":"ab","name":"Mac mini","cores":10,"git":true}}""");
        f.FootButton!.PerformClick();
        Assert.Equal((held, true, "Done"), (f.HoldOpen, f.Agents.Choices.Open, f.FootButton!.Text));
        f.FootButton.PerformClick();
        Assert.Equal((true, false, null), (d.Finished, f.Agents.Choices.Open, f.FootButton));
        Assert.Equal(System.Windows.Visibility.Visible, f.Agents.Strip.Visibility);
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

    static IReadOnlyList<BrowserKind> Three => [BrowserProfiles.Find("chrome")!, BrowserProfiles.Find("edge")!, BrowserProfiles.Find("brave")!];

    [Fact]
    public void The_first_starts_browser_is_picked_with_one_click() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (f, d, s, _) = First(x => (x.Accounts, x.Web) = ([new("claude", "a@example.com"), new("claude", "b@example.com")], new(Three, "edge", "Say this.")));
        Assert.Equal(["auto", "browser", "turns", "computers", "start"], f.Agents.Choices.Rows.Select(r => r.Is.Key));
        f.Agents.Choices["browser"]!.Press(0);
        Assert.Equal(["browser"], d.On);
        Assert.Equal(["auto", "browser", "which", "browsersays", "turns", "computers", "start"], f.Agents.Choices.Rows.Select(r => r.Is.Key));
        f.Agents.Choices["which"]!.Press(2);
        Assert.Equal("brave", d.Web.Id);
        Assert.Equal([false, false, true], f.Agents.Choices["which"]!.Is.Choices.Select(c => c.On));
        f.Close();
        s.Dispose();
    });

    /// With FLY_SHOT_DIR set: each step as it stands in the panel.
    [Fact]
    public void Pictures_of_the_setup() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = true;
        const string found = """{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"10.0.0.2"}]}""", number = """{"number":"482 913","name":"Mac mini"}""", done = """{"done":{"id":"ab","name":"Mac mini","cores":10,"git":true}}""";
        const string one = "work@example.com", two = "personal.address.of.somebody@example-company.co.uk";
        static SetupAccount[] All(string a, string b) => [new("claude", a), new("claude", b), new("codex", a), new("grok", a), new("agy", b)];
        (string Name, Action<Desk>? With, Action<Flyout, Desk, Setup, Action<double>> Do)[] steps =
        [
            ("first-one-account", null, (_, _, _, _) => { }),
            ("first-looking", d => d.Accounts = null, (_, _, _, _) => { }),
            ("first-all-four", d => (d.Installed, d.Accounts) = (["claude", "codex", "grok", "agy"], All(one, two)), (_, _, _, _) => { }),
            ("first-asks", d => d.Accounts = [new("claude", one), new("claude", two)], (_, _, s, _) => { s.Press("flip:start"); s.Press("flip:auto"); }),
            ("first-turns", null, (_, _, s, _) => s.Press("flip:turns")),
            ("first-browser-off", d => (d.Accounts, d.Web) = ([new("claude", one), new("claude", two)], new(Three, "edge", "")), (_, _, _, _) => { }),
            ("first-browser-on", d => (d.Accounts, d.Web) = ([new("claude", one), new("claude", two)], new(Three, "edge",
                $"No Edge profile is set for {two}. Name one after the address, or pick one under the account's Browser tile.")), (_, _, s, _) => s.Press("flip:browser")),
            ("first-no-app", d => (d.Accounts, d.Installed) = ([], []), (_, _, _, _) => { }),
            ("first-not-signed-in", d => d.Accounts = [], (_, _, _, _) => { }),
            ("broken-no-app", d => (d.Accounts, d.Installed, d.Finished) = ([], [], true), (_, _, _, _) => { }),
            ("broken-get", d => (d.Accounts, d.Installed, d.Finished) = ([], [], true), (_, _, s, _) => s.Press("apps")),
            ("broken-signed-out", d => (d.Accounts, d.Finished) = ([], true), (_, _, _, _) => { }),
            ("broken-offline", d => (d.Accounts, d.Finished) = ([new("claude", one, SetupRead.Offline)], true), (_, _, _, _) => { }),
            ("broken-expired", d => (d.Accounts, d.Finished) = ([new("claude", one), new("claude", two, SetupRead.Expired)], true), (_, _, _, _) => { }),
            ("broken-engine", d => (d.Accounts, d.Failed, d.Finished) = ([], "engine timed out", true), (_, _, _, _) => { }),
            ("computers-who", null, (_, d, s, _) => { s.Press("computers"); d.Near(Office); d.Say(found); }),
            ("computers-number", null, (_, d, s, _) => { s.Press("computers"); d.Near(Office); d.Say(found); s.Press("connect:ab"); d.Say(number); }),
            ("computers-connected", null, (f, d, s, w) => { s.Press("computers"); d.Near(Office); d.Say(found); d.Say(number); d.Say(done); }),
            ("computers-nobody", null, (_, _, s, w) => { s.Press("computers"); w(6); }),
            ("computers-failed", null, (_, d, s, _) => { s.Press("computers"); d.Near(Office); d.Say(number); d.Say("""{"failed":"The other computer stopped. Try again."}"""); }),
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
