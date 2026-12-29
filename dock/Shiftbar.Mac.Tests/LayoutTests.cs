using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Mac.Tests;

/// What must hold of the layout however it is changed, in made-up states. The recordings (ParityTests) say that it is as it was;
/// these say why.
public class LayoutTests
{
    const double Now = 1_000_000, Right = Panel.Wide - Panel.Edge;
    const string Long = "a-rather-long-name.of-one-person.with-more";

    static double Width(string text, double size, Heft bold = Heft.Plain) => text.Length * size * (bold == Heft.Plain ? 0.55 : 0.6);
    static readonly PanelLayout Layout = new(Width);

    static PanelAccount Account(string name = "work", int number = 1, bool active = true) => new()
    {
        Number = number, Active = active, Name = name, From = "@example.com", Email = name + "@example.com", Folders = ["/home/sam/api"], Under = ["week, resets in 2d · 5h 10%", "week, resets in 2d"],
        Meters = [new("5h", 34, "1h", "14:05"), new("wk", 71, "2d", "Mon 14:50")],
    };

    static PanelMachine Machine(string id = "here", string name = "This Mac") => new()
    {
        Id = id, Name = name, Up = true, Cores = 12, Cpu = 50, RamUsed = 8.0 * (1L << 30), RamTotal = 16.0 * (1L << 30), DiskFree = 90.0 * (1L << 30), DiskTotal = 200.0 * (1L << 30),
    };

    static PanelWindow Window(string name, params PanelRun[] runs) => new() { Cli = "claude", Pid = name.Length + 100, Session = name, Name = name, Folder = "/x/" + name, Status = "idle", Since = Now - 300, Runs = runs };
    static PanelRun Run(string label, string machine = "here", double ago = 60) => new() { Id = label, Label = label, Machine = machine, Started = Now - ago, Workers = 2 };
    static PanelView View(params PanelWindow[] windows) => new() { Machines = [Machine()], Windows = windows };

    static PanelState State(PanelAccount? claude = null, bool agents = true) => new()
    {
        Accounts = [new("claude", [claude ?? Account()]), new("codex", [Account("me")])], View = agents ? View(Window("Docs")) : null, SwitchDelay = 0,
        Config = new() { AutoSwitch = true, AutoSwitchPolicyAccepted = true, AutoSwitchAnyCliAccepted = true, TakeTurns = false, BrowserFollowsAccount = true },
        Browser = new() { Browser = "chrome", Installed = [new("chrome", "Google Chrome"), new("edge", "Microsoft Edge")], Profiles = [new("Default", "Work", ""), new("Profile 1", "Side", "s@example.com")] },
        Computers = new() { Machines = [new("mini", "Mac mini", 12)], Found = ["box1", "box2"] },
    };

    static Scene Body(PanelState state, Shown? shown = null, Ease? ease = null) => Layout.Body(state, Look.Night, Now, new() { Shown = shown ?? new(), Ease = ease ?? new(still: true) });

    static Shown After(params (string What, object? About)[] clicks)
    {
        var shown = new Shown();
        foreach (var (what, about) in clicks) Assert.Null(shown.Click(what, about));
        return shown;
    }

    static IEnumerable<TextOp> Texts(Scene s) => s.Ops.OfType<TextOp>();
    static TextOp Text(Scene s, string text) => Texts(s).Single(t => t.Text == text);
    static double End(TextOp t) => t.X + Width(t.Text, t.Size, t.Bold);
    static readonly Whose Claude = new("claude", 1);

    static readonly Dictionary<string, (string, object?)[]> Every = new()
    {
        ["tiles"] = [("unfold", Claude)], ["folders"] = [("unfold", Claude), ("do", "folders")], ["browser"] = [("unfold", Claude), ("do", "browser")],
        ["rename"] = [("unfold", Claude), ("do", "rename")], ["signin"] = [("unfold", Claude), ("do", "signin")], ["remove"] = [("unfold", Claude), ("do", "remove")],
        ["settings"] = [("settings", null)], ["all settings"] = [("settings", null), ("more", "autoSwitch"), ("more", "browserFollowsAccount"), ("more", "takeTurns")],
        ["ssh"] = [("settings", null), ("more", "takeTurns"), ("ssh", null)], ["asks"] = [("settings", null), ("ask", "takeTurns")],
    };

