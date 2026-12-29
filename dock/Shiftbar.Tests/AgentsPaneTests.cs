using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

/// The agents column, with made-up windows, runs and accounts.
[Collection("flyout")]
public sealed partial class AgentsPaneTests
{
    internal static readonly Machine Pc = new(LocalMachine.Id, "This PC", true, 31, 58.0 * (1 << 30), 64.0 * (1 << 30), 203.0 * (1 << 30), 1862.0 * (1 << 30)) { Cores = 20 };
    static readonly Machine Mini = new("mini", "Mac mini", true, 23, 10.0 * (1 << 30), 16.0 * (1 << 30), 31.0 * (1 << 30), 228.0 * (1 << 30)) { Cores = 12 };

    internal static AgentWindow Win(string cli, int pid, string? name, string folder, string status = AgentWindow.Busy) =>
        Bare(cli, pid, name, folder, status) with { Tag = $"{(char)('a' + pid % 6)}{pid % 10}" };
    static AgentWindow Bare(string cli, int pid, string? name, string folder, string status = AgentWindow.Busy) =>
        new(cli, pid, "s" + pid, name, @"C:\work\" + folder, status, DateTime.UtcNow.AddHours(-1)) { SinceUtc = DateTime.UtcNow.AddMinutes(-4.2) };

    internal static Run R(string label, double seconds, string machine = LocalMachine.Id, int workers = 0, double? est = null, string? phase = null, bool waiting = false, string? task = null) =>
        new(label + machine, "", "", label, "npm run " + label, null, machine, DateTime.UtcNow.AddSeconds(-seconds - 0.5), est, workers, phase, waiting, task);

    static LiveSession Live(int pid, string status, int account = 2, bool stopped = false) => new(pid, "s" + pid, @"C:\work\shop", @"C:\none", account, status, DateTime.UtcNow.AddHours(-1))
    {
        Stop = stopped ? new StoppedSession(pid, "s" + pid, @"C:\work\shop", @"C:\none", 1, "", Limit: new Limit("five_hour", DateTimeOffset.UtcNow.AddHours(1.1), DateTimeOffset.UtcNow.AddMinutes(-4))) : null, ContinueOn = stopped ? 2 : null,
    };

    internal static RunsView Busy(bool two = true) => new(two ? [Pc, Mini] : [Pc],
    [
        new(Win("claude", 5, "Launch page venues", "shop", AgentWindow.Idle), [], Live(5, "idle", stopped: true)),
        new(Win("claude", 7, null, "notes", AgentWindow.Waiting), [], Live(7, "waiting")),
        new(Win("agy", 2, "Resume the closure effort", "lab"), [R("Full runtime verification and build audit", 1120, two ? "mini" : "here", 2, 40, task: "task-350"), R("Export the report", 21, workers: 1)]),
        new(Win("codex", 1, "Audit the acceptance criteria", "api"), [R("Whole key check of the frozen build", 6239, two ? "mini" : "here", 3)]),
        new(Win("claude", 3, "Checkout page rework", "shop"), [R("Unit tests for the import", 128, workers: 4, est: 190), R("Type check", 12, two ? "mini" : "here", waiting: true)], Live(3, "busy")),
        new(Win("grok", 6, "Site copy pass", "site"), []),
        new(Win("claude", 4, "Hardening initiative", "assurance", AgentWindow.Idle), [], Live(4, "idle", 3)),
    ], new("Lint the workspace · failed in 48s", false, DateTime.UtcNow.AddMinutes(-3.2), "Checkout page rework", "claude"));

    static RunsView ForReadme() => new([Pc, Mini],
    [
        new(Win("claude", 7, "Dark mode for the docs", "docs", AgentWindow.Waiting), [], Live(7, "waiting")),
        new(Win("codex", 1, "Faster image uploads", "api"), [R("Unit tests for the upload queue", 372, "mini", 6)]),
        new(Win("agy", 2, "Search page redesign", "web"), [R("Type check", 41, "mini", 2)]),
        new(Win("claude", 3, "Checkout page rework", "shop"), [R("Whole test suite", 128, workers: 6, est: 190), R("Lint the workspace", 12, workers: 1), R("Build the storefront", 5, waiting: true)], Live(3, "busy")),
        new(Win("grok", 6, "Release notes", "site"), [R("Check every link", 754, workers: 2, est: 300)]),
        new(Win("claude", 4, "Flaky login test", "api", AgentWindow.Idle), [], Live(4, "idle")),
    ], new("Lint the workspace · done in 9s", true, DateTime.UtcNow.AddMinutes(-1.2), "Checkout page rework", "claude"));

    internal static Snapshot Others(string provider, double five, double week, double hours = 2, double days = 3)
    {
        var now = DateTimeOffset.UtcNow;
        return new(1, 1, [new Account(1, "me@example.com", true, "ok", new Usage(new Window(five, now.AddHours(hours)), new Window(week, now.AddDays(days)), null, null)) { Provider = provider }]);
    }

    /// `personal` at its 5-hour limit, as the stopped window says.
    internal static Snapshot Accounts()
    {
        var s = Fly.Three(34);
        var out_ = s.Accounts[0] with { Usage = new Usage(new Window(100, DateTimeOffset.UtcNow.AddHours(1.1)), new Window(58, DateTimeOffset.UtcNow.AddDays(2)), null, null), Alias = "personal" };
        return s with { Accounts = [out_, .. s.Accounts.Skip(1)] };
    }

    internal static Flyout Shown(RunsView? v, bool others = true)
    {
        var f = Fly.New(1300);
        if (others) f.Others = [("codex", Others("codex", 12, 40) with { Accounts = [Others("codex", 12, 40).Accounts[0] with { Plan = "prolite" }] }, null), ("grok", Others("grok", 0, 9), null), ("agy", Others("agy", 55, 22), null)];
        f.Render(Accounts(), null, sessions: [Live(3, "busy")]);
        f.SetStatus("12:00");
        f.ShowAgents(v);
        f.ShowForTest();
        return f;
    }

    [Fact]
    public void Each_window_shows_with_its_runs_and_the_old_list_gives_way() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(null);
        Assert.Single(f.SessionRows());
        var narrow = f.CardWidth;
        f.ShowAgents(Busy());
        f.UpdateLayout();
        Assert.Empty(f.SessionRows());
        Assert.Equal(narrow, f.CardWidth); // one width, whatever it shows
        var cards = f.Agents.Cards.ToList();
        Assert.Equal([CardKind.Stopped, CardKind.Waiting, CardKind.Window, CardKind.Window, CardKind.Window, CardKind.Window, CardKind.Window, CardKind.Quiet, CardKind.Quiet], cards.Select(c => c.Kind));
        // Those that run nothing simply go on under the others, and every bar is as tall as the next.
        Assert.Single(cards.Select(c => c.Height).Distinct());
        Assert.Equal(["Site copy pass", "Hardening initiative"], f.Agents.Cards.Where(c => c.Kind == CardKind.Quiet).Select(c => c.Name_));
        Assert.Equal(["Mac mini 3", "This PC 2"], f.Agents.Headings);
        Assert.Equal(("notes", "waiting for you 4m"), (cards[1].Name_, cards[1].State)); // no title: its folder
        Assert.Equal(["Audit the acceptance criteria", "Resume the closure effort", "Checkout page rework", "Checkout page rework", "Resume the closure effort"], cards.Where(c => c.Kind == CardKind.Window).Select(c => c.Name_)); // one line each, on each computer
        Assert.Equal(("Full runtime verification and build audit", true, "2 workers"), (cards[3].Run!.Label, cards[3].Late, cards[3].Workers));
        Assert.Equal(("Type check", "queued", null), (cards[4].Run!.Label, cards[4].Says, cards[4].Workers));
        Assert.Equal(("Unit tests for the import", false, "4 workers", 0), (cards[5].Run!.Label, cards[5].Late, cards[5].Workers, cards[5].More));
        Assert.Single(f.Agents.MachineHeads.Select(m => m.At).Distinct()); // memory and disk under each other on both
        Assert.True(f.Agents.MachineHeads.First().At is { Disk: > 0, Ram: > 0 });
        Assert.Equal([2, 3], f.Agents.MachineHeads.Select(m => m.Working)); // beside its memory: those with a command there and, here, those that only think
        Assert.StartsWith("4 of 6 accounts have room", f.StatusText);
        Assert.Equal("failed in 48s  Checkout page rework  ", f.LastRunText);
        f.ShowAgents(null);
        f.UpdateLayout();
        Assert.Equal(narrow, f.CardWidth);
        Assert.Single(f.SessionRows());
        f.Close();
    });

    [Fact]
    public void A_stopped_window_offers_to_continue_and_a_click_asks_for_the_window() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        LiveSession? go = null; AgentWindow? asked = null;
        f.ContinueRequested += s => go = s;
        f.WindowRequested += w => asked = w;
        var first = f.Agents.Cards.First();
        Assert.Equal("Continue", first.ContinueButton!.Text);
        first.ContinueButton.PerformClick();
        Assert.Equal(5, go!.Pid);
        f.Agents.Cards.ElementAt(3).Press();
        Assert.Equal("agy", asked!.Cli);
        f.Close();
    });

    [Fact]
    public void With_nothing_open_on_one_computer_only_the_accounts_show() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(new([Pc], [], null));
        Assert.False(f.HasAgents);
        f.ShowAgents(new([Pc, Mini], [], null));
        Assert.True(f.HasAgents);
        f.Close();
    });

    [Fact]
    public void A_card_is_kept_while_its_window_is_open() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        var codex = f.Agents.Cards.Single(c => c.Window!.Window.Cli == "codex");
        var v = Busy();
        f.ShowAgents(v with { Windows = [.. v.Windows.Reverse().Take(6)] });
        Assert.Contains(codex, f.Agents.Cards);
        Assert.DoesNotContain(f.Agents.Cards, c => c.Kind == CardKind.Stopped);
        f.Close();
    });

    [Fact]
    public void The_card_keeps_its_height_whatever_runs() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        var heights = new List<double>();
        foreach (var windows in new[] { 9, 3, 1, 0 })
        {
            f.ShowAgents(Busy() with { Windows = [.. Busy().Windows.Take(windows)], Machines = [Pc] });
            f.UpdateLayout();
            heights.Add(f.CardElement.ActualHeight);
        }
        Assert.True(f.HasAgents); // nothing open any more: they stay
        f.Agents.Strip.Apps.First().Fold(true); // the same card, whatever is unfolded on it
        f.UpdateLayout();
        heights.Add(f.CardElement.ActualHeight);
        Assert.Single(heights.Distinct());
        Assert.Equal(Flyout.ListWidth, f.CardWidth);
        f.Close();
    });

    /// `session` stays on `n`; `moving`: the default login has left it.
    static void Keep(Flyout f, Func<LiveSession, bool> which, int n = 2, bool moving = false) =>
        f.KeptOf = s => which(s) && Accounts().Accounts.First(a => a.Number == n) is { } a ? (a, moving ? a : null) : default;

    [Fact]
    public void A_pin_keeps_a_window_on_its_account() => Fly.Sta(() =>
    {
        if (!OperatingSystem.IsWindows()) return;
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        AgentCard Card() => f.Agents.Cards.First(c => c.Kind == CardKind.Window && c.Window!.Claude != null);
        f.KeptOf = _ => default;
        f.RefreshAgents();
        Assert.Null(Card().Kept);
        Assert.Null(f.Agents.Cards.First(c => c.Window!.Window.Cli == "codex").KeepButton); // its open windows keep their login anyway
        LiveSession? asked = null;
        f.KeepRequested += s => asked = s;
        Card().KeepButton!.PerformClick();
        Assert.Equal(Card().Window!.Claude, asked);
        Keep(f, s => s.SessionId == asked!.SessionId);
        f.RefreshAgents();
        Assert.Equal("work@example.com", Card().Kept); // the whole address, always
        f.Close();
    });

    [Theory]
    [InlineData(1470, 390, 1480, 400, "right bottom")] // near the corner: into it
    [InlineData(1500, 420, 1480, 400, "right bottom")] // half off the screen: into it too
    [InlineData(10, 100, 0, 100, "left")]
    [InlineData(700, -30, 700, 0, "top")]
    [InlineData(700, 200, 700, 200, "")]
    public void The_edges_of_the_screen_pull_the_card_in(double x, double y, double toX, double toY, string on)
    {
        var (card, edges) = Flyout.Magnet(new(x, y, 440, 640), new(0, 0, 1920, 1040), 24);
        Assert.Equal((toX, toY, on), (card.X, card.Y, edges.ToString()));
        Assert.Equal(edges, Flyout.Edges.Of(on));
    }

    [Fact]
    public void An_account_opens_and_unfolds_in_its_place() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        f.UpdateLayout();
        Assert.Equal(["claude", "codex", "grok", "agy"], f.Agents.Strip.Apps.Select(a => a.Opened.Provider));
        var claude = f.Agents.Strip.Apps.First();
        Assert.Equal([2, 1, 3], claude.Accounts.Select(a => a.Number)); // the one in use first
        System.Windows.Point On(int n) => claude.PlaceOf(n) is var (x, w) ? new(x + w / 2, AppRow.Tall / 2) : default;
        double Whole() => claude.Accounts.Sum(a => claude.PlaceOf(a.Number).W) + AppRow.Gap * (claude.Accounts.Count - 1);
        (Account? to, var wide) = (null, claude.PlaceOf(2).W);
        f.SwitchRequested += a => to = a;
        Assert.Equal((0, AgentsPane.BaseWidth), (claude.PlaceOf(2).X, Whole()));

        claude.Press(On(1)); // a tile stretches open where it is
        Assert.Equal(1, claude.Opened.Number);
        Assert.True(claude.PlaceOf(1).W > 200 && claude.PlaceOf(2).W < 40 && claude.PlaceOf(1).X > 0 && claude.Away);
        Assert.Equal(AgentsPane.BaseWidth, Whole());
        Assert.Null(to); // to look is not to switch

        var tools = f.Agents.Strip.ToolsOf("claude");
        claude.Press(On(1));
        Assert.Equal((1, true), (tools.Of!.Number, tools.Sheet.Open));
        claude.Press(On(3));
        Assert.Equal((3, true), (tools.Of!.Number, tools.Sheet.Open));
        claude.Press(On(3));
        Assert.False(tools.Sheet.Open);
        var codex = f.Agents.Strip.Apps.ElementAt(1);
        codex.Fold(true);
        f.UpdateLayout();
        Fly.Picture(f.CardElement); // painted
        Assert.StartsWith("resets ", codex.Says.Second); // unfolded: the very time
        codex.Fold(false);

        claude.Press(On(1));
        claude.Switch();
        claude.Switch(); // once is enough
        Assert.Equal(1, to!.Number);
        f.Render(Accounts() with { Accounts = [.. Accounts().Accounts.Select(a => a with { Active = a.Number == 1 })] }, null);
        Assert.Equal((1, 0d), (claude.Opened.Number, claude.PlaceOf(1).X)); // in use now: at the first place
        Assert.False(claude.Away);

        claude.Press(On(2));
        f.Agents.Strip.Reset();
        Assert.Equal(1, claude.Opened.Number);
        f.Close();
    });

    [Fact]
    public void A_click_elsewhere_takes_the_list_to_its_top_and_the_first_time_says_so() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var many = Busy() with { Windows = [.. Enumerable.Range(20, 24).Select(i => new WindowRuns(Win("codex", i, "Work " + i, "api"), [R("Suite " + i, 40)]))] };
        var f = Shown(many);
        var (on, told) = (true, false);
        f.TopOf = () => (on, told);
        f.TopTold += () => told = true;
        f.Settings.Changed += (key, value) => { if (key == "top") on = value == "on"; };
        f.HoldOpen = 0;
        f.SetPinned(true);
        f.UpdateLayout();
        double Down() { f.AgentScroller.Glide(200); f.UpdateLayout(); return f.AgentScroller.Offset; }

        var place = Down();
        Assert.True(place > 50);
        f.TurnedToTop();
        Assert.Equal((0d, Flyout.Hint.Asks, SettingsList.Names.Keep, SettingsList.Names.WentUp), (f.AgentScroller.Offset, f.HintNow, f.FootButton!.Text, f.LastRunText)); // whole beside its button
        Assert.False(told); // nobody has looked yet
        f.FootButton.PerformClick();
        Assert.Equal((place, false, true, SettingsList.Names.Stays), (f.AgentScroller.Offset, on, told, f.LastRunText));
        Assert.Null(f.FootButton);
        f.TurnedToTop();
        Assert.Equal(place, f.AgentScroller.Offset);

        on = true;
        f.TurnedToTop();
        Assert.Equal((0d, null), (f.AgentScroller.Offset, f.FootButton)); // told once is enough
        f.Close();
    });

    [Fact]
    public void One_account_is_unfolded_at_a_time_and_folds_once_the_panel_is_left() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        f.SetPinned(true);
        f.UpdateLayout();
        var strip = f.Agents.Strip;
        var (claude, codex) = (strip.Apps.First(), strip.Apps.ElementAt(1));
        claude.Open(1);
        claude.Fold(true);
        codex.Fold(true);
        Assert.Equal((null, true, false), (claude.Unfolded, codex.Unfolded != null, strip.ToolsOf("claude").Sheet.Open));
        claude.Fold(true);
        Assert.Equal((1, null), (claude.Unfolded?.Number, codex.Unfolded));

        f.HoldOpen = 0; // no dialog of its own is open
        f.FoldSoon();
        Assert.NotNull(claude.Unfolded); // not at once
        Assert.True(Fly.Until(() => claude.Unfolded == null));
        Assert.Equal((2, false), (claude.Opened.Number, strip.ToolsOf("claude").Sheet.Open)); // the one in use shows again
        f.Close();
    });

    [Fact]
    public void Many_accounts_leave_the_one_in_use_its_whole_address() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var row = new AppRow { Width = AgentsPane.BaseWidth };
        var one = Accounts().Accounts[0] with { Alias = null, Email = "some.body@company.com" };
        row.Update([.. Enumerable.Range(1, 9).Select(n => one with { Number = n, Active = n == 1 })], false);
        Assert.InRange(row.PlaceOf(9).W, 10, 34);
        Assert.True(row.PlaceOf(1).W >= 92 + AccountRow.AddressWidth(one, 9.75, false));
    });

    [Theory]
    [InlineData("✳ Audit the login", "Audit the login", true)]
    [InlineData("01 Audit the login page and its…", "Audit the login page and its tests", true)]
    [InlineData("pwsh", "Audit the login", false)]
    [InlineData("Audit the logout page", "Audit the login page", false)]
    public void A_tab_is_found_by_its_windows_name(string tab, string name, bool found) => Assert.Equal(found, TerminalTabs.Matches(tab, name));

    [Fact]
    public void The_other_computer_stands_first_whatever_either_is_doing() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var late = Win("claude", 3, "Checkout", "shop");
        var f = Shown(new([Pc, Mini], [new(late, [R("Slow one", 900, est: 10), R("Fine", 5, "mini")])], null));
        Assert.Equal(["Mac mini", "This PC"], f.Agents.MachineHeads.Select(m => m.Machine!.Name));
        Assert.Equal(["Mac mini 1", "This PC 1"], f.Agents.Headings);
        f.Close();
    });

    [Fact]
    public void A_run_without_a_computer_is_up_next_and_on_none() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var w = Win("claude", 3, "Checkout", "shop");
        var f = Shown(new([Pc, Mini], [new(w, [R("Lint", 9), R("Suite", 4, Run.Unplaced, waiting: true, phase: "Choosing a computer")])], null));
        Assert.Equal(["This PC 1", "Up next 1"], f.Agents.Headings);
        Assert.Equal("Choosing a computer", f.Agents.Cards.Last().Says);
        f.Close();
    });

    /// Whatever the figure jumps to, as many cores are lit at that very moment, not some looks later.
    [Fact]
    public void The_cores_change_together_with_the_figure() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        RunsView View(double cpu) => new([Pc with { Cpu = cpu }], [new(Win("claude", 3, "Checkout", "shop"), [R("Lint", 9)])], null); // 20 cores
        var f = Shown(View(10));
        int Lit() => f.Agents.MachineHeads.Single().Cores.Lit;
        Assert.Equal(2, Lit());
        foreach (var (cpu, lit) in new[] { (25.0, 5), (40, 8), (31, 6), (10, 2), (12, 2), (14, 3), (100, 20), (0, 0) })
        {
            f.ShowAgents(View(cpu));
            Assert.Equal((cpu, lit), (cpu, Lit()));
        }
        f.Close();
    });

    [Fact]
    public void Cores_are_lit_as_far_as_the_processor_is_busy_and_no_further_than_given() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (one, two) = (Win("claude", 3, "Checkout", "shop"), Win("codex", 4, "Audit", "api"));
        RunsView View(double cpu, params WindowRuns[] w) => new([Pc with { Cores = 8, Cpu = cpu }], w, null);
        string Lit(double cpu, params WindowRuns[] w)
        {
            var f = Shown(View(cpu, w));
            var now = string.Concat(f.Agents.MachineHeads.Single().Cores.Owners.Select(k => k == null ? '-' : k.Contains("claude") ? 'c' : 'x'));
            f.Close();
            return now;
        }
        var lint = new WindowRuns(one, [R("Lint", 9, workers: 2)]);
        var suite = new WindowRuns(two, [R("Suite", 8, workers: 3), R("Later", 1, workers: 4, waiting: true)]);
        Assert.Equal("ccxxx---", Lit(100, lint, suite)); // the rest of the load is someone else's
        Assert.Equal("ccx-----", Lit(38, lint, suite));
        Assert.Equal("cx------", Lit(2, lint, suite)); // whoever is at work shows
        Assert.Equal("cxxxxxxx", Lit(100, new WindowRuns(one, [R("Lint", 9, workers: 1)]), new WindowRuns(two, [R("Suite", 8, workers: 30)])));
        Assert.Equal("--------", Lit(90, new WindowRuns(one, [])));
    });

    [Fact]
    public void A_window_with_several_commands_is_one_line_that_opens() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(new([Pc], [new(Win("claude", 3, "Checkout", "shop"), [R("Lint", 9), R("Suite", 90, workers: 4), R("Slow one", 60, est: 10, workers: 2), R("Later", 5, waiting: true)])], null));
        var card = Assert.Single(f.Agents.Cards);
        Assert.Equal(("Slow one", 3, "7 workers"), (card.Run!.Label, card.More, card.Workers)); // what is late speaks for it; all that runs is counted
        card.PressMore();
        Assert.True(card is { HeadsAll: true, Late: false, Last: "7 workers" }); // the heading of all four, and of none in particular
        Assert.Equal([("Slow one", "2 workers", true), ("Suite", "4 workers", false), ("Lint", "1 worker", false), ("Later", null, false)], f.Agents.Cards.Skip(1).Select(c => (c.Run!.Label, c.Workers, c.Late)));
        f.Agents.Cards.First().PressMore();
        Assert.Same(card, Assert.Single(f.Agents.Cards));
        Assert.True(card is { HeadsAll: false, Late: true });
        f.Close();
    });

    /// As a person sees it, with the motion on: every frame of it is drawn, also the first, where there is no height yet.
    [Fact]
    public void Details_unfold_and_fold_again_with_the_motion_on() => Fly.Sta(() =>
    {
        Exception? wrong = null;
        System.Windows.Threading.DispatcherUnhandledExceptionEventHandler heard = (_, e) => { wrong ??= e.Exception; e.Handled = true; };
        System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += heard;
        Motion.PinEnabled = true;
        var f = Shown(Busy());
        foreach (var row in f.Agents.Strip.Apps)
            foreach (var a in row.Accounts.Select(x => x.Number).ToList())
            {
                row.Open(a, true);
                foreach (var open in new[] { true, false })
                {
                    row.Fold(open);
                    Assert.True(Fly.Until(() => Frames.AtRest));
                    Assert.Null(wrong);
                }
            }
        f.Close();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException -= heard;
    });

    /// A panel that redraws itself all day costs a processor core for nothing.
    [Fact]
    public void Nothing_moves_while_nothing_changes() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var f = Shown(Busy());
        f.ShowAgents(Without(Busy(), "Export the report", true)); // one ends, its tick and all
        f.Agents.Stay = TimeSpan.Zero;
        f.RefreshAgents();
        Assert.True(Fly.Until(() => Frames.AtRest));
        static bool Animated(System.Windows.DependencyObject o) => o is System.Windows.UIElement { HasAnimatedProperties: true } || Enumerable.Range(0, System.Windows.Media.VisualTreeHelper.GetChildrenCount(o)).Any(i => Animated(System.Windows.Media.VisualTreeHelper.GetChild(o, i)));
        Assert.False(Animated(f.CardElement));
        f.Close();
    });

    [Fact]
    public void A_button_stays_the_same_one_while_the_figures_beside_it_change() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        RunsView With(int workers) => new([Pc], [new(Win("claude", 3, "Checkout", "shop"), [R("Lint", 9, workers: workers)], Live(3, "busy"))], null);
        var f = Shown(With(1));
        Keep(f, _ => false);
        f.RefreshAgents();
        var pin = f.Agents.Cards.Single().KeepButton;
        f.ShowAgents(With(5));
        Assert.Equal("5 workers", f.Agents.Cards.Single().Workers);
        Assert.NotNull(pin);
        Assert.Same(pin, f.Agents.Cards.Single().KeepButton);
        using var menu = f.Agents.Cards.Single().MenuOf()!;
        Assert.Equal(["New terminal in this folder", "Keep on this account"], menu.Items.Cast<System.Windows.Forms.ToolStripItem>().Select(i => i.Text));
        f.Close();
    });

    [Fact]
    public void Two_sources_that_tell_of_the_same_thing_make_one_line() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        WindowRuns w = new(Win("claude", 3, "Checkout", "shop"), [R("Suite", 4, waiting: true), R("Suite", 4, waiting: true)]), idle = new(Win("grok", 6, "Site", "site"), []);
        var f = Shown(new([Pc], [w, w, idle, idle], null));
        Assert.Equal([("Checkout", 0), ("Site", 0)], f.Agents.Cards.Select(c => (c.Name_, c.More)));
        f.Close();
    });

    [Fact]
    public void A_computer_says_by_itself_what_runs_out() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy(false));
        Assert.Null(f.Agents.MachineHeads.Single().Short);
        f.ShowAgents(Busy(false) with { Machines = [Pc with { RamUsed = 62.0 * (1 << 30) }] });
        Assert.Equal("memory", f.Agents.MachineHeads.Single().Short);
        f.Close();
    });

    [Fact]
    public void What_waits_for_its_person_is_first_in_the_list() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var v = Busy();
        var f = Shown(v with { Windows = [.. v.Windows.Skip(1)] });
        Assert.Equal((CardKind.Waiting, "notes"), (f.Agents.Cards.First().Kind, f.Agents.Cards.First().Name_));
        f.ShowAgents(v with { Windows = [v.Windows[0]] });
        Assert.Equal(CardKind.Stopped, f.Agents.Cards.First().Kind);
        f.Close();
    });

    [Fact]
    public void A_bar_of_one_line_never_loses_its_workers() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var many = Enumerable.Range(20, 12).Select(i => new WindowRuns(Win("codex", i, "Window " + i, "api"), [R("Suite " + i, i)]));
        var f = Shown(new([Pc], [new(Win("claude", 1, "Phased", "x"), [R("a", 90, workers: 3, phase: "Suite 3 of 9")], Live(1, "busy")), new(Win("claude", 2, "Late", "x"), [R("b", 900, workers: 3, est: 10)]),
            new(Win("claude", 3, "Plain", "x"), [R("c", 80, workers: 3, est: 100)]), .. many], null));
        Assert.Equal(["3 workers", "3 workers", "3 workers"], new[] { "Phased", "Late", "Plain" }.Select(n => f.Agents.Cards.Single(c => c.Name_ == n).Last));
        // Its buttons have their room beside its name, whatever stands at its end.
        Keep(f, _ => false);
        f.RefreshAgents();
        var phased = f.Agents.Cards.Single(c => c.Name_ == "Phased");
        Assert.Equal(28, phased.ButtonsW);
        f.Close();
    });

    static RunsView Without(RunsView v, string label, bool? ok) => v with
    {
        Windows = [.. v.Windows.Select(w => w with { Runs = [.. w.Runs.Where(r => r.Label != label)] })],
        Ended = ok is { } o ? v.Windows.SelectMany(w => w.Runs).Where(r => r.Label == label).ToDictionary(r => r.Id, _ => o) : new Dictionary<string, bool>(),
    };

    [Theory]
    [InlineData(true, "done")]
    [InlineData(false, "failed")]
    [InlineData(null, "ended")]
    public void A_run_that_ends_says_so_in_its_place_and_then_leaves(bool? ok, string said) => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var busy = Busy();
        var f = Shown(busy);
        var at = f.Agents.Cards.ToList().FindIndex(c => c.Run?.Label == "Unit tests for the import");
        f.ShowAgents(Without(busy, "Unit tests for the import", ok));
        var card = f.Agents.Cards.ElementAt(at);
        Assert.Equal(("Unit tests for the import", said), (card.Run!.Label, card.Says));
        Assert.Equal(ok, card.Ended!.Ok);
        Assert.Contains("This PC 1", f.Agents.Headings); // it no longer counts
        f.Agents.Stay = TimeSpan.Zero;
        f.RefreshAgents();
        Assert.DoesNotContain(f.Agents.Cards, c => c.Run?.Label == "Unit tests for the import");
        f.Close();
    });

    [Fact]
    public void A_run_called_off_or_out_of_sight_just_goes() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var busy = Busy();
        var f = Shown(busy);
        f.ShowAgents(Without(busy, "Type check", null)); // never had its turn
        Assert.Empty(f.Agents.Endings);
        f.ShowAgents(Without(busy, "Whole key check of the frozen build", null) with { Machines = [Pc, Mini with { Up = false }] });
        Assert.Empty(f.Agents.Endings);
        f.Close();
    });

    /// With FLY_SHOT_DIR set: pictures of every state for the design board.
    [Fact]
    public void Pictures() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = false;
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            var tag = dark ? "dark" : "light";
            try
            {
                void Shot(string name, Flyout f) { f.UpdateLayout(); Fly.Save(Fly.Picture(f.CardElement, 1.5), Path.Combine(dir, $"{tag}-{name}.png")); Fly.Save(Fly.Picture(f.CardElement, 1), Path.Combine(dir, $"{tag}-{name}@1.png")); f.Dispose(); }
                foreach (var opened in new[] { false, true }) // for the README: dock/tools/make-readme-art.py
                {
                    var art = Fly.New(1300);
                    var accounts = Accounts();
                    art.Others = [("codex", Others("codex", 12, 40) with { Accounts = [Others("codex", 12, 40, 3.1, 5.1).Accounts[0] with { Email = "dev@example.com" }] }, null), ("grok", Others("grok", 7, 9, 4.1, 6.1), null), ("agy", Others("agy", 55, 82, 2.1, 2.1), null)];
                    art.Render(accounts with { Accounts = [.. accounts.Accounts.Select(x => x.Number == 3 ? x with { Email = "team@example.com", UsageStatus = "ok", Disabled = false, Usage = x.LastGoodUsage } : x)] }, null, sessions: [Live(3, "busy")]);
                    art.SetStatus("12:00");
                    art.ShowAgents(ForReadme());
                    art.ShowForTest();
                    if (opened) { art.Agents.Strip.Apps.First().Open(3); art.Agents.Strip.Apps.First().Fold(true); }
                    art.UpdateLayout();
                    Fly.Save(Fly.Picture(art.CardElement, 2), Path.Combine(dir, $"{tag}-readme{(opened ? "-accounts" : "")}@2.png"));
                    art.Dispose();
                }
                Shot("two-computers", Shown(Busy()));
                var c = Shown(Busy()); c.Agents.Strip.Apps.First().Open(1); Shot("accounts", c);
                Motion.PinEnabled = true;
                var e = Shown(Busy()); e.ShowAgents(Without(Without(Busy(), "Unit tests for the import", true) with { Ended = new Dictionary<string, bool> { ["Unit tests for the import" + LocalMachine.Id] = true, ["Whole key check of the frozen buildmini"] = false } }, "Whole key check of the frozen build", null) with { Ended = new Dictionary<string, bool> { ["Unit tests for the import" + LocalMachine.Id] = true, ["Whole key check of the frozen buildmini"] = false } });
                Motion.PinNow = Motion.Now + 1200; Frames.TickNow(); Shot("ended", e); Motion.PinNow = null; Motion.PinEnabled = false;
                Shot("one-computer", Shown(Busy(false)));
                var x = Shown(Busy(false)); x.Agents.Strip.Apps.First().Fold(true); Shot("accounts-expanded", x); var y = Shown(Busy(false)); y.Agents.Strip.Apps.First().Open(3); y.Agents.Strip.Apps.First().Fold(true); Shot("accounts-other", y);
                var k = Shown(Busy()); Keep(k, s => s.Status != "waiting"); k.RefreshAgents(); Shot("kept", k);
                var m = Shown(Busy()); Keep(m, s => s.Status == "busy", 3, moving: true); m.RefreshAgents(); Shot("kept-moving", m);
                Shot("quiet", Shown(new([Pc], [.. Busy(false).Windows.Where(w => w.Runs.Count == 0).Skip(1)], null), others: false));
                Shot("one-waits", Shown(Busy() with { Windows = [.. Busy().Windows.Skip(1)] }));
                Shot("one-stopped", Shown(Busy() with { Windows = [.. Busy().Windows.Take(1), .. Busy().Windows.Skip(2)] }));
                Shot("calm", Shown(Busy() with { Windows = [.. Busy().Windows.Skip(2)] }));
                Shot("twelve", Shown(Busy() with { Windows = [.. Busy().Windows.Skip(2), .. Enumerable.Range(20, 7).Select(i => new WindowRuns(Win(i % 2 == 0 ? "codex" : "claude", i, "One more piece of work " + i, "api"), [R("Suite " + i, 40 * i, i % 3 == 0 ? "mini" : "here", 2, 900)]))] }));
                Shot("nothing-open", Shown(new([Pc, Mini], [], null), others: false));
                var many = Busy(false) with { Windows = [.. Busy(false).Windows.Select(w => w.Window.Cli == "claude" && w.Runs.Count > 0 ? w with { Runs = [.. w.Runs, R("Lint the workspace", 44), R("Trade preparation tests of the server", 71, workers: 2, est: 20)] } : w)] };
                var op = Shown(many); op.Agents.Cards.First(c => c.More > 1).PressMore(); Shot("opened", op);
                var up = Shown(Busy() with { Windows = [.. Busy().Windows, .. Enumerable.Range(20, 20).Select(i => new WindowRuns(Win("codex", i, "Work " + i, "api"), [R("Suite " + i, 40)]))] });
                (up.TopOf, up.HoldOpen) = (() => (true, false), 0); up.SetPinned(true); up.UpdateLayout(); up.AgentScroller.Glide(200); up.TurnedToTop(); Shot("went-up", up);
                var week = Fly.New(1300); week.Others = [("codex", Others("codex", 0, 56) with { Accounts = [Others("codex", 0, 56).Accounts[0] with { Email = "someone.with.a.long.name@company-example.com", Usage = new Usage(null, new Window(56, DateTimeOffset.UtcNow.AddDays(6)), null, null) }] }, null), ("agy", Others("agy", 100, 100), null)]; week.Render(Accounts(), null); week.ShowAgents(Busy()); week.ShowForTest(); Shot("long-names-accounts", week); week = Fly.New(1300); week.Others = [("codex", Others("codex", 0, 56) with { Accounts = [Others("codex", 0, 56).Accounts[0] with { Email = "someone.with.a.long.name@company-example.com" }] }, null), ("agy", Others("agy", 100, 100), null)]; week.Render(Accounts(), null); week.ShowAgents(many); week.ShowForTest(); Shot("long-names", week);
                Shot("accounts-only", Shown(null));
                Shot("computer-away", Shown(Busy() with { Machines = [Pc, Mini with { Up = false, Note = "Last seen 2 min ago" }] }));
                foreach (var (name, app, open) in new[] { ("account", "claude", ""), ("account-codex", "codex", ""), ("account-resting", "claude", ""), ("account-remove", "claude", "remove"), ("account-signin", "claude", "signin"), ("account-rename", "claude", "rename"), ("account-folders", "claude", "folders"), ("account-browser", "claude", "browser") })
                {
                    var t = Shown(Busy());
                    t.BrowserChoices = _ => [new("Automatic", "Work", "browser-profile:", true), new("Personal", "", "browser-profile:1", false), new("Side project", "side@example.com", "browser-profile:2", false)];
                    t.Render(Accounts(), null, [new(@"D:\work\api", "work@example.com", ""), new(@"D:\work\site", "work@example.com", "")], [Live(3, "busy")]);
                    if (name == "account-resting") t.Agents.Strip.Apps.First().Open(1);
                    t.Agents.Strip.Apps.ElementAt(app == "codex" ? 1 : 0).Fold(true);
                    if (open.Length > 0) t.Agents.Strip.ToolsOf(app).Sheet["tiles"]!.Press(t.Agents.Strip.ToolsOf(app).Sheet["tiles"]!.Spots.ToList().FindIndex(x => x.Do == "open:" + open));
                    Shot(name, t);
                }
                foreach (var (name, open) in new[] { ("settings", ""), ("settings-auto", "auto"), ("settings-browser", "browser"), ("settings-computers", "turns"), ("settings-ssh", ""), ("settings-asks", "turns"), ("settings-alone", "") })
                {
                    var s = Shown(name == "settings-alone" ? null : Busy());
                    s.Settings.Show(name == "settings-asks" ? SheetTests.Now with { Auto = false, AutoAccepted = false, Turns = false } : SheetTests.Now);
                    s.ShowSettings();
                    if (open == "turns") { s.Settings.Sheet["auto"]!.Press(0); Shot(name + "-auto", s); continue; }
                    s.UpdateLayout(); s.UpdateLayout();
                    if (open.Length > 0) s.Settings.Sheet[open]!.Press(s.Settings.Sheet[open]!.Spots.Count - 1);
                    s.UpdateLayout(); s.UpdateLayout();
                    if (name == "settings-ssh") { s.Settings.Reveal("turns"); s.Settings.Sheet["ssh"]!.Press(0); }
                    if (open == "turns") { s.UpdateLayout(); s.Settings.View.Creep(1000); }
                    Shot(name, s);
                }
            }
            finally { Palette.ForceDark = null; }
        }
    });

    /// With FLY_SHOT_DIR set: what a run's end looks like as it happens, frame by frame.
    [Fact]
    public void Film() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = true;
        Palette.ForceDark = true;
        try
        {
            var f = Shown(Busy());
            void Pump(double ms) { var fr = new System.Windows.Threading.DispatcherFrame(); var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) }; t.Tick += (_, _) => { t.Stop(); fr.Continue = false; }; t.Start(); System.Windows.Threading.Dispatcher.PushFrame(fr); }
            Pump(300);
            f.ShowAgents(Without(Busy(), "Unit tests for the import", true));
            for (var i = 0; i < 12; i++) { Fly.Save(Fly.Picture(f.CardElement, 1), Path.Combine(dir, $"film-{i:00}.png")); Pump(i < 4 ? 80 : i == 4 ? 1750 : 25); }
            f.Agents.Strip.Apps.First().Open(3);
            for (var i = 0; i < 12; i++) { Fly.Save(Fly.Picture(f.CardElement, 1), Path.Combine(dir, $"open-{i:00}.png")); Pump(20); }
            f.Close();
        }
        finally { Palette.ForceDark = null; }
    });

    /// This very computer's agents, for a person to look at: SHIFTBAR_RUNS_PEEK names the picture to write, and
    /// SHIFTBAR_RUNS_FEED a feed command, its parts split by "|". The accounts stay made up.
    [Fact]
    public void Peek() => Fly.Sta(() =>
    {
        if (Environment.GetEnvironmentVariable("SHIFTBAR_RUNS_PEEK") is not { Length: > 0 } to) return;
        Motion.PinEnabled = false;
        var times = Path.GetTempFileName();
        var scan = new RunScan(StoreSecurity.UserProfile, new WindowsProcs(), new(times));
        var here = new LocalMachine();
        var feed = Environment.GetEnvironmentVariable("SHIFTBAR_RUNS_FEED")?.Split('|') is { Length: > 1 } c ? new FeedCommand(c[0], c[1..], _ => { }) : null;
        feed?.Start();
        var said = new List<string>();
        RunsView v = RunsView.Empty;
        for (var i = 0; i < 8; i++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            v = scan.Scan(ResumeStopped.LiveSessions(ResumeStopped.ConfigDirs(null)), feed?.Latest is { } f ? [f] : [], here.Read(), DateTime.UtcNow);
            said.Add($"{sw.ElapsedMilliseconds} ms ({scan.Took})");
            Thread.Sleep(1500);
        }
        feed?.Dispose();
        Palette.ForceDark = true;
        try { var x = Shown(v); Fly.Save(Fly.Picture(x.CardElement, 1.5), to); x.Dispose(); }
        finally { Palette.ForceDark = null; }
        said.AddRange(v.Windows.SelectMany(w => w.Runs.Select(r => $"{w.Window.Cli} {w.Window.Pid} | {w.Window.Name} | {r.Label} | {r.Machine} {r.Workers} {r.Estimate} {r.Phase} {r.Task}")));
        File.WriteAllLines(to + ".txt", said);
        File.Delete(times);
    });
}
