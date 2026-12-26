using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

/// Auto-switch for Codex, Grok and Antigravity, and the step from a CLI whose accounts are all out to the next with room.
public class ProviderSwitchTests
{
    // Codex's shared background server keeps the login it started with, and CODEX_API_KEY outranks the ChatGPT login:
    // a Codex window Shiftbar opens must avoid both, or it shows the account from before the swap.
    [Fact]
    public void Codex_windows_skip_the_shared_server_and_the_api_key()
    {
        Assert.Equal(["--no-daemon"], ProviderCli.Prefix("codex"));
        Assert.Equal("", ProviderCli.Env("codex")!["CODEX_API_KEY"]);
        foreach (var other in new[] { "grok", "agy" })
        {
            Assert.Empty(ProviderCli.Prefix(other));
            Assert.Null(ProviderCli.Env(other));
        }
    }

    static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    static Account A(int n, double? pct, bool active = false, string provider = "codex", string status = "ok", bool disabled = false, double? monthly = null, double resetHours = 2) =>
        new(n, $"u{n}@example.com", active, pct == null && status == "ok" ? "unavailable" : status,
            pct is { } p ? new Usage(new Window(p, Now.AddHours(resetHours)), null, monthly is { } m ? [new Window(m, Now.AddDays(9), "Monthly limit")] : null, null) : null,
            Disabled: disabled) { Provider = provider };

    static Snapshot S(params Account[] accounts) => new(1, accounts.FirstOrDefault(a => a.Active)?.Number, [.. accounts]);

    [Fact]
    public void TheOrderKeepsKnownClisOnceAndFallsBackToTheDefault()
    {
        Assert.Equal(["claude", "codex", "grok", "agy"], ProviderSwitch.Order(null));
        Assert.Equal(["claude", "codex", "grok", "agy"], ProviderSwitch.Order("  nonsense "));
        Assert.Equal(["grok", "agy", "codex", "claude"], ProviderSwitch.Order("Grok → Antigravity, codex; CLAUDE grok"));
        Assert.Equal(["claude", "codex"], ProviderSwitch.Order("claude, codex")); // the others are left out of it
        Assert.Equal("grok, agy", ProviderSwitch.Text(ProviderSwitch.Order("grok > gemini")));
        Assert.Equal(ProviderSwitch.DefaultOrder, new DockSettings().ProviderOrder);
    }

    [Fact]
    public void ALoginWithRoomOrNoReadingIsLeftAlone()
    {
        Assert.Equal(ProviderState.Room, ProviderSwitch.Check(S(A(1, 94, active: true), A(2, 0)), 95, 10));
        Assert.Equal(ProviderState.Room, ProviderSwitch.Check(S(A(1, null, active: true), A(2, 0)), 95, 10)); // unknown is never "out"
        Assert.Equal(ProviderState.Room, ProviderSwitch.Check(S(A(1, 99), A(2, 0)), 95, 10)); // no active login listed
    }

    [Fact]
    public void AtTheLineTheEngineIsAskedOnlyWhenAnotherAccountHasRoom()
    {
        Assert.Equal(ProviderState.Ask, ProviderSwitch.Check(S(A(1, 96, active: true), A(2, 84)), 95, 10));
        Assert.Equal(ProviderState.Out, ProviderSwitch.Check(S(A(1, 96, active: true), A(2, 86)), 95, 10)); // within the hysteresis: it would only come back
        Assert.Equal(ProviderState.Out, ProviderSwitch.Check(S(A(1, 96, active: true)), 95, 10));
        Assert.Equal(ProviderState.Out, ProviderSwitch.Check(S(A(1, 96, active: true), A(2, 0, disabled: true), A(3, null, status: "token_expired")), 95, 10));
    }

    [Fact]
    public void AnotherClisOwnWindowsAllBind()
    {
        Assert.Equal(ProviderState.Ask, ProviderSwitch.Check(S(A(1, 5, active: true, provider: "grok", monthly: 99), A(2, 5, provider: "grok", monthly: 10)), 95, 10));
        Assert.False(ProviderSwitch.HasRoom(A(1, 5, provider: "grok", monthly: 99), 95));
        Assert.True(ProviderSwitch.HasRoom(A(1, 5, provider: "claude", monthly: 99), 95)); // Claude's scoped windows count only as its engine's settings say
    }

