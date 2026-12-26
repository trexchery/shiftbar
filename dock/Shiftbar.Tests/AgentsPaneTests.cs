using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

/// The agents column, with made-up windows, runs and accounts.
[Collection("flyout")]
public sealed class AgentsPaneTests
{
    static readonly Machine Pc = new(LocalMachine.Id, "This PC", true, 31, 58.0 * (1 << 30), 64.0 * (1 << 30), 203.0 * (1 << 30), 1862.0 * (1 << 30)) { Cores = 20 };
    static readonly Machine Mini = new("mini", "Mac mini", true, 23, 10.0 * (1 << 30), 16.0 * (1 << 30), 31.0 * (1 << 30), 228.0 * (1 << 30)) { Cores = 12 };

    static AgentWindow Win(string cli, int pid, string? name, string folder, string status = AgentWindow.Busy) =>
        new(cli, pid, "s" + pid, name, @"C:\work\" + folder, status, DateTime.UtcNow.AddHours(-1)) { SinceUtc = DateTime.UtcNow.AddMinutes(-4.2) };

    static Run R(string label, double seconds, string machine = LocalMachine.Id, int workers = 0, double? est = null, string? phase = null, bool waiting = false, string? task = null) =>
        new(label + machine, "", "", label, "npm run " + label, null, machine, DateTime.UtcNow.AddSeconds(-seconds - 0.5), est, workers, phase, waiting, task);

    static LiveSession Live(int pid, string status, int account = 2, bool stopped = false) => new(pid, "s" + pid, @"C:\work\shop", @"C:\none", account, status, DateTime.UtcNow.AddHours(-1))
    {
        Stop = stopped ? new StoppedSession(pid, "s" + pid, @"C:\work\shop", @"C:\none", 1, "") : null, ContinueOn = stopped ? 2 : null,
    };

    static RunsView Busy(bool two = true) => new(two ? [Pc, Mini] : [Pc],
    [
        new(Win("claude", 5, "Launch page venues", "shop", AgentWindow.Idle), [], Live(5, "idle", stopped: true)),
        new(Win("claude", 7, null, "notes", AgentWindow.Waiting), [], Live(7, "waiting")),
        new(Win("agy", 2, "Resume the closure effort", "lab"), [R("Full runtime verification and build audit", 1120, two ? "mini" : "here", 2, 40, task: "task-350"), R("Export the report", 21, workers: 1)]),
        new(Win("codex", 1, "Audit the acceptance criteria", "api"), [R("Whole key check of the frozen build", 6239, two ? "mini" : "here", 3)]),
        new(Win("claude", 3, "Checkout page rework", "shop"), [R("Unit tests for the import", 128, workers: 4, est: 190), R("Type check", 12, two ? "mini" : "here", waiting: true)], Live(3, "busy")),
        new(Win("grok", 6, "Site copy pass", "site"), []),
        new(Win("claude", 4, "Hardening initiative", "assurance", AgentWindow.Idle), [], Live(4, "idle", 3)),
    ], new("Lint the workspace · failed in 48s", false, DateTime.UtcNow.AddMinutes(-3.2), "Checkout page rework", "claude"));

    static Snapshot Others(string provider, double five, double week)
    {
        var now = DateTimeOffset.UtcNow;
        return new(1, 1, [new Account(1, "me@example.com", true, "ok", new Usage(new Window(five, now.AddHours(2)), new Window(week, now.AddDays(3)), null, null)) { Provider = provider }]);
    }

    /// `personal` at its 5-hour limit, as the stopped window says.
    static Snapshot Accounts()
    {
        var s = Fly.Three(34);
        var out_ = s.Accounts[0] with { Usage = new Usage(new Window(100, DateTimeOffset.UtcNow.AddHours(1.1)), new Window(58, DateTimeOffset.UtcNow.AddDays(2)), null, null), Alias = "personal" };
        return s with { Accounts = [out_, .. s.Accounts.Skip(1)] };
    }

    static Flyout Shown(RunsView? v, bool others = true)
    {
        var f = Fly.New(1300);
        if (others) f.Others = [("codex", Others("codex", 12, 40), null), ("grok", Others("grok", 0, 9), null), ("agy", Others("agy", 55, 22), null)];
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
        Assert.True(f.CardWidth > narrow);
        var cards = f.Agents.Cards.ToList();
        Assert.Equal([CardKind.Stopped, CardKind.Waiting, CardKind.Run, CardKind.Run, CardKind.Run, CardKind.Run, CardKind.Run, CardKind.Quiet, CardKind.Quiet], cards.Select(c => c.Kind));
        Assert.Equal(["Mac mini 3", "This PC 2", "Other windows"], f.Agents.Headings);
        Assert.Equal(("notes", "waiting for you 4m"), (cards[1].Name_, cards[1].State)); // no title: its folder
        Assert.Equal(("Unit tests for the import", "Checkout page rework", "4 workers"), (cards[5].Run!.Label, cards[5].Name_, cards[5].Workers));
        Assert.Equal(("Full runtime verification and build audit", ("late · usually 40s", true)), (cards[3].Run!.Label, cards[3].Side));
        Assert.Equal(["Audit the acceptance criteria", "Resume the closure effort", "Checkout page rework", "Checkout page rework", "Resume the closure effort"], f.Agents.Heads.Select(h => h.Name_)); // named once over what each runs, on each computer
        Assert.Equal(("Type check", ("waiting its turn", false)), (cards[4].Run!.Label, cards[4].Side));
        Assert.Equal([("4 running", (bool?)false), ("2 need you", true), ("1 late", true)], f.Pills);
        Assert.StartsWith("4 of 6 have room", f.StatusText);
        Assert.Equal("✕ Checkout page rework  Lint the workspace · failed in 48s · 3m ago", f.LastRunText);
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
        Assert.Equal("Continue on account work", first.ContinueButton!.Text);
        first.ContinueButton.PerformClick();
        Assert.Equal(5, go!.Pid);
        f.Agents.Heads.ElementAt(1).Press();
        Assert.Equal("agy", asked!.Cli);
        f.Close();
    });