    public static TheoryData<string, string, bool> Unfolded()
    {
        var all = new TheoryData<string, string, bool>();
        foreach (var clicks in Every.Keys)
            foreach (var name in new[] { "work", Long })
                foreach (var agents in new[] { true, false }) all.Add(clicks, name, agents);
        return all;
    }

    [Theory, MemberData(nameof(Unfolded))]
    public void Nothing_lies_over_another_thing_or_past_the_edge(string clicks, string name, bool agents)
    {
        var account = Account(name) with { More = ["Sonnet 12% resets Sat 10:00", "extra usage 12.00 of 50.00 USD", "login expires Fri 10:00"] };
        var s = Body(State(account, agents), After(Every[clicks]));
        var texts = Texts(s).ToList();
        foreach (var t in texts) Assert.True(t.X >= Panel.Edge && End(t) <= Right + 0.5, t.ToString());
        foreach (var bar in s.Ops.OfType<BarOp>()) Assert.True(bar.X >= Panel.Edge && bar.X + bar.W <= Right + 0.5, bar.ToString());
        var bottom = 0.0;
        foreach (var p in s.Parts)
        {
            Assert.True(p.Y >= bottom - 0.01, $"{p.Key} lies over the one above it");
            bottom = p.Y + s.Pieces[p.Key].Tall;
        }
        Assert.True(bottom <= s.Height + 0.01);
        for (var i = 0; i < texts.Count; i++)
            for (var j = i + 1; j < texts.Count; j++)
                Assert.True(Math.Abs(texts[i].Base - texts[j].Base) > 8 || End(texts[i]) <= texts[j].X + 0.5 || End(texts[j]) <= texts[i].X + 0.5, $"{texts[i]} and {texts[j]}");
    }

    [Fact]
    public void Every_name_of_the_agents_starts_in_one_column_right_of_how_long()
    {
        var s = Body(State() with { View = View(Window("Docs", Run("Tests"), Run("Lint", ago: 30)), Window("Quiet"), Window("Asks") with { Status = "waiting" }, Window("Stop") with { Stopped = new(null) }) });
        foreach (var name in new[] { "Docs", "Quiet", "Asks", "Stop" }) Assert.Equal(Panel.Edge + Panel.Slab + 14 + Panel.Tag, Text(s, name).X);
        foreach (var long_ in new[] { "1:00", "stopped" }) Assert.InRange(Text(s, long_).X, Panel.Edge, Panel.Edge + Panel.Slab);
        Assert.All(s.Hits.Where(h => h.What == "window"), h => Assert.Equal(Panel.Bar, h.H));
    }

    [Fact]
    public void An_opened_window_names_each_of_its_commands_beside_its_own_time()
    {
        var state = State() with { View = View(Window("Docs", Run("Watch", ago: 5844), Run("Tests"), Run("Lint", ago: 30))) };
        var folded = Body(state);
        Assert.Equal(["1:37:24"], Texts(folded).Select(t => t.Text).Where(t => t.Contains(':')));
        var key = (string)folded.Hits.Single(h => h.What == "fold").About!;
        var s = Layout.Body(state, Look.Night, Now, new() { Shown = new(), Ease = new(still: true), Opened = new HashSet<string> { key } });
        foreach (var (label, time) in new[] { ("Watch", "1:37:24"), ("Tests", "1:00"), ("Lint", "0:30") }) Assert.InRange(Text(s, label).Base - Text(s, time).Base, -2, 2);
        Assert.True(Text(s, "Docs").Base < Text(s, "1:37:24").Base - 20); // the heading has no time of its own
        Assert.DoesNotContain(Texts(s), t => t.Text.StartsWith('+'));
        Assert.Contains(Texts(s), t => t.Text == "6 workers");
    }

    [Fact]
    public void An_address_is_always_whole()
    {
        var s = Body(State(Account(Long), agents: false));
        TextOp name = Text(s, Long), from = Texts(s).First(t => t.Text == "@example.com");
        Assert.Equal(name.X, from.X); // on two lines
        Assert.True(name.Base < from.Base);
        Assert.All(Texts(s), t => Assert.True(End(t) <= Right - 11.5, t.ToString()));
    }

