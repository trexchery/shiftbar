// tests/test_ui_tui.py: the dashboard against a stub switcher (made-up accounts, no store, no network).
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class TuiTests
{
    private static JsonObject Usage(int five = 30, int seven = 95) => new()
    {
        ["five_hour"] = new JsonObject { ["pct"] = five, ["resets_at"] = "2999-01-01T00:00:00Z" },
        ["seven_day"] = new JsonObject { ["pct"] = seven, ["resets_at"] = "2999-01-01T00:00:00Z" },
    };

    private sealed class Stub(TestHome home) : ITuiSwitcher
    {
        public string BackupDir { get; } = home.In("backup");
        public bool ForceUsageRefresh { get; set; }
        public List<string> Calls { get; } = [];
        public List<bool> Forced { get; } = [];
        public Exception? Fail { get; set; }
        public Exception? ActionFails { get; set; }
        public bool None { get; set; }
        public Action? Slow { get; set; }
        public Action? SlowLook { get; set; }
        private string _current = "2";

        public AccountsSnapshot AccountsSnapshot()
        {
            Forced.Add(ForceUsageRefresh);
            SlowLook?.Invoke();
            if (Fail is not null) throw Fail;
            var good = new UsageEntry { LastGood = Usage(), FetchedAt = Sys.Time() };
            AccountSnapshot[] accounts = None ? [] :
            [
                new("1", "a@x.com", "", "", false, "oauth", true, good),
                new("2", "b@x.com", "", "", true, "oauth", true, good, "work"),
                new("3", "c@x.com", "", "", false, "oauth", true, new UsageEntry { Sentinel = "token expired" }),
            ];
            return new AccountsSnapshot(None ? null : "2", accounts, Sys.Time());
        }

        private void Call(string what)
        {
            if (ActionFails is not null) throw ActionFails;
            Slow?.Invoke();
            Sys.Print("printed by the switcher");
            Sys.PrintErr("and to stderr");
            Calls.Add(what);
        }

        public JsonObject? SwitchTo(string number)
        {
            Call($"switch_to {number}");
            _current = number;
            return new JsonObject { ["switched"] = true, ["message"] = $"Switched to Account-{number}" };
        }

        public JsonObject? SwitchBest()
        {
            Call("switch best");
            return new JsonObject { ["switched"] = false, ["message"] = $"Already on Account-{_current}" };
        }

        public void SetAccountDisabled(string number, bool disabled) => Call($"disabled {number} {disabled}");
        public void RemoveAccount(string number) => Call($"remove {number}");
        public void AddAccount() => Call("add");
        public void AddAccountFromToken(string token, string? email, long? slot) => Call($"token {token} {email} {slot}");
    }

    private static (Dashboard, Stub) Open(TestHome home, string start = "dashboard")
    {
        var stub = new Stub(home);
        var dashboard = new Dashboard(stub, start) { Worker = work => work() };
        dashboard.Poll();
        dashboard.Drain();
        return (dashboard, stub);
    }

    /// <summary>Keys: names, or single characters.</summary>
    private static void Press(Dashboard dashboard, params string[] keys)
    {
        foreach (var key in keys)
        {
            dashboard.Press(key.Length == 1 ? TuiKey.Of(key[0]) : new TuiKey(key));
            dashboard.Drain();
        }
    }

    private static void Text(Dashboard dashboard, string text) => Press(dashboard, [.. text.Select(c => c.ToString())]);

    private static string Shown(Dashboard dashboard, int width = 80, int height = 40) =>
        string.Join("\n", dashboard.Screen(width, height).Select(l => string.Concat(l.Spans.Select(s => s.Text))));

    [Fact]
    public void CursorStartsOnTheActiveAccountAndEnterSwitchesTheHighlightedOne()
    {
        using var home = new TestHome();
        var (dashboard, stub) = Open(home);
        Assert.Equal("2", dashboard.Highlighted);
        Press(dashboard, "j");
        Assert.Equal("3", dashboard.Highlighted);
        Press(dashboard, "k", "up");
        Assert.Equal("1", dashboard.Highlighted);
        Press(dashboard, "enter");
        Assert.Equal(["switch_to 1"], stub.Calls);
        Assert.Contains(("Switch", "Switched to Account-1", "information"), dashboard.Toasts);
        Assert.Equal("", home.Stdout); // nothing the switcher prints reaches the screen
        Assert.Equal("", home.Stderr);
        Assert.Equal("1", dashboard.Highlighted); // a refresh keeps the cursor
    }

    [Fact]
    public void BestDisableAndRemoveConfirm()
    {
        using var home = new TestHome();
        var (dashboard, stub) = Open(home);
        Press(dashboard, "b");
        Assert.Contains(("Switch", "Already on Account-2", "warning"), dashboard.Toasts);
        Press(dashboard, "d");
        Assert.Equal(["switch best", "disabled 2 True"], stub.Calls);
        Assert.Contains(("Disable", "Account 2 disabled", "information"), dashboard.Toasts);
        Press(dashboard, "x");
        Assert.Equal("Remove account 2 (b@x.com)? Its stored login is deleted; its conversations stay.", dashboard.Asking);
        Assert.Contains("y yes   n no", Shown(dashboard));
        Press(dashboard, "b", "n"); // other keys do nothing while asking
        Assert.Null(dashboard.Asking);
        Assert.Equal(2, stub.Calls.Count);
        Press(dashboard, "x", "escape", "x", "y");
        Assert.Equal("remove 2", stub.Calls[^1]);
        Assert.Contains(("Remove", "Removed account 2", "information"), dashboard.Toasts);
        Press(dashboard, "a");
        Assert.StartsWith("Back up the current Claude Code login", dashboard.Asking);
        Press(dashboard, "y");
        Assert.Equal("add", stub.Calls[^1]);
    }

    [Fact]
    public void WatchIsReadOnlyUntilArmed()
    {
        using var home = new TestHome();
        var (dashboard, stub) = Open(home, "watch");
        Press(dashboard, "b", "d", "x", "a", "t", "enter");
        Assert.Empty(stub.Calls);
        Assert.Null(dashboard.Asking);
        Assert.False(dashboard.FormOpen);
        Assert.Contains("s Arm keys", Shown(dashboard));
        Assert.DoesNotContain("▌", Shown(dashboard));
        Press(dashboard, "s", "b");
        Assert.Equal(["switch best"], stub.Calls);
        Assert.DoesNotContain("Arm keys", Shown(dashboard));
        Assert.Contains("▌", Shown(dashboard));
    }

    [Fact]
    public void TokenFormValidatesAndConfirmsAnOccupiedSlot()
    {
        using var home = new TestHome();
        var (dashboard, stub) = Open(home);
        Press(dashboard, "t");
        Assert.True(dashboard.FormOpen);
        Press(dashboard, "enter"); // no token yet: stays open
        Assert.True(dashboard.FormOpen);
        Assert.Contains(("", "A token is required", "error"), dashboard.Toasts);
        Text(dashboard, "sk-testq");
        Press(dashboard, "backspace", "tab");
        Text(dashboard, "me@x.com");
        Press(dashboard, "tab");
        Text(dashboard, "0x");
        Press(dashboard, "enter");
        Assert.Contains(("", "The slot must be 1 or more", "error"), dashboard.Toasts);
        Press(dashboard, "backspace", "2");
        Assert.DoesNotContain("sk-test", Shown(dashboard)); // the token is masked
        Assert.Contains("•••••••", Shown(dashboard));
        Press(dashboard, "enter");
        Assert.Equal("Slot 2 is in use. Overwrite it?", dashboard.Asking);
        Press(dashboard, "y");
        Assert.Equal(["token sk-test me@x.com 2"], stub.Calls);
        Press(dashboard, "t");
        Text(dashboard, "sk-other");
        Press(dashboard, "enter"); // no label, no slot: nothing to ask
        Assert.Equal("token sk-other  ", stub.Calls[^1]);
        Press(dashboard, "t", "escape");
        Assert.False(dashboard.FormOpen);
    }

    [Fact]
    public void AgeNoteOnlyWhenTheSnapshotIsOldAndFailedRefreshKeepsCards()
    {
        using var home = new TestHome();
        var (dashboard, stub) = Open(home);
        Assert.Equal("", dashboard.SubTitle);
        stub.Fail = new IOException("offline");
        Press(dashboard, "f");
        Assert.Equal([false, true], stub.Forced);
        Assert.False(stub.ForceUsageRefresh);
        Assert.Equal(3, dashboard.Snapshot!.Accounts.Count);
        home.Clock.Advance(120);
        dashboard.ShowAge();
        Assert.StartsWith("updated 12", dashboard.SubTitle);
        Assert.Contains("updated 12", Shown(dashboard));
    }

    [Fact]
    public void FailuresOfAnActionBecomeNoticesAndOnlyOneRunsAtATime()
    {
        using var home = new TestHome();
        var (dashboard, stub) = Open(home);
        stub.ActionFails = new SwitchError("no room");
        Press(dashboard, "b");
        Assert.Contains(("Switch - failed", "no room", "error"), dashboard.Toasts);
        stub.ActionFails = new IOException("disk");
        Press(dashboard, "d");
        Assert.Contains(("Disable - failed", "OSError: disk", "error"), dashboard.Toasts);
        stub.ActionFails = null;
        Action? waiting = null;
        dashboard.Worker = work => waiting ??= work;
        Press(dashboard, "b", "b");
        Assert.Contains(("", "Another action is still running", "warning"), dashboard.Toasts);
        dashboard.Worker = work => work();
        waiting!();
        dashboard.Drain();
        Assert.Equal(["switch best"], stub.Calls);
    }

    [Fact]
    public void CtrlQQuitsAndCtrlCSaysSo()
    {
        using var home = new TestHome();
        var (dashboard, _) = Open(home);
        Press(dashboard, "ctrl+c");
        Assert.False(dashboard.Quit);
        Assert.Contains(("Do you want to quit?", "Press ctrl+q to quit the app", "information"), dashboard.Toasts);
        Press(dashboard, "ctrl+q");
        Assert.True(dashboard.Quit);
    }

    [Fact]
    public void TitleAndThemeFromSettings()
    {
        using var home = new TestHome();
        home.Write("backup/settings.json", "{\"ui\": {\"theme\": \"light\"}}");
        var (dashboard, _) = Open(home);
        dashboard.Title = "Shiftbar · accounts";
        Assert.Equal("light", dashboard.Theme);
        Assert.Same(Cards.Light, dashboard.Colors);
        Assert.Contains("Shiftbar · accounts", Shown(dashboard));
    }

    [Fact]
    public void AutoThemeResolvesToDark()
    {
        using var home = new TestHome();
        Assert.Equal("dark", Open(home).Item1.Theme);
    }

    [Fact]
    public void NoAccountsSaysHowToAddOne()
    {
        using var home = new TestHome();
        var stub = new Stub(home) { None = true };
        var dashboard = new Dashboard(stub) { Worker = work => work() };
        dashboard.Poll();
        dashboard.Drain();
        Assert.Null(dashboard.Highlighted);
        Assert.Contains("No managed accounts. Press a to store the current Claude Code login.", Shown(dashboard, 100));
        Press(dashboard, "j", "enter", "d", "x");
        Assert.Empty(stub.Calls);
        Assert.Null(dashboard.Asking);
    }

    [Fact]
    public void TheScreenFillsTheWindowAndFollowsTheCursor()
    {
        using var home = new TestHome();
        var (dashboard, _) = Open(home);
        foreach (var (width, height) in new[] { (80, 40), (30, 8), (80, 5), (10, 3) })
        {
            var screen = dashboard.Screen(width, height);
            Assert.Equal(height, screen.Count);
        }
        Assert.Contains("b@x.com", Shown(dashboard, 80, 8));
        Press(dashboard, "j");
        Assert.Contains("c@x.com", Shown(dashboard, 80, 8));
        Press(dashboard, "k", "k");
        Assert.Contains("a@x.com", Shown(dashboard, 80, 8));
        home.World.Env["COLORTERM"] = "truecolor";
        var frame = dashboard.Frame(40, 10);
        Assert.StartsWith("\x1b[1;1H", frame);
        Assert.Contains("\x1b[10;1H", frame);
        Assert.DoesNotContain("\n", frame);
        Assert.Contains("38;2;", frame);
        home.World.Env["NO_COLOR"] = "1";
        Assert.DoesNotContain("38;2;", dashboard.Frame(40, 10));
    }

    private sealed class Keys(params TuiKey[] keys) : ITuiTerminal
    {
        private readonly Queue<TuiKey> _keys = new(keys);
        public string Written = "";
        public bool Closed;
        public (int Width, int Height) Size => (60, 20);
        public TuiKey? ReadKey(int milliseconds)
        {
            if (_keys.Count > 0) return _keys.Dequeue();
            Thread.Sleep(5);
            return After?.Invoke();
        }
        public Func<TuiKey?>? After;
        public void Write(string text) => Written += text;
        public void Dispose() => Closed = true;
    }

    [Fact]
    public void RunDrawsUntilQAndReturnsTheExitCode()
    {
        foreach (var start in new[] { "dashboard", "watch" })
        {
            using var home = new TestHome();
            var terminal = new Keys(TuiKey.Of('q'));
            home.World.Local<TuiHost>().Open = () => terminal;
            Assert.Equal(0, Tui.RunOn(new Stub(home), start));
            Assert.Contains("cswap", terminal.Written);
            Assert.True(terminal.Closed);
        }
    }

    /// <summary>q in the middle of a switch: the program must not end before the switch did.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuittingWaitsForWhatRuns(bool looking)
    {
        using var home = new TestHome();
        using var going = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        void Hold() { going.Set(); finish.Wait(30000); }
        var stub = new Stub(home) { Slow = looking ? null : Hold, SlowLook = looking ? Hold : null };
        var terminal = new Keys(looking ? [] : [TuiKey.Of('b')]) { After = () => going.IsSet ? TuiKey.Of('q') : null };
        home.World.Local<TuiHost>().Open = () => terminal;
        var run = Task.Run(() => Tui.RunOn(stub, "dashboard"));
        Assert.True(going.Wait(30000));
        await Task.WhenAny(run, Task.Delay(500));
        Assert.False(run.IsCompleted);
        finish.Set();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(30)));
        if (!looking) Assert.Contains("switch best", stub.Calls);
    }

    [Fact]
    public void WithoutATerminalItSaysSo()
    {
        using var home = new TestHome();
        Assert.Equal(1, Tui.RunOn(new Stub(home), "dashboard"));
        Assert.Contains("needs a terminal", home.Stderr);
    }

    [Fact]
    public void CardShowsThresholdTickSeverityAndNotes()
    {
        using var home = new TestHome();
        var colors = Cards.Dark;
        var account = new AccountSnapshot("1", "a@x.com", "", "", true, "oauth", true,
            new UsageEntry { LastGood = Usage(40, 95), FetchedAt = Sys.Time() }, "work", true);
        var plain = Cards.Card(account, Sys.Time(), 90, colors).Plain;
        Assert.Contains("work", plain);
        Assert.Contains("disabled", plain);
        Assert.Contains(Cards.Tick, plain);
        Assert.Contains(Cards.Filled, plain);
        Assert.Contains("95%", plain);
        Assert.Equal(("ok", "warn", "crit"), (Cards.Severity(69), Cards.Severity(70), Cards.Severity(90)));
        var dead = new AccountSnapshot("2", "b@x.com", "", "", false, "oauth", true, new UsageEntry { Sentinel = "token expired" });
        Assert.Contains("token expired - log in again", Cards.Card(dead, Sys.Time(), null, colors).Plain);
    }

    /// <summary>The cards, text for text, against tui/cards.py.</summary>
    [Fact]
    public void CardsReadTheSameAsPythons()
    {
        using var home = new TestHome(fixedClock: false);
        const double now = 1_790_000_000; // the fixed "now" of both sides
        var usage = """
            {"five_hour": {"pct": 61.25, "resets_at": "2026-09-22T05:00:00Z"},
             "seven_day": {"pct": 72, "resets_at": "2026-09-10T00:00:00+00:00"},
             "scoped": [{"name": "Opus", "pct": 100, "resets_at": "2026-09-25T12:30:00Z"}, {"pct": 1.5}],
             "spend": {"pct": 12.5}}
            """;
        var said = Recorded.Said();
        var account = new AccountSnapshot("7", "a@x.com", "", "", true, "oauth", true,
            new UsageEntry { LastGood = PyJson.ParseObject(usage), FetchedAt = now - 30 });
        Assert.Equal(said.Replace("\r\n", "\n"), Cards.Card(account, now, 85.0, Cards.Dark).Plain);
    }
}
