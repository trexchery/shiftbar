using System.Globalization;
using Shiftbar.Mac;
using Xunit;

namespace Shiftbar.Mac.Tests;

sealed class FakeFront : IFront
{
    public List<string> Titles = [], Notes = [], Alerts = [], Ran = [], Looked = [];
    public List<(string About, string Why)> Refusals = [];
    public List<IReadOnlyList<Entry?>> Popups = [];
    public Queue<string?> Answers = new();
    public Func<string?, string?> Pick = _ => null;
    public bool OnScreen, Visible, Held, Opened, Settings, Quitted;
    public void Attach(Func<PanelState> state, Action<string, object?> act, Func<IReadOnlyList<Entry?>> menu) { }
    public void Title(string title) => Titles.Add(title);
    public bool PanelVisible => Visible;
    public void PanelRefresh() { }
    public void PanelOpen() => (Opened, Visible) = (true, true);
    public void PanelSettings() => Settings = true;
    public string? PanelAsked;
    public void PanelAsk(string setting) => PanelAsked = setting;
    public PanelPin? Pinned;
    public Task Placed() => Task.CompletedTask;
    public void PanelPinned(PanelPin pin) => (Pinned, Visible) = (pin, true);
    public bool PanelRefused(string about, string why) { Refusals.Add((about, why)); return OnScreen; }
    public void PanelHeld(bool held) => Held = held;
    public bool PanelOpens() => true;
    public void Popup(IReadOnlyList<Entry?> entries) => Popups.Add(entries);
    public void Notify(string title, string subtitle, string body) => Notes.Add($"{title}|{subtitle}|{body}");
    public void Alert(string message) => Alerts.Add(message);
    public string? Ask(string title, string message, string ok) => Answers.Dequeue();
    public List<string?> Asked = [];
    public string? Folder(string? at, string? message = null) { Asked.Add(message); return Pick(at); }
    public int Run(string file, string[] args) { Ran.Add($"{file} {string.Join(' ', args)}"); return 0; }
    public void ShowWindow(string? tty, int pid) => Looked.Add($"{tty} {pid}");
    public void Quit() => Quitted = true;
    public List<string> News = [];
    public string? Copied;
    public Staged? HandedOver;
    public void NotifyUpdate(string title, string body) => News.Add($"{title}|{body}");
    public bool Copy(string text) { Copied = text; return true; }
    public IReadOnlyList<string?> Names() => ["sam", "Samuel Vimes", "watchhouse", "Sam's MacBook Air"];
    public Task HandOver(Staged next) { HandedOver = next; return Task.CompletedTask; }
}

sealed class FakeBackend : IBackend
{
    public List<string> Heard = [];
    public DockSettings Config = new();
    public List<PanelGroup> Panel = [];
    public Snapshot? Accounts;
    public Dictionary<string, List<Account>> Providers = [];
    public List<string> Primes = [];
    public List<string> PrimeReady = [];
    public double Listed;
    public string? Refuses, Why;
    public bool Busy;
    public int Delay_;
    public Func<Task>? Hold, SaveHold;
    public Action? DuringStatus;

    Task Said(string what)
    {
        Heard.Add(what);
        return Refuses != null && what.StartsWith(Refuses) ? Task.FromException(new EngineException("No.")) : Task.CompletedTask;
    }
    public void Start() => Heard.Add("start");
    public void Stop() => Heard.Add("stop");
    public Task<BackendStatus> Status()
    {
        var status = (new BackendStatus(1, Listed, Config, Delay_, Accounts, Providers, Primes, Panel, "all well") { PrimeReady = PrimeReady }).Copy();
        var during = DuringStatus;
        DuringStatus = null;
        during?.Invoke();
        return Task.FromResult(status);
    }
    public Task<PanelBrowser> Browser() => Task.FromResult(new PanelBrowser { Browser = Config.Browser });
    public async Task<bool> Refresh(bool looked = false)
    {
        await Said("refresh");
        if (Hold != null) await Hold();
        return !Busy;
    }
    public async Task Save(string name, object? value, string? name2 = null, object? value2 = null)
    {
        if (SaveHold != null) await SaveHold();
        await Said($"save {name} {Text(value)}{(name2 == null ? "" : $" {name2} {Text(value2)}")}");
        BackendCore.Apply(Config, name, value);
    }
    static string Text(object? v) => v switch { ProfilePick p => $"{p.Email}={p.Dir}", Arrangement => "arrangement", _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" };
    public async Task<TurnedOn> CodexLiveSwap(bool on) { await Said($"codex {on}"); Config.CodexLiveSwap = on && Why == null; return new(Config.CodexLiveSwap, Why); }
    public async Task<DelaySet> SwitchDelay(int seconds) { await Said($"delay {seconds}"); if (Hold != null) await Hold(); Delay_ = seconds; return new(seconds); }
    public async Task<TurnsTaken> TakeTurns(bool on) { await Said($"turns {on}"); Config.TakeTurns = on; return new(on, [], []); }
    public Task SwitchOther(string cli, int number) => Said($"switch {cli} {number}");
    public async Task<IReadOnlyList<string>> Prime() { await Said("prime"); return Primes; }
    public Task Press(string what) => Said($"press {what}");
    public Task Look(bool on) => Said($"look {on}");
    public Task Settled() => Said("settled");
    public IReadOnlyList<ClaudeWindow> Claudes = [];
    public ContinueAnswer Continued = new("started", 2);
    public KeepAnswer Kept = new(1, null);
    public string Reconnected = "sent";
    public Task<IReadOnlyList<ClaudeWindow>> Windows() { Heard.Add("windows"); return Task.FromResult(Claudes); }
    public async Task<ContinueAnswer> Continue(string session, int? offered) { await Said($"continue {session} {offered}"); return Continued; }
    public async Task<KeepAnswer> Keep(string session) { await Said($"keep {session}"); return Kept; }
    public async Task<string> Reconnect(string session) { await Said($"reconnect {session}"); return Reconnected; }
    public Task WatchAgain() => Said("watchAgain");
    public Func<bool> Types = () => false;
    public Task<bool> Typing() => Task.FromResult(Types());
}

sealed class NoRelease : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage ask, CancellationToken ct) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
}

