using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

/// A made-up window: Claude Code's input box, and what was done to it.
sealed class FakeWindow : IMacWindow
{
    public string Box = "";
    public string Kind { get; init; } = "tmux";
    public bool Holds { get; init; } = true;
    public string? HeldBy;
    public readonly List<string> Did = [];
    /// What typing does to the box; by default the text goes in.
    public Func<string, string>? Takes;
    /// Claude Code took the line with its Return as a paste.
    public bool Pastes;
    /// The screen is another than the one read, at the moment of sending.
    public bool Changed;
    public bool Dialog;
    /// What it was sent opens a dialog where the box was.
    public bool ThenDialog;

    public string Hint = "  ? for shortcuts";

    static readonly string Rule = new('─', 100);
    public ScreenText? Look() => new(Dialog ? ["Do you want to proceed?", "❯ 1. Yes"] : [Rule, "❯ " + Box, Rule, Hint], null, 100, null);
    public string? Held(bool manual) => HeldBy;
    public bool? Type(string text) { Did.Add("type " + text); Box = Takes?.Invoke(text) ?? Box + text; return true; }
    public bool Enter() { Did.Add("enter"); Box = ""; return true; }
    public void Erase(int count) { Did.Add("erase " + count); Box = Box[..^count]; }
    /// The terminal broke off while it was asked to type.
    public bool Unknown;
    public bool? Send(ScreenText seen, string line)
    {
        if (Changed) return false;
        Did.Add("send " + line);
        if (Unknown) return null;
        if (ThenDialog) { Dialog = true; return true; }
        Box = Pastes && line.Length > 0 ? line : "";
        return true;
    }
}

public sealed class NativeJsonTests
{
    /// What the Mac app reads and writes where nothing can be looked up while it runs.
    [Theory]
    [InlineData(typeof(SessionTitles.Entry))]
    [InlineData(typeof(Dictionary<string, SessionTitles.Entry>))]
    [InlineData(typeof(Runs.RunHistory.Entry))]
    [InlineData(typeof(Dictionary<string, Runs.RunHistory.Entry>))]
    [InlineData(typeof(SessionTitles))]
    [InlineData(typeof(DockSettings))]
    public void EveryTypeIsKnownWhenItIsCompiled(Type type) => Assert.NotNull(SharedJson.Default.GetTypeInfo(type));

    [Fact]
    public void WhatAnAnswerLeavesOutKeepsItsUsualValue()
    {
        var a = Json.Parse<Snapshot>("""{"schemaVersion":1,"activeAccountNumber":1,"accounts":[{"number":1,"email":"work@example.com","active":true,"usageStatus":"ok"}]}""").Accounts[0];
        Assert.Equal("claude", a.Provider);
        Assert.True(Json.Read<DockSettings>("{}")!.ShowAgents == new DockSettings().ShowAgents);
    }
}

public sealed class TypingRulesTests
{
    static string? Ok() => null;

    [Fact]
    public void AnEmptyBoxGetsTheCommandAndItIsEnteredOnlyAfterItReadsBack()
    {
        var w = new FakeWindow();
        Assert.Equal("sent", ConsoleNudge.Nudge(w, Ok, carryOn: false));
        Assert.Equal(["type /remote-control", "enter"], w.Did);
    }

    [Theory]
    [InlineData("half a thought")]
    [InlineData("/model")]
    public void ABoxWithTextInItIsLeftAlone(string typed)
    {
        var w = new FakeWindow { Box = typed };
        Assert.Equal("refused not-empty", ConsoleNudge.Nudge(w, Ok, carryOn: false));
        Assert.Empty(w.Did);
    }

    [Fact]
    public void AScreenWithoutTheBoxGetsNothing()
    {
        var w = new FakeWindow { Dialog = true };
        Assert.Equal("refused unrecognised", ConsoleNudge.Nudge(w, Ok, carryOn: false));
        Assert.Empty(w.Did);
    }