    [Fact]
    public void With_nothing_open_on_one_computer_only_the_accounts_show() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(new([Pc], [], null));
        Assert.False(f.Wide);
        f.ShowAgents(new([Pc, Mini], [], null));
        Assert.True(f.Wide);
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
    public void Settings_open_and_close_over_both_columns() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        var wide = f.CardWidth;
        f.ShowSettings(new SettingsPanel());
        f.UpdateLayout();
        Assert.True(f.CardWidth < wide);
        f.ShowAgents(Busy());
        f.CloseSettings();
        f.UpdateLayout();
        Assert.Equal(wide, f.CardWidth);
        f.Close();
    });

    [Fact]
    public void The_card_keeps_its_height_whatever_runs() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        foreach (var compact in new[] { false, true })
        {
            f.SetCompact(compact);
            var heights = new List<double>();
            foreach (var windows in new[] { 9, 3, 1, 0 })
            {
                f.ShowAgents(Busy() with { Windows = [.. Busy().Windows.Take(windows)], Machines = [Pc] });
                f.UpdateLayout();
                heights.Add(f.CardElement.ActualHeight);
            }
            Assert.True(f.Wide); // nothing open any more: the column stays
            Assert.Single(heights.Distinct());
        }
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
        AgentCard Card() => f.Agents.Heads.First(c => c.Window!.Claude != null);
        f.KeptOf = _ => default;
        f.RefreshAgents();
        Assert.Null(Card().Kept);
        Assert.Null(f.Agents.Heads.First(c => c.Window!.Window.Cli == "codex").KeepButton); // its open windows keep their login anyway
        LiveSession? asked = null;
        f.KeepRequested += s => asked = s;
        Card().KeepButton!.PerformClick();
        Assert.Equal(Card().Window!.Claude, asked);
        Keep(f, s => s.SessionId == asked!.SessionId);
        f.RefreshAgents();
        Assert.Equal("work", Card().Kept);
        f.Close();
    });

    [Fact]
    public void The_switch_goes_to_the_compact_view_and_back() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Shown(Busy());
        var (wide, runs) = (f.CardWidth, f.Agents.Cards.Count());
        var chosen = new List<bool>();
        f.ViewChanged += chosen.Add;
        f.ViewSwitch.Press();
        f.UpdateLayout();
        Assert.True(f.CardWidth < wide);
        Assert.Equal(runs, f.Agents.Cards.Count());
        Assert.Equal(["work", "me@example.com", "me@example.com", "me@example.com"], f.Agents.Strip.Accounts.Select(a => a.ShortName));
        f.ShowSettings(new SettingsPanel());
        f.CloseSettings();
        f.ViewSwitch.Press();
        f.UpdateLayout();
        Assert.Equal(wide, f.CardWidth);
        Assert.Equal([true, false], chosen);
        f.Close();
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
        Assert.Equal("Choosing a computer", f.Agents.Cards.Last().Side.Text);
        f.Close();
    });

    [Fact]
    public void Each_core_at_work_shows_whose_it_is_and_a_run_keeps_its_own() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (one, two) = (Win("claude", 3, "Checkout", "shop"), Win("codex", 4, "Audit", "api"));
        RunsView View(params WindowRuns[] w) => new([Pc with { Cores = 8, Cpu = 75 }], w, null);
        var f = Shown(View(new WindowRuns(one, [R("Lint", 9, workers: 2)]), new WindowRuns(two, [R("Suite", 8, workers: 3), R("Later", 1, workers: 4, waiting: true)])));
        // Capitals: at work; small: given, and idle.
        string Now() => string.Concat(f.Agents.MachineHeads.Single().Cores.Work.Select(w => w.Run is not { } r ? "-" : (r.Contains("Lint") ? "l" : r.Contains("Suite") ? "s" : "t") is var c && w.Busy ? c.ToUpperInvariant() : c));
        Assert.Equal("LLSSS---", Now());
        f.ShowAgents(View(new WindowRuns(two, [R("Suite", 9, workers: 3)])) with { Machines = [Pc with { Cores = 8, Cpu = 20 }] });
        Assert.Equal("--SSs---", Now()); // it keeps its own three, and two are busy
        f.ShowAgents(View(new WindowRuns(two, [R("Suite", 9, workers: 3), R("Types", 1, workers: 9)])));
        Assert.Equal("TTSSSTtt", Now()); // six of eight busy, and more workers than cores: all are given
        f.ShowAgents(View(new WindowRuns(one, [R("Lint", 9, workers: 1)]), new WindowRuns(two, [R("Suite", 9, workers: 3), R("Types", 1, workers: 9)])));
        Assert.Contains("L", Now()); // a full processor still has one for a newcomer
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
        Assert.Equal(("Unit tests for the import", said), (card.Run!.Label, card.Side.Text));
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

    [Fact]
    public void The_lights_move_only_while_someone_can_see_them() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var f = Shown(Busy());
        AgentCard Of(string label) => f.Agents.Cards.First(c => c.Run?.Label == label);
        Assert.True(Of("Unit tests for the import").Light.Moving);
        Assert.Equal(Look.Current.Lamp, Of("Full runtime verification and build audit").Light.Color);
        Assert.Null(Of("Type check").Light.Color); // waits its turn: no light
        Assert.InRange(Of("Unit tests for the import").Line.Part, 0.6, 0.75);
        Assert.Equal(1, Of("Full runtime verification and build audit").Line.Part); // late: all of it, in amber
        Assert.Null(Of("Export the report").Line.Fill); // no estimate, no line
        f.Agents.Live = false;
        Assert.DoesNotContain(f.Agents.Cards, c => c.Light.Moving);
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
                Shot("two-computers", Shown(Busy()));
                var c = Shown(Busy()); c.SetCompact(true); Shot("compact", c);
                Motion.PinEnabled = true;
                var e = Shown(Busy()); e.ShowAgents(Without(Without(Busy(), "Unit tests for the import", true) with { Ended = new Dictionary<string, bool> { ["Unit tests for the import" + LocalMachine.Id] = true, ["Whole key check of the frozen buildmini"] = false } }, "Whole key check of the frozen build", null) with { Ended = new Dictionary<string, bool> { ["Unit tests for the import" + LocalMachine.Id] = true, ["Whole key check of the frozen buildmini"] = false } });
                Motion.PinNow = Motion.Now + 1200; Frames.TickNow(); Shot("ended", e); Motion.PinNow = null; Motion.PinEnabled = false;
                var o = Shown(Busy(false)); o.SetCompact(true); Shot("compact-one-computer", o);
                var x = Shown(Busy(false)); x.Rows().First().SetExpanded(true, animate: false); Shot("one-computer-expanded", x);
                var k = Shown(Busy()); Keep(k, s => s.Status != "waiting"); k.RefreshAgents(); Shot("kept", k);
                var q = Shown(Busy(false)); Keep(q, s => s.Status != "waiting"); q.RefreshAgents(); q.SetCompact(true); Shot("kept-compact", q);
                var m = Shown(Busy()); Keep(m, s => s.Status == "busy", 3, moving: true); m.RefreshAgents(); Shot("kept-moving", m);
                Shot("quiet", Shown(new([Pc], [.. Busy(false).Windows.Where(w => w.Runs.Count == 0).Skip(1)], null), others: false));
                Shot("nothing-open", Shown(new([Pc, Mini], [], null), others: false));
                Shot("accounts-only", Shown(null));
                Shot("computer-away", Shown(Busy() with { Machines = [Pc, Mini with { Up = false, Note = "Last seen 2 min ago" }] }));
                var s = Shown(Busy()); var panel = new SettingsPanel(); panel.ShowAgents.Checked = true; s.ShowSettings(panel); Shot("settings", s);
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