/// The app's decisions, with everything of macOS, the backend and the engine stood in for.
public sealed class ControllerTests : IDisposable
{
    readonly Temp t = new();
    readonly FakeFront front = new();
    readonly FakeBackend backend = new();
    readonly List<(string Args, string? Input)> asked = [];
    readonly Dictionary<string, string> env = [];
    Func<string[], Task<EngineResult>> answer = args => Task.FromResult(new EngineResult(0, args[0] == "machines" ? """{"machines":[{"host":"mini","name":"Mac mini","cores":12}],"found":["box"]}""" : args[0] == "switch" ? """{"switched":true}""" : "{}", ""));
    double clock = 100;
    Controller app = null!;
    LaunchAgent login = null!;

    static PanelAccount One(int n, bool active = false, string email = "work@example.com") =>
        new() { Number = n, Active = active, Email = email, Name = email.Split('@')[0], From = "@example.com", Folders = ["/home/sam/api"] };

    public ControllerTests()
    {
        backend.Panel = [new("claude", [One(1, true), One(2, email: "home@example.com")]), new("codex", [One(1, true), One(2)])];
        backend.Accounts = new(1, 1, [new(1, "work@example.com", true, "ok", new(new(40, null), null, null, null)), new(2, "home@example.com", false, "ok", null)]);
        app = Made();
    }

    public void Dispose() => t.Dispose();

    Controller Made(FakeFront? of = null, bool opens = false, PanelPin? pinned = null)
    {
        login = new(t.Path, "/A/Shiftbar.app/Contents/MacOS/Shiftbar", 501, (_, _) => 0);
        var engine = new EngineCli((args, input, _) =>
        {
            asked.Add((string.Join(' ', args), input));
            return answer(args);
        });
        return new(of ?? front, backend, engine, new AppPlaces
        {
            Home = t.Path, Data = t["data"], Backup = t["backup"], App = "/A/Shiftbar.app/Contents/MacOS/Shiftbar", Engine = "/A/cswap",
            ClaudeJson = t[".claude.json"], Env = name => env.GetValueOrDefault(name),
        }, login, opens: opens, pinned: pinned, clock: () => clock, delay: _ => Task.CompletedTask,
            // Never the real GitHub.
            updates: on => new Updates(t["data"], new Version(0, 10, 1), mac: true, on, new NoRelease()));
    }

    async Task Ready()
    {
        app.Heard(new ReadyEvent(1));
        await app.Idle();
        backend.Heard.Clear();
        asked.Clear();
    }

    async Task Do(string what, object? about)
    {
        app.Act(what, about);
        await app.Idle();
    }

    PanelAccount Shown1 => app.State().Accounts[0].Accounts[0];
    IEnumerable<string> Changes => asked.Select(a => a.Args).Where(a => !a.StartsWith("machines list"));

    static IEnumerable<string> Titles(IEnumerable<Entry?> entries) => entries.Select(e => e?.Text ?? "-");
    Entry Item(string text, IEnumerable<Entry?>? of = null) => (of ?? app.Menu()).First(e => e?.Text == text)!;
    async Task Click(Entry e)
    {
        e.Do!();
        await app.Idle();
    }

    [Fact]
    public async Task TheRefreshButtonTurnsWhileTheAccountsAreRead()
    {
        app = Made();
        await Ready();
        app.Heard(new ListingEvent(true));
        Assert.True(app.State().Refreshing);
        app.Heard(new ListingEvent(false));
        Assert.False(app.State().Refreshing);
        await Do("open", true);
        Assert.Contains("refresh", backend.Heard); // someone is looking: old readings are read anew
    }

    [Fact]
    public async Task ANotificationsButtonAsksForTheFolder()
    {
        app = Made();
        await Ready();
        var picked = new List<string>();
        app.Heard(new FolderEvent("Folder of the interrupted Codex work", picked.Add));
        await app.Idle();
        Assert.Empty(picked); // given up
        front.Pick = _ => t.Path;
        app.Heard(new FolderEvent("Folder of the interrupted Codex work", picked.Add));
        await app.Idle();
        Assert.Equal([t.Path], picked);
        Assert.Equal("Folder of the interrupted Codex work", front.Asked[^1]);
    }

    [Fact]
    public async Task ASessionsTerminalOpensInItsFolder()
    {
        backend.Claudes = [new(1, "s1", "work", null, false, null, null, null, null, false) { Row = new(t.Path, "~/work", "default login · idle", false, null, "Terminal in this folder", null) }];
        await Ready();
        await Do("open", true);
        front.Visible = true;
        app.Refresh();
        await app.Idle();
        await Do("sessionterminal", "s1");
        Assert.Contains("run --restore-rc", File.ReadAllText(Directory.GetFiles(t["data", "terminal"]).Single()));
    }

    // ---- A newer version, and a report ----

    /// An installed app of text, a release of the next one, and a controller that has asked for it.
    async Task<(Apps Apps, Controller App)> Offered()
    {
        var apps = new Apps();
        var made = new Controller(front, backend, new EngineCli((args, _, _) => answer(args)), new AppPlaces
        {
            Home = t.Path, Data = t["data"], Backup = t["backup"], App = Path.Combine(apps.App, "Contents", "MacOS", "Shiftbar"), Engine = "/A/cswap",
            ClaudeJson = t[".claude.json"], Env = name => env.GetValueOrDefault(name),
        }, login, clock: () => clock, delay: _ => Task.CompletedTask, updates: on => new Updates(t["data"], new Version(0, 10, 1), mac: true, on, apps.Hub)
        {
            Ditto = apps.New().Ditto, Examine = _ => null,
        });
        app = made;
        await Ready();
        clock += 11;
        made.Tick();
        await made.Idle();
        return (apps, made);
    }