    [Fact]
    public void ABoxThatReadsOtherwiseIsNeverEntered()
    {
        var w = new FakeWindow { Takes = t => "x" + t };
        Assert.StartsWith("left", ConsoleNudge.Nudge(w, Ok, carryOn: false));
        Assert.DoesNotContain("enter", w.Did);
    }

    [Fact]
    public void TextIsTakenOutAgainWhenTheWindowIsNoLongerReady()
    {
        var w = new FakeWindow();
        var asks = 0;
        Assert.Equal("aborted busy", ConsoleNudge.Nudge(w, () => asks++ > 0 ? "busy" : null, carryOn: false));
        Assert.Equal(["type /remote-control", "erase 15"], w.Did);
    }

    [Fact]
    public void ATerminalThatEntersWhatItTypesSendsOnceIntoTheScreenItRead()
    {
        var w = new FakeWindow { Holds = false };
        Assert.Equal("sent", ConsoleNudge.Nudge(w, Ok, carryOn: false));
        Assert.Equal(["send /remote-control"], w.Did);
    }

    [Fact]
    public void AScreenThatChangedMeanwhileIsNotTypedInto()
    {
        var w = new FakeWindow { Holds = false, Changed = true };
        Assert.Equal("refused changed", ConsoleNudge.Nudge(w, Ok, carryOn: false));
        Assert.Empty(w.Did);
    }

    [Fact]
    public void ALineTakenAsAPasteIsEnteredOnceTheBoxReadsExactlyIt()
    {
        var w = new FakeWindow { Holds = false, Pastes = true };
        Assert.Equal("sent", ConsoleNudge.Nudge(w, Ok, carryOn: false));
        Assert.Equal(["send /remote-control", "send "], w.Did);
    }

    [Fact]
    public void WhatMayHaveBeenTypedIsNeverTypedAgain()
    {
        var w = new FakeWindow { Holds = false, Unknown = true };
        Assert.Equal("left unknown", ConsoleNudge.Nudge(w, Ok, carryOn: false));
    }

    [Fact]
    public void ALineThatWasEnteredIsSentEvenWhenTheBoxIsGoneAfterIt()
    {
        var w = new FakeWindow { Holds = false, ThenDialog = true };
        Assert.Equal("sent", ConsoleNudge.Submit(w, "/exit", Ok));
        Assert.Equal(["send /exit"], w.Did);
    }

    [Fact]
    public void ADimmedSuggestionInATmuxPaneIsAnEmptyBoxAndTypedTextIsNot()
    {
        var rule = new string('─', 40);
        var (rows, attrs) = MacWindows.Styled($"{rule}\n❯ \u001b[7mT\u001b[27m\u001b[2mry \"fix the tests\"\u001b[0m\n{rule}\n", 40);
        Assert.Equal(ConsoleNudge.BoxState.Empty, ConsoleNudge.Parse(rows, 40, attrs).State);
        (rows, attrs) = MacWindows.Styled($"{rule}\n❯ \u001b[38;2;153;153;153mgrey words\u001b[39m\n{rule}\n", 40);
        Assert.Equal(ConsoleNudge.BoxState.Text, ConsoleNudge.Parse(rows, 40, attrs).State);
    }

    [Fact]
    public void TheShellLineIsQuotedAndOnlyABarePromptTakesIt()
    {
        var plan = new HandOverPlan("/opt/x/cswap", ["run", "2", "--", "--resume", "a'b"], "/Users/u/my proj", null);
        Assert.Equal("cd -- '/Users/u/my proj' && '/opt/x/cswap' 'run' '2' '--' '--resume' 'a'\\''b'", MacWindows.Line(plan, []));
        Assert.Null(MacWindows.Line(plan with { Cwd = "/a\nb" }, []));
        // fish alone reads a backslash inside quotes: this folder's name would end them and run what follows.
        Assert.StartsWith("cd -- '/a\\\\'\\'';id #' && ", MacWindows.Line(plan with { Cwd = "/a\\';id #" }, [], "fish"));
        Assert.StartsWith("cd -- '/a\\'\\'';id #' && ", MacWindows.Line(plan with { Cwd = "/a\\';id #" }, [], "zsh"));
        Assert.Null(MacWindows.Line(plan with { Cwd = "/a!b" }, [], "tcsh"));
        Assert.Equal(1, MacWindows.PromptRow(["bye", "u@mac proj % ", "", ""]));
        Assert.Null(MacWindows.PromptRow(["u@mac proj % rm -r build"]));
        Assert.Null(MacWindows.PromptRow(["➜  proj git:(main)"]));
    }
}