    [Fact]
    public void WorkCarriesOnInTheNextCliWithRoomWrappingRound()
    {
        string[] order = ["claude", "codex", "grok", "agy"];
        Assert.Equal("agy", ProviderSwitch.Fallback("grok", order, p => p is "agy" or "claude"));
        Assert.Equal("claude", ProviderSwitch.Fallback("grok", order, p => p is "claude" or "codex")); // past the end, from the start
        Assert.Equal("codex", ProviderSwitch.Fallback("claude", order, p => p != "claude"));
        Assert.Null(ProviderSwitch.Fallback("claude", order, p => p == "claude")); // never itself
        Assert.Null(ProviderSwitch.Fallback("grok", ["claude", "codex"], _ => true)); // left out of the order
        Assert.Null(ProviderSwitch.Fallback("claude", ["claude"], _ => true));
    }

    [Fact]
    public void ACliHasRoomWhenAnyOfItsAccountsDoes()
    {
        Assert.True(ProviderSwitch.HasRoom(S(A(1, 20, active: true)), 95));
        Assert.True(ProviderSwitch.HasRoom(S(A(1, 97, active: true), A(2, 0)), 95)); // a switch inside it first
        Assert.True(ProviderSwitch.HasRoom(S(A(1, 0)), 95));
        Assert.False(ProviderSwitch.HasRoom(S(A(1, 97, active: true), A(2, 99)), 95));
        Assert.False(ProviderSwitch.HasRoom(S(A(1, null, active: true, status: "token_expired")), 95));
        Assert.False(ProviderSwitch.HasRoom(S(A(1, 97, active: true), A(2, 0, disabled: true)), 95));
        Assert.False(ProviderSwitch.HasRoom((Snapshot?)null, 95));
    }

    [Fact]
    public void WorkRunsOnTheActiveLoginWithRoomElseTheRoomiestOther()
    {
        Assert.Equal(1, ProviderSwitch.RoomOn(S(A(1, 50, active: true), A(2, 0)), 95)?.Number); // no needless switch
        Assert.Equal(3, ProviderSwitch.RoomOn(S(A(1, 97, active: true), A(2, 60), A(3, 10)), 95)?.Number);
        Assert.Null(ProviderSwitch.RoomOn(S(A(1, 97, active: true), A(2, 96)), 95));
    }

    [Fact]
    public void ResumeArgumentsPerCli()
    {
        Assert.Equal(["resume", "s1", ProviderSwitch.ContinuePrompt], ProviderSwitch.ResumeArgs("codex", "s1"));
        Assert.Equal(["--resume", "s1", ProviderSwitch.ContinuePrompt], ProviderSwitch.ResumeArgs("grok", "s1"));
        Assert.Equal(["--conversation", "s1", "--prompt-interactive", ProviderSwitch.ContinuePrompt], ProviderSwitch.ResumeArgs("agy", "s1"));
        Assert.DoesNotContain('"', ProviderSwitch.ContinuePrompt); // one console argument
    }

    [Fact]
    public void OnlyStopsAfterTheTrayStartedAreActedOnByThemselves()
    {
        var started = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
        var grace = TimeSpan.FromMinutes(10);
        Assert.True(ProviderSwitch.Automatic(started.AddMinutes(1), started, grace));
        Assert.True(ProviderSwitch.Automatic(started.AddMinutes(-5), started, grace));
        Assert.False(ProviderSwitch.Automatic(started.AddHours(-2), started, grace)); // there at startup: offered, not replayed
    }

    [Fact]
    public void TheNextResetIsTheSoonestAccountsLastFullWindow()
    {
        var accounts = new List<Account> { A(1, 99, monthly: 99), A(2, 90, resetHours: 5), A(3, 10), A(4, 99, disabled: true, resetHours: 0.5) };
        Assert.Equal(Now.AddHours(5), ProviderSwitch.NextReset(accounts, 85, Now)); // #1 waits for its monthly window, #2 only five hours
        Assert.Null(ProviderSwitch.NextReset([A(3, 10)], 85, Now));
    }

