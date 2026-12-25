using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

// All credentials in this file are synthetic.

public class ModelTests
{
    const string ListJson = """
    {
      "schemaVersion": 1,
      "activeAccountNumber": 2,
      "accounts": [
        { "number": 1, "email": "a@example.com", "organizationName": "", "active": false,
          "usageStatus": "token_expired", "usage": null, "disabled": true,
          "lastGoodUsage": { "fiveHour": { "pct": 12.0, "resetsAt": "2026-06-22T23:29:59Z" } },
          "loginExpiresAt": "2026-07-01T00:00:00Z" },
        { "number": 2, "email": "b@example.com", "alias": "work", "active": true, "usageStatus": "ok",
          "usage": {
            "fiveHour": { "pct": 25.0, "resetsAt": "2026-06-22T23:29:59Z", "countdown": "2h", "clock": "23:29" },
            "sevenDay": { "pct": 91.5, "resetsAt": "2026-06-26T17:59:59Z", "expectedPct": 40.0, "aheadOfPace": true },
            "scoped": [ { "name": "Fable", "pct": 99.0, "resetsAt": "2026-06-26T17:59:59Z" } ],
            "spend": { "used": 1.5, "limit": 10, "pct": 15, "currency": "USD" }
          },
          "usageAgeSeconds": 42.5, "someFutureField": { "x": 1 } },
        { "number": 3, "email": "c@example.com", "active": false, "usageStatus": "unavailable",
          "usage": null, "usageError": "http-429" }
      ],
      "unclaimedCredentials": []
    }
    """;

    [Fact]
    public void ParsesListPayloadIncludingAdditiveFields()
    {
        var s = Json.Parse<Snapshot>(ListJson);
        Assert.Equal(2, s.ActiveAccountNumber);
        Assert.Equal(3, s.Accounts.Count);

        var b = s.Accounts[1];
        Assert.True(b.Active);
        Assert.Equal("work  ·  b@example.com", b.DisplayName);
        Assert.Equal(91.5, b.Usage!.SevenDay!.Pct);
        Assert.True(b.Usage.SevenDay.AheadOfPace);
        Assert.Equal("Fable", b.Usage.Scoped![0].Name);
        Assert.Equal(15, b.Usage.Spend!.Pct);
        Assert.Equal(new DateTimeOffset(2026, 6, 22, 23, 29, 59, TimeSpan.Zero), b.Usage.FiveHour!.ResetsAt);
        Assert.Null(b.StatusNote);
        Assert.Equal(99.0, Format.Peak(b));

        var a = s.Accounts[0];
        Assert.True(a.Disabled);
        Assert.Null(a.Usage);
        Assert.Equal(12.0, a.ShownUsage!.FiveHour!.Pct); // last-known shown when live is untrusted
        Assert.Contains("token expired", a.StatusNote);

        Assert.Equal("usage unavailable (http-429)", s.Accounts[2].StatusNote);
    }

    [Fact]
    public void DetectsEngineErrorPayload()
    {
        var err = Json.TryError("""{"schemaVersion":1,"error":{"type":"AccountNotFoundError","message":"no such account"}}""");
        Assert.Equal("no such account", err!.Message);
        Assert.Null(Json.TryError(ListJson));
        Assert.Null(Json.TryError("not json"));
    }

    [Fact]
    public void ParsesAutoEventStreamAndSkipsNoise()
    {
        var stdout = """
            {"schemaVersion":1,"event":"poll","ts":"2026-06-22T10:00:00Z","active":{"number":1,"email":"a@example.com"},"headroomPct":{"1":5.0},"threshold":90}
            not json at all
            {"schemaVersion":1,"event":"switch","ts":"2026-06-22T10:00:01Z","trigger":"proactive","from":{"number":1,"email":"a@example.com"},"to":{"number":2,"email":"b@example.com"},"warnings":[],"dryRun":false}
            {"schemaVersion":1,"event":"account-quarantined","number":"3","email":"c@example.com","reason":"invalid_grant"}
            {"schemaVersion":1,"event":"all-exhausted","earliestResetAt":"2026-06-22T12:00:00Z"}
            """;
        var events = Engine.ParseEvents(stdout);
        Assert.Equal(["poll", "switch", "account-quarantined", "all-exhausted"], events.Select(e => e.Event));
        Assert.Equal(2, events[1].To!.Number);
        Assert.Equal("proactive", events[1].Trigger);
        Assert.Equal("c@example.com", events[2].Email);
        Assert.NotNull(events[3].EarliestResetAt);
    }
}

public class RedactionTests
{
    [Theory]
    [InlineData("token sk-ant-oat01-AAAAAAAAAAAAAAAAAAAA leaked", "token [redacted] leaked")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuvwxyz", "Authorization: [redacted]")]
    [InlineData("{\"refreshToken\": \"sk-ant-ort01-zzz\"}", "{[redacted]}")]
    [InlineData("{\"access_token\":\"xyz\"}", "{[redacted]}")]
    [InlineData("{\"id_token\": \"abc\"}", "{[redacted]}")]
    [InlineData("jwt eyJhbGciOiJub25lIn0.eyJzdWIiOiJzeW50aGV0aWMifQ.c2ln end", "jwt [redacted] end")]
    [InlineData("key sk-proj-SYNTHETIC0000000000 x", "key [redacted] x")]
    [InlineData("key xai-SYNTHETIC0000000000 x", "key [redacted] x")]
    [InlineData("refresh_token=SYNTHETIC; rest", "[redacted]; rest")]
    [InlineData("OPENAI_API_KEY=SYNTHETIC123 next", "OPENAI_[redacted] next")]
    [InlineData("password: hunter2", "[redacted]")]
    [InlineData("password = \"hunter 2\" next", "[redacted] next")]
    [InlineData("access_token = \"abc\"", "[redacted]")]
    [InlineData("OPENAI_API_KEY=\"sk-short\"", "OPENAI_[redacted]")]
    [InlineData("{\"api_key\": \"abc123\"}", "{\"[redacted]}")]
    [InlineData("{\"password\": \"hunter2\"}", "{\"[redacted]}")]
    [InlineData("{'access_token': 'abc'}", "{'[redacted]}")]
    [InlineData("gh ghp_SYNTHETIC000000000000000000000000000", "gh [redacted]")]
    [InlineData("gh github_pat_SYNTHETIC_0000000000000000", "gh [redacted]")]
    [InlineData("aws AKIAIOSFODNN7EXAMPLE", "aws [redacted]")]
    [InlineData("slack xoxb-0000000000-SYNTHETIC", "slack [redacted]")]
    [InlineData("gcp AIzaSYNTHETIC-synthetic-synthetic-000", "gcp [redacted]")]
    [InlineData("stripe rk_test_SYNTHETIC0000000000", "stripe [redacted]")]
    [InlineData("x -----BEGIN RSA PRIVATE KEY-----\nSYNTHETIC\n-----END RSA PRIVATE KEY----- y", "x [redacted] y")]
    [InlineData("x\n-----BEGIN OPENSSH PRIVATE KEY-----\nSYNTHETIC", "x\n[redacted]")]
    [InlineData("Switched to #2 b@example.com", "Switched to #2 b@example.com")]
    [InlineData(@"Saved C:\Users\me\AppData\Local\shiftbar\settings.json for a.b@example.com",
        @"Saved C:\Users\me\AppData\Local\shiftbar\settings.json for a.b@example.com")]
    public void RedactsSecrets(string input, string expected) => Assert.Equal(expected, Engine.Redact(input));
}

public class FormatTests
{
    static readonly DateTimeOffset Now = new(2026, 6, 22, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FormatsResetTimes()
    {
        Assert.Equal("now", Format.When(Now.AddMinutes(-1), Now));
        Assert.Equal("in 1m", Format.When(Now.AddSeconds(20), Now));
        Assert.Equal("in 45m", Format.When(Now.AddMinutes(45), Now));
        Assert.Equal("in 2h 05m", Format.When(Now.AddMinutes(125), Now));
        Assert.Equal("7m ago", Format.Age(420));
        Assert.Equal("2h ago", Format.Age(7300));
        Assert.Equal(Now.AddDays(3).ToLocalTime().ToString("ddd HH:mm"), Format.When(Now.AddDays(3), Now));
    }

    [Fact]
    public void TooltipStaysUnderWindowsLimit()
    {
        var acct = new Account(1, new string('x', 200) + "@example.com", true, "ok",
            new Usage(new Window(10, null), new Window(20, null), null, null));
        var tip = Summary.Tooltip(new Snapshot(1, 1, [acct]), auto: true);
        Assert.True(tip.Length <= 127);
        Assert.Equal("Shiftbar — no accounts yet", Summary.Tooltip(null, false));
    }

    [Fact]
    public void QuotesArgumentsForConsole()
    {
        Assert.Equal("run", Engine.QuoteArg("run"));
        Assert.Equal("\"C:\\Program Files\\x\\cswap.exe\"", Engine.QuoteArg(@"C:\Program Files\x\cswap.exe"));
        Assert.Equal("\"a&b\"", Engine.QuoteArg("a&b"));
        Assert.Equal("'run'", Engine.PsQuote("run"));
        Assert.Equal("'it''s $x `n %PATH% & more'", Engine.PsQuote("it's $x `n %PATH% & more"));
        Assert.Equal("('say '+[char]34+'hi'+[char]34+'')", Engine.PsQuote("say \"hi\"")); // never a `"` in the script
    }

    [Fact]
    public void FindProgramFallsBackToKnownDirectories()
    {
        using var t = new TempDir();
        var exe = Path.Combine(t.Path, "pg-nowhere-on-path.exe");
        File.WriteAllText(exe, "");
        Assert.Equal(exe, Engine.FindProgram("pg-nowhere-on-path.exe", Path.Combine(t.Path, "missing"), t.Path));
        Assert.Null(Engine.FindProgram("pg-nowhere-on-path.exe", Path.Combine(t.Path, "missing")));
    }

    [Fact]
    public void TheConsoleShellIsPowerShellWithCmdAsTheFallback()
    {
        Assert.Equal(["-NoLogo", "-NoExit", "-Command", @"& 'C:\Program Files\x\cswap.exe' 'run' '3' '--' '--resume' 'sid' 'it''s'"],
            Engine.ShellArgs(@"C:\Program Files\PowerShell\7\pwsh.exe", null, @"C:\Program Files\x\cswap.exe", ["run", "3", "--", "--resume", "sid", "it's"]));
        Assert.Equal(["-NoLogo", "-NoExit", "-Command", @"$Host.UI.RawUI.WindowTitle = 'Claude · a'; & 'C:\x\cswap.exe' 'run'"],
            Engine.ShellArgs(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "Claude · a", @"C:\x\cswap.exe", ["run"]));
        Assert.Equal(["/k", @"C:\x\cswap.exe", "run", "a&b"], Engine.ShellArgs(Engine.Cmd, null, @"C:\x\cswap.exe", ["run", "a&b"]));
        Assert.Equal(["/k", @"title Claude  a && C:\x\cswap.exe run ""a&b"""], Engine.ShellArgs(Engine.Cmd, "Claude & a", @"C:\x\cswap.exe", ["run", "a&b"]));
        Assert.True(Engine.Shell.EndsWith("pwsh.exe", StringComparison.OrdinalIgnoreCase) || Engine.Shell.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase));
    }