/// `MacWindows` against made-up tools, with a real process standing in for Claude Code's.
public sealed class MacWindowsTests : IDisposable
{
    readonly Home home = new();
    public void Dispose() => home.Dispose();

    /// tmux, osascript and ps as far as `MacWindows` asks them.
    sealed class Tools
    {
        public readonly FakeWindow Window = new();
        public readonly List<string> Keys = [];
        public string Mode = "0", Synced = "0";
        public DateTimeOffset ClientActivity = DateTimeOffset.UtcNow.AddHours(-1);
        public bool NoPane, Denied, Front, NoApp;
        public string? Tab = "/dev/ttys001";
        public string Panes = "/dev/ttys001 %3 live\n", ClientAt = "%3";
        public bool NoClients, Silent;
        public int Asked;

        public (int, string, string) Run(string exe, string[] args)
        {
            if (exe.EndsWith("osascript"))
            {
                Asked++;
                if (Silent) return (-1, "", "timeout");
                if (Denied) return (1, "", "execution error: Not authorized to send Apple events to Terminal. (-1743)");
                var script = args[1];
                if (NoApp || args[2] != Tab || !script.Contains("com.apple.Terminal")) return (0, "none\n", "");
                if (script.Contains("return \"found")) return (0, $"found 100 {(Front ? "true" : "false")}\n" + string.Join('\n', Window.Look()!.Rows) + "\n", "");
                Assert.Contains("is not (item 2 of argv) then return \"changed\"", script);
                if (args[3] != string.Join('\n', Window.Look()!.Rows)) return (0, "changed\n", "");
                Window.Send(Window.Look()!, args[4]);
                return (0, "sent\n", "");
            }
            var verb = args.First(a => a is "list-panes" or "display-message" or "capture-pane" or "send-keys" or "list-clients");
            var last = args[^1];
            if (verb == "list-panes") return (0, NoPane ? "" : Panes, "");
            if (verb == "capture-pane") return (0, string.Join('\n', Window.Look()!.Rows) + "\n", "");
            if (verb == "list-clients") return NoClients ? (1, "", "lost server") : (0, $"{ClientActivity.ToUnixTimeSeconds()} {ClientAt}\n", "");
            if (verb == "display-message") return (0, last.Contains("pane_width") ? "100 1\n" : $"{Mode} {Synced}\n", "");
            Keys.Add(string.Join(' ', args[Array.IndexOf(args, "%3")..]));
            if (args.Contains("-l")) Window.Type(last); else if (last == "Enter") Window.Enter(); else Window.Erase(int.Parse(args[^2]));
            return (0, "", "");
        }
    }

    MacWindows Mac(Tools t, bool tmux = true, TimeSpan? idle = null) => new()
    {
        Run = t.Run, Tty = _ => "/dev/ttys001", Socket = _ => null, Tmux = () => tmux ? "tmux" : null,
        Idle = () => idle ?? TimeSpan.FromMinutes(5), Folder = () => home.Dir, Groups = _ => front, Apps = true,
    };

    [Fact]
    public void Terminal_and_iTerm_are_left_alone_until_they_are_asked_for()
    {
        var asked = new List<string>();
        var mac = new MacWindows { Tty = _ => "/dev/ttys001", Tmux = () => null, Groups = _ => front, Run = (exe, _) => { asked.Add(exe); return (0, "", ""); } };
        Assert.Equal((null, "cannot terminal"), mac.Find(home.Pid, asked: true));
        Assert.Empty(asked);
    }

    (int, int)? front = (50, 50); // Claude Code's group, and the one its terminal is with

    string Remote(MacWindows mac) => mac.Nudge(home.Pid, "sid", manual: false, carryOn: false);