    [Fact]
    public void An_open_account_and_its_tools_stand_on_one_card()
    {
        var alone = State();
        var state = alone with { Accounts = [alone.Accounts[0] with { Accounts = [alone.Accounts[0].Accounts[0], alone.Accounts[0].Accounts[0] with { Number = 7, Active = false }] }, .. alone.Accounts.Skip(1)] };
        static RectOp? Card(Scene s) => s.Ops.OfType<RectOp>().SingleOrDefault(r => r.X < Panel.Edge - 5 && r.Line != null);
        Assert.Null(Card(Body(state)));
        var s = Body(state, After(("unfold", Claude)));
        var card = Card(s)!;
        var tools = s.Hits.Where(h => h.What is "do" or "include").ToList();
        Assert.Contains(tools, h => h.What == "include");
        Assert.All(tools.Append(s.Hits.First(h => h.What == "unfold")), h => Assert.True(h.Y > card.Y && h.Y + h.H < card.Y + card.H, $"{h}"));
        Assert.All(s.Hits.Where(h => h.What == "window"), h => Assert.True(h.Y > card.Y + card.H + 5 || h.Y + h.H < card.Y));
        // Its app's only account has nowhere to switch to.
        Assert.DoesNotContain(Body(alone, After(("unfold", Claude))).Hits, h => h.What == "include");
    }

    [Fact]
    public void A_question_gives_way_where_the_Remove_tile_was()
    {
        var tile = Body(State(), After(("unfold", Claude))).Hits.Last(h => h.What == "do");
        var s = Body(State(), After(("unfold", Claude), ("do", "remove")));
        foreach (var x in new[] { tile.X + 1, tile.X + tile.W - 1 })
            foreach (var y in new[] { tile.Y + 1, tile.Y + tile.H - 1 })
                Assert.Equal("keep", s.At(x, y)?.What);
        var yes = s.Hits.Single(h => h.What == "yes");
        Assert.True(yes.X + yes.W <= tile.X);
    }

    [Fact]
    public void Unfolding_settles_and_never_turns_back()
    {
        var (ease, shown) = (new Ease(10), new Shown());
        var closed = Body(State(), shown, ease).Height;
        var whole = Body(State(), After(("unfold", Claude))).Height;
        shown.Click("unfold", Claude);
        var tall = new List<double>();
        for (var ms = 0; ms < 260; ms += 10)
        {
            ease.Now = 10 + ms / 1000.0;
            var s = Body(State(), shown, ease);
            tall.Add(s.Height);
            Assert.Equal(s.Parts.Select(p => p.Key).Order(), s.Pieces.Keys.Order());
        }
        Assert.Equal(tall.Order(), tall);
        Assert.Equal(closed, tall[0]);
        Assert.Equal(whole, tall[^1], 9);
        Assert.False(ease.Moving);
        Assert.True(tall[10] - closed > 0.8 * (whole - closed)); // quick at first
    }

    [Fact]
    public void Settings_opened_again_are_folded_at_once()
    {
        var (ease, shown) = (new Ease(1), After(("settings", null)));
        var folded = Body(State(), shown, ease).Height;
        shown.Click("more", "autoSwitch");
        Body(State(), shown, ease);
        ease.Now = 2;
        Assert.True(Body(State(), shown, ease).Height > folded);
        shown.Click("settings", null);
        Body(State(), shown, ease);
        shown.Click("settings", null);
        Assert.Equal(folded, Body(State(), shown, ease).Height);
    }

    [Fact]
    public void A_failure_is_told_for_ten_minutes_and_a_success_not_at_all()
    {
        List<string> Says(double ago, bool ok = false) => [.. Texts(Layout.Footer(new() { Headline = "room", View = new() { Last = new("Tests · failed in 9s", ok, true, Now - ago, "Docs", "codex") } },
            Look.Night, Now, false, false)).Select(t => t.Text)];
        Assert.Equal(["failed in 9s", "Docs", "Tests · 2m ago"], Says(120));
        Assert.Equal(["failed in 9s", "Docs", "Tests"], Says(5));
        Assert.Equal(["room"], Says(700));
        Assert.Equal(["room"], Says(5, true));
    }