    /// Every argument reaches the program as typed, through the shell's `-Command` script (the conhost form, with its title).
    [Fact]
    public void ThePowerShellConsoleHandsArgumentsOverVerbatim()
    {
        var python = Engine.FindOnPath("python.exe");
        if (python == null) return; // the probe
        string[] args = ["-I", "-c", "import sys,json;print(json.dumps(sys.argv[1:]))", "run", "--", "it's \"quoted\"", "50% & more; `x` $y", "a b", "Ünïcödé · dot"];
        var shellArgs = Engine.ShellArgs(Engine.Shell, "Claude · test", python, args);
        var psi = new System.Diagnostics.ProcessStartInfo(Engine.Shell) { UseShellExecute = false, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var a in shellArgs.Where(a => a != "-NoExit")) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        using var p = System.Diagnostics.Process.Start(psi)!;
        var line = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        Assert.Equal(args[3..], JsonSerializer.Deserialize<string[]>(line)!);
    }

    /// Opt in with SHIFTBAR_LAUNCH_SMOKE=<folder>: a real console opens (Windows Terminal where installed) exactly as
    /// the tray opens one, and the program inside writes what it received into that folder.
    [Fact]
    public void ARealConsoleLaunchCarriesEveryArgument()
    {
        var python = Engine.FindOnPath("python.exe");
        if (Environment.GetEnvironmentVariable("SHIFTBAR_LAUNCH_SMOKE") is not { Length: > 0 } dir || python == null) return;
        var file = Path.Combine(dir, "launch-smoke.json");
        File.Delete(file);
        string[] args = ["run", "--", "it's \"quoted\"", "50% & more; `x` $y", "a b", "Ünïcödé · dot"];
        Engine.LaunchConsoleWith(python, "Claude · smoke; test", dir,
            ["-I", "-c", "import sys,json;open(sys.argv[1],'w',encoding='utf-8').write(json.dumps(sys.argv[2:]))", file, .. args]);
        for (var i = 0; i < 100 && !File.Exists(file); i++) Thread.Sleep(100);
        Assert.Equal(args, JsonSerializer.Deserialize<string[]>(File.ReadAllText(file))!);
    }
}

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dock-test-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
}

public class StorageTests
{
    [Fact]
    public void SettingsRoundTripAtomicallyAndClampRefresh()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "sub", "settings.json");
        new DockSettings { AutoSwitch = true, RefreshSeconds = 5 }.Save(file);
        var loaded = DockSettings.Load(file);
        Assert.True(loaded.AutoSwitch);
        Assert.Equal(DockSettings.MinRefreshSeconds, loaded.RefreshSeconds);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(file)!)); // no temp files left behind
    }

    [Fact]
    public void CorruptSettingsFallBackToDefaults()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "settings.json");
        File.WriteAllText(file, "{ not json");
        Assert.False(DockSettings.Load(file).AutoSwitch);
    }

    [Fact]
    public void PurgesEnrollmentLeftovers()
    {
        using var t = new TempDir();
        Directory.CreateDirectory(Path.Combine(t.Path, "abc", "sub"));
        File.WriteAllText(Path.Combine(t.Path, "abc", ".credentials.json"), "{\"synthetic\":true}");
        ClaudeCli.PurgeEnrollLeftovers(t.Path);
        Assert.Empty(Directory.GetDirectories(t.Path));
        ClaudeCli.PurgeEnrollLeftovers(Path.Combine(t.Path, "missing")); // absent root is fine
    }

    [Fact]
    public void HardenRestrictsDirectoryAndChildrenToCurrentUser()
    {
        using var t = new TempDir();
        var store = Path.Combine(t.Path, "store");
        Directory.CreateDirectory(Path.Combine(store, "credentials"));
        File.WriteAllText(Path.Combine(store, "credentials", "x.enc"), "dpapi1:synthetic");

        StoreSecurity.Harden(store);

        Assert.True(StoreSecurity.IsHardened(store));
        var me = WindowsIdentity.GetCurrent().User!;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var fileRules = new FileInfo(Path.Combine(store, "credentials", "x.enc")).GetAccessControl()
            .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.NotEmpty(fileRules);
        Assert.All(fileRules, r => Assert.True(r.IdentityReference.Equals(me) || r.IdentityReference.Equals(system)));
        // A file created afterwards inherits the same restriction.
        var later = Path.Combine(store, "later.json");
        File.WriteAllText(later, "{}");
        Assert.All(new FileInfo(later).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            r => Assert.True(r.IdentityReference.Equals(me) || r.IdentityReference.Equals(system)));
    }
}