    [Fact]
    public void ATmuxPaneIsFoundByItsTerminalAndTypedIntoWithSendKeys()
    {
        home.Session("busy", Home.Said("Working."));
        var t = new Tools();
        Assert.Equal("sent", Remote(Mac(t)));
        Assert.Equal(["%3 -l -- /remote-control", "%3 Enter"], t.Keys);
    }

    [Theory]
    [InlineData("1", "0", "refused scrolled")]
    [InlineData("0", "1", "refused synced")]
    public void APaneWhoseKeysWouldGoElsewhereGetsNothing(string mode, string synced, string said)
    {
        home.Session("idle", Home.Said("Done."));
        var t = new Tools { Mode = mode, Synced = synced };
        Assert.Equal(said, Remote(Mac(t)));
        Assert.Empty(t.Keys);
    }

    [Fact]
    public void NothingIsTypedIntoAPaneSomeoneIsTypingIn()
    {
        home.Session("idle", Home.Said("Done."));
        var t = new Tools { ClientActivity = DateTimeOffset.UtcNow };
        Assert.Equal("refused user-active", Remote(Mac(t)));
        Assert.Empty(t.Keys);
    }

    [Fact]
    public void ATerminalTabIsTypedIntoOnlyWhenIdleAndNotBeingLookedAtByAPersonAtTheKeys()
    {
        home.Session("busy", Home.Said("Working."));
        var t = new Tools();
        Assert.Equal("refused busy", Remote(Mac(t, tmux: false))); // what it types is entered: not while a turn runs
        home.Session("idle", Home.Said("Done."));
        Assert.Equal("refused user-active", Remote(Mac(new Tools { Front = true }, tmux: false, idle: TimeSpan.FromSeconds(1))));
        Assert.Equal("sent", Remote(Mac(t, tmux: false)));
        Assert.Equal(["send /remote-control"], t.Window.Did);
    }

    [Fact]
    public void AnotherTerminalOrARefusalOfMacOsIsAnAnswer()
    {
        home.Session("idle", Home.Said("Done."));
        Assert.Equal("cannot terminal", Remote(Mac(new Tools { Tab = null }, tmux: false)));
        Assert.Equal("cannot not-allowed", Remote(Mac(new Tools { Denied = true }, tmux: false)));
        var none = new Tools { NoPane = true, Tab = null };
        Assert.Equal("cannot terminal", Remote(Mac(none)));
        Assert.Empty(none.Window.Did);
    }