    [Fact]
    public void The_foot_tells_once_that_the_list_went_up_with_a_button_against_it()
    {
        Scene Foot(Hint hint) => Layout.Footer(new() { Headline = "room", View = new() { Last = new("Tests · failed in 9s", false, true, Now - 5, "Docs", "codex") } }, Look.Night, Now, true, false, hint: hint);
        var asks = Foot(Hint.Asks);
        Assert.Equal(["Keep my place", "Back at the top"], Texts(asks).Select(t => t.Text));
        var button = asks.Hits.Single(h => h.What == "keepplace");
        Assert.True(End(Text(asks, "Back at the top")) < button.X && button.X + button.W <= Right);
        Assert.Equal(["It stays where you leave it"], Texts(Foot(Hint.Stays)).Select(t => t.Text));
        Assert.DoesNotContain(Foot(Hint.None).Hits, h => h.What == "keepplace");
    }

    [Fact]
    public void Cores_are_lit_as_busy_as_the_computer_is_and_one_at_least_for_each_window()
    {
        static WorkLine Line(string cli, int workers) => new(cli, new() { Cli = cli }, new(), [], workers);
        static string[] Lit(PanelMachine m, params WorkLine[] lines) => [.. Plan.Owners(m, lines, new Dictionary<string, Leg>(), new HashSet<string>(), new HashSet<string>()).Select(c => c.Cli ?? "-")];
        Assert.Equal([.. Enumerable.Repeat("claude", 2), .. Enumerable.Repeat("codex", 4), .. Enumerable.Repeat("-", 6)], Lit(Machine(), Line("claude", 2), Line("codex", 9)));
        Assert.Equal([.. Enumerable.Repeat("claude", 2), .. Enumerable.Repeat("other", 4), .. Enumerable.Repeat("-", 6)], Lit(Machine(), Line("claude", 2)));
        Assert.Equal(["claude", .. Enumerable.Repeat("-", 11)], Lit(Machine() with { Cpu = 0 }, Line("claude", 4)));
        Assert.Equal(32, Lit(Machine() with { Cores = 96 }).Length);
        Assert.Empty(Lit(Machine() with { Cores = 0 }));
    }

    // ---- What can be done with a Claude Code window ----

    static readonly PanelWindow Stop = Window("Stop") with { Stopped = new(Now + 7200), Account = 1 };
    static ClaudeWindow Its(PanelWindow w, int? on = null, int? keeps = null, int? moves = null, bool reconnect = false, string? other = null) =>
        new(w.Pid, w.Session!, w.Folder!, w.Account, w.Stopped != null, on, null, keeps, moves, reconnect, other);
    static Scene With(PanelWindow w, ClaudeWindow? its, double over = 0)
    {
        var state = State() with { Accounts = [new("claude", [Account(), Account("home", 2, false)])], View = View(w), Windows = its != null ? [its] : [] };
        return Layout.Body(state, Look.Night, Now, new() { Over = over > 0 ? new Dictionary<string, double> { [Panel.KeyOf(w)] = over } : new() });
    }

    [Fact]
    public void A_stopped_window_with_room_elsewhere_has_the_one_bright_button()
    {
        var s = With(Stop, Its(Stop, on: 2));
        var go = s.Hits.Single(h => h.What == "continue");
        Assert.Same(Stop, go.About);
        Assert.Equal((24, Right - 10), (go.H, go.X + go.W));
        Assert.Equal(go, s.At(go.X + 3, go.Y + 3)!.Value);
        Assert.True(End(Text(s, "back in 2h")) <= go.X); // an address goes whole or not at all
        Assert.DoesNotContain(With(Stop, Its(Stop)).Hits, h => h.What == "continue");
        Assert.Contains(With(Stop, Its(Stop, other: "codex")).Hits, h => h.What == "continue");
        Assert.Contains(Texts(With(Stop with { Stopped = new(null) }, null)), t => t.Text == "work@example.com hit its limit");
    }