    [Fact]
    public async Task ANewVersionIsAskedForOnceADayToldOnceAndPutInPlaceWhenNothingWouldBeCutShort()
    {
        var (apps, _) = await Offered();
        using var _a = apps;
        Assert.Equal(("0.11", "0.10.1", true), (app.State().Newer!.Version, app.State().Newer!.Own, app.State().Newer!.Installs));
        Assert.Equal(["Shiftbar 0.11 is out|It is at the top of Shiftbar's settings."], front.News);
        Assert.Contains("save updateTold 0.11", backend.Heard);
        Assert.Equal("Shiftbar 0.11 is out \u00b7 Update", app.Menu()[1]!.Text);
        var asked = apps.Hub.Asked;
        clock += 3600;
        app.Tick();
        await app.Idle();
        Assert.Equal(asked, apps.Hub.Asked); // once a day
        clock += 24 * 3600;
        app.Tick();
        await app.Idle();
        Assert.Equal(asked + 1, apps.Hub.Asked);
        Assert.Single(front.News); // one notice a version

        var looks = 0;
        var waited = false;
        backend.Types = () =>
        {
            waited |= app.State().Newer!.Waits;
            return ++looks < 14; // a line is on its way into a window for a while
        };
        await Do("update", null);
        Assert.True(waited);
        Assert.Contains("stop", backend.Heard);
        Assert.Equal(apps.App, front.HandedOver!.Target);
        Assert.Equal("0.10.1", apps.Version); // the swap itself is the handover's
    }

    /// The steps of this program as the Mac app writes them stay in a report; without them it says nothing of where it went wrong.
    [Fact]
    public void AReportKeepsTheStepsOfTheMacApp()
    {
        var text = Report.Build("0.11.0", "macOS 14.0", [], [], ["2026-12-27T13:14:18.88-06:00 System.InvalidOperationException: The backend stopped.",
            "   at Shiftbar.Mac.Controller.<Quietly>d__81.MoveNext() + 0xa8", "   at Someone.Else() + 0x1 for jane"], ["jane"]);
        Assert.Contains("Controller.<Quietly>d__81.MoveNext() + 0xa8", text);
        Assert.Contains("(left out)", text);
        Assert.DoesNotContain("jane", text);
    }

    /// A switch that the backend begins while it is asked whether it types.
    [Fact]
    public async Task WhatBeginsAtTheLastMomentKeepsTheUpdateWaiting()
    {
        var (apps, _) = await Offered();
        using var _a = apps;
        var looks = 0;
        IDisposable? underway = null;
        backend.Types = () =>
        {
            looks++;
            if (looks == 1) underway = Underway.Begin();
            if (looks == 3) underway!.Dispose();
            return false;
        };
        await Do("update", null);
        underway?.Dispose();
        Assert.Equal(3, looks);
        Assert.NotNull(front.HandedOver);
    }

    [Fact]
    public async Task ASignInUnderWayKeepsTheUpdateWaiting()
    {
        var (apps, _) = await Offered();
        using var _a = apps;
        var sign = SignIn.Hold(t["data"]);
        var downloaded = Path.Combine(Path.GetDirectoryName(apps.App)!, ".shiftbar-update", "new", "Shiftbar.app");
        var looks = 0;
        backend.Types = () => false;
        app.Act("update", null);
        Assert.Null(front.HandedOver);
        for (var i = 0; i < 500 && !Directory.Exists(downloaded); i++) await Task.Delay(10);
        app.Heard(new ReadyEvent(1)); // the backend started again meanwhile
        Assert.True(Directory.Exists(downloaded));
        sign.Dispose();
        await app.Idle();
        Assert.NotNull(front.HandedOver);
        Assert.False(SignIn.Running(t["data"]));
    }

    [Fact]
    public async Task WithTheSettingOffNothingIsAskedAndNothingOffered()
    {
        backend.Config.CheckForUpdates = false;
        var (apps, _) = await Offered();
        using var _a = apps;
        Assert.Equal(0, apps.Hub.Asked);
        Assert.Null(app.State().Newer);
        await Do("set", new SetTo("checkForUpdates", true));
        Assert.Equal("0.11", app.State().Newer!.Version);
        await Do("set", new SetTo("checkForUpdates", false));
        Assert.Null(app.State().Newer);
    }

    [Fact]
    public async Task WhereItCannotReplaceItselfTheDownloadPageOpens()
    {
        var (apps, _) = await Offered();
        using var _a = apps;
        Directory.Delete(Path.GetDirectoryName(apps.App)!, recursive: true);
        await Do("update", null);
        Assert.Equal([$"/usr/bin/open {Updates.Page}"], front.Ran);
        Assert.False(app.State().Newer!.Installs);
        Assert.Null(front.HandedOver);
    }

    [Fact]
    public async Task AReportIsCopiedAndShownWithoutAnyonesNames()
    {
        await Ready();
        t.Put("data/shiftbar.log", "2026-01-01T10:00:00.0000000+00:00 Switched work@example.com for sam on watchhouse, Samuel Vimes\n");
        var entry = Item("Report a problem");
        entry.Do!();
        await app.Idle();
        var said = app.State().Problem!;
        Assert.Equal(said.Text, front.Copied);
        Assert.True(said.Copied && front.Visible);
        Assert.StartsWith("Shiftbar ", said.Text);
        foreach (var name in new[] { "work@", "sam", "Sam", "Vimes", "watchhouse" }) Assert.DoesNotContain(name, said.Text);
        await Do("report-go", null);
        Assert.Null(app.State().Problem);
        Assert.Equal([$"/usr/bin/open {Report.NewIssue}"], front.Ran);
        entry.Do!();
        await app.Idle();
        app.Act("open", false); // the panel was closed
        Assert.Null(app.State().Problem);
    }