    [Fact]
    public void TheCarryOnLineNeedsTheStopStillStandingAndThePersonAway()
    {
        home.Session("idle", Home.AtLimit());
        var t = new Tools();
        Assert.Equal("refused user-active", Mac(t, idle: TimeSpan.FromSeconds(2)).Nudge(home.Pid, "sid", false, true, home.Folders));
        Assert.Equal("sent", Mac(t).Nudge(home.Pid, "sid", false, true, home.Folders));
        Assert.StartsWith("%3 -l -- Shiftbar:", t.Keys[0]);
        home.Session("idle", Home.Said("Done."));
        Assert.Equal("refused no-stop", Mac(new Tools()).Nudge(home.Pid, "sid", false, true, home.Folders));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStoppedClaudeCodeWhoseBoxStillShowsGetsNothing(bool tmux)
    {
        home.Session("idle", Home.Said("Done."));
        var t = new Tools();
        front = (50, 70); // Ctrl+Z: the terminal is with the shell, which would run what is typed
        Assert.Equal("refused not-in-front", Remote(Mac(t, tmux)));
        front = null;
        Assert.Equal("refused not-in-front", Remote(Mac(t, tmux)));
        Assert.Empty(t.Window.Did);
        Assert.Empty(t.Keys);
    }

    [Fact]
    public void ADeadPaneThatHadTheSameTerminalIsNotTheWindow()
    {
        home.Session("idle", Home.Said("Done."));
        Assert.Equal("cannot terminal", Remote(Mac(new Tools { Panes = "/dev/ttys001 %3 dead\n", Tab = null })));
        Assert.Equal("sent", Remote(Mac(new Tools { Panes = "/dev/ttys001 %2 dead\n/dev/ttys001 %3 live\n" })));
    }

    [Fact]
    public void WhoIsAtAPaneMustBeKnownAndSomeoneAtAnotherIsNoReason()
    {
        home.Session("idle", Home.Said("Done."));
        var t = new Tools { NoClients = true };
        Assert.Equal("refused unreadable", Remote(Mac(t)));
        Assert.Empty(t.Keys);
        Assert.Equal("sent", Remote(Mac(new Tools { ClientActivity = DateTimeOffset.UtcNow, ClientAt = "%9" })));
    }

    [Fact]
    public void AnUnansweredQuestionOfMacOsIsNotPutAgainUntilThePersonAsks()
    {
        home.Session("idle", Home.Said("Done."));
        var t = new Tools { Silent = true };
        var mac = Mac(t, tmux: false);
        Assert.Equal("cannot not-allowed", Remote(mac));
        var asked = t.Asked;
        Assert.Equal("cannot not-allowed", Remote(mac));
        Assert.Equal(asked, t.Asked);
        t.Silent = false;
        Assert.Equal("sent", mac.Nudge(home.Pid, "sid", manual: true, carryOn: false));
    }

    [Fact]
    public void WithVimKeysOnNothingIsTypedWhileLettersAreCommands()
    {
        home.Session("idle", Home.Said("Done."));
        File.WriteAllText(Path.Combine(home.Dir, "settings.json"), "{ \"editorMode\": \"vim\" }");
        var t = new Tools();
        Assert.Equal("refused vim-keys", Remote(Mac(t)));
        Assert.Empty(t.Keys);
        t.Window.Hint = "  -- INSERT --";
        Assert.Equal("sent", Remote(Mac(t)));
    }

    [Fact]
    public void OneLetterBeforeAGreySuggestionIsSomeonesText()
    {
        MacWindows Pane(string box) => new()
        {
            Tty = _ => "/dev/ttys001", Socket = _ => null, Tmux = () => "tmux",
            Run = (_, args) => (0, args.Contains("list-panes") ? "/dev/ttys001 %3 live\n" : args.Contains("capture-pane")
                ? $"{new string('─', 40)}\n❯ {box}\n{new string('─', 40)}\n" : "40 1\n", ""),
        };
        ConsoleNudge.BoxState Read(string box) => Pane(box).Find(1).Window!.Look() is { } s ? ConsoleNudge.Parse(s.Rows, s.Width, s.Attrs).State : throw new InvalidOperationException();
        Assert.Equal(ConsoleNudge.BoxState.Text, Read("f\u001b[2mix the tests\u001b[0m"));
        Assert.Equal(ConsoleNudge.BoxState.Empty, Read("\u001b[7mf\u001b[27m\u001b[2mix the tests\u001b[0m"));
        Assert.Equal(ConsoleNudge.BoxState.Empty, Read("\u001b[2mfix the tests\u001b[0m"));
    }

    [Fact]
    public void ASemicolonAtTheEndIsTypedAndDoesNotEndTmuxsCommand()
    {
        var t = new Tools();
        Assert.True(Mac(t).Find(home.Pid).Window!.Type("a;b;"));
        Assert.Equal(["%3 -l -- a;b\\;"], t.Keys);
    }

    /// A pane that runs Claude Code, then on `/exit` the shell's prompt.
    sealed class Exits
    {
        public readonly List<string> Typed = [];
        public string Prompt = "u@mac proj % ";
        string _box = "", _line = "";
        bool _gone;
        /// Someone at the keyboard in that pane.
        public bool Watched;
        /// The shell that started Claude Code runs a script: no process group of its own for it.
        public bool Script;
        public (int, int)? Groups(int pid) => pid == 70 ? (Script ? 50 : 70, _gone ? 70 : 50) : (50, 50);
        public (int, string, string) Run(string exe, string[] args)
        {
            var rule = new string('─', 100);
            if (args.Contains("list-panes")) return (0, "/dev/ttys001 %3 live\n", "");
            if (args.Contains("list-clients")) return (0, Watched ? $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()} %3\n" : "", "");
            if (args.Contains("capture-pane")) return (0, _gone ? $"bye\n{Prompt}{_line}\n" : $"{rule}\n❯ {_box}\n{rule}\n", "");
            if (args.Contains("display-message")) return (0, args[^1].Contains("pane_width") ? "100 1\n" : "0 0\n", "");
            if (args.Contains("-l")) { Typed.Add(args[^1]); if (_gone) _line = args[^1]; else _box = args[^1]; }
            else if (args[^1] == "Enter") { Typed.Add("enter"); if (_box == "/exit") _gone = true; }
            return (0, "", "");
        }
    }

    [Fact]
    public void AKeptWindowLeavesWithExitAndItsShellGetsTheLine()
    {
        home.Session("idle", Home.Said("Done."));
        var live = ResumeStopped.LiveSessions(home.Folders()).Single();
        var plan = new HandOverPlan("/x/cswap", ["run", "2"], "/tmp/proj", null);
        MacWindows Make(Exits e, string parent) => new()
        {
            Run = e.Run, Tty = _ => "/dev/ttys001", Socket = _ => null, Tmux = () => "tmux", Idle = () => null, Folder = () => home.Dir,
            ParentOf = p => p == live.Pid ? 70 : null, NameOf = _ => parent, Groups = e.Groups,
        };
        var exits = new Exits();
        Assert.Equal("sent", Make(exits, "zsh").HandOver(live, plan, [], _ => true, 3000));
        Assert.Equal(["/exit", "enter", "cd -- '/tmp/proj' && '/x/cswap' 'run' '2'", "enter"], exits.Typed);
        var strange = new Exits { Prompt = "➜  proj " };
        Assert.Equal("exited no-prompt", Make(strange, "zsh").HandOver(live, plan, [], _ => true, 600));
        Assert.Equal(["/exit", "enter"], strange.Typed);
        var none = new Exits();
        Assert.Equal("refused no-shell", Make(none, "launchd").HandOver(live, plan, [], _ => true, 600));
        none.Script = true; // what the script does next is not known
        Assert.Equal("refused no-shell", Make(none, "bash").HandOver(live, plan, [], _ => true, 600));
        (none.Script, none.Watched) = (false, true);
        Assert.Equal("refused user-active", Make(none, "zsh").HandOver(live, plan, [], _ => true, 600));
        Assert.Empty(none.Typed);
    }
}

/// The passes both systems run, and what the Mac's panel asks for.
public sealed class WindowPassTests : IDisposable
{
    readonly Home home = new();
    public void Dispose() => home.Dispose();

