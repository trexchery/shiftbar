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
        Assert.Equal("'a\u2019\u2019 b\u2018\u2018'", Engine.PsQuote("a\u2019 b\u2018")); // a curly quote ends a literal as well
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
        Assert.DoesNotContain("\"Agent", saved); // the retired keys all begin with it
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

public class OldEngineTests
{
    [Fact]
    public void The_python_engine_s_files_go_once_no_session_runs_on_them()
    {
        var engine = Directory.CreateTempSubdirectory("shiftbar-old-engine").FullName;
        var inside = Directory.CreateDirectory(Path.Combine(engine, "_internal", "lib")).FullName;
        File.WriteAllText(Path.Combine(engine, "cswap.exe"), "new");
        var library = Path.Combine(inside, "python.dll");
        File.WriteAllText(library, "x");
        using (File.Open(library, FileMode.Open, FileAccess.Read, FileShare.Read)) // a session still runs on it
            Engine.RemoveOldRuntime(engine);
        Assert.True(File.Exists(library));
        Engine.RemoveOldRuntime(engine);
        Engine.RemoveOldRuntime(engine); // gone already
        Assert.Equal([Path.Combine(engine, "cswap.exe")], Directory.GetFileSystemEntries(engine));
        Directory.Delete(engine, true);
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

/// The tray's own menus and the add-account flow (WinForms, outside the flyout).
public class TrayMenuTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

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

    [Fact]
    public void EnrollingPutsBackTheLoginThatWasLive()
    {
        Assert.Equal(1, TrayApp.LoginToRestore(1, 2)); // the login moved to the new account: switch back
        Assert.Equal(1, TrayApp.LoginToRestore(1, null)); // no live login after enrolling: switch back
        Assert.Null(TrayApp.LoginToRestore(1, 1)); // the login did not move
        Assert.Null(TrayApp.LoginToRestore(null, 2)); // nothing was live before
    }

    /// Regression: clicking an item in the add-account menu used to dispose the ContextMenuStrip synchronously inside Closed,
    /// causing ObjectDisposedException inside ToolStripDropDown.SetVisibleCore.
    [Fact]
    public void AddAccountMenuClickClosesAndDisposesWithoutThrowing()
    {
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try
            {
                var claudeClicked = 0;
                var otherClicked = new List<string>();
                var menu = TrayApp.BuildAddMenu(["codex", "grok"], () => claudeClicked++, otherClicked.Add, () => { });
                Exception? threadError = null;
                void OnError(object? _, ThreadExceptionEventArgs e) => threadError = e.Exception;
                Application.ThreadException += OnError;
                try
                {
                    menu.Opacity = 0; // Windows brings it onto a screen: seen by nobody
                    menu.Show(new Point(-32000, -32000));
                    Assert.True(Until(() => menu.Visible && IsWindowVisible(menu.Handle)), "the add-account menu never showed");
                    var item = menu.Items[0];
                    var pt = new Point(item.Bounds.Left + item.Bounds.Width / 2, item.Bounds.Top + item.Bounds.Height / 2);
                    var lParam = (nint)((pt.Y << 16) | (pt.X & 0xFFFF));
                    SendMessage(menu.Handle, 0x0201, 1, lParam);
                    SendMessage(menu.Handle, 0x0202, IntPtr.Zero, lParam);
                    Assert.Null(threadError);
                    Assert.Equal(1, claudeClicked);
                    Assert.Empty(otherClicked);
                    Assert.True(Until(() => menu.IsDisposed), "the add-account menu was not disposed after closing");
                }
                finally
                {
                    Application.ThreadException -= OnError;
                    if (!menu.IsDisposed) menu.Dispose();
                }
            }
            catch (Exception e) { failure = e; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