    [Fact]
    public void TheEngineCallAndTheNewSessionsArguments()
    {
        Assert.Equal(["grok", "auto", "--json", "--threshold", "92.5", "--hysteresis", "10"], Engine.ProviderAutoArgs("grok", 92.5, 10));
        Assert.Equal(["agy", "auto", "--json", "--threshold", "95"], Engine.ProviderAutoArgs("agy", 95, null));
        var prompt = ProviderSwitch.Prompt(@"C:\Users\me\.claude-swap-backup\handoff\n.md");
        Assert.DoesNotContain('"', prompt);
        Assert.Equal([prompt], ProviderSwitch.CliArgs("codex", prompt));
        Assert.Equal([prompt], ProviderSwitch.CliArgs("grok", prompt));
        Assert.Equal(["--prompt-interactive", prompt], ProviderSwitch.CliArgs("agy", prompt));
        Assert.Equal("Grok: a@x.com switched out · b@x.com active", ProviderSwitch.Notice("grok", new(1, "a@x.com"), new(2, "b@x.com")));
    }

    [Fact]
    public void ATransplantedSessionResumesWithTheTargetsOwnCommandAndAnythingElseStartsFromNotes()
    {
        var t = Json.Parse<Transplant>("""
            {"schemaVersion":1,"mode":"transplant","source":"grok","target":"codex","sessionId":"01a2-x","messages":4,
             "path":"C:\\Users\\me\\.codex\\sessions\\r.jsonl","args":["resume","01a2-x","You were carried over to this CLI."]}
            """);
        Assert.True(t.Resumes);
        Assert.Equal(["resume", "01a2-x", "You were carried over to this CLI."], ProviderSwitch.CarryArgs("codex", t));
        Assert.Equal("w continues in Codex, with the whole Grok conversation.", ProviderSwitch.CarryNotice("w", "grok", "codex", t));

        var file = Json.Parse<Transplant>("""{"mode":"file","path":"C:\\n.md","source":"claude","target":"agy","sessionId":null,"args":[]}""");
        Assert.False(file.Resumes);
        Assert.Equal(["--prompt-interactive", ProviderSwitch.Prompt(@"C:\n.md")], ProviderSwitch.CarryArgs("agy", file));
        Assert.Equal("w continues in Antigravity, with the whole Claude conversation.", ProviderSwitch.CarryNotice("w", "claude", "agy", file));

        var notes = Json.Parse<Transplant>("""{"mode":"notes","path":"C:\\n.md","source":"codex","target":"claude","args":[],"fallback":"OSError: x"}""");
        Assert.False(notes.Resumes);
        Assert.Equal([ProviderSwitch.Prompt(@"C:\n.md")], ProviderSwitch.CarryArgs("claude", notes));
        Assert.Equal("w continues in Claude, from notes of the Codex session.", ProviderSwitch.CarryNotice("w", "codex", "claude", notes));
        Assert.Equal(["run", "3", "--", "--resume", "id", "go"], Launch.Run(3, false, ["--resume", "id", "go"]));
    }