    static readonly DateTimeOffset Reset = DateTimeOffset.UtcNow.AddHours(2);
    static Account A(int n, double used, bool active) => new(n, $"synthetic{n}@example.invalid", active, "ok",
        new Usage(new Window(used, Reset), new Window(used, Reset), null, null));

    [Fact]
    public async Task AStoppedWindowIsToldToCarryOnOnce()
    {
        home.Session("idle", Home.AtLimit());
        var snap = new Snapshot(1, 1, [A(1, 100, true), A(2, 10, false)]);
        var told = new List<string>();
        RcPass Rc() => new()
        {
            Reconnect = () => true, Kept = _ => false, Waits = _ => null, Nudge = (_, _) => Task.FromResult("sent"), Dropped = (_, _) => { },
            Log = _ => { }, Failed = e => throw e, Uuid = () => "u", Folder = () => "elsewhere",
        };
        var path = Path.Combine(home.Root, "carried-on.json");
        CarryOnPass Carry(RcPass rc) => new(path)
        {
            AutoSwitch = () => true, Snap = () => snap, Rc = rc, Moving = (_, _) => false, Resumed = () => new Dictionary<string, DateTime>(),
            Line = (_, _) => 97, RefusedUntil = new Dictionary<int, DateTimeOffset>(), ScopedRefusedUntil = new Dictionary<(int, string), DateTimeOffset>(),
            Waits = _ => null, Nudge = s => { told.Add(s.SessionId); return Task.FromResult("sent"); }, Notify = (_, _, _) => { },
            Log = _ => { }, Failed = e => throw e, Folders = _ => [(home.Dir, 2)], Login = () => (1, DateTime.MinValue),
        };
        var rc = Rc();
        rc.Observe(1);
        await Carry(rc).TickAsync();
        await Carry(rc).TickAsync(); // as after a restart
        Assert.Equal(["sid"], told);
    }