public class SettingsDefaultsTests
{
    [Fact]
    public void KeysAbsentFromAnOlderFileKeepTheirDefaults()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "settings.json");
        File.WriteAllText(file, """{ "AutoSwitch": true, "RefreshSeconds": 300 }""");
        var s = DockSettings.Load(file);
        Assert.True(s.AutoSwitch);
        Assert.True(s.PreserveRemoteControl); // on unless the user turns it off
        Assert.False(s.AutoProjectAccount);
        Assert.False(s.QuotaNotifications);

        var fresh = new DockSettings();
        Assert.True(fresh.PreserveRemoteControl);
        Assert.False(fresh.AutoProjectAccount);
        Assert.False(fresh.QuotaNotifications);
    }

    [Fact]
    public void AnOlderFileWithRetiredKeysStillLoadsAndDropsThemOnSave()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "settings.json");
        File.WriteAllText(file, """
            { "AutoSwitch": true, "AgentLastRepo": "C:\\repo", "AgentIssues": 3, "AgentOpenPrs": 5, "AgentDraftPrs": true,
              "AgentUltracode": true, "AskApproval": false, "AgentSummaryAt": "2026-10-30T08:00:00+00:00",
              "MoveWorkflows": true, "MoveWorkflowsAccepted": true, "QuotaNotifications": true }
            """);
        var s = DockSettings.Load(file);
        Assert.True(s.AutoSwitch);
        Assert.True(s.QuotaNotifications);
        s.Save(file);
        var saved = File.ReadAllText(file);
        Assert.DoesNotContain("Agent", saved);
        Assert.DoesNotContain("MoveWorkflows", saved);
        Assert.DoesNotContain("AskApproval", saved);
    }

    [Fact]
    public void ExplicitValuesRoundTrip()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Path, "settings.json");
        new DockSettings { PreserveRemoteControl = false, AutoProjectAccount = true, QuotaNotifications = true }.Save(file);
        var s = DockSettings.Load(file);
        Assert.False(s.PreserveRemoteControl);
        Assert.True(s.AutoProjectAccount);
        Assert.True(s.QuotaNotifications);
    }
}

public class QuotaAlertTests
{
    static Account A(string email, double? fiveHour = null, double? weekly = null, string status = "ok", string? org = null, List<Window>? scoped = null) =>
        new(1, email, false, status,
            status == "ok" ? new Usage(fiveHour is { } f ? new Window(f, null) : null, weekly is { } w ? new Window(w, null) : null, scoped, null) : null,
            // Last-known readings exist but must never be read as live ones.
            LastGoodUsage: status == "ok" ? null : new Usage(new Window(5, null), new Window(5, null), null, null),
            OrganizationUuid: org);

    static List<QuotaAlert> Seen(QuotaAlerts q, params Account[] accounts) => q.Observe(accounts);

    [Fact]
    public void FirstReadingIsASilentBaseline()
    {
        var q = new QuotaAlerts();
        Assert.Empty(Seen(q, A("a@example.com", 95, 100)));
        Assert.Empty(Seen(q, A("a@example.com", 95, 100)));
    }

    [Fact]
    public void AlertsOnNearExhaustedAndResetOnlyOnce()
    {
        var q = new QuotaAlerts();
        Seen(q, A("a@example.com", 10));
        Assert.Empty(Seen(q, A("a@example.com", Palette.WarnPct - 0.1)));

        var near = Assert.Single(Seen(q, A("a@example.com", Palette.WarnPct)));
        Assert.Equal((QuotaState.Near, "5-hour"), (near.State, near.Window));
        Assert.Equal("a@example.com · 5-hour at 80%", near.Line);
        Assert.Empty(Seen(q, A("a@example.com", 90))); // still near: no repeat

        var spent = Assert.Single(Seen(q, A("a@example.com", 100)));
        Assert.Equal(QuotaState.Exhausted, spent.State);
        Assert.Equal("a@example.com · 5-hour limit reached", spent.Line);
        Assert.Empty(Seen(q, A("a@example.com", 100)));

        var reset = Assert.Single(Seen(q, A("a@example.com", 3)));
        Assert.Equal(QuotaState.Normal, reset.State);
        Assert.Equal("a@example.com · 5-hour limit reset", reset.Line);
        Assert.Empty(Seen(q, A("a@example.com", 4)));
    }

    [Fact]
    public void SkippingNearStillAlertsExhausted()
    {
        var q = new QuotaAlerts();
        Seen(q, A("a@example.com", 10));
        Assert.Equal(QuotaState.Exhausted, Assert.Single(Seen(q, A("a@example.com", 100))).State);
    }

    [Fact]
    public void EasingDownIsSilentButAnExhaustedWindowCanAlertAgain()
    {
        var q = new QuotaAlerts();
        Seen(q, A("a@example.com", 85)); // baseline: already near
        Assert.Empty(Seen(q, A("a@example.com", 10))); // Near -> Normal
        Seen(q, A("a@example.com", 100));
        Assert.Empty(Seen(q, A("a@example.com", 85))); // Exhausted -> Near
        Assert.Equal(QuotaState.Exhausted, Assert.Single(Seen(q, A("a@example.com", 100))).State);
    }

    [Fact]
    public void UnavailableDataNeverChangesStateOrCountsAsZero()
    {
        var q = new QuotaAlerts();
        Seen(q, A("a@example.com", 100)); // baseline: exhausted
        foreach (var bad in new[] { "unavailable", "token_expired", "relogin_required", "api_key", "something_new" })
            Assert.Empty(Seen(q, A("a@example.com", status: bad)));
        Assert.Empty(Seen(q, new Account(1, "a@example.com", false, "ok", null))); // ok but no reading
        Assert.Empty(Seen(q, A("a@example.com", 100))); // were an outage read as 0 %, this would re-alert
        Assert.Equal(QuotaState.Normal, Assert.Single(Seen(q, A("a@example.com", 10))).State);

        Seen(q, A("b@example.com", 10));
        Assert.Empty(Seen(q, A("b@example.com", status: "unavailable")));
        Assert.Equal(QuotaState.Near, Assert.Single(Seen(q, A("b@example.com", 85))).State);

        // A missing window is unknown, not 0 %.
        Seen(q, A("c@example.com", 100, 100));
        Assert.Empty(Seen(q, A("c@example.com", fiveHour: null, weekly: 100)));
        Assert.Empty(Seen(q, A("c@example.com", 100, 100)));
    }

    [Fact]
    public void WindowsAndAccountsAreTrackedSeparately()
    {
        var q = new QuotaAlerts();
        var opus = new List<Window> { new(10, null, "Opus") };
        Seen(q, A("a@example.com", 10, 10, scoped: opus), A("b@example.com", 10, 10, org: "org-1"));

        var alerts = Seen(q,
            A("a@example.com", 10, 90, scoped: [new(100, null, "Opus")]),
            A("b@example.com", 10, 10, org: "org-1"));
        Assert.Equal(["a@example.com · weekly at 90%", "a@example.com · Opus limit reached"], alerts.Select(a => a.Line));

        // Same email, other organization: a different account.
        Assert.Empty(Seen(q, A("b@example.com", 10, 10, org: "org-2")));
    }

    [Fact]
    public void AliasNamesTheAccount()
    {
        var q = new QuotaAlerts();
        Seen(q, A("a@example.com", 10) with { Alias = "work" });
        Assert.Equal("work · 5-hour at 85%", Assert.Single(Seen(q, A("a@example.com", 85) with { Alias = "work" })).Line);
    }

    [Fact]
    public void OneRefreshBecomesOneBalloon()
    {
        Assert.Null(QuotaAlerts.Balloon([]));

        var q = new QuotaAlerts();
        var accounts = Enumerable.Range(1, 5).Select(i => A($"u{i}@example.com", 10)).ToArray();
        Seen(q, accounts);
        var alerts = Seen(q, accounts.Select(a => A(a.Email, 90)).ToArray());
        Assert.Equal(5, alerts.Count);

        var (title, text) = QuotaAlerts.Balloon(alerts)!.Value;
        Assert.Equal("Quota update", title);
        Assert.Equal("u1@example.com · 5-hour at 90%\nu2@example.com · 5-hour at 90%\nu3@example.com · 5-hour at 90%\n+2 more", text);
        Assert.Equal("u1@example.com · 5-hour at 90%", QuotaAlerts.Balloon(alerts.Take(1).ToList())!.Value.Text);
    }
}

public class ProjectMapTests
{
    const string MappingsJson = """
    { "schemaVersion": 1, "mappings": {
        "c:\\work\\client": { "email": "b@example.com", "organizationUuid": "org-1", "added": "2026-01-01T00:00:00Z" },
        "c:\\work": { "email": "a@example.com", "organizationUuid": "" },
        "c:\\no-email": { "organizationUuid": "x" },
        "c:\\junk": "nope" } }
    """;

    static string Write(TempDir t, string text)
    {
        var file = Path.Combine(t.Path, "mappings.json");
        File.WriteAllText(file, text);
        return file;
    }