    [Fact]
    public void A_pin_stands_after_the_name_of_a_window_at_work_and_shows_on_others_under_the_pointer()
    {
        static IconOp? Pin(Scene s) => s.Ops.OfType<IconOp>().SingleOrDefault(i => i.Name.StartsWith("pin", StringComparison.Ordinal));
        PanelWindow busy = Window("Docs", Run("Tests")), idle = Window("Rest");
        var s = With(busy, Its(busy));
        Assert.Equal(End(Text(s, "Docs")) + 16, Pin(s)!.X);
        Assert.False(s.Hits.Single(h => h.What == "keep").Unseen);
        Assert.Null(Pin(With(busy, null)));
        s = With(idle, Its(idle));
        Assert.Null(Pin(s));
        var spot = s.Hits.Single(h => h.What == "keep");
        Assert.Equal("window", s.At(spot.X + 3, spot.Y + 3)!.Value.What); // not to be hit where it does not show
        s = With(idle, Its(idle), over: 1);
        Assert.Equal("pin", Pin(s)!.Name);
        Assert.Equal("keep", s.At(spot.X + 3, spot.Y + 3)!.Value.What);
        s = With(idle, Its(idle, keeps: 2) with { Account = 2 });
        Assert.Equal("pin.fill", Pin(s)!.Name);
        Assert.Contains(Texts(s), t => t.Text == "on home@example.com · idle");
        s = With(busy with { Status = "busy" }, Its(busy, keeps: 2, moves: 2));
        Assert.Contains(Texts(s), t => t.Text.StartsWith("moves back to ", StringComparison.Ordinal));
        Assert.Contains(With(idle, Its(idle, reconnect: true)).Hits, h => h.What == "reconnect");
    }

    // ---- The first start ----

    static PanelState First(params SetupRow[] now) => State() with
    {
        Setup = new(new("On this Mac", "", [new("claude", "ok", "Claude Code") { Note = "work@example.com, home@example.com" }, new("codex", "app", "Codex", new SetupButton("Sign in", true, "signin:codex")) { Note = "not signed in" }]),
            new("", "", now, Foot: new("Done", false, "done"))) { Welcome = true },
    };

    [Fact]
    public void The_first_start_has_the_panel_to_itself_and_its_choices_are_lines_of_the_settings()
    {
        var state = First(new("auto", "", "Auto-switch near a limit", new SetupButton("Turn on", false, "flip:auto")) { On = false, Note = "needs a second account", Dim = true },
            new("yesauto", "", "", new SetupButton("Turn on", true, "yes:auto")) { Note = "Moves only between your own accounts." },
            new("computers", "pc", "Run tests on other computers", new SetupButton("Connect", false, "computers")) { Note = "a Mac or PC on your network" });
        var s = Body(state);
        Assert.Equal(["signin:codex", "flip:auto", "yes:auto", "computers"], s.Hits.Select(h => { Assert.Equal("setup", h.What); return h.About; }));
        Assert.DoesNotContain(Texts(s), t => t.Text is "Docs" or "This Mac" || t.Text.StartsWith("No agent", StringComparison.Ordinal));
        // Each address on a line of its own under the name, whole.
        TextOp name = Text(s, "Claude Code"), one = Text(s, "work@example.com"), two = Text(s, "home@example.com");
        Assert.Equal((name.X, name.X), (one.X, two.X));
        Assert.True(name.Base < one.Base && one.Base + 15 < two.Base);
        Assert.Equal("setup", Layout.Footer(state, Look.Night, Now, false, false).Hits.Single(h => h.What == "setup").What);
        foreach (var t in Texts(s)) Assert.True(End(t) <= Right + 0.5, t.ToString());
    }

    [Fact]
    public void The_first_starts_browser_is_a_strip_and_what_is_missing_a_line()
    {
        var s = Body(First(new("browser", "", "Switch the browser too", new SetupButton("Turn off", false, "flip:browser")) { On = true, Note = "opens each account's own profile" },
            new("which", "", "Browser", new SetupButton("Chrome", false, "which:chrome"), new SetupButton("Edge", true, "which:edge")) { Strip = true },
            new("browsersays", "", "") { Note = "No Edge profile is set for home@example.com." }));
        Assert.Equal(["signin:codex", "flip:browser", "which:chrome", "which:edge"], s.Hits.Select(h => h.About));
        Assert.Contains(Texts(s), t => t.Text.Contains("home@example.com."));
        foreach (var t in Texts(s)) Assert.True(End(t) <= Right + 0.5, t.ToString());
    }