    [Fact]
    public void AWindowThatCannotBeTypedIntoIsSaidAtOnceAndOnlyOnce()
    {
        var first = CarryOn.After("cannot terminal", 0, 0);
        Assert.Equal((false, true), (first.Done, first.Tell));
        Assert.False(CarryOn.After("cannot terminal", first.Tries, first.Refusals).Tell);
        var rc = new RcReconnect();
        var e = new RcReconnect.Entry("sid", 1, "none", "/tmp/proj", "new", 1);
        rc.Queue(e, DateTime.UtcNow);
        Assert.Equal(RcReconnect.Step.GiveUp, rc.Report(e, "cannot terminal", DateTime.UtcNow));
        Assert.Empty(rc.Entries);
    }

    [Fact]
    public async Task APersonsReconnectIsTypedAndThenWaitedFor()
    {
        var typed = new List<bool>();
        var rc = new RcPass
        {
            Reconnect = () => true, Kept = _ => false, Waits = _ => null, Nudge = (_, manual) => { typed.Add(manual); return Task.FromResult("sent"); },
            Dropped = (_, _) => { }, Log = _ => { }, Failed = e => throw e,
        };
        var e = new RcReconnect.Entry("sid", 1, Path.Combine(home.Root, "none.jsonl"), "/tmp/proj", "new", 1);
        Assert.Equal((null, false), await rc.AskedAsync(e));
        Assert.Equal([true], typed);
        Assert.Single(rc.Queue.Entries);
    }

    [Fact]
    public async Task ASecondClickOnReconnectTypesNothing()
    {
        using var loop = new Loop();
        var data = Environment.GetEnvironmentVariable("SHIFTBAR_DATA");
        Environment.SetEnvironmentVariable("SHIFTBAR_DATA", Path.Combine(home.Root, "desktop"));
        try
        {
            await loop.Run(async () =>
            {
                using var upkeep = new BackendUpkeep(new Engine("unused"), new DockSettings(), () => null, (_, _) => { }, () => Task.CompletedTask, followsLogins: false);
                upkeep.UseWindows(new MacWindows { Tty = _ => null, Folder = () => home.Dir });
                upkeep.dropped["sid"] = new("sid", 1, Path.Combine(home.Root, "none.jsonl"), "/tmp/proj", "new", 1);
                var (first, second) = (upkeep.ReconnectAsync("sid"), upkeep.ReconnectAsync("sid"));
                Assert.Equal("not-owed", await second);
                Assert.Equal("terminal", await first);
                Assert.Equal("terminal", await upkeep.ReconnectAsync("sid")); // it failed, so the button is there again
                return true;
            });
        }
        finally { Environment.SetEnvironmentVariable("SHIFTBAR_DATA", data); }
    }