    // ---- The Claude Code windows ----

    static readonly PanelWindow Api = new() { Cli = "claude", Pid = 70, Session = "sid", Folder = "/home/sam/api", Status = "idle" };

    async Task Shows(ClaudeWindow its)
    {
        await Ready();
        (front.Visible, backend.Claudes) = (true, [its]);
        app.Heard(new AgentsEvent(new() { Windows = [Api] }));
        await app.Idle();
    }

    [Fact]
    public async Task OnlyAnOpenPanelAsksWhatCanBeDoneWithTheWindowsAndOnlyWhenOneMoved()
    {
        await Ready();
        app.Heard(new AgentsEvent(new() { Windows = [Api] }));
        await app.Idle();
        Assert.DoesNotContain("windows", backend.Heard);
        await Shows(new(70, "sid", "api", 1, false, null, null, null, null, false));
        backend.Heard.Clear();
        app.Heard(new AgentsEvent(new() { Windows = [Api with { Since = 5 }] }));
        await app.Idle();
        Assert.Empty(backend.Heard);
        app.Heard(new AgentsEvent(new() { Windows = [Api with { Stopped = new(null) }] }));
        await app.Idle();
        Assert.Equal(["windows"], backend.Heard);
        Assert.Equal(70, app.State().Windows.Single().Pid);
    }

    [Fact]
    public async Task ContinueGoesToTheAccountThatWasOfferedAndSaysWhatCameOfIt()
    {
        await Shows(new(70, "sid", "api", 1, true, 2, null, null, null, false));
        await Do("continue", Api);
        Assert.Contains("continue sid 2", backend.Heard);
        Assert.Equal("Shiftbar||api continues on home@example.com. Close the stopped window when you like.", front.Notes.Single());
        backend.Continued = new("in-place", 1);
        await Do("continue", Api);
        Assert.Equal("Shiftbar||The default login is now on work@example.com: type continue in the api window to carry on.", front.Notes.Last());
        backend.Continued = new("continued", null);
        await Do("continue", Api);
        Assert.Equal(2, front.Notes.Count);
        backend.Refuses = "continue";
        await Do("continue", Api);
        Assert.Equal("Shiftbar|Could not continue the session|No.", front.Notes.Last());
    }

    [Fact]
    public async Task ThePinReconnectAndTheRightClickOfAWindow()
    {
        await Shows(new(70, "sid", "api", 1, false, null, null, null, null, true));
        await Do("keep", Api);
        Assert.Contains("keep sid", backend.Heard);
        Assert.Empty(front.Notes);
        backend.Kept = new(null, "terminal");
        await Do("menu", Api);
        Assert.Equal(["New terminal in this folder", "Keep on this account"], Titles(front.Popups.Single()));
        await Click(front.Popups[0][1]!);
        Assert.Contains("cannot type into the terminal of api", front.Notes.Single());
        await Do("reconnect", Api);
        Assert.Contains("reconnect sid", backend.Heard);
        backend.Reconnected = "user-active";
        await Do("reconnect", Api);
        Assert.Equal("Shiftbar||api: could not type /remote-control (user-active). Type it in that window.", front.Notes.Last());
        await Do("menu", Api with { Cli = "codex" });
        Assert.Single(front.Popups);
    }

    // ---- The panel's own pin, and the first start ----

