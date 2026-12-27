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
        ["settings"] = [("settings", null)], ["all settings"] = [("settings", null), ("more", "autoSwitch"), ("more", "browserFollowsAccount"), ("more", "computers")],
        ["ssh"] = [("settings", null), ("more", "computers"), ("ssh", null)], ["asks"] = [("settings", null), ("ask", "takeTurns")],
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
    public void An_address_is_always_whole()
    {
        var s = Body(State(Account(Long), agents: false));
        TextOp name = Text(s, Long), from = Texts(s).First(t => t.Text == "@example.com");
        Assert.Equal(name.X, from.X); // on two lines
        Assert.True(name.Base < from.Base);
        Assert.All(Texts(s), t => Assert.True(End(t) <= Right - 11.5, t.ToString()));
    }

    [Fact]
    public void A_question_gives_way_where_the_Remove_tile_was()
    {
        var tile = Body(State(), After(("unfold", Claude))).Hits.Last(h => h.What == "do");
        var s = Body(State(), After(("unfold", Claude), ("do", "remove")));
        foreach (var x in new[] { tile.X + 1, tile.X + tile.W - 1 })
            foreach (var y in new[] { tile.Y + 1, tile.Y + 47 })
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

    /// What panel.py stopped at: the panel on a new computer, and an account whose limits could not be read.
    [Fact]
    public void Nothing_to_show_is_shown_all_the_same()
    {
        Assert.Contains(Texts(Body(new() { View = new() })), t => t.Text.StartsWith("No agent is open", StringComparison.Ordinal));
        var none = Account() with { Meters = [] };
        Assert.Contains(Texts(Body(State(none))), t => t.Text == "work@example.com");
        Assert.Contains(Texts(Body(State(none, agents: false))), t => t.Text == "–");
    }
}
