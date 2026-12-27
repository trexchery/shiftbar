// tests/test_storage_system.py: the security wrapper (through the faked process), Claude's locks and
// process detection.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class KeychainTests
{
    private sealed class Security : IDisposable
    {
        public TestHome Home { get; } = new(Platform.MacOS);
        public ProcessOutcome Reply { get; set; } = new(0, "", "");
        public Exception? Throw { get; set; }

        public Security()
        {
            Home.World.Keychain = new SecurityToolKeychain();
            Home.Processes.Answer = _ => Throw is null ? Reply : throw Throw;
        }

        public ProcessSpec Last => Home.Processes.Runs[^1];
        public void Dispose() => Home.Dispose();
    }

    [Fact]
    public void GetPasswordCases()
    {
        using var security = new Security();
        security.Reply = new(0, "secret\n\n", "");
        Assert.Equal("secret\n", MacKeychain.GetPassword("svc", "acct"));
        Assert.Equal("/usr/bin/security", security.Last.FileName);
        Assert.Equal(["find-generic-password", "-a", "acct", "-w", "-s", "svc"], security.Last.Args);
        Assert.Equal(5, security.Last.TimeoutS);
        security.Reply = new(44, "", "");
        Assert.Null(MacKeychain.GetPassword("svc", "acct"));
        security.Reply = new(1, "", " boom \n");
        var error = Assert.Throws<KeychainError>(() => MacKeychain.GetPassword("svc", "acct"));
        Assert.Equal("security find-generic-password failed (rc 1): boom", error.Message);
        security.Throw = new ProcessTimeout("security", 5);
        Assert.Throws<KeychainError>(() => MacKeychain.GetPassword("svc", "acct"));
    }

    [Fact]
    public void SetPasswordUsesStdinWithHexAndQuoting()
    {
        using var security = new Security();
        MacKeychain.SetPassword("my \"svc\"", "ac\\ct", "p@ss word");
        Assert.Equal(["-i"], security.Last.Args);
        var tokens = PyCompat.ShlexSplit(security.Last.Input!);
        Assert.Equal(["add-generic-password", "-U"], tokens.Take(2));
        Assert.Equal("my \"svc\"", tokens[tokens.IndexOf("-s") + 1]);
        Assert.Equal("ac\\ct", tokens[tokens.IndexOf("-a") + 1]);
        Assert.Equal("p@ss word", Encoding.UTF8.GetString(Convert.FromHexString(tokens[tokens.IndexOf("-X") + 1])));
    }

    [Fact]
    public void SetPasswordFallsBackToArgvAboveTheLimit()
    {
        using var security = new Security();
        var password = new string('x', MacKeychain.SecurityStdinLineLimit);
        MacKeychain.SetPassword("svc", "acct", password);
        Assert.Equal("add-generic-password", security.Last.Args[0]);
        Assert.Null(security.Last.Input);
        Assert.Equal(Convert.ToHexString(Encoding.UTF8.GetBytes(password)).ToLowerInvariant(),
            security.Last.Args[security.Last.Args.IndexOf("-X") + 1]);
    }

    [Fact]
    public void SetAndDeleteFailures()
    {
        using var security = new Security();
        security.Reply = new(1, "", "denied");
        Assert.Throws<KeychainError>(() => MacKeychain.SetPassword("s", "a", "v"));
        Assert.Throws<KeychainError>(() => MacKeychain.DeletePassword("s", "a"));
        foreach (var rc in new[] { 0, 44 })
        {
            security.Reply = new(rc, "", "");
            MacKeychain.DeletePassword("s", "a");
        }
        security.Throw = new ProcessTimeout("security", 5);
        Assert.Throws<KeychainError>(() => MacKeychain.SetPassword("s", "a", "v"));
    }

    [Fact]
    public void AccountNameFallsBack()
    {
        using var home = new TestHome(Platform.MacOS);
        home.World.Env["USER"] = "someone";
        Assert.Equal("someone", MacKeychain.AccountName());
        home.World.Env["USER"] = "";
        var name = MacKeychain.AccountName();
        if (OperatingSystem.IsWindows()) Assert.Equal("claude-code-user", name);
        else Assert.NotEmpty(name);
    }
}

public class ClaudeLocksTests
{
    private static TestHome Quick()
    {
        var home = new TestHome(fixedClock: false);
        home.World.ClaudeLockTimeoutS = 0.5;
        return home;
    }