    [Fact]
    public async Task ThePanelOpensWhereItWasPinnedAndItsPlaceIsSaved()
    {
        PanelPin was = new(true, true, 30, 40, "right");
        var (again, opened, quiet) = (new FakeFront(), new FakeFront(), new FakeFront());
        Made(again, pinned: was).Start();
        Assert.Equal(was, again.Pinned); // also at login, and before anything is read
        Made(opened, opens: true, pinned: was with { On = false }).Start();
        Assert.True(opened is { Visible: true, Pinned: null });
        Made(quiet, pinned: was with { On = false }).Start();
        Assert.False(quiet.Visible);
        await Ready();
        Assert.Null(front.Pinned);
        await Do("pinned", new PanelPin(false, false, 1, 2, ""));
        Assert.Equal((false, false, null, null), (backend.Config.Pinned, backend.Config.PinnedOnTop, backend.Config.PinnedX, backend.Config.PinnedTo));
        await Do("pinned", new PanelPin(true, false, 1, 2, "left top"));
        Assert.Equal((true, false, 1, 2, "left top"), (backend.Config.Pinned, backend.Config.PinnedOnTop, backend.Config.PinnedX, backend.Config.PinnedY, backend.Config.PinnedTo));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheFirstStartsLoginSwitchSettlesAndACopyBesideThePersonsOwnLeavesTheLoginAlone(bool isolated)
    {
        if (isolated) env["DATA"] = "/x";
        await Ready();
        app.Heard(new StartupEvent(true));
        await app.Idle();
        Assert.Equal(!isolated, login.On);
        Assert.Contains("settled", backend.Heard);
    }

    // ---- The menu ----

    [Fact]
    public async Task TheMenuHasTheTraysLinesAndWhatNeitherItNorThePanelHas()
    {
        backend.Accounts = new(1, 1, [new(1, "work@example.com", true, "ok", null), new(2, "home@example.com", false, "ok", null) { Alias = "home" }]);
        backend.Providers = new() { ["codex"] = [new(1, "c@example.com", true, "ok", null)] };
        await Ready();
        Assert.Equal(["Open dashboard", "-", "TEAM", "Switch to", "Add Claude account…", "Add Codex account…", "Add from setup-token…", "Switch history",
            "-", "TERMINALS", "Open terminal", "-", "UPKEEP", "Auto-switch near a limit", "Title in the menu bar", "Refresh interval",
            "-", "Refresh now", "Settings…", "Report a problem", "Quit"], Titles(app.Menu()));
        Assert.Equal(["#1 work@example.com", "#2 home", "Codex #1 c@example.com"], Titles(Item("Switch to").Inside!));
        Assert.Equal((true, null), (Item("Switch to").Inside![0]!.On, Item("Switch to").Inside![0]!.Do));
        Assert.Null(Item("TEAM").Do);
        await Click(Item("#2 home", Item("Switch to").Inside));
        Assert.Contains("switch 2 --json", Changes);
        await Click(Item("Open dashboard"));
        Assert.True(front.Opened);
        await Click(Item("Settings…"));
        Assert.True(front.Settings);
        await Click(Item("Refresh now"));
        Assert.Contains("refresh", backend.Heard);
        await Click(Item("Quit"));
        Assert.True(front.Quitted);
        Assert.Equal("stop", backend.Heard.Last());
    }

    [Fact]
    public async Task AutoPrimesLinesStandInTheMenuWhileItIsOn()
    {
        backend.Accounts = new(1, 1, [new(1, "work@example.com", true, "ok", null)]);
        await Ready();
        Assert.DoesNotContain("Auto-Prime", Titles(app.Menu()));
        backend.Config.AutoPrime = true;
        backend.PrimeReady = ["#2 home", "#3 side"];
        app.Refresh();
        await app.Idle();
        Assert.Equal(["No fresh 5-hour windows right now"], Titles(Item("Auto-Prime").Inside!));
        await Click(Item("Prime 2 fresh 5-hour windows"));
        Assert.Contains("prime", backend.Heard);
    }

    [Fact]
    public async Task AutoSwitchIsTickedFromTheMenuAndAsksInThePanelTheFirstTime()
    {
        await Ready();
        await Click(Item("Auto-switch near a limit"));
        Assert.Equal("autoSwitch", front.PanelAsked);
        Assert.DoesNotContain(backend.Heard, h => h.StartsWith("save autoSwitch"));
        backend.Config.AutoSwitchPolicyAccepted = backend.Config.AutoSwitchAnyCliAccepted = true;
        app.Refresh();
        await app.Idle();
        await Click(Item("Auto-switch near a limit"));
        Assert.Contains(backend.Heard, h => h.StartsWith("save autoSwitch True"));
        Assert.True(Item("Auto-switch near a limit").On);
    }

    [Fact]
    public async Task ATerminalFromTheMenuTakesTheFoldersAccountOrTheDefaultLogin()
    {
        await Ready();
        front.Pick = _ => t.Path;
        await Click(Item("Open terminal"));
        var script = File.ReadAllText(Directory.GetFiles(t["data", "terminal"]).Single());
        Assert.Contains("exec /A/cswap run --restore-rc\n".Replace(" --restore-rc", backend.Config.PreserveRemoteControl ? " --restore-rc" : ""), script);
        Assert.Equal("Open a terminal in…", front.Asked[^1]);
    }

    [Fact]
    public async Task TheHistoryNamesAccountsAndItsLogIsRevealed()
    {
        await Ready();
        t.Put(Path.Combine("backup", "claude-swap.log"), "2026-11-03 10:11:00,000 - INFO - Switched from account 1 to 2\n");
        var history = Item("Switch history").Inside!;
        Assert.Equal("work@example.com → home@example.com   2026-11-03 10:11", history[0]!.Text);
        await Click(history[^1]!);
        Assert.Equal($"/usr/bin/open -R {Path.Combine(t["backup"], "claude-swap.log")}", front.Ran.Single());
    }

    [Fact]
    public async Task ATokenGoesOnlyThroughTheEnginesInput()
    {
        await Ready();
        front.Answers = new([" t@x.com ", " SYNTHETIC-token "]);
        await Click(Item("Add from setup-token…"));
        Assert.Equal([("add-token - --email t@x.com", "SYNTHETIC-token\n")], asked.Where(a => !a.Args.StartsWith("machines")));
        front.Answers = new([null]);
        await Click(Item("Add from setup-token…"));
        Assert.Single(Changes);
    }

    [Fact]
    public async Task TheTitlesSettingsAreSavedAndShown()
    {
        await Ready();
        var menu = Item("Title in the menu bar").Inside!;
        Assert.True(Item("Show account name in menu bar", menu).On);
        Assert.Equal("⇄ work · 40%", front.Titles.Last());
        await Click(Item("Show account name in menu bar", menu));
        Assert.Equal("⇄ 40%", front.Titles.Last());
        await Click(Item("None", Item("Title percentage", menu).Inside));
        Assert.Equal("⇄", front.Titles.Last());
        var saved = MenuBarSettings.Load(t["backup", MenuBarSettings.Name]);
        Assert.Equal((false, "off"), (saved.ShowAccountName, saved.TitlePct));
        Assert.Equal([("1 minute", false), ("3 minutes", true), ("5 minutes", false)], Item("Refresh interval").Inside!.Select(e => (e!.Text, e.On)));
        await Click(Item("5 minutes", Item("Refresh interval").Inside));
        Assert.Equal(300, backend.Config.RefreshSeconds);
        Assert.True(Item("5 minutes", Item("Refresh interval").Inside).On);
    }

    [Fact]
    public async Task TheBackendsAutoSwitchIsMirroredInTheMenusFile()
    {
        backend.Config.AutoSwitch = true;
        await Ready();
        Assert.True(MenuBarSettings.Load(t["backup", MenuBarSettings.Name]).AutoSwitchEnabled);
        Assert.DoesNotContain(backend.Heard, h => h.StartsWith("save"));
    }

    // ---- Adding accounts and terminals ----

    [Fact]
    public async Task ThePlusOffersTheClisHereAndAnotherComputer()
    {
        backend.Providers = new() { ["codex"] = [] };
        await Ready();
        await Do("plus", null);
        Assert.Equal(["Claude Code account…", "Codex account…", "-", "Another computer"], Titles(front.Popups.Single()));
        await Click(front.Popups[0][0]!);
        await Click(front.Popups[0][1]!);
        var scripts = Directory.GetFiles(t["data", "terminal"]).Select(File.ReadAllText).Order().ToList();
        Assert.Contains(scripts, s => s.Contains("exec /A/Shiftbar.app/Contents/MacOS/Shiftbar --add-account\n"));
        Assert.Contains(scripts, s => s.Contains("--add-provider codex\n"));
        await Click(front.Popups[0][^1]!);
        Assert.True(front.Opened);
        Assert.Contains("press another", backend.Heard);
    }

    [Fact]
    public async Task ASignInAskedByTheSetupOrThePanelOpensInTerminal()
    {
        await Ready();
        app.Heard(new SignInEvent("grok"));
        await Do("signin", new Whose("claude", 1));
        Assert.Equal(2, Directory.GetFiles(t["data", "terminal"]).Length);
    }

    string Script() => File.ReadAllText(Directory.GetFiles(t["data", "terminal"]).Single());

    [Theory]
    [InlineData(false, true, "run 2 --restore-rc")]
    [InlineData(true, false, "run")]
    public async Task AClaudeTerminalHonoursTheFoldersAccountAndRemoteControl(bool byFolder, bool remote, string run)
    {
        var folder = Directory.CreateDirectory(t["project", "deep"]).FullName;
        t.Put(Path.Combine("backup", "mappings.json"), "{\"mappings\":{\"" + t["project"].Replace("\\", "\\\\") + "\":{\"email\":\"home@example.com\"}}}");
        (backend.Config.AutoProjectAccount, backend.Config.PreserveRemoteControl) = (byFolder, remote);
        await Ready();
        front.Pick = _ => folder;
        await Do("terminal", new Whose("claude", 2));
        Assert.Contains($"exec /A/cswap {run}\n", Script());
        Assert.Contains("cd -- ", Script());
        Assert.Equal($"save terminalFolder {folder}", backend.Heard.Single());
    }

    [Fact]
    public async Task ATerminalOfAnotherCliIsThatOfTheAccountAsItIsOnceTheFolderIsPicked()
    {
        await Ready();
        front.Pick = _ => // meanwhile another account comes into use
        {
            backend.Panel = [new("codex", [One(1), One(2, true)])];
            return t.Path;
        };
        await Do("terminal", new Whose("codex", 1));
        Assert.Contains("exec /A/cswap codex run 1\n", Script());
    }

    [Fact]
    public async Task AFolderOpensWithItsAccountOrSaysItIsGone()
    {
        front.OnScreen = true;
        await Ready();
        await Do("folder", new FolderOf(1, t.Path));
        Assert.Contains("exec /A/cswap run 1 --restore-rc\n", Script());
        await Do("folder", new FolderOf(1, t["gone"]));
        var said = front.Refusals.Single();
        Assert.Equal(Shown.Of(new("claude", 1)), said.About);
        Assert.Contains("not there any more", said.Why);
    }

    [Fact]
    public async Task AWindowIsBroughtToTheFront()
    {
        await Do("window", new PanelWindow { Tty = "ttys001", Pid = 42 });
        Assert.Equal(["ttys001 42"], front.Looked);
    }

    // ---- What is done with accounts ----

    [Theory]
    [InlineData("include", "claude", 1, false, "disable 1")]
    [InlineData("include", "claude", 1, true, "enable 1")]
    [InlineData("include", "codex", 1, false, "codex disable 1 --json")]
    [InlineData("remove", "claude", 1, false, "remove 1")]
    [InlineData("remove", "grok", 1, false, "grok remove 1 --json")]
    public async Task WhatIsDoneWithAnAccountIsAskedOfTheEngine(string what, string cli, int number, bool on, string call)
    {
        await Ready();
        await Do(what, what == "include" ? new Include(cli, number, on) : new Whose(cli, number));
        Assert.Equal([call], Changes);
        Assert.Empty(front.Refusals);
        Assert.Contains("refresh", backend.Heard);
    }

    [Theory]
    [InlineData("desk", "alias 1 -- desk")]
    [InlineData("-x", "alias 1 -- -x")]
    [InlineData("", "alias 1 --unset")]
    public async Task ANameGoesToTheEngine(string name, string call)
    {
        await Ready();
        await Do("rename", new Renamed(new("claude", 1), name));
        Assert.Equal([call], Changes);
    }

    [Fact]
    public async Task ASwitchInThePanelMovesAtOnceAndGoesBackWhenItIsRefused()
    {
        await Ready();
        var gate = new TaskCompletionSource();
        answer = async _ => { await gate.Task; return new(1, "", "Error: No."); };
        backend.Refuses = "save";
        backend.SaveHold = () => gate.Task;
        app.Act("include", new Include("claude", 1, false));
        app.Act("set", new SetTo("autoPrime", true));
        app.Refresh(); // read again in between
        Assert.Equal((false, true), (Shown1.Included, app.State().Config.AutoPrime));
        gate.SetResult();
        await app.Idle();
        Assert.Equal((true, false), (Shown1.Included, app.State().Config.AutoPrime));
        Assert.Equal([Shown.Of(new("claude", 1)), "autoPrime"], front.Refusals.Select(r => r.About).Order());
        Assert.Equal(2, front.Notes.Count); // not on screen: told as notices
        Assert.Contains("Shiftbar|work@example.com|No.", front.Notes);
        Assert.Contains("Shiftbar|Start each 5-hour limit right away|No.", front.Notes);
    }

    [Fact]
    public async Task AChangeHoldsUntilAListingThatBeganAfterIt()
    {
        await Ready();
        backend.Refuses = "refresh"; // the listing fails, not the change
        await Do("include", new Include("claude", 1, false));
        await Do("remove", new Whose("codex", 1));
        Assert.Empty(front.Refusals);
        Assert.False(Shown1.Included);
        Assert.Equal([new Whose("codex", 1)], app.State().Leaving);
        backend.Listed = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60; // the backend's own next one
        app.Refresh();
        await app.Idle();
        Assert.True(Shown1.Included);
        Assert.Empty(app.State().Leaving);
    }

    [Fact]
    public async Task ANameAndAFolderShowBeforeTheAccountsAreListedAgain()
    {
        await Ready();
        backend.Busy = true;
        front.Pick = _ => "/home/sam/new";
        await Do("rename", new Renamed(new("claude", 1), "desk"));
        await Do("addfolder", 1);
        await Do("unmap", new FolderOf(1, "/home/sam/api"));
        var a = Shown1;
        Assert.Equal(("desk", "desk", "  work@example.com"), (a.Alias, a.Name, a.From));
        Assert.Equal(["/home/sam/new"], a.Folders);
        Assert.Contains("map 1 /home/sam/new", Changes);
        Assert.Contains("unmap /home/sam/api", Changes);
        await Do("rename", new Renamed(new("claude", 1), ""));
        a = Shown1;
        Assert.Equal((null, "work", "@example.com"), (a.Alias, a.Name, a.From));
    }

    [Fact]
    public async Task ChangesAreCarriedOutInTheOrderTheyWereAskedFor()
    {
        await Ready();
        var gate = new TaskCompletionSource();
        answer = async _ => { await gate.Task; return new(0, "{}", ""); };
        app.Act("rename", new Renamed(new("claude", 1), "a"));
        app.Act("include", new Include("claude", 1, false));
        app.Act("rename", new Renamed(new("claude", 1), "b"));
        Assert.Single(Changes); // one at a time
        gate.SetResult();
        await app.Idle();
        Assert.Equal(["alias 1 -- a", "disable 1", "alias 1 -- b"], Changes);
    }

    [Fact]
    public async Task NothingSlowHoldsUpASetting()
    {
        backend.Config.AutoSwitch = true;
        await Ready();
        var slow = new TaskCompletionSource();
        answer = async _ => { await slow.Task; return new(0, "{}", ""); };
        backend.Hold = () => slow.Task;
        app.Act("include", new Include("claude", 1, false));
        app.Act("set", new SetTo("switchDelay", 30));
        app.Act("set", new SetTo("autoSwitch", false));
        Assert.False(backend.Config.AutoSwitch);
        slow.SetResult();
        await app.Idle();
    }

    [Fact]
    public async Task AnAnswerFromBeforeAChangeNeverUndoesIt()
    {
        await Ready();
        backend.DuringStatus = () => app.Act("set", new SetTo("quotaNotifications", true));
        app.Refresh();
        await app.Idle();
        Assert.True(app.State().Config.QuotaNotifications);
    }

    [Fact]
    public async Task OfSeveralClicksOnlyTheLastIsCarriedOut()
    {
        await Ready();
        var gate = new TaskCompletionSource();
        backend.Hold = () => gate.Task;
        app.Act("set", new SetTo("switchDelay", 10)); // holds the line
        foreach (var on in new[] { true, false, true }) app.Act("set", new SetTo("takeTurns", on));
        Assert.True(app.State().Config.TakeTurns);
        gate.SetResult();
        await app.Idle();
        Assert.Equal(["turns True"], backend.Heard.Where(h => h.StartsWith("turns")));
    }

    [Theory]
    [InlineData("autoSwitch", true, "save autoSwitch True autoSwitchPolicyAccepted True")]
    [InlineData("autoSwitch", false, "save autoSwitch False")]
    [InlineData("providerOrder", "codex, claude", "save providerOrder codex, claude")]
    [InlineData("browser", "edge", "save browser edge")]
    [InlineData("switchDelay", 30, "delay 30")]
    [InlineData("takeTurns", true, "turns True")]
    [InlineData("codexLiveSwap", true, "codex True")]
    public async Task EachSettingGoesWhereItIsKept(string key, object value, string heard)
    {
        await Ready();
        await Do("set", new SetTo(key, value));
        Assert.Contains(heard, backend.Heard);
        Assert.Empty(front.Refusals);
    }

    [Fact]
    public async Task StartAtLoginIsTheLoginItem()
    {
        await Ready();
        await Do("set", new SetTo("launchAtLogin", true));
        Assert.True(login.On && app.State().Config.LaunchAtLogin == true);
        await Do("set", new SetTo("launchAtLogin", false));
        Assert.False(login.On || app.State().Config.LaunchAtLogin == true);
    }

    [Fact]
    public void TheSetupTurnsStartAtLoginOnButNotInACopyThatRunsBeside()
    {
        env["DATA"] = t.Path;
        app.Heard(new StartupEvent(true));
        Assert.False(login.On);
        env.Clear();
        app.Heard(new StartupEvent(true));
        Assert.True(login.On);
        app.Heard(new StartupEvent(false));
        Assert.False(login.On);
    }

    [Fact]
    public async Task CodexThatPicksItsOwnProviderIsLeftAloneAndSaysSo()
    {
        await Ready();
        (backend.Why, front.OnScreen) = ("own-provider:azure", true);
        await Do("set", new SetTo("codexLiveSwap", true));
        Assert.Contains("azure", front.Refusals.Single().Why);
        Assert.False(app.State().Config.CodexLiveSwap);
    }

    [Fact]
    public async Task ProfilesArePickedForTwoAddressesAtOnceAndArrangementsKept()
    {
        await Ready();
        var gate = new TaskCompletionSource();
        backend.Hold = () => gate.Task;
        app.Act("set", new SetTo("switchDelay", 1));
        await Do_("profile", new Picked(1, "Work@example.com", "Default"));
        await Do_("profile", new Picked(2, "home@example.com", "Profile 1"));
        Assert.Equal("Default", app.State().Config.BrowserProfiles!["work@example.com"]);
        Assert.Equal("Profile 1", app.State().Config.BrowserProfiles!["home@example.com"]);
        gate.SetResult();
        await app.Idle();
        await Do("profile", new Picked(1, "Work@example.com", null));
        Assert.Equal(["home@example.com"], app.State().Config.BrowserProfiles!.Keys);
        await Do("arranged", new Arrangement());
        Assert.Equal("save arrangement arrangement", backend.Heard[^1]);
        Task Do_(string what, object about) { app.Act(what, about); return Task.CompletedTask; }
    }

    [Fact]
    public async Task OneComputerAtATimeIsAddedOrTakenAwayAndARefusalIsTold()
    {
        await Ready();
        Assert.Equal("Mac mini", app.State().Computers!.Machines!.Single().Name);
        Assert.Equal(["box"], app.State().Computers!.Found!);
        var gate = new TaskCompletionSource();
        var before = answer;
        answer = async args => { if (args[1] != "list") await gate.Task; return await before(args); };
        app.Act("addhost", "sam@10.0.0.5");
        app.Act("unhost", "mini");
        app.Act("addhost", "other");
        Assert.Equal("sam@10.0.0.5", app.State().Adding);
        gate.SetResult();
        await app.Idle();
        Assert.Equal(["machines add -- sam@10.0.0.5"], Changes);
        Assert.Null(app.State().Adding);
        Assert.Contains("watchAgain", backend.Heard);
        answer = args => args[1] == "list" ? before(args) : Task.FromResult(new EngineResult(1, "", "Could not remove mini."));
        front.OnScreen = true;
        await Do("unhost", "mini");
        Assert.Equal(("computers", "Could not remove mini."), front.Refusals.Single());
    }

    [Fact]
    public async Task AClickInThePanelSwitchesOnlyToAnotherAccount()
    {
        await Ready();
        foreach (var (cli, n) in new[] { ("claude", 1), ("claude", 2), ("codex", 2), ("grok", 1) }) await Do("account", new Whose(cli, n));
        Assert.Equal(["switch 2 --json"], Changes);
        Assert.Contains("switch codex 2", backend.Heard);
    }

    // ---- The backend, the panel and the clock ----

    [Fact]
    public async Task OpeningLooksAndClosingLeaves()
    {
        await Ready();
        await Do("open", true);
        await Do("open", false);
        await Do("setup", "same:123 456");
        Assert.Equal(["look True", "look False", "press leave", "press same:123 456"], backend.Heard.Where(h => !h.StartsWith("refresh")));
        app.Heard(new SetupEvent(new(Now: new("Which are yours?", "", []) { Holds = true })));
        Assert.True(front.Held);
        app.Heard(new SetupEvent(null));
        Assert.False(front.Held);
    }

    [Fact]
    public async Task AStoppedBackendIsToldAndStartedAgainThreeTimes()
    {
        await Ready();
        app.Heard(new StoppedEvent(null));
        Assert.Equal("Paused: the backend stopped", app.State().Headline);
        Assert.Equal(["Backend stopped||Auto-switch and quota alerts pause until it restarts."], front.Notes);
        Assert.Equal("Restart backend", app.Menu()[0]!.Text);
        app.Tick();
        Assert.DoesNotContain("start", backend.Heard); // not at once
        for (var i = 0; i < 5; i++)
        {
            clock += 4;
            app.Tick();
            app.Heard(new StoppedEvent(null));
        }
        Assert.Equal(3, backend.Heard.Count(h => h == "start"));
        front.Visible = true;
        app.Heard(new ReadyEvent(1)); // a restarted one hears that the panel is open
        await app.Idle();
        Assert.Contains("look True", backend.Heard);
        Assert.Equal("all well", app.State().Headline);
    }

    [Fact]
    public async Task ASignInElsewhereIsNoticed()
    {
        await Ready();
        t.Put(".claude.json", """{"oauthAccount":{"emailAddress":"work@example.com"}}""");
        app.Tick();
        await app.Idle();
        Assert.DoesNotContain("refresh", backend.Heard); // the one already shown
        t.Put(".claude.json", """{"oauthAccount":{"emailAddress":"home@example.com"}}""");
        File.SetLastWriteTimeUtc(t[".claude.json"], DateTime.UtcNow.AddMinutes(1));
        app.Tick();
        await app.Idle();
        Assert.Contains("refresh", backend.Heard);
    }

    [Fact]
    public async Task AClosedPanelAsksNothingOfTheBackend()
    {
        await Ready();
        var read = 0;
        backend.DuringStatus = () => read++;
        for (var i = 0; i < 20; i++)
        {
            clock += 30;
            app.Tick();
        }
        await app.Idle();
        Assert.Equal(0, read);
        Assert.Empty(backend.Heard);
    }

    [Fact]
    public async Task NotificationsOfTheBackendAreShownAndTheAccountsReadWhenTheComputersChange()
    {
        await Ready();
        app.Heard(new NotifyEvent("Near the limit", "work"));
        Assert.Equal(["Shiftbar|Near the limit|work"], front.Notes);
        app.Heard(new ComputersEvent());
        await app.Idle();
        Assert.Contains(asked, a => a.Args == "machines list --json");
    }

    [Fact]
    public async Task StartingFollowsTheLoginItemAndThenStartsTheBackend()
    {
        var pathed = false;
        app.Start(() => { pathed = true; Assert.DoesNotContain("start", backend.Heard); return Task.CompletedTask; });
        await app.Idle();
        Assert.True(pathed);
        Assert.Equal(["start"], backend.Heard);
    }
}