    [Fact]
    public void A_screen_reader_hears_the_computers_the_questions_and_what_a_button_is_for()
    {
        var s = Body(State() with { View = View(Window("api", Run("tests"))) });
        var computer = Assert.Single(s.Reads, r => r.Heading);
        Assert.Equal("This Mac, processor 50%, 1 working, RAM 8.0 of 16 GB, disk 90.0 GB free", computer.Words);
        var first = Body(First());
        Assert.Contains(first.Reads, r => r is { Heading: true, Asks: "clis", Words: "On this Mac" });
        Assert.EndsWith(": Codex", first.Told[("setup", "signin:codex")].Name);
        var foot = Layout.Footer(State(), Look.Night, Now, true, false);
        Assert.Equal(["Refresh now", "Settings", "Unpin and hide", "Hide"], new[] { "refresh", "settings", "pin", "close" }.Select(w => foot.Told[(w, null)].Name));
    }

    [Fact]
    public void Folded_words_are_not_heard()
    {
        var ease = new Ease(0);
        var shown = After(("settings", null), ("part", "box"));
        Assert.Contains(Body(State() with { Computers = new() { Machines = [new("box", "Box")] } }, After(("settings", null), ("more", "takeTurns"), ("part", "box"))).Reads, r => r.Words.StartsWith("Disconnect Box?"));
        Assert.DoesNotContain(Body(State(), After()).Reads, r => r.Words.StartsWith("Disconnect"));
    }

    [Fact]
    public void The_settings_are_six_and_what_becomes_of_old_windows_is_in_sight()
    {
        string[] Switches(PanelState state, params (string, object?)[] more) => [.. Body(state, After([("settings", null), .. more])).Hits.Where(h => h.What is "set" or "ask")
            .Select(h => h.About is SetTo to ? to.Key : (string)h.About!)];
        var on = State() with { Config = State().Config with { BrowserFollowsAccount = true, TakeTurns = true }, Browser = new() { Installed = [new("chrome", "Google Chrome")], Browser = "chrome" } };
        Assert.Equal(["autoSwitch", "autoPrime", "browserFollowsAccount", "closeOldBrowserWindows", "takeTurns", "quotaNotifications", "backToTop", "launchAtLogin"], Switches(on));
        Assert.DoesNotContain("closeOldBrowserWindows", Switches(on with { Config = on.Config with { BrowserFollowsAccount = false } }));
        Assert.Contains(Body(on with { Computers = new() { Machines = [new("box", "Box")] } }, After(("settings", null))).Ops.OfType<TextOp>(), t => t.Text == "so they share this computer and Box");
        Assert.Contains(Texts(Body(on, After(("settings", null)))), t => t.Text == "in Chrome, each account's own profile");
    }

    [Fact]
    public void The_settings_scroll_as_an_ordinary_list_with_no_edges()
    {
        var s = Body(State(), After(("settings", null), ("more", "autoSwitch"), ("more", "takeTurns")));
        var deck = new Deck { Plain = true };
        var view = 200;
        deck.Place(s, 0, view, 1);
        Assert.All(deck.Spots, x => Assert.Equal(Deck.How.Open, x.How));
        Assert.Equal(s.Height - view, deck.End(s.Height, view));
        Assert.Equal(37, deck.Settle(37, deck.End(s.Height, view))); // no resting on a whole piece
        var last = deck.Items[^1];
        Assert.Equal(last.Y + last.Tall - view, deck.Reach(last.Key));
        Assert.Null(deck.Press(view - 4));
    }

    static ClaudeWindow Open(string id, string? go = null) => new(1, id, id, 1, go != null, null, null, null, null, false)
    {
        Row = new("/Users/sam/" + id, "~/" + id, "work · idle · 3m", go != null, 40, "Terminal in this folder", go),
    };

    static PanelState Alone(params ClaudeWindow[] windows) => State(agents: false) with { Windows = windows };