    [Fact]
    public void TheEnginesEventLinesParseAsClaudes()
    {
        var events = Engine.ParseEvents("""
            {"event": "switch", "from": {"number": 1, "email": "a@x.com"}, "to": {"number": 2, "email": "b@x.com"}, "trigger": "threshold"}
            {"event": "all-exhausted", "from": {"number": 1, "email": "a@x.com"}, "earliestResetAt": "2026-12-01T10:00:00+00:00"}
            """);
        Assert.Equal(2, events[0].To!.Number);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), events[1].EarliestResetAt);
    }

    [Fact]
    public void QuotaAlertsNameTheCliAndKeepSameEmailLoginsApart()
    {
        var quota = new QuotaAlerts();
        Account Same(string provider, double pct) => A(1, pct, provider: provider) with { Email = "me@example.com" };
        Assert.Empty(quota.Observe([Same("claude", 10), Same("codex", 10)])); // the silent baseline, one per CLI
        var alerts = quota.Observe([Same("claude", 10), Same("codex", 100)]);
        Assert.Equal("Codex me@example.com · 5-hour limit reached", Assert.Single(alerts).Line);
    }

    [Fact]
    public void TheSwitchLineMeasuresEachClisLoginOnItsOwn()
    {
        var line = new SwitchLine();
        Account At(string provider, double pct, int minute) => A(1, pct, provider: provider) with { Email = "me@example.com", UsageFetchedAt = Now.AddMinutes(minute) };
        foreach (var m in new[] { 0, 5, 10 })
        {
            line.Observe([At("claude", 50, m)], Now.AddMinutes(m));
            line.Observe([At("grok", 40 + m, m)], Now.AddMinutes(m)); // 1 pt/min
        }
        Assert.Equal(SwitchLine.Ceiling, line.For(At("claude", 50, 10), null));
        Assert.Equal(90, line.For(At("grok", 50, 10), null), 1);
    }

    [Fact]
    public void AStopWithNoClaudeAccountLeftOffersTheOtherCli()
    {
        string? text = null;
        var t = new Thread(() =>
        {
            var stop = new StoppedSession(1, "stop", @"C:\code\api", @"C:\cfg", 2, "t.jsonl", Limit: new Limit("five_hour", Now.AddMinutes(48), Now.AddMinutes(-1)));
            var row = new Shiftbar.Fly.SessionRow(new(1, "stop", @"C:\code\api", @"C:\cfg", 2, "idle", Now.UtcDateTime) { Stop = stop, ContinueIn = "agy" }, null, null, Now);
            text = row.ContinueButton?.Text;
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        Assert.Equal("Continue in Antigravity", text);
    }

    [Fact]
    public void TheHeaderAndTooltipCountEveryClisAccounts()
    {
        var all = new List<Account> { A(1, 10, active: true, provider: "claude"), A(2, 99, provider: "codex", monthly: 99), A(3, 20, provider: "grok"), A(4, null, provider: "agy") };
        Assert.StartsWith("2 of 4 accounts have room · 1 unknown", Summary.HeaderAll(all, 95, Now));
        Assert.StartsWith("2 of 4 have room · 1 unknown", Summary.TooltipAll(all, false, 95));
        Assert.Equal("", Summary.HeaderAll(new List<Account>(), 95, Now));
        // A monthly window at the line holds a Grok account back until it resets; Claude's scoped windows do not count.
        Assert.Equal(Now.AddDays(9), Summary.NextReset([A(1, 5, provider: "grok", monthly: 99)], 95, Now));
    }

    [Theory]
    [InlineData("team", "Team")]
    [InlineData("plus", "Plus")]
    [InlineData("enterprise", "Enterprise")]
    [InlineData("business", "Business")]
    [InlineData("k12", "K12")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ThePlanReadsAsAShortLabel(string? plan, string? label) =>
        Assert.Equal(label, A(1, 1) with { Plan = plan } is var a ? a.PlanLabel : null);

    [Fact]
    public void AnAccountWhoseLimitsAreAllNamedShowsItsBusiestInTheTooltip()
    {
        var agy = new Account(1, "me@example.com", true, "ok",
            new Usage(null, null, [new Window(0, Now.AddHours(5), "Claude and GPT models · 5-hour"), new Window(36, Now.AddHours(4), "Gemini models · 5-hour")], null)) { Provider = "agy" };
        Assert.StartsWith("1 of 1 have room", Summary.TooltipAll([agy], false, 95));
        Assert.Contains("me 36%", Summary.TooltipAll([agy], false, 95));
    }

    static Account Agy(double gemini, double claude, bool active = true, int n = 1) => new Account(n, $"me{n}@example.com", active, "ok",
        new Usage(null, null, [new Window(gemini, Now.AddHours(4), "Gemini models · 5-hour"), new Window(gemini / 2, Now.AddDays(4), "Gemini models · weekly"),
            new Window(claude, Now.AddHours(5), "Claude and GPT models · 5-hour")], null)) { Provider = "agy" };

    static readonly List<(string, string)> Models = ProviderSwitch.ParseModels(
        "Fetching available models...\ngemini-4-neon-high\tGemini 4 Neon (High)\nclaude-opus-5-5-low\tClaude Opus 5.5 (Low)\r\nclaude-opus-5-5-medium\tClaude Opus 5.5 (Medium)\ngpt-oss-120b-medium\tGPT-OSS 120B (Medium)\n");

    [Fact]
    public void AnAntigravityLoginWithItsGeminiGroupOutStillTakesWorkOnClaudeModels()
    {
        var agy = Agy(gemini: 100, claude: 0);
        Assert.False(ProviderSwitch.HasRoom(agy, 85)); // not every window has room
        Assert.True(ProviderSwitch.CanTake(agy, 85));
        Assert.Equal(["Claude and GPT models"], ProviderSwitch.RoomGroups(agy, 85));
        var snap = new Snapshot(1, 1, [agy]);
        Assert.True(ProviderSwitch.HasRoom(snap, 85)); // so the work of a CLI that ran out can carry on here
        Assert.Same(agy, ProviderSwitch.RoomOn(snap, 85));
        Assert.Equal(ProviderState.Room, ProviderSwitch.Check(snap, 85, 10)); // not "out": its Claude models are free
        Assert.Equal("claude-opus-5-5-medium", ProviderSwitch.ModelFor(agy, 85, Models));
        Assert.Equal(["--model", "claude-opus-5-5-medium"], ProviderSwitch.ModelArgs(ProviderSwitch.ModelFor(agy, 85, Models)));
    }

    [Fact]
    public void AnAntigravityModelIsNamedOnlyWhenAGroupIsOutAndOneHasRoom()
    {
        Assert.Null(ProviderSwitch.ModelFor(Agy(30, 0), 85, Models)); // every window has room: its own default
        Assert.Equal("gemini-4-neon-high", ProviderSwitch.ModelFor(Agy(10, 100), 85, Models)); // Claude out: a Gemini model
        var spent = Agy(100, 100);
        Assert.False(ProviderSwitch.CanTake(spent, 85));
        Assert.Null(ProviderSwitch.ModelFor(spent, 85, Models));
        Assert.Equal(ProviderState.Out, ProviderSwitch.Check(new Snapshot(1, 1, [spent]), 85, 10));
        Assert.False(ProviderSwitch.CanTake(A(1, 100), 85)); // another CLI: one window out is out
        Assert.Equal(4, Models.Count); // the header line is skipped
    }

    [Fact]
    public void AnAntigravityAccountWithEveryWindowFreeIsPreferredToOneWithAGroupOut()
    {
        var half = Agy(100, 0, active: true, n: 1);
        var full = Agy(20, 0, active: false, n: 2);
        Assert.Equal(ProviderState.Ask, ProviderSwitch.Check(new Snapshot(1, 1, [half, full]), 85, 10)); // a switch gets Gemini back
    }

    [Fact]
    public void ASessionIsActedOnOncePerStopSpellAndAFastSecondStopIsTheActsOwnFailure()
    {
        var t0 = new DateTime(2026, 11, 29, 2, 5, 0, DateTimeKind.Utc);
        var spell = ProviderSwitch.Spell;
        Assert.Equal(ProviderSwitch.StopAct.Act, ProviderSwitch.Judge(null, t0, spell));
        Assert.Equal(ProviderSwitch.StopAct.Skip, ProviderSwitch.Judge(t0, t0.AddSeconds(-30), spell)); // the stop we already acted on
        Assert.Equal(ProviderSwitch.StopAct.Failed, ProviderSwitch.Judge(t0, t0.AddSeconds(3), spell)); // what we reopened stopped again at once
        Assert.Equal(ProviderSwitch.StopAct.Act, ProviderSwitch.Judge(t0, t0.AddHours(6), spell)); // a real new spell, after a reset
    }

    [Fact]
    public void TheLastActIsFoundWhateverSuffixTheOldKeysHad()
    {
        var a = new DateTime(2026, 11, 29, 2, 5, 14, DateTimeKind.Utc);
        var moves = new Dictionary<string, DateTime>
        {
            ["codex:s1#2026-11-29T02:04:34.2160000"] = a, // an older build keyed by the stop's time
            ["codex:s1"] = a.AddMinutes(1),
            ["codex:s10"] = a.AddHours(9), // another session whose id starts the same
            ["grok:s1"] = a.AddHours(9),
        };
        Assert.Equal(a.AddMinutes(1), ProviderSwitch.LastActed(moves, "codex", "s1"));
        Assert.Null(ProviderSwitch.LastActed(moves, "agy", "s1"));
    }

    [Fact]
    public void NoMoreThanThreeWindowsAnHourOpenByThemselves()
    {
        var now = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);
        Assert.True(ProviderSwitch.UnderBudget([now.AddMinutes(-10), now.AddMinutes(-20)], now));
        Assert.False(ProviderSwitch.UnderBudget([now.AddMinutes(-10), now.AddMinutes(-20), now.AddMinutes(-59)], now));
        Assert.True(ProviderSwitch.UnderBudget([now.AddMinutes(-10), now.AddMinutes(-20), now.AddMinutes(-61)], now)); // the old one has aged out
    }

    [Theory]
    [InlineData("Gemini models · 5-hour", "5h")]
    [InlineData("Claude and GPT models · weekly", "wk")]
    [InlineData("Monthly limit", "mo")]
    [InlineData("Something else", "")]
    public void ANamedWindowsMeterTag(string name, string tag) => Assert.Equal(tag, AccountFacts.KindOf(name));

    [Fact]
    public void AnAntigravityRowShowsAFiveHourAndAWeeklyMeterAsAClaudeOneDoes()
    {
        // The reported row: Gemini weekly 82 %, Gemini 5-hour 22 %, Claude and GPT both 0.
        var agy = new Account(1, "me@example.com", true, "ok", new Usage(null, null, [
            new Window(82, Now.AddDays(1), "Gemini Models · weekly"), new Window(22, Now.AddHours(5), "Gemini Models · 5-hour"),
            new Window(0, Now.AddDays(6), "Claude and GPT models · weekly"), new Window(0, Now.AddHours(5), "Claude and GPT models · 5-hour")], null)) { Provider = "agy" };
        Assert.Equal([("5h", (double?)22), ("wk", 82)], AccountFacts.MetersOf(agy));
        var claudeGroupBusier = agy with { Usage = agy.Usage! with { Scoped = [new Window(10, null, "Gemini Models · 5-hour"), new Window(60, null, "Claude and GPT models · 5-hour")] } };
        Assert.Equal([("5h", (double?)60)], AccountFacts.MetersOf(claudeGroupBusier)); // the busiest group's figure; no weekly window, no weekly meter
        var none = agy with { Usage = null };
        Assert.Equal([("5h", (double?)null), ("wk", null)], AccountFacts.MetersOf(none));
        // The expanded list shows the same two lines, 5-hour then weekly, each the busiest group's window with its reset.
        Assert.Equal(agy.Usage!.Scoped![1], AccountFacts.Busiest(agy.Usage.Scoped, "5h"));
        Assert.Equal(agy.Usage.Scoped[0], AccountFacts.Busiest(agy.Usage.Scoped, "wk"));
        Assert.Null(AccountFacts.Busiest(claudeGroupBusier.Usage!.Scoped!, "wk"));
    }

    [Fact]
    public void AModelsOwnLimitIsToldBeforeItStopsThatModel()
    {
        Account With(double pct, bool off = false) => new(1, "me@example.com", true, "ok",
            new Usage(new Window(10, Now.AddHours(2)), new Window(40, Now.AddDays(3)), [new Window(pct, Now.AddDays(3), "Opus")], null), Disabled: off);
        static IReadOnlyList<string> Says(Account a) => AccountFacts.Under(a, AccountFacts.Meters(a, Now));
        Assert.Equal(["week, resets in 3d · 5h 10%", "week, resets in 3d"], Says(With(79)));
        Assert.Equal(["Opus 88% · week, resets in 3d · 5h 10%", "Opus 88% · week, resets in 3d", "Opus 88%"], Says(With(88)));
        Assert.StartsWith("Opus used up", Says(With(100))[0]);
        Assert.Equal(["Opus 88%"], Says(With(88) with { Active = false }));
        Assert.Equal(["resets in 3d", "3d"], Says(With(79) with { Active = false }));
        Assert.Null(AccountFacts.Hidden(With(100, off: true)));
    }

    [Fact]
    public void AGroupsLongNameIsKeptShortInTheList() =>
        Assert.Equal("Claude & GPT · weekly", Shiftbar.Fly.AccountRow.Short("Claude and GPT models · weekly"));

    [Fact]
    public void AWindowDippingAPointOrTwoIsNotAFreshAlertEachWay()
    {
        var quota = new QuotaAlerts();
        List<QuotaAlert> At(double pct) => quota.Observe([A(1, pct, provider: "codex")]);
        Assert.Empty(At(50));
        Assert.Single(At(100)); // limit reached
        Assert.Empty(At(98)); // rolled back a little: still the same spell
        Assert.Empty(At(100)); // and up again: no second "limit reached"
        Assert.Single(At(10)); // really reset
        Assert.Single(At(Palette.WarnPct + 1)); // near
        Assert.Empty(At(Palette.WarnPct - 2)); // a dip under the line
        Assert.Empty(At(Palette.WarnPct + 1)); // back over it: not told again
    }
}