    static readonly Account A = new(1, "a@example.com", true, "ok", null);
    static readonly Account B = new(2, "b@example.com", false, "ok", null, OrganizationUuid: "org-1");

    [Fact]
    public void MissingCorruptAndMisshapenFilesReadAsEmpty()
    {
        using var t = new TempDir();
        Assert.Empty(ProjectMap.Load(Path.Combine(t.Path, "mappings.json")));
        Assert.Empty(ProjectMap.Load(Write(t, "{ not json")));
        Assert.Empty(ProjectMap.Load(Write(t, "[]")));
        Assert.Empty(ProjectMap.Load(Write(t, """{ "mappings": [] }""")));
        Assert.Empty(ProjectMap.Load(Write(t, """{ "schemaVersion": 1 }""")));
    }

    [Fact]
    public void ParsesEntriesAndSkipsMalformedOnes()
    {
        using var t = new TempDir();
        var maps = ProjectMap.Load(Write(t, MappingsJson));
        Assert.Equal([@"c:\work", @"c:\work\client"], maps.Select(m => m.Folder));
        Assert.Equal(["work", "client"], maps.Select(m => m.Leaf));
        Assert.Equal(("a@example.com", ""), (maps[0].Email, maps[0].Org));
        Assert.Equal(("b@example.com", "org-1"), (maps[1].Email, maps[1].Org));
        Assert.Equal(@"c:\", new ProjectMapping(@"c:\", "a@example.com", "").Leaf);
    }

    [Fact]
    public void MatchesByEmailAndOrganization()
    {
        var personal = new ProjectMapping(@"c:\work", "a@example.com", "");
        var team = new ProjectMapping(@"c:\work\client", "b@example.com", "org-1");
        Assert.True(personal.Matches(A));
        Assert.False(personal.Matches(B));
        Assert.True(team.Matches(B));
        Assert.False(team.Matches(B with { OrganizationUuid = "org-2" })); // same email, other organization
        Assert.False(team.Matches(B with { OrganizationUuid = null }));
    }

    [Fact]
    public void NearestMappedAncestorDecidesTheAccount()
    {
        using var t = new TempDir();
        var maps = ProjectMap.Load(Write(t, MappingsJson));
        string Pick(params string[] folders) => string.Join(" ", folders.Select(f => ProjectMap.AccountFor(f, [A, B], maps)?.Email ?? "-"));

        Assert.Equal("a@example.com b@example.com b@example.com a@example.com",
            Pick(@"C:\Work", @"C:\Work\Client", @"C:\WORK\client\src\deep", @"C:\work\other"));
        Assert.Equal("- -", Pick(@"C:\Work2", @"D:\work")); // a shared prefix is not an ancestor
        Assert.Null(ProjectMap.AccountFor(@"C:\work\client", [A], maps)); // its account is gone: no guess
        Assert.Null(ProjectMap.AccountFor(@"C:\work", [A], []));
    }
}

public class LaunchTests
{
    [Fact]
    public void RestoreRcComesBeforeTheDoubleDash()
    {
        Assert.Equal(["run", "2", "--restore-rc"], Launch.Run(2, true));
        Assert.Equal(["run", "2", "--restore-rc", "--", "Read notes.md and continue"], Launch.Run(2, true, "Read notes.md and continue"));
        var args = Launch.Run(null, true, "--resume");
        Assert.Equal(["run", "--restore-rc", "--", "--resume"], args);
        Assert.True(Array.IndexOf(args, "--restore-rc") < Array.IndexOf(args, "--"));
    }

    [Fact]
    public void RestoreRcIsOmittedWhenTurnedOff()
    {
        Assert.Equal(["run", "2"], Launch.Run(2, false));
        Assert.Equal(["run", "2", "--", "prompt"], Launch.Run(2, false, "prompt"));
        Assert.Equal(["run", "--", "prompt"], Launch.Run(null, false, "prompt"));
    }

    [Fact]
    public void SwitchBalloonNamesBothAccounts()
    {
        Assert.Equal("a@example.com switched out · b@example.com active",
            Format.SwitchNotice(new AccountRef(1, "a@example.com"), new AccountRef(2, "b@example.com")));
        Assert.Equal("switched · b@example.com active", Format.SwitchNotice(null, new AccountRef(2, "b@example.com")));
    }
}

/// Drives the real engine end to end against a synthetic home directory.
/// Set SHIFTBAR_TEST_ENGINE to a cswap.exe (build.ps1 does); skipped otherwise.
[Collection("engine")]
public class EngineIntegrationTests
{
    [Fact]
    public async Task EnrollListSealRemove()
    {
        var exe = Environment.GetEnvironmentVariable("SHIFTBAR_TEST_ENGINE");
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return; // no engine build available

        using var home = new TempDir();
        var saved = new Dictionary<string, string?>();
        void Set(string k, string? v) { saved.TryAdd(k, Environment.GetEnvironmentVariable(k)); Environment.SetEnvironmentVariable(k, v); }
        Set("USERPROFILE", home.Path);
        Set("HOME", home.Path);
        Set("CLAUDE_CONFIG_DIR", null);
        // Usage fetches must not leave the machine: route them into a dead proxy.
        Set("HTTPS_PROXY", "http://127.0.0.1:9");
        Set("HTTP_PROXY", "http://127.0.0.1:9");
        try
        {
            var login = Path.Combine(home.Path, "login");
            Directory.CreateDirectory(login);
            File.WriteAllText(Path.Combine(login, ".credentials.json"), JsonSerializer.Serialize(new
            {
                claudeAiOauth = new { accessToken = "sk-ant-oat01-SYNTHETIC", refreshToken = "sk-ant-ort01-SYNTHETIC", expiresAt = 4102444800000, scopes = new[] { "user:inference" } },
            }));
            File.WriteAllText(Path.Combine(login, ".claude.json"), JsonSerializer.Serialize(new
            {
                oauthAccount = new { emailAddress = "synthetic@example.com", accountUuid = "acc-1", organizationUuid = "org-1", organizationName = "" },
            }));

            var engine = new Engine(exe);
            var enrolled = await engine.CommandAsync("enroll", login);
            Assert.Contains("synthetic@example.com", enrolled);
            Assert.DoesNotContain("SYNTHETIC", enrolled);

            var snap = await engine.ListAsync();
            var acct = Assert.Single(snap.Accounts);
            Assert.Equal("synthetic@example.com", acct.Email);
            Assert.False(acct.Active); // enrollment never touches the default login

            var raw = await engine.RunAsync(["list", "--json"]);
            Assert.DoesNotContain("SYNTHETIC", raw.Stdout + raw.Stderr);

            var enc = Directory.GetFiles(Path.Combine(home.Path, ".claude-swap-backup", "credentials"), "*.enc");
            Assert.NotEmpty(enc);
            Assert.All(enc, f =>
            {
                var text = File.ReadAllText(f);
                Assert.StartsWith("dpapi1:", text);
                Assert.DoesNotContain("SYNTHETIC", System.Text.Encoding.Latin1.GetString(Convert.FromBase64String(text["dpapi1:".Length..])));
            });

            await engine.CommandWithInputAsync("y\n", "remove", "1");
            Assert.Empty((await engine.ListAsync()).Accounts);
        }
        finally
        {
            foreach (var kv in saved) Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        }
    }
}

/// What the render tests pin about the machine they run on, so they prove the same thing on any display. A small CI screen
/// would otherwise cap the flyout at 80% of its height; other scales and a missing Segoe UI change every measured size.
/// To see how the layout holds elsewhere, set PG_TEST_WORKAREA_HEIGHT (default 1080 at 100%, scaled up with PG_TEST_SCALE), PG_TEST_SCALE (default: the display's)
/// and PG_TEST_FONT (default: Segoe UI; a name that is not installed shows the fallback font) before running.
static class RenderPins
{
    // A property, not a field: reading Ui before PinUi has run would fix its scale.
    internal static int WorkAreaHeight => int.TryParse(Environment.GetEnvironmentVariable("PG_TEST_WORKAREA_HEIGHT"), out var h) ? h : Ui.S(1080); // 1080 px at 100%, the screen of a bigger display at higher scales