    private static void Age(string directory, double seconds) =>
        Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddSeconds(-seconds));

    private static double AgeOf(string directory) => (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory)).TotalSeconds;

    [Fact]
    public void LockDirLocations()
    {
        using var home = Quick();
        Assert.Equal(home.In(".claude.lock"), ClaudeLocks.CredentialsLockDir());
        Assert.Equal(home.In(".claude", ".oauth_refresh.lock"), ClaudeLocks.OauthRefreshLockDir());
        Assert.Equal(home.In(".claude.json.lock"), ClaudeLocks.ConfigLockDir());
        var profile = Path.Combine(home.Root, "prof");
        home.World.Env["CLAUDE_CONFIG_DIR"] = profile;
        Assert.Equal(profile + ".lock", ClaudeLocks.CredentialsLockDir());
        Assert.Equal(Path.Combine(profile, ".claude.json.lock"), ClaudeLocks.ConfigLockDir());
    }

    [Fact]
    public void AcquireReleaseAndMissingParent()
    {
        using var home = Quick();
        var path = home.In("a", "b.lock");
        using (ClaudeLocks.ProperLockfile(path)) Assert.True(Directory.Exists(path));
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void ContentionTimesOut()
    {
        using var home = Quick();
        var path = home.In("x.lock");
        using var held = ClaudeLocks.ProperLockfile(path);
        var error = Assert.Throws<ClaudeCodeLockTimeout>(() => ClaudeLocks.ProperLockfile(path, timeout: 0.2));
        Assert.Contains("refreshing", error.Message);
    }

    [Fact]
    public void StaleLockIsTakenOverAndAFreshOneRespected()
    {
        using var home = Quick();
        var path = home.In("x.lock");
        Directory.CreateDirectory(path);
        Age(path, 120);
        using (ClaudeLocks.ProperLockfile(path, staleness: 60)) Assert.True(AgeOf(path) < 5);
        Directory.CreateDirectory(path);
        Assert.Throws<ClaudeCodeLockTimeout>(() => ClaudeLocks.ProperLockfile(path, timeout: 0.1, staleness: 60));
    }

    [Fact]
    public void ReleaseToleratesAStolenLockAndTheToucherRefreshes()
    {
        using var home = Quick();
        home.World.ClaudeLockTouchS = 0.05;
        var path = home.In("x.lock");
        using (ClaudeLocks.ProperLockfile(path))
        {
            Age(path, 100);
            var watch = Stopwatch.StartNew();
            while (AgeOf(path) > 10 && watch.Elapsed.TotalSeconds < 5) Thread.Sleep(50);
            Assert.True(AgeOf(path) < 10);
            Directory.Delete(path); // stolen
        }
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void CredentialsLockTakesBothAndReleasesThem()
    {
        using var home = Quick();
        var primary = ClaudeLocks.OauthRefreshLockDir();
        var legacy = ClaudeLocks.CredentialsLockDir();
        using (ClaudeLocks.ClaudeCredentialsLock())
        {
            Assert.True(Directory.Exists(primary));
            Assert.True(Directory.Exists(legacy));
        }
        Assert.False(Directory.Exists(primary));
        Assert.False(Directory.Exists(legacy));
    }

    [Fact]
    public void CredentialsLockContentionRules()
    {
        using var home = Quick();
        var primary = ClaudeLocks.OauthRefreshLockDir();
        var legacy = ClaudeLocks.CredentialsLockDir();
        Directory.CreateDirectory(primary);
        Assert.Throws<ClaudeCodeLockTimeout>(() => ClaudeLocks.ClaudeCredentialsLock(timeout: 0.1));
        Assert.False(Directory.Exists(legacy));
        Directory.Delete(primary);
        Directory.CreateDirectory(legacy);
        Assert.Throws<ClaudeCodeLockTimeout>(() => ClaudeLocks.ClaudeCredentialsLock(timeout: 0.1));
        Assert.False(Directory.Exists(primary));
    }

    [Fact]
    public void CredentialsLockUsesStaleness60AndTheProfilePair()
    {
        using var home = Quick();
        var profile = Path.Combine(home.Root, "prof");
        var refresh = Path.Combine(profile, ".oauth_refresh.lock");
        Directory.CreateDirectory(refresh);
        Age(refresh, 30); // older than the config staleness (10 s), younger than 60 s
        Assert.Throws<ClaudeCodeLockTimeout>(() => ClaudeLocks.ClaudeCredentialsLock(timeout: 0.1, configHome: profile));
        Age(refresh, 90);
        using (ClaudeLocks.ClaudeCredentialsLock(timeout: 0.5, configHome: profile)) Assert.True(Directory.Exists(profile + ".lock"));
        Assert.False(Directory.Exists(ClaudeLocks.CredentialsLockDir()));
    }

    [Fact]
    public void ConfigLockIsStaleAfter10s()
    {
        using var home = Quick();
        var path = ClaudeLocks.ConfigLockDir();
        Directory.CreateDirectory(path);
        Age(path, 30);
        using (ClaudeLocks.ClaudeConfigLock(timeout: 0.5)) Assert.True(Directory.Exists(path));
    }
}

public class ProcessDetectionTests
{
    private const string Stamp = "Wed Sep  2 20:35:59 2026";

    private sealed class Probe : NativePidProbe
    {
        public Func<long, double?>? Start;
        public Func<long, bool>? Claude;
        public Func<long, long?>? Creation;
        public override double? StartedAt(long pid) => Start is null ? base.StartedAt(pid) : Start(pid);
        public override bool IsClaude(long pid) => Claude?.Invoke(pid) ?? base.IsClaude(pid);
        public override long? Created(long pid) => Creation is null ? base.Created(pid) : Creation(pid);
    }

    private static TestHome Home(out Probe probe)
    {
        var home = new TestHome(fixedClock: false);
        home.World.Pids = probe = new Probe();
        return home;
    }

    private static int DeadPid()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Guard.OriginalEnv["SystemRoot"], "System32", "cmd.exe"), "/c exit") { CreateNoWindow = true }
            : new ProcessStartInfo("/usr/bin/true");
        var child = Process.Start(info)!;
        child.WaitForExit();
        GC.KeepAlive(child); // still holding its handle, so the id is not reused
        return child.Id;
    }

    [Fact]
    public void IsPidAliveBasics()
    {
        using var home = Home(out _);
        Assert.True(ProcessDetection.IsPidAlive(Environment.ProcessId));
        foreach (var bad in new[] { 0, 1, -5 }) Assert.False(ProcessDetection.IsPidAlive(bad));
        Assert.False(ProcessDetection.IsPidAlive(DeadPid()));
    }

    [Fact]
    public void LstartParsing()
    {
        Assert.Equal(1788381359.0, ProcessDetection.ParseLstart(Stamp));
        foreach (var junk in new[] { "", "garbage", "Wed Foo  2 20:35:59 2026", "Wed Sep 2 25:99 2026" })
            Assert.Null(ProcessDetection.ParseLstart(junk));
    }

    [Fact]
    public void PidMatchesRecordRules()
    {
        using var home = Home(out var probe);
        Assert.True(ProcessDetection.PidMatchesRecord(4242, null));
        Assert.True(ProcessDetection.PidMatchesRecord(4242, ""));
        var recorded = ProcessDetection.ParseLstart(Stamp)!.Value;
        probe.Start = _ => recorded + 30;
        Assert.True(ProcessDetection.PidMatchesRecord(4242, Stamp));
        probe.Start = _ => recorded + 10_000;
        probe.Claude = _ => false;
        Assert.False(ProcessDetection.PidMatchesRecord(4242, Stamp));
        probe.Claude = _ => true;
        Assert.True(ProcessDetection.PidMatchesRecord(4242, Stamp));
        probe.Start = _ => null;
        Assert.True(ProcessDetection.PidMatchesRecord(4242, Stamp));
        Assert.True(ProcessDetection.PidMatchesRecord(4242, "not a date"));
    }

    [Fact]
    public void FiletimeStampWithinTwoSeconds()
    {
        using var home = Home(out var probe);
        home.World.Platform = Platform.Windows;
        probe.Creation = _ => 134_000_000_000_000_000;
        Assert.True(ProcessDetection.PidMatchesRecord(1234, "134000000010000000"));
        Assert.False(ProcessDetection.PidMatchesRecord(1234, "134000000050000000"));
        probe.Creation = _ => null;
        Assert.True(ProcessDetection.PidMatchesRecord(1234, "134000000050000000"));
    }

    private static string Record(long pid, params (string Key, JsonNode? Value)[] over)
    {
        var record = new JsonObject
        {
            ["pid"] = pid, ["sessionId"] = "s-1", ["cwd"] = "C:/w", ["startedAt"] = 1_700_000_000_000, ["kind"] = "interactive",
            ["entrypoint"] = "cli",
        };
        foreach (var (k, v) in over) record[k] = v;
        return PyJson.Dumps(record);
    }

    [Fact]
    public void ScanMissingDirAndNonDirectory()
    {
        using var home = Home(out _);
        Assert.Equal((0, 0), (ProcessDetection.ScanSessions().Sessions.Count, ProcessDetection.ScanSessions().Unreadable));
        home.Write(".claude/sessions", "x");
        Assert.Throws<IOException>(() => ProcessDetection.ScanSessions());
    }

    [Fact]
    public void ScanListsLiveSkipsDeadAndCountsBadRecords()
    {
        using var home = Home(out _);
        var me = Environment.ProcessId;
        var dead = DeadPid();
        home.Write($".claude/sessions/{me}.json", Record(me, ("status", "busy")));
        home.Write($".claude/sessions/{dead}.json", Record(dead));
        var bad = new Dictionary<string, string>
        {
            ["100.json"] = "{nope", ["101.json"] = "[]", ["102.json"] = Record(102, ("sessionId", 5)),
            ["103.json"] = Record(1L << 40), ["104.json"] = new string('[', 100_000),
        };
        foreach (var (name, body) in bad) home.Write(".claude/sessions/" + name, body);
        File.WriteAllBytes(home.In(".claude", "sessions", "105.json"), [0xff, 0xfe, 0, (byte)'b']);
        var (sessions, unreadable) = ProcessDetection.ScanSessions();
        var only = Assert.Single(sessions);
        Assert.Equal((me, "busy", "s-1"), (only.Pid, only.Status, only.SessionId));
        Assert.Equal(bad.Count + 1, unreadable);
        Assert.Equal(sessions, ProcessDetection.ListSessions());
    }

    [Fact]
    public void ARecycledPidIsNotASession()
    {
        using var home = Home(out var probe);
        var me = Environment.ProcessId;
        home.Write($".claude/sessions/{me}.json", Record(me, ("procStart", Stamp)));
        probe.Start = _ => ProcessDetection.ParseLstart(Stamp) + 99999;
        probe.Claude = _ => false;
        var (sessions, unreadable) = ProcessDetection.ScanSessions();
        Assert.Equal((0, 0), (sessions.Count, unreadable));
    }

    [Fact]
    public void KeyedSessionWithoutARecord()
    {
        using var home = Home(out _);
        var me = Environment.ProcessId;
        var key = home.In(".claude", "sessions", $"{me}.abc123.key");
        home.Write(key, "");
        File.SetLastWriteTimeUtc(key, DateTime.UtcNow.AddSeconds(600));
        var (sessions, unreadable) = ProcessDetection.ScanSessions();
        var found = Assert.Single(sessions);
        Assert.Equal(new ClaudeSession(me, "", "", 0, "interactive", "cli"), found);
        Assert.Equal(0, unreadable);
        File.SetLastWriteTimeUtc(key, DateTime.UtcNow.AddDays(-1));
        if (ProcessDetection.StartedEpoch(me) is not null) Assert.Empty(ProcessDetection.ScanSessions().Sessions);
        home.Write($".claude/sessions/{me}.json", Record(me));
        Assert.Single(ProcessDetection.ScanSessions().Sessions);
    }

    [Fact]
    public void IdeLockfilesOnlyLive()
    {
        using var home = Home(out _);
        var me = Environment.ProcessId;
        home.Write(".claude/ide/5001.lock", PyJson.Dumps(new JsonObject { ["pid"] = me, ["workspaceFolders"] = PyJson.Strings(["C:/w"]) }));
        home.Write(".claude/ide/5002.lock", PyJson.Dumps(new JsonObject { ["pid"] = 1 << 30, ["ideName"] = "Dead" }));
        home.Write(".claude/ide/5003.lock", "{broken");
        home.Write(".claude/ide/notes.txt", "");
        var instance = Assert.Single(ProcessDetection.ListIdeInstances());
        Assert.Equal((5001L, (long)me, "Unknown IDE"), (instance.Port, instance.Pid, instance.IdeName));
        Assert.Equal(["C:/w"], instance.WorkspaceFolders);
        var (sessions, ides) = ProcessDetection.GetRunningInstances();
        Assert.Equal((0, 1), (sessions.Count, ides.Count));
    }

    [Fact]
    public void ProcessCreatedIsAFiletimeOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var home = Home(out _);
        Assert.True(ProcessDetection.ProcessCreated(Environment.ProcessId) > 130_000_000_000_000_000);
    }
}