    [Fact]
    public async Task ContinueOpensAWindowOnTheOfferedAccountOnceAndNamesWhatItIsNot()
    {
        using var loop = new Loop();
        var data = Environment.GetEnvironmentVariable("SHIFTBAR_DATA");
        Environment.SetEnvironmentVariable("SHIFTBAR_DATA", Path.Combine(home.Root, "desktop"));
        try
        {
            home.Session("idle", Home.AtLimit());
            var snap = new Snapshot(1, 2, [A(1, 100, false), A(2, 100, true), A(3, 5, false)]);
            var opened = new List<int>();
            await loop.Run(async () =>
            {
                using var upkeep = new BackendUpkeep(new Engine("unused"), new DockSettings(), () => snap, (_, _) => { }, () => Task.CompletedTask, followsLogins: false);
                upkeep.UseWindows(new MacWindows { Tty = _ => null }, folders: _ => [(home.Dir, 1)], login: () => (2, DateTime.MinValue));
                upkeep.OpenWindow = (_, target, _) => opened.Add(target.Number);
                var window = Assert.Single(await upkeep.ClaudeWindowsAsync());
                Assert.True(window.AtLimit);
                Assert.True(Assert.Single(upkeep.WithStops(ResumeStopped.LiveSessions([(home.Dir, 1)]))).AtLimit); // and so it stands among the agents
                Assert.Equal(3, window.ContinueOn);
                Assert.Equal(new("gone", null), await upkeep.ContinueWindowAsync("another", null));
                Assert.Equal(new("changed", 3), await upkeep.ContinueWindowAsync("sid", 2));
                Assert.Empty(opened);
                Assert.Equal(new("started", 3), await upkeep.ContinueWindowAsync("sid", 3));
                Assert.Equal(new("continued", null), await upkeep.ContinueWindowAsync("sid", 3));
                Assert.Null(Assert.Single(await upkeep.ClaudeWindowsAsync()).ContinueOn);
                // A window on a profile of its own stays there; the pin sends it after the default login, and says at once that it cannot.
                Assert.Equal(1, Assert.Single(await upkeep.ClaudeWindowsAsync()).StaysOn);
                Assert.Equal(new(null, "terminal"), await upkeep.KeepAsync("sid"));
                Assert.Equal(2, Assert.Single(await upkeep.ClaudeWindowsAsync()).MovingTo);
                Assert.Equal("not-owed", await upkeep.ReconnectAsync("sid"));
                return true;
            });
            Assert.Equal([3], opened);
        }
        finally { Environment.SetEnvironmentVariable("SHIFTBAR_DATA", data); }
    }
}

/// A temp config folder with one session, whose process is a real one that only sleeps.
sealed class Home : IDisposable
{
    readonly TempDir tmp = new();
    readonly Process child = Process.Start(OperatingSystem.IsWindows()
        ? new ProcessStartInfo("ping", ["-n", "120", "127.0.0.1"]) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }
        : new ProcessStartInfo("/bin/sleep", ["120"]) { UseShellExecute = false })!;
    public string Root => tmp.Path;
    public string Dir => Path.Combine(Root, "config");
    public int Pid => child.Id;
    public List<(string, int?)> Folders() => [(Dir, 1)];

    public static string Said(string text) => JsonSerializer.Serialize(new
    {
        type = "assistant", timestamp = DateTimeOffset.UtcNow.AddSeconds(1),
        message = new { role = "assistant", stop_reason = "end_turn", content = new[] { new { type = "text", text } } },
    });

    public static string AtLimit() => JsonSerializer.Serialize(new
    {
        type = "assistant", timestamp = DateTimeOffset.UtcNow, isApiErrorMessage = true, apiError = "usage_limit_reached",
        message = new { role = "assistant", content = new[] { new { type = "text", text = "You've hit your limit" } } },
    });

    /// The record and the transcript, last written five minutes ago.
    public void Session(string status, string line)
    {
        var start = child.StartTime.ToUniversalTime();
        Directory.CreateDirectory(Path.Combine(Dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(Dir, "projects", "p"));
        File.WriteAllText(Path.Combine(Dir, "sessions", Pid + ".json"), JsonSerializer.Serialize(new
        {
            pid = Pid, sessionId = "sid", cwd = Root, status, kind = "interactive",
            procStart = OperatingSystem.IsWindows() ? start.ToFileTimeUtc().ToString() : start.ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture),
        }));
        var transcript = Path.Combine(Dir, "projects", "p", "sid.jsonl");
        File.WriteAllText(transcript, line + "\n");
        File.SetLastWriteTimeUtc(transcript, DateTime.UtcNow.AddMinutes(-5));
    }

    public void Dispose()
    {
        if (!child.HasExited) child.Kill();
        child.WaitForExit();
        child.Dispose();
        tmp.Dispose();
    }
}
