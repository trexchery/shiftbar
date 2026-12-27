using System.Text.Json;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public sealed class SetupTests
{
    sealed class Host : ISetupHost
    {
        public Action<JsonElement> Heard = _ => { };
        public Action<IReadOnlyList<NearComputer>> Near = _ => { };
        public Action Refuse = () => { };
        public readonly List<string> Told = [], Opened = [], SignIns = [];
        public int Dials, Hung, Looks, Stopped, Joined;
        public (Action<System.Text.Json.Nodes.JsonObject>, Action) Connect(Action<JsonElement> heard) { Dials++; Heard = heard; return (x => Told.Add(JsonSerializer.Serialize(x)), () => Hung++); }
        public Action Look(Action<IReadOnlyList<NearComputer>> heard, Action refused) { Looks++; (Near, Refuse) = (heard, refused); return () => Stopped++; }
        public IReadOnlyList<(string, string)> Known { get; set; } = [];
        public IReadOnlyList<string> Installed { get; set; } = ["claude"];
        public IReadOnlyList<string> SignedIn { get; set; } = ["claude"];
        public bool Turns { get; set; }
        public void TakeTurns() => Turns = true;
        public bool Starts { get; set; }
        public bool Finished { get; set; }
        public void SignIn(string cli) => SignIns.Add(cli);
        public void Open(string link) => Opened.Add(link);
        public void Connected() => Joined++;
        public void Say(string json) => Heard(JsonDocument.Parse(json).RootElement);
    }

    static (Host H, Setup S, Action<double> Wait) New(Action<Host>? with = null)
    {
        var h = new Host();
        with?.Invoke(h);
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var s = new Setup(h) { Clock = () => now };
        return (h, s, x => { now = now.AddSeconds(x); s.Tick(); });
    }

    static void Yes(Setup s)
    {
        var was = s.Clock;
        s.Clock = () => was().AddSeconds(1);
        s.Press(s.Now!.Rows.SelectMany(r => r.Buttons).Single(b => b.Do.StartsWith("same")).Do);
        s.Clock = was;
    }

    static string[] Rows(Setup s) => [.. s.Now!.Rows.Select(r => $"{r.Lead ?? r.Icon} {r.Text}" + string.Concat(r.Buttons.Select(b => $" [{b.Text}]")))];
    static void Click(Setup s, string row, string text) => s.Press(s.Now!.Rows.Single(r => r.Text.Contains(row)).Buttons.Single(b => b.Text == text).Do);

    [Fact]
    public void Nothing_is_looked_for_before_the_person_says_yes_and_it_is_asked_once()
    {
        var (h, s, _) = New();
        s.Begin();
        Assert.Equal(["pc Mac or PC on this network [No] [Yes]"], Rows(s));
        Assert.Equal((0, 0), (h.Dials, h.Looks));
        s.Press("no");
        Assert.Equal(("Let tests take turns?", true), (s.Now!.Title, s.Now.Last));
        s.Press("turns:no");
        Assert.True(h is { Finished: true, Starts: true, Turns: false, Looks: 0 });
        Assert.Equal("Turn off", s.Now!.Foot!.Text); // said once that it starts with the computer
        s.Leave();
        Assert.Null(s.Now);
        s.Begin();
        Assert.Null(s.Now);
    }

    [Fact]
    public void A_question_without_an_answer_is_asked_again()
    {
        var (h, s, _) = New();
        s.Begin();
        s.Leave();
        Assert.Equal("Use another computer too?", s.Now!.Title);
        s.Press("yes");
        s.Leave();
        Assert.Equal((1, 1, "Use another computer too?"), (h.Hung, h.Stopped, s.Now!.Title));
        Assert.False(h.Finished);
    }

    [Fact]
    public void Two_computers_are_connected_and_the_next_one_is_looked_for()
    {
        var (h, s, wait) = New();
        s.Begin();
        s.Press("yes");
        Assert.Equal(("Skip", false), (s.Now!.Foot!.Text, s.Now.Foot.Primary));
        h.Near([new("Mac mini", "macOS", "192.168.1.5"), new("STUDIO", "Windows", "192.168.1.6")]);
        Assert.Equal(["mac Mac mini [Set up]", "pc STUDIO [Set up]", "add Not listed? [Set up]"], Rows(s));
        h.Say("""{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"192.168.1.5"}]}""");
        Assert.Equal(["mac Mac mini [Connect]", "pc STUDIO [Set up]", "add Not listed? [Set up]"], Rows(s)); // in its place
        Click(s, "Mac mini", "Connect");
        h.Say("""{"number":"482 913","name":"Mac mini"}""");
        Assert.Equal("482 913 Same on Mac mini? [No] [Yes]", Rows(s)[0]);
        Assert.Equal("each can run commands on the other", s.Now!.Note);
        wait(1);
        Click(s, "Same on", "Yes");
        Assert.Equal("482 913 Now press Yes on Mac mini [Cancel]", Rows(s)[0]);
        Assert.Equal(["{\"pick\":\"ab\"}", "{\"yes\":true,\"number\":\"482 913\"}"], h.Told);
        h.Say("""{"done":{"id":"ab","name":"Mac mini","cores":10,"git":true}}""");
        Assert.Equal("✓ Mac mini connected", Rows(s)[0]);
        Assert.Equal((1, 1, true), (h.Joined, h.Dials, s.Now!.Foot!.Primary));
        wait(3);
        Assert.Equal((2, 1), (h.Dials, h.Hung));
        h.Say("""{"looking":{"known":["ab","192.168.1.5"]}}""");
        h.Say("""{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"192.168.1.5"}]}"""); // it still looks for others, too
        Assert.Equal(["pc STUDIO [Set up]", "add Not listed? [Set up]"], Rows(s));
        h.Near([new("Mac mini", "macOS", "192.168.1.5"), new("STUDIO", "Windows", "192.168.1.6")]);
        h.Known = [("Mac mini", "macOS")];
        h.Near([new("Mac mini", "macOS", "192.168.1.5"), new("STUDIO", "Windows", "192.168.1.6")]);
        Assert.Equal(2, Rows(s).Length); // the connected one is not offered again

        Click(s, "STUDIO", "Set up");
        var steps = s.Now!.Rows[0];
        Assert.Equal(("On STUDIO, open", Setup.Site, "Cancel", false), (steps.Text, steps.Big, steps.Buttons.Single().Text, s.Now.Foot!.Primary));
        h.Say("""{"found":[{"id":"cd","name":"STUDIO","system":"Windows","at":"192.168.1.6"}]}""");
        Assert.Equal("pc STUDIO [Connect]", Rows(s)[0]); // it was opened there
        h.Say("""{"found":[]}""");
        h.Near([]);
        Assert.Equal(("Any others?", 1, true), (s.Now!.Title, s.Now.Rows.Count, s.Now.Foot!.Primary)); // nothing is left to do but to say so
        s.Press("end");
        Assert.Equal("Let tests take turns?", s.Now!.Title);
        s.Press("turns:yes");
        Assert.True(h is { Turns: true, Finished: true });
    }

    [Fact]
    public void Nobody_answers_and_the_way_on_still_shows()
    {
        var (h, s, wait) = New();
        s.Begin();
        s.Press("yes");
        Assert.Empty(s.Now!.Rows);
        var told = 0;
        s.Changed += () => told++;
        wait(6);
        Assert.Equal(1, told); // time alone changes it: that is told, once
        wait(1);
        Assert.Equal(1, told);
        Assert.Equal(("Another computer?", "On the other computer, open"), (s.Now!.Title, s.Now.Rows.Single().Text));
        h.Near([new("STUDIO", "Windows", "192.168.1.6")]);
        Assert.Equal(["pc STUDIO [Set up]", "add Not listed? [Set up]"], Rows(s));
        Click(s, "Not listed", "Set up");
        Assert.Equal("add On the other computer, open [Cancel]", Rows(s)[1]);
        h.Refuse();
        Assert.Contains("net Shiftbar may not look on this network [Allow]", Rows(s));
        s.Press("allow");
        Assert.Equal([Setup.Allow], h.Opened);
    }

    [Fact]
    public void An_office_full_of_computers_shows_four_and_the_rest_on_a_click()
    {
        var (h, s, _) = New();
        s.Another();
        h.Near([.. Enumerable.Range(1, 9).Select(i => new NearComputer("Desk " + i, "Windows", "10.0.0." + i))]);
        Assert.Equal(["pc Desk 1 [Set up]", "pc Desk 2 [Set up]", "pc Desk 3 [Set up]", "pc Desk 4 [Set up]", "more 5 more [Show]", "add Not listed? [Set up]"], Rows(s));
        h.Say("""{"found":[{"id":"ab","name":"Desk 8","system":"Windows","at":"10.0.0.8"}]}""");
        Assert.Contains("pc Desk 8 [Connect]", Rows(s)); // the one that waits is always among them
        s.Press("all");
        Assert.Equal(10, Rows(s).Length);
    }

    [Fact]
    public void One_that_is_connected_is_not_listed_whatever_it_is_called_on_the_network()
    {
        var (h, s, _) = New(x => x.Known = [("Mac mini", "macOS")]);
        s.Another();
        h.Say("""{"looking":{"known":["10.0.0.7"]}}""");
        h.Near([new("Ada's Mac mini", "macOS", "10.0.0.5"), new("Lab", "Windows", "10.0.0.7"), new("Desk", "Windows", "10.0.0.6")]);
        Assert.Equal(["pc Desk [Set up]", "add Not listed? [Set up]"], Rows(s));
    }

    [Fact]
    public void One_more_computer_later_ends_by_itself_and_asks_nothing_else()
    {
        var (h, s, wait) = New(x => x.Finished = true);
        s.Begin();
        Assert.Null(s.Now);
        s.Another();
        Assert.Equal("Done", s.Now!.Foot!.Text);
        h.Say("""{"number":"111 222","name":"Lab"}"""); // pressed over there
        Assert.Equal("111 222 Same on Lab? [No] [Yes]", Rows(s)[0]);
        h.Say("""{"failed":"The numbers did not match. Try again."}""");
        Assert.Equal("! The numbers did not match [Try again]", Rows(s)[0]);
        s.Press("again");
        Assert.Equal(2, h.Dials);
        h.Say("""{"done":{"id":"x","name":"Lab","git":false}}""");
        Assert.Equal("install Git there to run tests", s.Now!.Rows[0].Note);
        wait(3);
        Assert.NotNull(s.Now); // that is to be read
        wait(9);
        Assert.Null(s.Now);
        Assert.False(h.Starts);
    }

    [Fact]
    public void Without_an_AI_app_it_says_where_to_get_one_and_with_one_how_to_sign_in()
    {
        var (h, s, _) = New(x => (x.Installed, x.SignedIn) = ([], []));
        Assert.Equal("No AI app here yet", s.Clis!.Rows.Single().Text);
        s.Press("apps");
        Assert.Equal(["Claude Code", "Codex", "Grok", "Antigravity"], s.Clis!.Rows.Select(r => r.Text));
        s.Press("get:codex");
        Assert.Equal(["https://github.com/openai/codex"], h.Opened);
        h.Installed = ["codex", "agy"];
        Assert.Equal(["Codex", "Antigravity"], s.Clis!.Rows.Select(r => r.Text));
        Assert.Equal([true, false], s.Clis.Rows.Select(r => r.Buttons[0].Primary)); // one bright button
        s.Begin();
        Assert.False(s.Now!.Rows[0].Buttons[1].Primary);
        s.Press("signin:codex");
        Assert.Equal(["codex"], h.SignIns);
        h.SignedIn = ["codex"];
        Assert.Null(s.Clis);
    }

    [Fact]
    public void After_a_yes_it_can_still_be_given_up_and_one_that_did_not_connect_is_named()
    {
        var (h, s, _) = New(x => x.Finished = true);
        s.Another();
        const string found = """{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"192.168.1.5"}]}""", number = """{"number":"482 913","name":"Mac mini"}""";
        h.Say(found);
        h.Say(number);
        Yes(s);
        Assert.Equal(["482 913 Now press Yes on Mac mini [Cancel]", "add Not listed? [Set up]"], Rows(s)); // it is there once
        s.Press("stop");
        Assert.Equal((1, 2), (h.Hung, h.Dials));
        h.Say(found);
        Assert.Equal("mac Mac mini [Connect]", Rows(s)[0]);
        h.Say(number);
        h.Say("""{"failed":"The other computer stopped. Try again."}""");
        Assert.Equal("! Mac mini did not connect [Try again]", Rows(s)[0]);
    }

    [Fact]
    public void A_click_that_was_under_way_says_yes_to_no_number()
    {
        var (h, s, wait) = New(x => x.Finished = true);
        s.Another();
        h.Say("""{"number":"482 913","name":"Studio"}""");
        s.Press("same:482 913"); // a Connect stood there a moment ago
        s.Press("same");
        Assert.Empty(h.Told);
        wait(1);
        h.Say("""{"number":"111 222","name":"Studio"}""");
        s.Press("same:482 913");
        Assert.Empty(h.Told);
        wait(1);
        s.Press("same:111 222");
        Assert.Single(h.Told);
    }

    [Fact]
    public void Computers_of_one_name_are_two_and_none_takes_the_others_place()
    {
        var (h, s, _) = New(x => x.Finished = true);
        s.Another();
        h.Near([new("Other", "macOS", "10.0.0.2"), new("Other", "Windows", "10.0.0.3"), new("😀", "Windows", "10.0.0.4")]);
        Assert.Equal(s.Now!.Rows.Count, s.Now.Rows.Select(r => r.Key).Distinct().Count());
        h.Near([]);
        h.Say("""{"found":[{"id":"cd","name":"Studio","system":"macOS","at":"10.0.0.5"}]}""");
        h.Say("""{"found":[{"id":"ab","name":"Studio","system":"macOS","at":"10.0.0.6"},{"id":"cd","name":"Studio","system":"macOS","at":"10.0.0.5"}]}""");
        Assert.Equal(["cd", "ab", "other"], s.Now!.Rows.Select(r => r.Key));
        h.Say("""{"found":[{"id":"ab","name":"Studio","system":"macOS","at":"10.0.0.6"}]}""");
        Assert.Equal(["ab", "other"], s.Now!.Rows.Select(r => r.Key));
    }

    [Fact]
    public void After_a_failure_another_one_can_be_connected()
    {
        var (h, s, _) = New(x => x.Finished = true);
        s.Another();
        h.Say("""{"found":[{"id":"ab","name":"Mac mini","system":"macOS"},{"id":"cd","name":"Lab","system":"Windows"}]}""");
        s.Press("connect:ab");
        h.Say("""{"failed":"Mac mini did not agree."}""");
        s.Press("connect:cd");
        Assert.Equal((2, "{\"pick\":\"cd\"}"), (h.Dials, h.Told[^1]));
    }

    [Fact]
    public void Plus_among_the_first_questions_does_not_end_them()
    {
        var (h, s, wait) = New();
        s.Begin();
        s.Press("no");
        s.Another();
        h.Say("""{"done":{"id":"ab","name":"Lab"}}""");
        s.Leave();
        Assert.Equal((false, "Let tests take turns?"), (h.Finished, s.Now!.Title)); // asked when it opens again
        s.Press("turns:no");
        Assert.Equal((true, "Turn off"), (h.Finished, s.Now!.Foot!.Text));
    }

    [Fact]
    public void Only_who_never_had_Shiftbar_is_asked()
    {
        var dir = Directory.CreateTempSubdirectory("setup").FullName;
        try
        {
            var file = Path.Combine(dir, "settings.json");
            Assert.False(DockSettings.Load(file).SetUp);
            File.WriteAllText(Path.Combine(dir, "run-times.json"), "{}");
            Assert.False(DockSettings.Load(file).SetUp); // its first minute was cut short: that is kept
            File.Delete(file);
            Assert.True(DockSettings.Load(file).SetUp); // a user from before, who never changed a setting
            File.WriteAllText(file, "{}");
            Assert.True(DockSettings.Load(file).SetUp);
            File.WriteAllText(file, "not json");
            Assert.True(DockSettings.Load(file).SetUp);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void An_engine_that_does_not_start_is_told_of()
    {
        var s = new Setup(new Broken());
        s.Another();
        Assert.Equal("! blocked [Try again]", Rows(s)[0]);
        s.Dispose();
    }

    sealed class Broken : ISetupHost
    {
        public (Action<System.Text.Json.Nodes.JsonObject>, Action) Connect(Action<JsonElement> heard) => throw new EngineException("blocked");
        public Action Look(Action<IReadOnlyList<NearComputer>> heard, Action refused) => () => { };
        public IReadOnlyList<(string, string)> Known => [];
        public IReadOnlyList<string> Installed => [];
        public IReadOnlyList<string> SignedIn => [];
        public bool Turns => false;
        public void TakeTurns() { }
        public bool Starts { get; set; }
        public bool Finished { get; set; } = true;
        public void SignIn(string cli) { }
        public void Open(string link) { }
        public void Connected() { }
    }
}