    [Fact]
    public void The_sessions_stand_under_the_accounts_where_the_agents_are_not_shown_five_of_them_at_first()
    {
        var all = Enumerable.Range(1, 7).Select(n => Open($"p{n}", n == 1 ? "Continue on home" : null)).ToArray();
        var s = Body(Alone(all));
        Assert.Contains(Texts(s), t => t.Text == "Sessions");
        Assert.Equal(5, s.Hits.Count(h => h.What == "sessionterminal"));
        Assert.Single(s.Hits, h => h.What == "sessioncontinue" && Equals(h.About, "p1"));
        Assert.Contains(Texts(s), t => t.Text == "+2 more");
        var shown = After(("allsessions", null));
        Assert.Equal(7, Body(Alone(all), shown).Hits.Count(h => h.What == "sessionterminal"));
        Assert.DoesNotContain(Texts(Body(Alone())), t => t.Text == "Sessions");
        Assert.DoesNotContain(Texts(Body(Alone(all), After(("settings", null)))), t => t.Text == "Sessions");
        Assert.DoesNotContain(Texts(Body(State() with { Windows = all })), t => t.Text == "Sessions");
    }

    [Fact]
    public void Up_and_down_move_a_ring_over_the_accounts_and_Enter_switches_to_the_ringed_one()
    {
        var state = Alone() with { Accounts = [new("claude", [Account(), Account("home", 2, active: false)])] };
        var s = Body(state);
        var keys = new Keys();
        var rows = Keys.Accounts(s);
        Assert.Equal([1, 2], rows.Select(h => ((Whose)h.About!).Number));
        Assert.Equal(s.Ops.Count, keys.Ringed(s, 2, Look.Night, rows).Ops.Count); // no ring before a key
        List<Keys.Target> buttons = Keys.Buttons([(2, s)]);
        Assert.Null(keys.Pressed(buttons, false));
        keys.Step(rows, true);
        Assert.Equal(1, keys.Ring!.Value.Number);
        keys.Step(rows, true);
        keys.Step(rows, true); // it stops at the end
        Assert.Equal(2, keys.Ring!.Value.Number);
        var ring = Assert.IsType<RectOp>(keys.Ringed(s, 2, Look.Night, rows).Ops[^1]);
        Assert.Equal((Look.Night["text"], 1.0), (ring.Line, ring.Thick));
        Assert.Equal("account", keys.Pressed(buttons, false)!.Value.Hit.What);
        Assert.Null(keys.Pressed(buttons, true)); // Space is for a button that Tab is on
        keys.Reset();
        keys.Step(rows, false);
        Assert.Equal(2, keys.Ring!.Value.Number);
    }

    [Fact]
    public void Tab_goes_over_every_button_that_shows_and_round_again()
    {
        var s = Body(Alone(Open("p1")));
        var foot = Layout.Footer(Alone(), Look.Night, Now, false, false);
        var keys = new Keys();
        var buttons = Keys.Buttons([(2, s), (3, foot)]);
        var seen = Enumerable.Range(0, buttons.Count).Select(_ => keys.Tab(buttons, false)!.Value).ToList();
        Assert.Equal(buttons, seen);
        Assert.Contains(seen, t => t.Hit.What == "sessionterminal");
        Assert.Equal("refresh", seen.First(t => t.View == 3).Hit.What);
        Assert.Equal(buttons[0], keys.Tab(buttons, false)!.Value); // round again
        Assert.Equal(buttons[^1], keys.Tab(buttons, true)!.Value);
        Assert.Equal(buttons[^1], keys.Pressed(buttons, true));
        var ring = Assert.IsType<RectOp>(keys.Ringed(foot, 3, Look.Night).Ops[^1]);
        Assert.Equal(buttons[^1].Hit.X - 2, ring.X);
        Assert.Equal(s.Ops.Count, keys.Ringed(s, 2, Look.Night).Ops.Count); // the ring is in one view only
        keys.Clicked();
        Assert.Null(keys.Focus);
    }