    // Ui reads these once, the first time anything touches it: before any test runs.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void PinUi()
    {
        if (float.TryParse(Environment.GetEnvironmentVariable("PG_TEST_SCALE"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)) UiPins.Scale = s;
        if (Environment.GetEnvironmentVariable("PG_TEST_FONT") is { Length: > 0 } f) UiPins.Family = f;
    }
}

[Collection("flyout")] // MotionTests pin the theme (Palette.ForceDark is process-wide): never alongside these
public class RenderTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    static IEnumerable<Control> All(Control c) => c.Controls.Cast<Control>().SelectMany(x => All(x).Prepend(x));

    static List<string> SectionLabels(Control c) =>
        c.Controls.Cast<Control>().SelectMany(x => x is Label { Tag: "section" } l ? [l.Text] : SectionLabels(x)).ToList();

    static IEnumerable<AccountRow> FindRows(Control c) =>
        c.Controls.Cast<Control>().SelectMany(x => x is AccountRow r ? [r] : FindRows(x));

    // ---- Failures that identify themselves ----

    /// The machine's real display, fonts and session, in every failure and in the test output: a CI failure that
    /// cannot be reproduced still says what the runner looked like.
    static string Describe()
    {
        static string Try(Func<object?> f) { try { return Convert.ToString(f(), System.Globalization.CultureInfo.InvariantCulture) ?? "null"; } catch (Exception e) { return e.GetType().Name; } }
        using var body = Ui.Font(9f);
        using var semibold = Ui.Font(9f, semibold: true);
        return $"screen work={Try(() => Screen.PrimaryScreen?.WorkingArea)} bounds={Try(() => Screen.PrimaryScreen?.Bounds)} screens={Try(() => Screen.AllScreens.Length)}"
            + $" | dpi={Try(() => { using var g = Graphics.FromHwnd(IntPtr.Zero); return g.DpiX; })} Ui.Scale={Ui.Scale}"
            + $" | font={body.Name}/{semibold.Name} default={SystemFonts.DefaultFont.Name} segoeUi={Try(() => FontFamily.Families.Any(f => f.Name == "Segoe UI"))}"
            + $" | interactive={Environment.UserInteractive} session={Try(() => SystemInformation.TerminalServerSession)} cursor={Try(() => Cursor.Position)} os={Environment.OSVersion.Version}"
            + $" | pinned workArea={RenderPins.WorkAreaHeight} scale={UiPins.Scale?.ToString() ?? "-"} font={UiPins.Family ?? "-"}";
    }

    string _env = "";

    static string Show(object? o) => o switch
    {
        null => "null",
        string s => $"\"{s}\"",
        System.Collections.IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Show)) + "]",
        _ => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    Xunit.Sdk.XunitException Fail(string what) => new($"{what} [{_env}]");
    void True(bool ok, string what) { if (!ok) throw Fail(what); }
    void Eq<T>(T expected, T actual, string what) { if (!Same(expected, actual)) throw Fail($"{what}: expected {Show(expected)}, got {Show(actual)}"); }
    void InRange(int actual, int low, int high, string what) { if (actual < low || actual > high) throw Fail($"{what}: {actual} is outside {low}..{high}"); }

    static bool Same<T>(T a, T b)
    {
        try { Assert.Equal(a, b); return true; } catch (Xunit.Sdk.XunitException) { return false; }
    }

    /// Pumps messages until `done`, to a generous deadline: a loaded runner is slow, never wrong.
    static bool Until(Func<bool> done, int ms = 15000)
    {
        var end = Environment.TickCount64 + ms;
        for (Application.DoEvents(); !done(); Application.DoEvents())
        {
            if (Environment.TickCount64 > end) return false;
            Thread.Sleep(5);
        }
        return true;
    }

