// tests/test_session_run.py: argument handling, config dir choice, process hand-off, and Windows sealing.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class SessionRunTests
{
    private static readonly (string Email, string Org) Alice = FakeSessionSwitcher.Alice;
    private static readonly (string Email, string Org) Bob = FakeSessionSwitcher.Bob;

    [Fact]
    public void ArgumentsAfterTheDoubleDashReachClaudeVerbatim()
    {
        using var home = new TestHome();
        var args = Session.ParseRunArgs(["2", "--no-share", "--restore-rc", "--", "-p", "--no-share", "--", "x y"]);
        Assert.Equal("2", args.Account);
        Assert.True(args.NoShare && args.RestoreRc && !args.ShareHistory);
        Assert.Equal(["-p", "--no-share", "--", "x y"], args.Tail);
        args = Session.ParseRunArgs(["--share-history", "--require-session", "--debug"]);
        Assert.Null(args.Account);
        Assert.True(args.ShareHistory && args.RequireSession && args.Debug);
        Assert.Empty(args.Tail);
        Assert.False(Session.ParseRunArgs(["--no-share-history"]).ShareHistory);
    }

    [Fact]
    public void SessionLaunchSetsTheProfileAndStripsTheAuthOverrides()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        home.World.Env["ANTHROPIC_API_KEY"] = home.World.Env["ANTHROPIC_AUTH_TOKEN"] = "synthetic";
        home.World.Env["CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR"] = "";
        home.World.Env["KEEP_ME"] = "1";
        var launched = sw.Launched("2", ["-p", "hi"]);
        var profile = sw.Profile(2);
        Assert.Equal("claude-bin", launched.Binary);
        Assert.Equal(["claude-bin", "-p", "hi"], launched.Argv);
        Assert.Equal(profile, launched.Env["CLAUDE_CONFIG_DIR"]);
        Assert.Equal("1", launched.Env["KEEP_ME"]);
        Assert.DoesNotContain(launched.Env.Keys, Session.AuthOverrideEnvVars.Contains);
        Assert.False(launched.Env.ContainsKey("CLAUDE_SECURESTORAGE_CONFIG_DIR"));
        Assert.Contains("Ignoring ANTHROPIC_API_KEY, ANTHROPIC_AUTH_TOKEN for this session", home.Stdout);
        Assert.Contains("Launching Account-2 (bob@example.com) [session mode]", home.Stdout);
        Assert.False(Directory.Exists(Path.Combine(profile, Session.RunMarkers))); // POSIX registers nothing
    }

    [Fact]
    public void TheActiveAccountTakesTheFastPath()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        sw.Current = Alice;
        home.World.Env["ANTHROPIC_API_KEY"] = "synthetic";
        var launched = sw.Launched("1", ["-p", "x"]);
        Assert.Equal(["claude-bin", "-p", "x"], launched.Argv);
        Assert.Equal(home.World.Env, launched.Env);
        Assert.Contains("already the active default login", home.Stdout);
        Assert.False(Directory.Exists(sw.Profile(1)));
        Assert.Empty(sw.ConsumeCalls);
        var error = Assert.Throws<SessionError>(() => new SessionManager(sw).Run("1", [], requireSession: true));
        Assert.Contains("active default login", error.Message);
    }

    [Fact]
    public void APresetConfigDirDisablesTheFastPath()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        sw.Current = Alice;
        home.World.Env["CLAUDE_CONFIG_DIR"] = home.In("elsewhere");
        var launched = sw.Launched("1");
        Assert.Equal(sw.Profile(1), launched.Env["CLAUDE_CONFIG_DIR"]);
        Assert.Contains("CLAUDE_CONFIG_DIR is already set", home.Stdout);
    }

    [Fact]
    public void MappedDirectoryDecidesTheAccount()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        sw.Mapping = ("2", Bob.Email);
        Assert.EndsWith("2-bob_example.com", sw.Launched(null).Env["CLAUDE_CONFIG_DIR"]);
        sw.Mapping = (null, "gone@example.com");
        var launched = sw.Launched(null, ["--resume", "1"]);
        Assert.Equal(["claude-bin", "--resume", "1"], launched.Argv);
        Assert.Equal(home.World.Env, launched.Env);
        Assert.Contains("Mapped account gone@example.com no longer exists", home.Stdout);
        sw.Mapping = (null, null);
        Assert.Equal(home.World.Env, sw.Launched(null).Env);
        Assert.Contains($"No account mapped for {home.Cwd}", home.Stdout);
    }

    private static void Bridge(string root, string folder, string name = "s.jsonl") =>
        WriteTo(Path.Combine(root, "projects", Session.ProjectDirName(folder), name), "{\"type\": \"bridge-session\"}\n");

    private static void WriteTo(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void RestoreRcLooksInTheProfileThatWillRun()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        Bridge(sw.Profile(2), home.Cwd);
        Assert.Equal("--remote-control", sw.Launched("2", ["--resume", "1"], restoreRc: true).Argv[^1]);
        Assert.DoesNotContain("--remote-control", sw.Launched("2", ["--resume", "1"]).Argv);
        Bridge(home.In(".claude"), home.Cwd); // never another profile's history
        sw.Current = Alice;
        Assert.Equal("--remote-control", sw.Launched("1", restoreRc: true).Argv[^1]); // the fast path reads the default home
    }

    [Fact]
    public void Refusals()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var manager = new SessionManager(sw);
        sw.Accounts["2"]["kind"] = "api_key";
        Assert.Contains("API-key", Assert.Throws<SessionError>(() => manager.Run("2", [])).Message);
        home.Processes.Found.Clear();
        Assert.Contains("not found on PATH", Assert.Throws<SessionError>(() => manager.Run("1", [])).Message);
        Assert.Contains("not found on PATH", Assert.Throws<SessionError>(() => manager.ExecDefault([])).Message);
        home.Processes.Found["claude"] = "claude-bin";
        home.World.EUid = () => 0;
        Assert.Contains("Refusing to run as root", Assert.Throws<SessionError>(() => manager.Run("1", [])).Message);
        home.World.EUid = () => 1000;
        sw.Platform = Platform.Windows;
        Assert.Contains("not supported on Windows",
            Assert.Throws<SessionError>(() => manager.Run("1", [], shareHistory: true)).Message);
    }

    [Fact]
    public void RunCommandReportsErrorsAndCancellation()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        Assert.Equal(1, Assert.Throws<SystemExit>(() => Session.RunOn(["9"], _ => sw)).Code);
        Assert.Contains("Error: Account not found", home.Stderr);
        home.World.Local<SessionHost>().Exec = (_, _, _) => throw new KeyboardInterrupt();
        Assert.Equal(130, Assert.Throws<SystemExit>(() => Session.RunOn(["1"], _ => sw)).Code);
        Assert.Contains("Operation cancelled", home.Stderr);
    }

    // ---- the Windows wrapper and sealing -------------------------------------------------------------

    private static (FakeSessionSwitcher, List<System.Diagnostics.ProcessStartInfo>) Windows(TestHome home, int code = 0,
        Action<string>? onRun = null)
    {
        var sw = SessionRig.Set(home);
        sw.Platform = Platform.Windows;
        home.Processes.OnStart = info =>
        {
            onRun?.Invoke(info.Environment["CLAUDE_CONFIG_DIR"]!);
            return SessionRig.Exits(code);
        };
        return (sw, home.Processes.Starts);
    }

    [Fact]
    public void TheWindowsWrapperMirrorsTheExitCodeAndSealsAfterwards()
    {
        using var home = new TestHome();
        var markers = new List<string>();
        var (sw, starts) = Windows(home, 3, profile =>
        {
            markers.AddRange(Directory.GetFiles(Path.Combine(profile, Session.RunMarkers)).Select(p => Path.GetFileName(p)!));
            var file = Path.Combine(profile, ".credentials.json");
            File.WriteAllText(file, File.ReadAllText(file).Replace("rt-a", "rt-a-rotated"));
        });
        sw.Adopting();
        Assert.Equal(3, Assert.Throws<SystemExit>(() => new SessionManager(sw).Run("1", ["--flag"])).Code);
        var profile = sw.Profile(1);
        Assert.Equal([Environment.ProcessId.ToString()], markers);
        Assert.Equal("claude-bin", starts[0].FileName);
        Assert.Equal(OperatingSystem.IsWindows() ? "--flag" : "", starts[0].Arguments);
        Assert.Equal(profile, starts[0].Environment["CLAUDE_CONFIG_DIR"]);
        Assert.False(starts[0].RedirectStandardInput || starts[0].RedirectStandardOutput || starts[0].RedirectStandardError
                     || starts[0].CreateNoWindow || starts[0].UseShellExecute); // the console as it is
        Assert.False(File.Exists(Path.Combine(profile, ".credentials.json")));
        Assert.True(File.Exists(Path.Combine(profile, ".claude.json")));
        Assert.Contains("rt-a-rotated", sw.Backups[("1", Alice.Email)]);
        Assert.Empty(Directory.GetFiles(Path.Combine(profile, Session.RunMarkers)));
    }

    [Theory]
    [InlineData(-1073741510, 130)] // STATUS_CONTROL_C_EXIT: Ctrl+C ended it
    [InlineData(-1073741819, -1073741819)] // a crash
    [InlineData(0, 0)]
    public void ExitCodesAreMirrored(int child, int expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = new TestHome();
        var (sw, _) = Windows(home, child);
        Assert.Equal(expected, Assert.Throws<SystemExit>(() => new SessionManager(sw).Run("1", [])).Code);
    }

    [Fact]
    public void CtrlCGoesToClaudeAndTheWrapperExits130AfterSealing()
    {
        using var home = new TestHome();
        var (sw, _) = Windows(home, 0, _ => Sys.World.Interrupt.Cancel());
        sw.Adopting();
        Assert.Equal(130, Assert.Throws<SystemExit>(() => new SessionManager(sw).Run("1", [])).Code);
        Assert.False(File.Exists(Path.Combine(sw.Profile(1), ".credentials.json")));
        Assert.False(home.World.Interrupt.IsCancellationRequested);
    }

    [Fact]
    public void ASecondCtrlCDuringTheSealKeepsClaudesCode()
    {
        using var home = new TestHome();
        var (sw, _) = Windows(home, 5);
        var calls = 0;
        sw.Adopt = (_, _, _) => ++calls > 0 ? throw new KeyboardInterrupt() : false;
        Assert.Equal(5, Assert.Throws<SystemExit>(() => new SessionManager(sw).Run("1", [])).Code);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)] // Ctrl+C ended the probe before our own handler ran
    [InlineData(false)] // our handler ran first
    public void CtrlCDuringSetupCancelsAndKeepsTheProfile(bool fromExitCode)
    {
        using var home = new TestHome();
        var (sw, starts) = Windows(home);
        var probes = 0;
        home.Processes.Answer = _ =>
        {
            if (++probes < 3) return new ProcessOutcome(1, "", ""); // two checks before the seed, one after
            if (!fromExitCode) Sys.World.Interrupt.Cancel();
            return new ProcessOutcome(fromExitCode ? unchecked((int)0xC000013A) : 1, "", "");
        };
        Assert.Equal(130, Assert.Throws<SystemExit>(() => Session.RunOn(["1"], _ => sw)).Code);
        Assert.Contains("Operation cancelled", home.Stderr);
        Assert.True(File.Exists(Path.Combine(sw.Profile(1), ".claude.json"))); // nothing was removed as "invalid"
        Assert.Empty(Directory.GetFiles(Path.Combine(sw.Profile(1), Session.RunMarkers)));
        Assert.Empty(starts);
    }

    [Fact]
    public void AFailedSetupStillDropsTheRunMarker()
    {
        using var home = new TestHome();
        var (sw, starts) = Windows(home);
        sw.Configs.Clear();
        Assert.Throws<SessionError>(() => new SessionManager(sw).Run("1", []));
        Assert.Empty(Directory.GetFiles(Path.Combine(sw.Profile(1), Session.RunMarkers)));
        Assert.Empty(starts);
    }

    [Fact]
    public void ALoginLostBetweenSetupAndLaunchIsRetriedOnce()
    {
        using var home = new TestHome();
        var (sw, starts) = Windows(home);
        var probes = 0;
        home.Processes.Answer = _ =>
        {
            probes++;
            return new ProcessOutcome(0,
                "{\"loggedIn\": true, \"authMethod\": \"claude.ai\", \"email\": \"alice@example.com\", \"orgId\": \"org-a\"}", "");
        };
        Directory.CreateDirectory(sw.Profile(1));
        var error = Assert.Throws<SessionError>(() => new SessionManager(sw).Run("1", []));
        Assert.Contains("lost its login while starting", error.Message);
        Assert.Equal(2, probes);
        Assert.Empty(starts);
    }

    private static string MakeProfile(FakeSessionSwitcher sw)
    {
        var profile = sw.Profile(1);
        WriteTo(Path.Combine(profile, ".credentials.json"), sw.Backups[("1", Alice.Email)]);
        WriteTo(Path.Combine(profile, ".claude.json"), FakeSessionSwitcher.Config(Alice));
        return profile;
    }

    [Fact]
    public void SealNeedsEveryCondition()
    {
        using var home = new TestHome();
        var (sw, _) = Windows(home);
        var profile = MakeProfile(sw);
        var credentials = Path.Combine(profile, ".credentials.json");
        var manager = new SessionManager(sw);
        void Seal() => manager.SealProfile(profile, "1", Alice.Email, Alice.Org);

        sw.Adopt = (_, _, _) => null; // a live claude or an unreadable record: undecidable
        Seal();
        Assert.True(File.Exists(credentials));
        sw.Adopting();

        using var running = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            OperatingSystem.IsWindows() ? "ping" : "sleep", OperatingSystem.IsWindows() ? "-n 60 127.0.0.1" : "60")
            { CreateNoWindow = true, RedirectStandardOutput = true })!;
        using var ended = new Ended(running);
        var other = running.Id;
        WriteTo(Path.Combine(profile, Session.RunMarkers, other.ToString()), ""); // another live wrapper
        Seal();
        Assert.True(File.Exists(credentials));
        File.Delete(Path.Combine(profile, Session.RunMarkers, other.ToString()));

        sw.Backups[("1", Alice.Email)] = FakeSessionSwitcher.Creds("different"); // two generations
        sw.Adopt = (_, _, _) => false;
        Seal();
        Assert.True(File.Exists(credentials));
        sw.Backups[("1", Alice.Email)] = File.ReadAllText(credentials);

        Seal();
        Assert.False(File.Exists(credentials));
        Assert.True(File.Exists(Path.Combine(profile, ".claude.json")));
    }

    [Fact]
    public void SiblingsReachTheBackupBeforeThePlaintextGoes()
    {
        using var home = new TestHome();
        var (sw, _) = Windows(home);
        var profile = MakeProfile(sw);
        var credentials = Path.Combine(profile, ".credentials.json");
        var newer = PyJson.ParseObject(File.ReadAllText(credentials))!;
        newer["mcpOAuth"] = new JsonObject { ["srv"] = new JsonObject { ["token"] = "t" } };
        newer["claudeAiOauth"]!["accessToken"] = "refreshed";
        File.WriteAllText(credentials, PyJson.Dumps(newer));
        var manager = new SessionManager(sw);
        File.WriteAllText(Path.Combine(profile, ".claude.json"), Made.AccountConfig("someone@else.com", "org-x")); // drifted
        manager.SealProfile(profile, "1", Alice.Email, Alice.Org);
        Assert.True(File.Exists(credentials));
        Assert.DoesNotContain("mcpOAuth", sw.Backups[("1", Alice.Email)]);
        File.WriteAllText(Path.Combine(profile, ".claude.json"), FakeSessionSwitcher.Config(Alice));
        manager.SealProfile(profile, "1", Alice.Email, Alice.Org);
        Assert.False(File.Exists(credentials));
        Assert.True(PyJson.Same(newer, PyJson.Parse(sw.Backups[("1", Alice.Email)])));
    }

    [Fact]
    public void UnreadableBackupOrIdentityLeavesTheProfileAlone()
    {
        using var home = new TestHome();
        var (sw, _) = Windows(home);
        var profile = MakeProfile(sw);
        var credentials = Path.Combine(profile, ".credentials.json");
        sw.ReadEx = (_, _) => ("", true);
        new SessionManager(sw).SealProfile(profile, "1", Alice.Email, Alice.Org);
        Assert.True(File.Exists(credentials));
        sw.ReadEx = null;
        var newer = PyJson.ParseObject(File.ReadAllText(credentials))!;
        newer["pluginSecrets"] = new JsonObject { ["a"] = 1 };
        File.WriteAllText(credentials, PyJson.Dumps(newer));
        File.WriteAllText(Path.Combine(profile, ".claude.json"), "{broken"); // never write an unknown profile into the backup
        new SessionManager(sw).SealProfile(profile, "1", Alice.Email, Alice.Org);
        Assert.True(File.Exists(credentials));
        Assert.DoesNotContain("pluginSecrets", sw.Backups[("1", Alice.Email)]);
    }

    [Fact]
    public void ARecycledPidIsNotALiveWrapperAndDeadMarkersAreRemoved()
    {
        if (!OperatingSystem.IsWindows()) return; // creation-time stamps exist on Windows only
        using var home = new TestHome();
        var profile = home.In("p");
        var markers = Path.Combine(profile, Session.RunMarkers);
        Directory.CreateDirectory(markers);
        long me = Environment.ProcessId;
        var created = ProcessDetection.ProcessCreated(me)!.Value;
        var mine = Path.Combine(markers, me.ToString());
        File.WriteAllText(mine, created.ToString());
        Assert.Equal([me], Session.LiveRunMarkerPids(profile));
        Assert.Empty(Session.LiveRunMarkerPids(profile, ignore: me));
        File.WriteAllText(mine, (created + 1_000_000_000).ToString()); // same PID, another process
        Assert.Empty(Session.LiveRunMarkerPids(profile));
        Assert.False(File.Exists(mine));
        File.WriteAllText(Path.Combine(markers, "99999999"), "");
        File.WriteAllText(mine, "garbage"); // an unreadable stamp counts as live
        Assert.True(Session.LiveRunMarkers(profile));
        Assert.False(File.Exists(Path.Combine(markers, "99999999")));
    }

    [Fact]
    public void TheIdleSweepSealsClosedWindowsSilently()
    {
        using var home = new TestHome();
        var (sw, _) = Windows(home);
        sw.Adopting();
        var profile = MakeProfile(sw);
        new SessionManager(sw).SealIdleProfiles();
        Assert.False(File.Exists(Path.Combine(profile, ".credentials.json")));
        Assert.Equal("", home.Stdout);
        sw.Platform = Platform.MacOS; // not Windows: nothing is sealed
        MakeProfile(sw);
        new SessionManager(sw).SealIdleProfiles();
        Assert.True(File.Exists(Path.Combine(profile, ".credentials.json")));
    }

    [Theory]
    [InlineData(new[] { "-p", "hi there" }, "-p \"hi there\"")]
    [InlineData(new[] { "", "a\"b", @"c:\x\", "d e\\" }, "\"\" a\\\"b c:\\x\\ \"d e\\\\\"")]
    [InlineData(new[] { "x&y", "--name=\"z\"", "line\nbreak" }, "x&y --name=\\\"z\\\" line\nbreak")]
    public void TheCommandLineIsPythonsList2cmdline(string[] args, string expected) =>
        Assert.Equal(expected, SessionManager.CommandLine(args));

    private sealed class Ended(System.Diagnostics.Process process) : IDisposable
    {
        public void Dispose() => process.Kill();
    }
}