    [Fact]
    public void The_refresh_button_says_when_the_accounts_were_read()
    {
        var at = new DateTimeOffset(2026, 12, 27, 14, 5, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 27)));
        var state = State() with { Listed = at.ToUnixTimeSeconds() };
        Assert.Equal("Refresh now · updated 14:05", Layout.Footer(state, Look.Night, Now, false, false).Told[("refresh", null)].Name);
        Assert.Equal("Refresh now", Layout.Footer(state with { Refreshing = true }, Look.Night, Now, false, false).Told[("refresh", null)].Name);
    }

    [Fact]
    public void The_refresh_button_turns_and_comes_to_rest_upright()
    {
        var spin = new Spin();
        Assert.False(spin.Moving(0));
        spin.Set(true, 10);
        Assert.Equal(180, spin.Angle(10.375), 6);
        Assert.True(spin.Moving(100));
        spin.Set(false, 100.7); // nearly round: once more, never a twitch
        Assert.True(spin.Moving(100.8));
        Assert.InRange(spin.Angle(101), 0.1, 359.9);
        Assert.False(spin.Moving(101.7));
        Assert.Equal(0, spin.Angle(101.7));
    }

    [Fact]
    public void The_settings_say_what_keeps_the_browser_from_following()
    {
        var state = State() with { Browser = new() { Browser = "edge", Installed = [new("edge", "Microsoft Edge")], Says = "No Edge profile is set for b@example.com." } };
        var shown = After(("settings", null));
        Assert.Contains(Texts(Body(state, shown)), t => t.Text.Contains("b@example.com"));
        state = state with { Config = state.Config with { BrowserFollowsAccount = false } };
        Assert.DoesNotContain(Texts(Body(state, shown)), t => t.Text.Contains("b@example.com"));
    }

    // ---- The foot ----

    [Fact]
    public void The_foot_says_how_the_panel_is_pinned()
    {
        static (string Pin, bool Line, string Signs) Foot(bool pinned, bool top)
        {
            var s = Layout.Footer(new(), Look.Night, Now, pinned, false, top);
            return (s.Ops.OfType<IconOp>().Single(i => i.Name.StartsWith("pin", StringComparison.Ordinal)).Name, s.Ops.OfType<RectOp>().Any(), string.Join(' ', s.Hits.Select(h => h.What)));
        }
        Assert.Equal(("pin", false, "refresh settings pin plus"), Foot(false, false));
        Assert.Equal(("pin.fill", false, "refresh settings pin close plus"), Foot(true, false));
        Assert.Equal(("pin.fill", true, "refresh settings pin close plus"), Foot(true, true));
        Assert.Equal("Keep on top", Layout.Footer(new(), Look.Night, Now, true, false, anew: true).Told[("pin", null)].Name);
    }

    [Fact]
    public void The_edges_of_the_screen_pull_the_panel_in()
    {
        Box screen = new(0, 25, 1440, 850), at = new(500, 300, 440, 640);
        Assert.Equal((at with { Y = 235 }, new Edges(false, false, false, true)), Magnet.To(at, screen)); // it would reach past the foot
        var small = at with { H = 200 };
        Assert.Equal((small, default(Edges)), Magnet.To(small, screen));
        Assert.Equal((small with { X = 1000, Y = 25 }, Edges.Of("right top")), Magnet.To(small with { X = 985, Y = 40 }, screen));
        Assert.Equal((small with { X = 0 }, Edges.Of("left")), Magnet.To(small with { X = -300 }, screen));
        Assert.Equal("right bottom", Edges.Of("right bottom").ToString());
        Assert.Equal(new(1000, 675, 440, 200), Magnet.Put(small with { X = 3000, Y = 3000 }, screen, default)); // its screen went away
    }

    /// What the panel before this one stopped at: the panel on a new computer, and an account whose limits could not be read.
    [Fact]
    public void Nothing_to_show_is_shown_all_the_same()
    {
        Assert.Contains(Texts(Body(new() { View = new() })), t => t.Text.StartsWith("No agent is open", StringComparison.Ordinal));
        var none = Account() with { Meters = [] };
        Assert.Contains(Texts(Body(State(none))), t => t.Text == "work@example.com");
        Assert.Contains(Texts(Body(State(none, agents: false))), t => t.Text == "–");
    }
}