    /// WinForms needs an STA thread. The body's failure comes back with its own stack (a bare `throw failure` would
    /// reset it to this line), after the machine's facts went to the test output.
    void Sta(Action body)
    {
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try
            {
                _env = Describe();
                output.WriteLine(_env);
                body();
            }
            catch (Exception e) { failure = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// An off-screen flyout on a pinned work area. Holding it open stops another window taking focus (the runner's own
    /// console, a test host) from hiding it halfway; hiding on losing focus is not what these tests are about.
    static DashboardForm NewForm(int? workAreaHeight = null) =>
        new() { WorkAreaHeight = workAreaHeight ?? RenderPins.WorkAreaHeight, Location = new Point(-10000, -10000), HoldOpen = 1 };

    // ---- The tests ----

    /// Smoke test: the dashboard lays out a realistic snapshot without throwing.
    /// Set DOCK_RENDER_OUT=<file.png> to also save what it drew.
    [Fact]
    public void DashboardRendersAccounts()
    {
        var now = DateTimeOffset.UtcNow;
        Window W(double p, double hours, string? name = null) => new(p, now.AddHours(hours), name);
        var snap = new Snapshot(1, 2,
        [
            new Account(1, "personal@example.com", false, "ok", new Usage(W(34, 2.2), W(58, 50), null, null)),
            new Account(2, "work@example.com", true, "ok", new Usage(W(92, 1.1), W(71, 30), [W(88, 70, "Opus")], null), Alias: "work"),
            new Account(3, "side@example.com", false, "token_expired", null,
                LastGoodUsage: new Usage(W(5, 4), W(12, 90), null, null), Disabled: true),
        ]);
        void RowsAre(DashboardForm form, int height, string what)
        {
            var heights = FindRows(form).Select(r => r.Height).ToList();
            True(heights.Count == 3 && heights.All(h => h == height), $"{what}: row heights {Show(heights)}, expected three of {height}");
        }
        Sta(() =>
        {
            using var form = NewForm();
            form.Render(snap, null);
            const string summary = "2 of 3 accounts have room · next reset in 1h"; // #3 is excluded; the soonest 5-hour reset is #2's
            form.SetStatus("12:00");
            True(form.StatusText.StartsWith(summary), $"a refresh time is not news: the header is the summary, got \"{form.StatusText}\"");
            form.SetStatus(DashboardForm.Updating);
            True(form.StatusText.StartsWith(summary), $"updating lives in the refresh button's tip, got \"{form.StatusText}\"");
            form.SetStatus(DashboardForm.Offline);
            True(form.StatusText.StartsWith("offline · " + summary), $"offline shows in the header, before the summary; got \"{form.StatusText}\"");
            True(form.BestEnabled, "personal (58%) has more room than work (92%): Use best is on");
            form.SetStatus("12:00");
            form.Location = new Point(-10000, -10000); // off-screen: never steals the user's desktop
            form.Show();
            True(Until(() => form.Visible && IsWindowVisible(form.Handle)), "the flyout never showed");
            using var bmp = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
            InRange(form.Height, Ui.S(200), Ui.S(360), "three slim rows, not cards: flyout height");
            output.WriteLine($"measured: three rows {form.Height} (allowed {Ui.S(200)}..{Ui.S(360)})");
            RowsAre(form, Ui.S(52), "the slim row");
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_OUT") is { Length: > 0 } outPath) bmp.Save(outPath);
            Eq(["ACCOUNTS"], SectionLabels(form), "one section: the accounts");

            // A refresh while the flyout is hidden must leave it hidden: WM_SETREDRAW TRUE sets WS_VISIBLE, which put a blank,
            // never-activated (so never auto-hidden) flyout on the desktop.
            form.Hide();
            form.Render(snap with { Accounts = [.. snap.Accounts.Skip(1)] }, null); // something changed: a rebuild
            Application.DoEvents();
            True(!IsWindowVisible(form.Handle), "a refresh while hidden made the flyout visible");
            form.Show();
            form.Render(snap, null);
            Application.DoEvents();

            // Expanded row (accordion) must also lay out.
            var row = FindRows(form).First();
            var collapsed = row.Height; int expanded;
            row.SetExpanded(true, animate: false);
            Application.DoEvents();
            expanded = row.Height;
            True(expanded > Ui.S(100), $"an expanded row is taller than {Ui.S(100)}: collapsed {collapsed}, expanded {expanded}");
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_EXPANDED_OUT") is { Length: > 0 } exOut)
            {
                using var eb = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(eb, new Rectangle(0, 0, form.Width, form.Height));
                eb.Save(exOut);
            }

            // Settings open inside the flyout, widened to fit, and close back to the accounts.
            row.SetExpanded(false, animate: false);
            var narrow = form.Width;
            var settings = new SettingsPanel();
            form.ShowSettings(settings);
            Application.DoEvents();
            True(form.SettingsOpen && form.Width >= settings.Width && form.Height > Ui.S(200),
                $"settings fill the flyout: open={form.SettingsOpen}, flyout {form.Width}x{form.Height}, panel width {settings.Width}, needs height > {Ui.S(200)}");
            string[] sections = ["SWITCHING", "ACCOUNTS & SESSIONS", "NOTIFICATIONS", "BROWSER", "STARTUP"];
            Eq(sections.ToList(), All(settings).OfType<Label>().Select(l => l.Text).Where(sections.Contains).ToList(), "the settings' section names");
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_SETTINGS_OUT") is { Length: > 0 } sOut)
            {
                using var sb = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(sb, new Rectangle(0, 0, form.Width, form.Height));
                sb.Save(sOut);
            }
            // Search keeps the rows whose name, hint or section match every word.
            settings.Search.Text = "switching delay";
            Eq([SettingsPanel.Names.SwitchDelay], settings.VisibleRows.ToList(), "search \"switching delay\" (section word and name)");
            settings.Search.Text = "codex";
            Eq([SettingsPanel.Names.ProviderOrder, SettingsPanel.Names.CodexLive], settings.VisibleRows.ToList(), "search \"codex\" (name or hint)");
            settings.Search.Text = "quota";
            Eq(new List<string>(), settings.VisibleRows.ToList(), "search \"quota\" (no longer a setting's word)");
            settings.Search.Text = "limit alerts";
            Eq([SettingsPanel.Names.QuotaNotify], settings.VisibleRows.ToList(), "search \"limit alerts\"");
            settings.Search.Text = "browser";
            Eq([SettingsPanel.Names.BrowserFollows, SettingsPanel.Names.Browser, SettingsPanel.Names.CloseOldWindows], settings.VisibleRows.ToList(), "search \"browser\"");
            settings.Search.Text = "sessions";
            Eq([SettingsPanel.Names.CodexLive, SettingsPanel.Names.AutoPrime, SettingsPanel.Names.ReconnectRc, SettingsPanel.Names.AutoProject,
                SettingsPanel.Names.TerminalFolder], settings.VisibleRows.ToList(), "search \"sessions\"");
            settings.Search.Text = "";
            Eq([SettingsPanel.Names.AutoSwitch, SettingsPanel.Names.ProviderOrder, SettingsPanel.Names.SwitchDelay, SettingsPanel.Names.CodexLive,
                SettingsPanel.Names.AutoPrime, SettingsPanel.Names.ReconnectRc, SettingsPanel.Names.AutoProject, SettingsPanel.Names.TerminalFolder,
                SettingsPanel.Names.QuotaNotify,
                SettingsPanel.Names.BrowserFollows, SettingsPanel.Names.Browser, SettingsPanel.Names.CloseOldWindows,
                SettingsPanel.Names.Startup], settings.VisibleRows.ToList(), "all settings rows, in order");
            True(!settings.VisibleRows.Contains("Move running workflows"), "unsafe workflow migration is not offered");
            form.CloseSettings();
            True(!form.SettingsOpen, "closing settings leaves them open");
            True(form.Visible, "closing settings keeps the flyout open, but it is hidden");
            Eq(narrow, form.Width, "closing settings gives the flyout its width back");

            // The notice that replaces Windows' balloon: drawn off-screen, never shown here.
            using var toast = new Toast("All accounts near their limits", "work@example.com · 5-hour at 92%. Earliest reset in 1h 6m, on personal@example.com.", Palette.Current.Live, null);
            True(toast.Width > Ui.S(300) && toast.Height > Ui.S(50) && toast.Height < Ui.S(160), $"toast is {toast.Width}x{toast.Height}, expected width > {Ui.S(300)} and height in ({Ui.S(50)}, {Ui.S(160)})");
            output.WriteLine($"measured: toast {toast.Width}x{toast.Height}, expanded row {expanded}");
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_TOAST_OUT") is { Length: > 0 } tOut)
            {
                using var tb = new Bitmap(toast.Width, toast.Height);
                toast.DrawToBitmap(tb, new Rectangle(0, 0, toast.Width, toast.Height));
                toast.ActionButton!.DrawToBitmap(tb, toast.ActionButton.Bounds); // a never-shown card prints no child window
                tb.Save(tOut);
            }
        });
    }

    /// The flyout never grows past 80% of the screen's work area: on a short display it stops there and its list scrolls.
    /// This is what the other tests pin out of the way, so a small CI screen cannot hide it.
    [Fact]
    public void FlyoutStopsAtEightyPercentOfTheWorkArea()
    {
        var snap = new Snapshot(1, 1, [.. Enumerable.Range(1, 6).Select(n => new Account(n, $"a{n}@example.com", n == 1, "ok", null))]);
        Sta(() =>
        {
            using var tall = NewForm(1080);
            tall.Render(snap, null);
            using var short_ = NewForm(300);
            short_.Render(snap, null);
            Eq(240, short_.Height, "a 300 px work area caps the flyout at 80%");
            True(tall.Height > short_.Height, $"a tall work area lets the flyout grow: tall {tall.Height}, short {short_.Height}");
        });
    }

    /// Opening one row while another is open animates both at once: the flyout must grow or shrink in one direction with
    /// its bottom edge still, not bounce (a timer per row resized it down for the closing row, then up for the opening one).
    [Fact]
    public void SwitchingTheOpenRowDoesNotBounceTheFlyout()
    {
        var snap = new Snapshot(1, 1,
        [
            new Account(1, "a@example.com", true, "ok", null),
            new Account(2, "b@example.com", false, "ok", null),
        ]);
        Sta(() =>
        {
            using var form = NewForm();
            form.Render(snap, null);
            form.Show();
            True(Until(() => form.Visible && IsWindowVisible(form.Handle)), "the flyout never showed");
            var rows = FindRows(form).ToList();
            form.ToggleRow(rows[0]);
            // While a row animates on the overlay, the window itself waits off-screen: positions count once it lands.
            True(Until(() => !rows[0].Animating && !form.IsMorphing), "the first row never finished opening");
            var bottom = form.Bottom;
            var heights = new List<int> { form.Height };
            form.SizeChanged += (_, _) => heights.Add(form.Height);
            form.ToggleRow(rows[1]);
            True(Until(() => !rows[0].Animating && !rows[1].Animating && !form.IsMorphing), "the rows never finished animating");
            var steps = heights.Zip(heights.Skip(1), (a, b) => Math.Sign(b - a)).Where(d => d != 0).Distinct().Count();
            True(steps <= 1, $"the flyout bounced: heights {Show(heights)}");
            Eq(bottom, form.Bottom, "the bottom edge stays put");
        });
    }

    /// While a row animates, the list's client area must stay the same width. A row grew inside a list that had not grown
    /// yet, so the list overflowed for a frame: its vertical scrollbar flashed on, the rows no longer fit across, and the
    /// horizontal one came with it, so the rows jittered sideways every frame.
    [Fact]
    public void AnimatingARowFlashesNoScrollbar()
    {
        var snap = new Snapshot(1, 1,
        [
            new Account(1, "a@example.com", true, "ok", null),
            new Account(2, "b@example.com", false, "ok", null),
        ]);
        Sta(() =>
        {
            using var form = NewForm();
            form.Render(snap, null);
            form.Show();
            True(Until(() => form.Visible && IsWindowVisible(form.Handle)), "the flyout never showed");
            var rows = FindRows(form).ToList();
            var list = rows[0].Parent!;
            var widths = new List<int> { list.ClientSize.Width };
            list.ClientSizeChanged += (_, _) => widths.Add(list.ClientSize.Width);
            form.ToggleRow(rows[0]);
            True(Until(() => !rows[0].Animating), "the first row never finished opening");
            form.ToggleRow(rows[1]);
            True(Until(() => !rows[0].Animating && !rows[1].Animating), "the rows never finished animating");
            True(widths.Distinct().Count() == 1, $"the list's width jittered: {Show(widths)}");
        });
    }

    /// A row lists its account's project folders in the expanded view when they fit on a line,
    /// and always in its context menu (open a pinned terminal there, or remove the assignment).
    [Fact]
    public void RowShowsProjectFoldersAndOffersThemInItsMenu()
    {
        var snap = new Snapshot(1, 1,
        [
            new Account(1, "a@example.com", true, "ok", null),
            new Account(2, "b@example.com", false, "ok", null),
        ]);
        var long1 = @"c:\work\" + new string('x', 40);
        var maps = new List<ProjectMapping> { new(@"c:\work\client", "a@example.com", ""), new(@"c:\work\app", "a@example.com", "") };
        var wide = new List<ProjectMapping> { new(long1, "b@example.com", ""), new(long1 + "2", "b@example.com", "") };
        Sta(() =>
        {
            using var form = NewForm();
            var actions = new List<string>();
            form.AccountAction += (_, act) => actions.Add(act);
            form.Render(snap, null, [.. maps, .. wide]);
            form.Show();
            True(Until(() => form.Visible && IsWindowVisible(form.Handle)), "the flyout never showed");
            var rows = FindRows(form).ToList();
            True(rows.Count == 2, $"two rows expected, got {rows.Count}");
            foreach (var r in rows) r.SetExpanded(true, animate: false);
            var plain = new AccountRow(snap.Accounts[1], DateTimeOffset.Now);
            plain.SetExpanded(true, animate: false);
            Eq(plain.Height + Ui.S(22), rows[0].Height, "\"Projects · client, app\" fits: one more line than a plain row");
            Eq(plain.Height, rows[1].Height, "two 40-character folders don't fit: menu only");

            var menu = rows[0].ShowMenu(Point.Empty);
            var projects = menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Projects");
            True(menu.Items.Cast<ToolStripItem>().Any(i => i.Text == "Assign project folder…"), $"the menu offers to assign a folder; it has {Show(menu.Items.Cast<ToolStripItem>().Select(i => i.Text))}");
            Eq(["client", "app"], projects.DropDownItems.Cast<ToolStripItem>().Select(i => i.Text).ToList(), "the project folders in the menu");
            var client = projects.DropDownItems.OfType<ToolStripMenuItem>().First(i => i.Text == "client");
            Eq(@"c:\work\client", client.ToolTipText, "a folder's tip is its full path");
            Eq(["Open terminal", "Remove"], client.DropDownItems.Cast<ToolStripItem>().Select(i => i.Text).ToList(), "a folder's actions");
            client.DropDownItems.Cast<ToolStripItem>().First(i => i.Text == "Remove").PerformClick();
            True(Until(() => actions.Count > 0), "Remove never reached the dashboard's handler");
            Eq([@"project-remove:c:\work\client"], actions, "the dashboard's actions");

            var wideMenu = rows[1].ShowMenu(Point.Empty);
            Eq(2, wideMenu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Projects").DropDownItems.Count, "the wide folders are in the menu");
            wideMenu.Close();
            if (!menu.IsDisposed) menu.Close();
            Application.DoEvents();
            plain.Dispose();
        });
    }

    /// The Sessions section under the accounts: stopped windows first with their Continue button, past five collapsed into
    /// "+N more"; a weekly pace line on the rows that have one; the keyboard ring; a toast's action button.
    /// Set DOCK_RENDER_SESSIONS_OUT=<file.png> to also save what it drew.
    [Fact]
    public void SessionsPaceKeyboardAndToastAction()
    {
        var now = DateTimeOffset.UtcNow;
        Window W(double p, double hours) => new(p, now.AddHours(hours));
        var snap = new Snapshot(1, 2,
        [
            new Account(1, "personal@example.com", false, "ok", new Usage(W(34, 2.2), new Window(40, now.AddDays(3), WillLastToReset: true, AheadOfPace: false), null, null)),
            new Account(2, "work@example.com", true, "ok", new Usage(W(99, 0.8),
                new Window(81, now.AddDays(2), AheadOfPace: true, WillLastToReset: false, ProjectedExhaustionAt: now.AddHours(20)), null, null), Alias: "work"),
        ]);
        LiveSession S(string id, string cwd, string status, double ageH, int account) =>
            new(100 + id.Length, id, cwd, @"C:\cfg", account, status, now.UtcDateTime.AddHours(-ageH));
        var stopped = new StoppedSession(1, "stop", @"C:\code\api", @"C:\cfg", 2, "t.jsonl", Status: "idle", Limit: new Limit("five_hour", now.AddMinutes(48), now.AddMinutes(-1)), OwnRefused: true);
        var sessions = new List<LiveSession>
        {
            S("a", @"C:\code\web", "busy", 0.5, 2), S("bb", @"C:\code\docs", "idle", 2, 1), S("ccc", @"C:\code\infra", "busy", 3, 2),
            S("dddd", @"C:\code\cli", "waiting", 4, 1), S("eeeee", @"C:\code\site", "busy", 5, 2), S("ffffff", @"C:\code\old", "idle", 30, 1),
            new(1, "stop", @"C:\code\api", @"C:\cfg", 2, "idle", now.UtcDateTime.AddHours(-1)) { Stop = stopped, ContinueOn = 1 },
        };
        Sta(() =>
        {
            using var form = NewForm();
            var switched = new List<int>();
            LiveSession? continued = null;
            form.SwitchRequested += a => switched.Add(a.Number);
            form.ContinueRequested += s => continued = s;
            form.Render(snap, null, null, sessions, 95);
            form.Show();
            True(Until(() => form.Visible && IsWindowVisible(form.Handle)), "the flyout never showed");
            Eq(["ACCOUNTS", "SESSIONS"], SectionLabels(form), "accounts, then sessions");
            var rows = All(form).OfType<SessionRow>().ToList();
            Eq(Sessions.Shown, rows.Count, "five session rows before the rest collapse");
            Eq("stop", rows[0].Session.SessionId, "the stopped window comes first");
            Eq("Continue on personal", rows[0].ContinueButton?.Text, "the stopped row's primary action");
            True(rows.Skip(1).All(r => r.ContinueButton == null), "only a stop at a limit offers Continue");
            var more = All(form).OfType<Label>().Single(l => l.Tag as string == "more");
            Eq("+2 more", more.Text, "the collapsed rest");
            rows[0].ContinueButton!.PerformClick();
            Eq("stop", continued?.SessionId, "Continue reaches the dashboard's handler");
            Eq([Ui.S(64), Ui.S(64)], FindRows(form).Select(r => r.Height).ToList(), "both accounts have a pace line");
            True(form.BestEnabled, "personal has more room than work");
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_SESSIONS_OUT") is { Length: > 0 } outPath)
            {
                using var bmp = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                bmp.Save(outPath);
            }
            InvokeClick(more);
            Eq(sessions.Count, All(form).OfType<SessionRow>().Count(), "+N more shows every session");
            form.Render(snap, null, null, [], 95);
            Eq(["ACCOUNTS"], SectionLabels(form), "no live window: no Sessions section");

            // Keyboard: Down rings the first (active) row, Down again the next; Enter switches to it; Up stops at the top.
            True(form.HandleKey(Keys.Down) && form.RingEmail == "work@example.com", $"Down rings the first row, got {Show(form.RingEmail)}");
            True(form.HandleKey(Keys.Enter) && switched.Count == 0, "Enter on the active account switches nothing");
            form.HandleKey(Keys.Down);
            Eq("personal@example.com", form.RingEmail, "Down moves the ring");
            form.HandleKey(Keys.Down);
            Eq("personal@example.com", form.RingEmail, "the ring stays on the last row");
            form.HandleKey(Keys.Enter);
            Eq([1], switched, "Enter switches to the ringed account");
            form.Render(snap with { Accounts = [.. snap.Accounts] }, "x", null, null, 95); // a rebuild keeps the ring
            Eq("personal@example.com", form.RingEmail, "a rebuild keeps the ring");
            form.HandleKey(Keys.Up); form.HandleKey(Keys.Up);
            Eq("work@example.com", form.RingEmail, "Up stops at the top");
            True(form.HandleKey(Keys.Escape) && !form.Visible, "Esc hides the flyout");

            // A toast's one action: themed primary button, it runs and dismisses.
            var ran = false;
            using var plain = new Toast("work stopped at work's limit", "Continue it on personal.", Palette.Warn, null);
            using var toast = new Toast("work stopped at work's limit", "Continue it on personal.", Palette.Warn, null, ("Continue on personal", () => ran = true));
            True(toast.ActionButton is { Style: PillStyle.Primary } b && b.Text == "Continue on personal", "the toast has its action button");
            True(toast.Height > plain.Height, $"the action adds a row: {toast.Height} vs {plain.Height}");
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_TOAST_ACTION_OUT") is { Length: > 0 } tOut)
            {
                using var tb = new Bitmap(toast.Width, toast.Height);
                toast.DrawToBitmap(tb, new Rectangle(0, 0, toast.Width, toast.Height));
                toast.ActionButton!.DrawToBitmap(tb, toast.ActionButton.Bounds); // a never-shown card prints no child window
                tb.Save(tOut);
            }
            toast.ActionButton!.PerformClick();
            True(ran, "clicking the action runs it");
        });
    }

    /// The README's flyout: a section per CLI, each with its own meters, and a carry-on toast. Synthetic accounts only.
    /// Set DOCK_RENDER_README_OUT=<flyout.png> and DOCK_RENDER_README_TOAST_OUT=<toast.png> to save what it drew.
    [Fact]
    public void FlyoutListsEveryCliInItsOwnSection()
    {
        var now = DateTimeOffset.UtcNow;
        Window W(double p, double hours) => new(p, now.AddHours(hours));
        Usage U(double five, double week, double days, bool ahead = false) =>
            new(W(five, 2.5), new Window(week, now.AddDays(days), AheadOfPace: ahead, WillLastToReset: !ahead), null, null);
        Account A(string provider, int n, string email, bool active, Usage u, string? alias = null, string? plan = null) =>
            new(n, email, active, "ok", u, Alias: alias, Plan: plan) { Provider = provider };
        var claude = new Snapshot(1, 2,
        [
            A("claude", 1, "personal@example.com", false, U(100, 62, 3, ahead: true)),
            A("claude", 2, "work@example.com", true, U(100, 97, 1.2, ahead: true), alias: "work"),
        ]);
        var others = new List<(string, Snapshot?, string?)>
        {
            ("codex", new Snapshot(1, 1, [A("codex", 1, "dev@example.com", true, U(18, 31, 4), plan: "plus")]), null),
            ("grok", new Snapshot(1, 1, [A("grok", 1, "me@example.com", true, U(7, 12, 5))]), null),
            ("agy", new Snapshot(1, 1, [A("agy", 1, "me@example.com", true, U(40, 22, 6))]), null),
        };
        Sta(() =>
        {
            using var form = NewForm();
            form.Others = others;
            form.Render(claude, null, null, null, 95);
            form.Show();
            True(Until(() => form.Visible && IsWindowVisible(form.Handle)), "the flyout never showed");
            Eq(["CLAUDE", "CODEX", "GROK", "ANTIGRAVITY"], SectionLabels(form), "a section per CLI, Claude first");
            Eq(5, FindRows(form).Count(), "every account gets a row");
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_README_OUT") is { Length: > 0 } outPath)
            {
                using var bmp = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
                bmp.Save(outPath);
            }
            using var toast = new Toast("Continued in another CLI", "api continues in Codex, with the whole Claude conversation.", Palette.Current.Live, null);
            if (Environment.GetEnvironmentVariable("DOCK_RENDER_README_TOAST_OUT") is { Length: > 0 } tOut)
            {
                using var tb = new Bitmap(toast.Width, toast.Height);
                toast.DrawToBitmap(tb, new Rectangle(0, 0, toast.Width, toast.Height));
                tb.Save(tOut);
            }
        });
    }

    static void InvokeClick(Control c) => typeof(Control).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(c, [EventArgs.Empty]);

    /// Regression: a refresh re-renders (disposing every row) while a row's menu is open.
    /// Clicking an item then closed the menu through the disposed row, which threw before the click ran.
    [Fact]
    public void MenuOfDisposedRowStillClicksAndIsDisposed()
    {
        var snap = new Snapshot(1, 1,
        [
            new Account(1, "a@example.com", true, "ok", null),
            new Account(2, "b@example.com", false, "ok", null),
        ]);
        Sta(() =>
        {
            using var form = NewForm();
            Account? opened = null;
            form.TerminalRequested += a => opened = a;
            form.Render(snap, null);
            form.Show();
            True(Until(() => form.Visible && IsWindowVisible(form.Handle)), "the flyout never showed");
            var rows = FindRows(form).ToList();
            var menu = rows[0].ShowMenu(Point.Empty);
            form.Render(snap, null);
            True(rows.All(r => !r.IsDisposed), "nothing shown changed: the same rows, no rebuild to flicker");
            form.Render(new Snapshot(1, 1, [snap.Accounts[0], snap.Accounts[1] with { Disabled = true }]), null);
            True(rows.All(r => r.IsDisposed), "a changed account rebuilds every row");

            menu.Items.Cast<ToolStripItem>().First(i => i.Text == "Open terminal").PerformClick();
            True(Until(() => opened != null), "Open terminal never reached the dashboard's handler");
            Eq(1, opened?.Number, "still reaches the dashboard's handler");
            True(Until(() => menu.IsDisposed), "the menu of a disposed row was not disposed");
        });
    }

    [Fact]
    public void EnrollingPutsBackTheLoginThatWasLive()
    {
        Eq(1, TrayApp.LoginToRestore(1, 2), "the login moved to the new account: switch back");
        Eq(1, TrayApp.LoginToRestore(1, null), "no live login after enrolling: switch back");
        Eq<int?>(null, TrayApp.LoginToRestore(1, 1), "the login did not move");
        Eq<int?>(null, TrayApp.LoginToRestore(null, 2), "nothing was live before");
    }

    /// Regression: clicking an item in the add-account menu used to dispose the ContextMenuStrip synchronously inside Closed,
    /// causing ObjectDisposedException inside ToolStripDropDown.SetVisibleCore.
    [Fact]
    public void AddAccountMenuClickClosesAndDisposesWithoutThrowing()
    {
        Sta(() =>
        {
            var claudeClicked = 0;
            var otherClicked = new List<string>();
            var menu = TrayApp.BuildAddAccountMenu(["codex", "grok"], () => claudeClicked++, otherClicked.Add);
            Exception? threadError = null;
            void OnError(object? _, ThreadExceptionEventArgs e) => threadError = e.Exception;
            Application.ThreadException += OnError;
            try
            {
                menu.Show(new Point(-32000, -32000));
                True(Until(() => menu.Visible && IsWindowVisible(menu.Handle)), "the add-account menu never showed");
                var item = menu.Items[0];
                var pt = new Point(item.Bounds.Left + item.Bounds.Width / 2, item.Bounds.Top + item.Bounds.Height / 2);
                var lParam = (nint)((pt.Y << 16) | (pt.X & 0xFFFF));
                const uint WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
                SendMessage(menu.Handle, WM_LBUTTONDOWN, 1, lParam);
                SendMessage(menu.Handle, WM_LBUTTONUP, IntPtr.Zero, lParam);
                True(threadError == null, $"clicking the add-account menu threw: {threadError}");
                Eq(1, claudeClicked, "Claude Code account handler should run");
                Assert.Empty(otherClicked);
                True(Until(() => menu.IsDisposed), "the add-account menu was not disposed after closing");
            }
            finally
            {
                Application.ThreadException -= OnError;
                if (!menu.IsDisposed) menu.Dispose();
            }
        });
    }
}

public class StatsSyncTests
{
    [Fact]
    public async Task RunsOnceThenRestsHalfAnHourAndLogsAFailure()
    {
        using var dir = new TempDir();
        var calls = Path.Combine(dir.Path, "calls.txt");
        var ok = Path.Combine(dir.Path, "ok.cmd");
        File.WriteAllText(ok, $"@echo %*>>\"{calls}\"\r\n@echo {{\"status\":\"current\"}}\r\n");
        var errors = new List<Exception>();
        var engine = new Engine(ok);
        engine.StatsSyncTick(errors.Add);
        var first = engine.StatsSync;
        engine.StatsSyncTick(errors.Add); // still running
        Assert.Same(first, engine.StatsSync);
        await first!;
        engine.StatsSyncTick(errors.Add); // done, but within the half hour
        Assert.Same(first, engine.StatsSync);
        Assert.Equal("stats-sync --json", File.ReadAllText(calls).Trim());
        Assert.Empty(errors);

        var fail = Path.Combine(dir.Path, "fail.cmd");
        File.WriteAllText(fail, "@echo {\"status\":\"error\",\"reason\":\"ledger unreadable\"}\r\n@exit /b 1\r\n");
        var broken = new Engine(fail);
        broken.StatsSyncTick(errors.Add);
        await broken.StatsSync!;
        Assert.Contains("ledger unreadable", Assert.Single(errors).Message);
    }
}
