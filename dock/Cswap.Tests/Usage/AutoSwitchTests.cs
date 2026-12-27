// tests/test_autoswitch.py: decisions, state, events, loop timing and the command line, against a stand-in
// switcher. All credentials are synthetic.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public sealed class AutoSwitchTests : IDisposable
{
    private const double Now = 1_800_000_000.0;
    private const double Hour = 3600;

    private readonly TestHome _home = new();
    public AutoSwitchTests() => _home.Clock.Now = Now;
    public void Dispose() => _home.Dispose();

    // ---- the stand-in and its builders ----------------------------------------------------------

    private static string Iso(double ts) => PyCompat.IsoFormatUtc(PyCompat.UtcFromUnix(ts));

    private static JsonObject Usage(double five = 0, double seven = 0, double? fiveReset = null, double? sevenReset = null,
        params (string Name, double Pct)[] scoped) => new()
    {
        ["five_hour"] = new JsonObject { ["pct"] = five, ["resets_at"] = Iso(fiveReset ?? Now + 3 * Hour) },
        ["seven_day"] = new JsonObject { ["pct"] = seven, ["resets_at"] = Iso(sevenReset ?? Now + 3 * 86400) },
        ["scoped"] = PyJson.Arr(scoped.Select(s => (JsonNode?)new JsonObject
            { ["name"] = s.Name, ["pct"] = s.Pct, ["resets_at"] = Iso(sevenReset ?? Now + 3 * 86400) })),
    };

    private static UsageEntry Entry(double five = 0, double seven = 0, double age = 1.0, double? fiveReset = null,
        double? sevenReset = null, double? nextPollAt = null, params (string, double)[] scoped) => new()
    {
        LastGood = Usage(five, seven, fiveReset, sevenReset, scoped), FetchedAt = Now - age, AgeS = age, NextPollAt = nextPollAt,
    };

    private static string Credentials(string num, double expiresIn = 8 * Hour) => PyJson.Dumps(new JsonObject
    {
        ["claudeAiOauth"] = new JsonObject
        {
            ["accessToken"] = $"at-{num}", ["refreshToken"] = $"rt-{num}", ["expiresAt"] = (long)((Now + expiresIn) * 1000),
        },
    });

    private class FakeSwitcher : IAutoSwitcher
    {
        public FakeSwitcher(string backupDir, params string[] slots)
        {
            Dir = backupDir;
            Slots = [.. slots.Length > 0 ? slots : ["1", "2"]];
            Emails = Slots.ToDictionary(n => n, n => $"acct{n}@example.com");
            Entries = Slots.ToDictionary(n => n, _ => Entry(10.0));
            Creds = Slots.ToDictionary(n => n, n => Credentials(n));
        }

        protected string Dir;
        public virtual string BackupDir => Dir;
        public List<string> Slots;
        public string? Active = "1";
        public bool LiveLogin = true;
        public Dictionary<string, string> Emails, Creds, Kinds = new();
        public Dictionary<string, JsonObject> Identities = new();
        public HashSet<string> Disabled = [];
        public Dictionary<string, UsageEntry> Entries;
        public Dictionary<string, RefreshOutcome> Grants = new();
        public Dictionary<string, List<long>> LivePids = new();
        public List<(HashSet<string>? Fetch, bool Scheduled)> Calls = [];
        public List<string> Switches = [];
        public (double Threshold, string[] Models) Inputs;
        public Action? OnSwitch;
        public Func<JsonObject>? SwitchReply;
        public Exception? CollectError;

        public void SetPollPolicyInputs(double threshold, IReadOnlyList<string>? models) => Inputs = (threshold, [.. models ?? []]);
        public bool FollowsLogins() => false;
        public JsonObject FollowLogins() => new() { ["status"] = "alone" };
        public string? CurrentAccountNumber() => Active;
        public bool HasLiveLogin() => LiveLogin;
        public List<string> SwitchableAccountNumbers() => [.. Slots.Where(n => !Disabled.Contains(n))];
        public string AccountEmail(string num) => Emails.GetValueOrDefault(num, "");
        public string AccountKind(string num) => Kinds.GetValueOrDefault(num, "oauth");

        public JsonObject AccountIdentity(string num) => (Identities.GetValueOrDefault(num) ?? new JsonObject
        {
            ["email"] = Emails.GetValueOrDefault(num), ["organizationUuid"] = "", ["uuid"] = $"uuid-{num}",
        }).Clone()!;

        public List<long> LiveSessionPidsFor(string num, string email) => LivePids.GetValueOrDefault(num, []);
        public string ReadAccountCredentials(string num, string email) => Creds.GetValueOrDefault(num, "");
        public RefreshOutcome ConsumeBackupGrant(string num, string email, string snapshot) =>
            Grants.GetValueOrDefault(num) ?? new RefreshOutcome(Creds.GetValueOrDefault(num), null);

        public bool BackfillAccountUuid(string num, string uuid, string? expectedEmail = null, string? expectedOrg = null)
        {
            var identity = AccountIdentity(num);
            identity["uuid"] = uuid;
            Identities[num] = identity;
            return true;
        }

        public Dictionary<string, UsageEntry> UsageEntriesByAccount(IReadOnlySet<string>? fetch = null, bool scheduled = false)
        {
            if (CollectError is not null) throw CollectError;
            Calls.Add((fetch?.ToHashSet(), scheduled));
            return new(Entries);
        }

        public JsonObject? SwitchTo(string identifier, bool jsonOutput = false, bool force = false, bool exclusive = false)
        {
            if (SwitchReply is not null) return SwitchReply();
            OnSwitch?.Invoke();
            var before = Active!;
            Active = identifier;
            Switches.Add(identifier);
            JsonObject Ref(string n) => new() { ["number"] = long.Parse(n), ["email"] = Emails[n] };
            return new JsonObject
            {
                ["schemaVersion"] = 1, ["switched"] = before != Active, ["from"] = Ref(before), ["to"] = Ref(Active),
                ["strategy"] = "direct", ["reason"] = "switched", ["warnings"] = new JsonArray(),
            };
        }
    }

    private sealed class Rig
    {
        public FakeSwitcher Sw;
        public double Now = AutoSwitchTests.Now;
        public List<AutoSwitchEvent> Events = [];
        public AutoSwitchSettings Settings;
        public AutoSwitchEngine Engine;

        public Rig(string directory, string[]? slots = null, Func<AutoSwitchSettings, AutoSwitchSettings>? settings = null)
        {
            Directory.CreateDirectory(directory);
            Sw = new FakeSwitcher(directory, slots ?? []);
            var defaults = new AutoSwitchSettings { CooldownSeconds = 0 };
            Settings = settings?.Invoke(defaults) ?? defaults;
            Engine = Make();
        }

        public AutoSwitchEngine Make(bool dryRun = false) => new(Sw, Settings, e =>
        {
            Events.Add(e);
        }, dryRun: dryRun, clock: () => Now);

        public TickOutcome Tick()
        {
            Events.Clear();
            return Engine.Tick();
        }

        public List<string> Kinds => [.. Events.Select(e => e.Kind)];
        public AutoSwitchEvent Event(string kind) => Events.First(e => e.Kind == kind);
        public T Event<T>() where T : AutoSwitchEvent => Events.OfType<T>().First();
        public string Reason => Event<NoSwitchEvent>().Reason;
        public string Detail => Event<NoSwitchEvent>().Detail;
        public JsonObject State => AutoSwitch.ReadState(Engine.StatePath);
        public void WriteState(string json) => AutoSwitch.WriteState(Engine.StatePath, PyJson.ParseObject(json)!);
        public void Two(double first, double second) => (Sw.Entries["1"], Sw.Entries["2"]) = (Entry(first), Entry(second));
        public void Third()
        {
            Sw.Slots.Add("3");
            Sw.Emails["3"] = "acct3@example.com";
        }
    }

    private Rig New(string[]? slots = null, Func<AutoSwitchSettings, AutoSwitchSettings>? settings = null, string name = "rig") =>
        new(_home.In(name), slots, settings);

    private static readonly string[] Three = ["1", "2", "3"];

    // ---- the decision ---------------------------------------------------------------------------

    [Fact]
    public void BelowThresholdStaysAndReportsExactNumbers()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(85.555555);
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal(["poll", "no-switch"], rig.Kinds);
        Assert.Equal("85.555555% < 90%", rig.Detail);
        rig.Sw.Entries["1"] = Entry(89.9);
        rig.Tick();
        Assert.Equal("89.9% < 90%", rig.Detail);
    }

    [Fact]
    public void ProactiveSwitchToACandidateWithHysteresis()
    {
        var rig = New();
        rig.Two(92.0, 40.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        var e = rig.Event<SwitchEvent>();
        Assert.Equal(("proactive", false), (e.Trigger, e.DryRun));
        Assert.Equal("{\"number\":2,\"email\":\"acct2@example.com\"}", PyJson.Dumps(e.ToJson()["to"], compact: true));
        Assert.Equal(["2"], rig.Sw.Switches);
        var state = rig.State;
        Assert.Equal(("2", 1L, "proactive"), (state["lastSwitchTo"].Str()!, state["lastSwitchFrom"].Int()!.Value, state["leftTrigger"].Str()!));
        Assert.Equal(Now, state["lastSwitchAt"].Num());
        Assert.False(state.ContainsKey("manualPin"));
        Assert.Equal(["lastSwitchAt", "lastSwitchTo", "lastSwitchFrom", "leftHeadroom", "leftTrigger", "schemaVersion"],
            state.Select(p => p.Key));
    }

    [Fact]
    public void CandidateMustBeBelowTheLineAndBeatHysteresis()
    {
        var rig = New();
        rig.Two(92.0, 85.0); // only 7 points better
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Equal("no-qualifying-candidate", rig.Reason);
        rig.Two(99.0, 91.0); // better, but above the line
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Empty(rig.Sw.Switches);
    }

    [Fact]
    public void AtLimitTakesAnyCandidateWithRoom()
    {
        var rig = New();
        rig.Two(100.0, 97.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal("at-limit", rig.Event<SwitchEvent>().Trigger);
    }

    [Fact]
    public void TheWeeklyWindowBindsToo()
    {
        var rig = New();
        (rig.Sw.Entries["1"], rig.Sw.Entries["2"]) = (Entry(10.0, 95.0), Entry(10.0, 20.0));
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal(["2"], rig.Sw.Switches);
    }

    [Fact]
    public void CooldownBlocksProactiveButNotAtLimit()
    {
        var rig = New(settings: s => s with { CooldownSeconds = 300 });
        AutoSwitch.WriteState(rig.Engine.StatePath, new JsonObject { ["lastSwitchAt"] = Now - 10 });
        rig.Two(92.0, 40.0);
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("cooldown", rig.Reason);
        rig.Sw.Entries["1"] = Entry(100.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal(Now, rig.State["lastSwitchAt"].Num());
    }

    [Fact]
    public void TwoAccountsHoveringAtTheLineNeverTradePlaces()
    {
        var rig = New();
        rig.Two(90.5, 89.5);
        for (var i = 0; i < 5; i++) Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Empty(rig.Sw.Switches);
    }

    [Fact]
    public void TheAccountJustLeftIsNotReturnedToUnlessItRecovered()
    {
        var rig = New();
        rig.Two(95.0, 40.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick()); // 1 -> 2, leaving at 5% headroom
        rig.Two(60.0, 92.0); // 1 recovered
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal(["2", "1"], rig.Sw.Switches);
        rig.Two(93.0, 88.0); // 1 -> 2 again is barred while 2 has not recovered
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Equal(["2", "1"], rig.Sw.Switches);
    }

    [Fact]
    public void EveryoneOverTheLineMovesToWhoeverResetsSooner()
    {
        var rig = New();
        double soon = Now + Hour, late = Now + 3 * Hour;
        (rig.Sw.Entries["1"], rig.Sw.Entries["2"]) = (Entry(95.0, fiveReset: late), Entry(93.0, fiveReset: soon));
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal(["2"], rig.Sw.Switches);
        (rig.Sw.Entries["1"], rig.Sw.Entries["2"]) = (Entry(95.0, fiveReset: soon), Entry(93.0, fiveReset: late));
        Assert.Equal(TickOutcome.Blocked, rig.Tick()); // the other one is no sooner: stay
    }

    [Fact]
    public void UnmanagedOrMissingActiveAccountNeverActs()
    {
        var rig = New();
        rig.Sw.Active = null;
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("unmanaged-active-account", rig.Reason);
        var poll = rig.Events[0].ToJson();
        Assert.Equal("{}", PyJson.Dumps(poll["headroomPct"]));
        Assert.Null(poll["active"]);
        rig.Sw.LiveLogin = false;
        rig.Tick();
        Assert.Equal("no-active-account", rig.Reason);
    }

    // ---- unknown usage, hand-picked hold, failover ------------------------------------------------

    [Fact]
    public void UnknownActiveUsageCountsTicksThenFailsOver()
    {
        var rig = New();
        (rig.Sw.Entries["1"], rig.Sw.Entries["2"]) = (new UsageEntry { LastError = "http-500" }, Entry(30.0));
        foreach (var k in new[] { 1, 2 })
        {
            Assert.Equal(TickOutcome.NoAction, rig.Tick());
            Assert.Equal(("active-usage-unknown", $"{k}/3 before failover"), (rig.Reason, rig.Detail));
        }
        Assert.Equal("{\"1\": \"http-500\"}", PyJson.Dumps(rig.Event("poll").ToJson()["fetchErrors"]));
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal("failover", rig.Event<SwitchEvent>().Trigger);
    }

    [Fact]
    public void TokenExpiredActiveIdlesForHalfAnHourThenCounts()
    {
        var rig = New();
        (rig.Sw.Entries["1"], rig.Sw.Entries["2"]) = (new UsageEntry { Sentinel = "token expired" }, Entry(30.0));
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("active-idle", rig.Reason);
        rig.Now += 1800;
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("active-idle", rig.Reason);
        rig.Now += 1;
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("active-usage-unknown", rig.Reason);
    }

    [Fact]
    public void AHandPickedAccountHoldsUntilItRunsOut()
    {
        var rig = New();
        rig.WriteState("{\"manualPin\": 1}");
        rig.Two(95.0, 30.0);
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("manual-pin", rig.Reason);
        rig.Sw.Entries["1"] = new UsageEntry { LastError = "http-500" }; // failover is held too
        for (var i = 0; i < 4; i++)
        {
            rig.Tick();
            Assert.Contains(rig.Reason, new[] { "manual-pin", "active-usage-unknown" });
        }
        Assert.Empty(rig.Sw.Switches);
        rig.Sw.Entries["1"] = Entry(100.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.False(rig.State.ContainsKey("manualPin"));
    }

    private sealed class RecordingCli(FakeSwitcher sw) : ICliSwitcher
    {
        public string BackupDir => sw.BackupDir;
        public string? CurrentAccountNumber() => sw.Active;
        public bool ForceUsageRefresh { get; set; }
        public JsonObject? ListAccounts(bool showTokenStatus = false, bool jsonOutput = false) => null;
        public JsonObject? Status(bool jsonOutput = false) => null;
        public JsonObject? Switch(string? strategy = null, bool jsonOutput = false, IReadOnlyList<string>? models = null, string? modelSource = null) => null;
        public JsonObject? SwitchTo(string identifier, bool jsonOutput = false, bool force = false, bool exclusive = false) => sw.SwitchTo(identifier);
        public void AddAccount(long? slot = null, bool assumeYes = false, string? alias = null) { }
        public void AddAccountFromToken(string token, string? email = null, long? slot = null, bool assumeYes = false) { }
        public void RemoveAccount(string identifier, bool assumeYes = false) { }
        public void SetAccountDisabled(string identifier, bool disabled) { }
        public void ListMappings() { }
        public void MapDirectory(string path, string identifier) { }
        public bool UnmapDirectory(string path) => false;
        public List<(string Number, string Alias, string Email)> ListAliases() => [];
        public string UnsetAlias(string identifier) => "";
        public (string Number, string Alias) SetAlias(string identifier, string alias) => ("", "");
        public void RefuseSessionShell() { }
        public (long First, long Second) SwapAccounts(string first, string second) => (0, 0);
        public (long Source, long Slot, bool Swapped) MoveAccount(string account, string target) => (0, 0, false);
        public bool Unclaimed(string? purgeId = null) => false;
        public void Purge() { }
    }

    [Fact]
    public void SwitchRecordedPinsOnlyARealManualChange()
    {
        var rig = New();
        var cli = new RecordingCli(rig.Sw);
        void Go(string to, bool manual) => AutoSwitch.SwitchRecorded(cli, () => cli.SwitchTo(to), manual, rig.Engine.StatePath);
        Go("2", true);
        Assert.Equal(2, rig.State["manualPin"].Int());
        Go("2", true); // no change
        Assert.Equal(2, rig.State["manualPin"].Int());
        Go("1", false);
        Assert.False(rig.State.ContainsKey("manualPin"));
        Go("1", true);
        Assert.False(rig.State.ContainsKey("manualPin")); // nothing changed, so nothing pinned
        Assert.Throws<InvalidOperationException>(() =>
            AutoSwitch.SwitchRecorded(cli, () => throw new InvalidOperationException("boom"), true, rig.Engine.StatePath));
    }

    [Fact]
    public void StateKeepsUnknownKeysAndSurvivesACorruptFile()
    {
        var rig = New();
        rig.WriteState("{\"somethingNew\": [1, 2], \"manualPin\": 9}");
        rig.Two(95.0, 30.0);
        rig.Tick();
        Assert.Equal("[1, 2]", PyJson.Dumps(rig.State["somethingNew"]));
        _home.Write(rig.Engine.StatePath, "{not json");
        Assert.Empty(AutoSwitch.ReadState(rig.Engine.StatePath));
    }

    // ---- exhaustion, candidates, API keys ---------------------------------------------------------

    [Fact]
    public void AllExhaustedReportsTheEarliestUsableMoment()
    {
        var rig = New();
        double r1 = Now + 2 * Hour, r2 = Now + 5 * Hour, r3 = Now + 9 * Hour;
        rig.Third();
        rig.Sw.Entries["1"] = Entry(100.0, 100.0, fiveReset: r1, sevenReset: r2); // usable again at r2
        rig.Sw.Entries["2"] = Entry(100.0, fiveReset: r3, sevenReset: r3);
        rig.Sw.Entries["3"] = Entry(100.0, 100.0, fiveReset: r1, sevenReset: r3);
        rig.Sw.OnSwitch = null;
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Equal(Iso(r2).Replace("+00:00", "Z"), rig.Event<AllExhaustedEvent>().EarliestResetAt);
        Assert.Equal(600, rig.Engine.Delay(TickOutcome.Blocked)); // known reset, capped at the longest sleep
    }

    [Fact]
    public void AllExhaustedWithAnUnknownResetIsNullAndSlow()
    {
        var rig = New();
        rig.Two(100.0, 100.0);
        rig.Sw.Entries["2"].LastGood!["five_hour"]!["resets_at"] = null;
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Null(rig.Event("all-exhausted").ToJson()["earliestResetAt"]);
        Assert.Equal(300, rig.Engine.Delay(TickOutcome.Blocked));
    }

    [Fact]
    public void CandidatesWithoutReadableUsageCannotBeCompared()
    {
        var rig = New();
        (rig.Sw.Entries["1"], rig.Sw.Entries["2"]) = (Entry(95.0), new UsageEntry { LastError = "timeout" });
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Equal(("no-comparison", "no candidate has readable usage"), (rig.Reason, rig.Detail));
    }

    [Fact]
    public void NoCandidatesAndDisabledAccounts()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(95.0);
        rig.Sw.Disabled.Add("2");
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Equal("no-candidates", rig.Reason);
        Assert.Equal(300, rig.Engine.Delay(TickOutcome.Blocked));
    }

    [Fact]
    public void ApiKeyAccountsAreALastResortAndOnlyWhenOptedIn()
    {
        void Seed(Rig r)
        {
            r.Sw.Kinds["3"] = "api_key";
            r.Two(100.0, 100.0);
            r.Sw.Entries["3"] = new UsageEntry { Sentinel = "api key" };
        }
        var rig = New(Three, s => s with { IncludeApiKeyAccounts = true });
        Seed(rig);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal(["3"], rig.Sw.Switches);
        var off = New(Three, name: "off");
        Seed(off);
        Assert.Equal(TickOutcome.Blocked, off.Tick());
        Assert.Empty(off.Sw.Switches);
        off.Sw.Active = "3";
        Assert.Equal(TickOutcome.NoAction, off.Tick());
        Assert.Equal("active-api-key", off.Reason);
    }

    [Fact]
    public void ModelScopedWindowsCountOnlyWhenNamed()
    {
        var rig = New(settings: s => s with { Model = "Fable" });
        rig.Sw.Entries["1"] = Entry(10.0, scoped: ("Fable", 96.0));
        rig.Sw.Entries["2"] = Entry(10.0, scoped: ("Fable", 20.0));
        Assert.Equal((90.0, "Fable"), (rig.Sw.Inputs.Threshold, string.Join(",", rig.Sw.Inputs.Models)));
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal("{\"5h\": 10.0, \"7d\": 0.0, \"Fable\": 96.0}", PyJson.Dumps(rig.Event("poll").ToJson()["windowsPct"]!["1"]));
        var plain = New(name: "plain");
        (plain.Sw.Entries["1"], plain.Sw.Entries["2"]) = (Entry(10.0, scoped: ("Fable", 96.0)), Entry(10.0));
        Assert.Equal(TickOutcome.NoAction, plain.Tick());
    }

    [Fact]
    public void AModelNameNoAccountReportsWarnsOnce()
    {
        var rig = New(settings: s => s with { Model = "Fabel" });
        (rig.Sw.Entries["1"], rig.Sw.Entries["2"]) = (Entry(10.0, scoped: ("Fable", 5.0)), Entry(10.0));
        rig.Tick();
        Assert.Contains("Fabel", rig.Event<ConfigWarningEvent>().Message);
        rig.Tick();
        Assert.DoesNotContain("config-warning", rig.Kinds);
    }

    // ---- freshening and quarantine ----------------------------------------------------------------

    [Fact]
    public void AnInvalidGrantQuarantinesAndTheNextCandidateIsUsed()
    {
        var rig = New(Three);
        rig.Two(95.0, 10.0);
        rig.Sw.Entries["3"] = Entry(30.0);
        rig.Sw.Creds["2"] = Credentials("2", expiresIn: 60); // about to expire: refresh through the consume gate
        rig.Sw.Grants["2"] = new RefreshOutcome(null, "invalid_grant");
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal(["3"], rig.Sw.Switches);
        var q = rig.Event("account-quarantined").ToJson();
        Assert.Equal(("2", "invalid_grant", "acct2@example.com"), (q["number"].Str()!, q["reason"].Str()!, q["email"].Str()!));
        Assert.StartsWith("sha256:", rig.State["quarantine"]!["2"]!["refreshTokenFingerprint"].Str());
        Assert.Equal(["email", "reason", "at", "refreshTokenFingerprint"], rig.State["quarantine"]!["2"]!.AsObject().Select(p => p.Key));
        rig.Sw.Active = "1"; // a quarantined slot is never a candidate again
        rig.Sw.Entries["3"] = Entry(100.0);
        rig.Tick();
        Assert.Contains("all-exhausted", rig.Kinds);
        Assert.Equal(["3"], rig.Sw.Switches);
    }

    [Fact]
    public void AnIdentityConflictQuarantines()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(95.0);
        rig.Sw.Creds["2"] = Credentials("2", expiresIn: 60);
        rig.Sw.Grants["2"] = new RefreshOutcome(Credentials("2"), null,
            new JsonObject { ["uuid"] = "someone-else", ["organizationUuid"] = null });
        Assert.Equal(TickOutcome.Blocked, rig.Tick());
        Assert.Equal("identity-conflict", rig.Event<QuarantineEvent>().Reason);
        Assert.Equal("no-viable-target", rig.Reason);
        Assert.Empty(rig.Sw.Switches);
    }

    [Fact]
    public void AnEmptySlotUuidIsBackfilledFromTheTokenIdentity()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(95.0);
        rig.Sw.Identities["2"] = new JsonObject { ["email"] = "acct2@example.com", ["organizationUuid"] = "", ["uuid"] = "" };
        rig.Sw.Creds["2"] = Credentials("2", expiresIn: 60);
        rig.Sw.Grants["2"] = new RefreshOutcome(Credentials("2"), null, new JsonObject { ["uuid"] = "u-2", ["organizationUuid"] = null });
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal("u-2", rig.Sw.Identities["2"]["uuid"].Str());
    }

    [Fact]
    public void SystemicFailuresReportTheMostActionableCause()
    {
        var rig = New(Three);
        rig.Two(95.0, 10.0);
        rig.Sw.Entries["3"] = Entry(10.0);
        foreach (var (n, kind) in new[] { ("2", "consume-busy"), ("3", "store-unmirrored") })
        {
            rig.Sw.Creds[n] = Credentials(n, expiresIn: 60);
            rig.Sw.Grants[n] = new RefreshOutcome(null, kind);
        }
        Assert.Equal(TickOutcome.Error, rig.Tick());
        var error = rig.Event<ErrorEvent>();
        Assert.Contains("CLAUDE_SECURESTORAGE_CONFIG_DIR", error.Message);
        Assert.True(error.Transient);
    }

    [Fact]
    public void TransientRefreshFailuresAreARetryableError()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(95.0);
        rig.Sw.Creds["2"] = Credentials("2", expiresIn: 60);
        rig.Sw.Grants["2"] = new RefreshOutcome(null, "timeout");
        Assert.Equal(TickOutcome.Error, rig.Tick());
        Assert.Equal("could not freshen any candidate (network?)", rig.Event<ErrorEvent>().Message);
    }

    [Fact]
    public void QuarantineIsReleasedWhenTheCredentialOrAccountChanges()
    {
        var rig = New();
        rig.WriteState("""
            {"quarantine": {"2": {"email": "acct2@example.com", "reason": "invalid_grant", "at": "x", "refreshTokenFingerprint": "sha256:old"}}}
            """);
        rig.Sw.Entries["1"] = Entry(10.0);
        rig.Tick();
        var released = rig.Event<UnquarantineEvent>();
        Assert.Equal(("2", "credentials-replaced"), (released.Number, released.Reason));
        Assert.Equal("{}", PyJson.Dumps(rig.State["quarantine"]));
        rig.WriteState("{\"quarantine\": {\"2\": {\"email\": \"old@example.com\", \"refreshTokenFingerprint\": null}}}");
        rig.Tick();
        Assert.Equal("account-replaced", rig.Event<UnquarantineEvent>().Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALiveRunSessionOnTheTargetIsNotRefreshed(bool mac)
    {
        _home.World.Platform = mac ? Platform.MacOS : Platform.Windows;
        var rig = New();
        rig.Sw.Entries["1"] = Entry(95.0);
        rig.Sw.Creds["2"] = Credentials("2", expiresIn: 60);
        rig.Sw.Grants["2"] = new RefreshOutcome(null, "invalid_grant");
        rig.Sw.LivePids["2"] = [4242];
        var outcome = rig.Tick();
        if (mac)
        {
            Assert.Equal(TickOutcome.Blocked, outcome);
            Assert.Equal("no-viable-target", rig.Reason);
        }
        else
        {
            Assert.Equal(TickOutcome.Switched, outcome);
            Assert.DoesNotContain("account-quarantined", rig.Kinds);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASwitchErrorWithALiveSessionMovesToTheNextTarget(bool mac)
    {
        _home.World.Platform = mac ? Platform.MacOS : Platform.Windows;
        var rig = New(Three);
        rig.Two(95.0, 10.0);
        rig.Sw.Entries["3"] = Entry(30.0);
        rig.Sw.LivePids["2"] = [4242];
        var failures = 1;
        rig.Sw.OnSwitch = () =>
        {
            if (failures-- > 0) throw new SwitchError("profile is ahead");
        };
        if (mac) // a live target is skipped up front there
        {
            rig.Sw.Entries["3"] = Entry(30.0);
            rig.Sw.OnSwitch = () => throw new SwitchError("other");
            Assert.Equal(TickOutcome.Error, rig.Tick());
            Assert.Empty(rig.Sw.Switches);
        }
        else
        {
            Assert.Equal(TickOutcome.Switched, rig.Tick());
            Assert.Equal(["3"], rig.Sw.Switches);
        }
        rig.Sw.Active = "1";
        rig.Sw.LivePids.Clear();
        rig.Sw.OnSwitch = () => throw new SwitchError("other");
        Assert.Equal(TickOutcome.Error, rig.Tick());
    }

    // ---- dry run, buffer, errors ------------------------------------------------------------------

    [Fact]
    public void DryRunDescribesTheMoveAndWritesNothing()
    {
        var rig = New();
        rig.Engine = rig.Make(dryRun: true);
        rig.WriteState("{\"quarantine\": {\"2\": {\"email\": \"x@example.com\"}}}");
        var before = _home.Read(rig.Engine.StatePath);
        rig.Two(95.0, 10.0);
        rig.Third();
        rig.Sw.Entries["3"] = Entry(20.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        var e = rig.Event("switch").ToJson();
        Assert.True(e["dryRun"].Bool());
        Assert.Equal(3, e["to"]!["number"].Int()); // 2 is quarantined and never released in a dry run
        Assert.Empty(rig.Sw.Switches);
        Assert.Equal(before, _home.Read(rig.Engine.StatePath));
        Assert.DoesNotContain("account-unquarantined", rig.Kinds);
        Assert.StartsWith("[dry-run] would switch Account-1 -> Account-3", rig.Event("switch").Human());
    }

    [Fact]
    public void TheRandomBufferAppliesToProactiveOnly()
    {
        var rig = New(settings: s => s with { SwitchBufferSeconds = 30 });
        var waits = new List<double>();
        rig.Engine.BufferWait = waits.Add;
        rig.Two(95.0, 10.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.InRange(Assert.Single(waits), 0, 30);
        rig.Sw.Active = "1";
        rig.Sw.Entries["1"] = Entry(100.0);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Single(waits); // at-limit skips the wait
    }

    [Theory]
    [InlineData("user-switched")]
    [InlineData("disabled")]
    [InlineData("quarantined")]
    public void ADecisionChangedDuringTheBufferDoesNotSwitch(string change)
    {
        var rig = New(Three, s => s with { SwitchBufferSeconds = 30 });
        rig.Two(95.0, 10.0);
        rig.Sw.Entries["3"] = Entry(20.0);
        rig.Engine.BufferWait = _ =>
        {
            if (change == "user-switched") rig.Sw.Active = "3";
            else if (change == "disabled") rig.Sw.Disabled.Add("2");
            else rig.WriteState("{\"quarantine\": {\"2\": {\"email\": \"acct2@example.com\"}}}");
        };
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("decision-changed", rig.Reason);
        Assert.Empty(rig.Sw.Switches);
    }

    [Fact]
    public void ASwitchThatChangedNothingReportsAlreadyActive()
    {
        var rig = New();
        rig.Two(95.0, 10.0);
        rig.Sw.SwitchReply = () => new JsonObject { ["switched"] = false, ["reason"] = "already-active" };
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal(("already-active", "already-active"), (rig.Reason, rig.Detail));
        Assert.False(rig.State.ContainsKey("lastSwitchAt"));
    }

    [Fact]
    public void ATickNeverThrows()
    {
        var rig = New();
        rig.Sw.CollectError = new InvalidOperationException("boom");
        Assert.Equal(TickOutcome.Error, rig.Tick());
        Assert.Equal("boom", rig.Event("error").ToJson()["message"].Str());
        Assert.True(rig.Event<ErrorEvent>().Transient);
    }

    [Fact]
    public void EveryEventCarriesSchemaVersionKindAndTimestamp()
    {
        var rig = New();
        rig.Two(95.0, 10.0);
        rig.Tick();
        foreach (var e in rig.Events)
        {
            var doc = e.ToJson();
            Assert.Equal((1L, e.Kind), (doc["schemaVersion"].Int()!.Value, doc["event"].Str()!));
            Assert.EndsWith("Z", doc["ts"].Str());
            Assert.NotEmpty(e.Human());
        }
    }

    // ---- collection -------------------------------------------------------------------------------

    private static bool Has(HashSet<string>? fetch, params string[] slots) => fetch is not null && slots.All(fetch.Contains);

    [Fact]
    public void NearTheLineEveryCandidateIsRefetchedBelowItOnlyTheActiveIs()
    {
        var rig = New(Three);
        rig.Two(40.0, 10.0);
        rig.Sw.Entries["3"] = Entry(10.0);
        rig.Tick();
        Assert.DoesNotContain(rig.Sw.Calls, c => Has(c.Fetch, "2", "3"));
        rig.Sw.Calls.Clear();
        rig.Sw.Entries["1"] = Entry(80.0); // within 15 points of the 90% line
        rig.Tick();
        Assert.Contains(rig.Sw.Calls, c => Has(c.Fetch, "1", "2", "3"));
    }

    [Fact]
    public void AStaleOrNeverFetchedActiveIsNominated()
    {
        var rig = New();
        rig.Sw.Entries["1"] = new UsageEntry();
        rig.Tick();
        Assert.Contains(rig.Sw.Calls, c => Has(c.Fetch, "1"));
    }

    [Fact]
    public void ExhaustedCandidatesWithAWidePlanAreNotHammered()
    {
        var rig = New(Three);
        rig.Sw.Entries["1"] = Entry(80.0);
        rig.Sw.Entries["2"] = Entry(100.0, nextPollAt: Now + 1500);
        rig.Sw.Entries["3"] = Entry(10.0);
        rig.Tick();
        var escalated = rig.Sw.Calls.Where(c => c.Fetch is { Count: > 0 } && !c.Scheduled).Select(c => c.Fetch!).ToList();
        Assert.NotEmpty(escalated);
        Assert.DoesNotContain(escalated, f => f.Contains("2"));
        Assert.True(Has(escalated[0], "1", "3"));
    }

    [Fact]
    public void ConsumeFirstMovesToTheSoonestWeeklyResetWithFreshUsage()
    {
        var rig = New(settings: s => s with { Strategy = "consume-first" });
        rig.Sw.Entries["1"] = Entry(40.0, sevenReset: Now + 5 * 86400);
        rig.Sw.Entries["2"] = Entry(30.0, sevenReset: Now + 86400);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
        Assert.Equal("consume-first", rig.Event<SwitchEvent>().Trigger);
        rig.Sw.Active = "1";
        rig.Sw.Entries["2"] = Entry(30.0, age: 250.0, sevenReset: Now + 86400); // not fresh even after the refetch
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        Assert.Equal("stale-usage", rig.Reason);
    }

    [Fact]
    public void ConsumeFirstReasonsWhenThereIsNothingToDo()
    {
        var rig = New(settings: s => s with { Strategy = "consume-first" });
        rig.Sw.Entries["1"] = Entry(40.0, sevenReset: Now + 86400);
        rig.Sw.Entries["2"] = Entry(30.0, sevenReset: Now + 5 * 86400);
        rig.Tick();
        Assert.Equal("already-consuming-soonest", rig.Reason);
        rig.Sw.Entries["1"].LastGood!["seven_day"]!["resets_at"] = null;
        rig.Tick();
        Assert.Equal("reset-unknown", rig.Reason);
        rig.Sw.Disabled.Add("2");
        rig.Tick();
        Assert.Equal("below-threshold", rig.Reason);
    }

    // ---- loop -------------------------------------------------------------------------------------

    [Fact]
    public void StopBeforeStartExitsAtOnce()
    {
        var rig = New();
        rig.Engine.Stop();
        Assert.Equal(0, rig.Engine.RunLoop());
        Assert.Empty(rig.Events);
    }

    [Fact]
    public void LoopTicksSleepsAndStops()
    {
        var rig = New();
        var waits = new List<double>();
        rig.Engine.TickWait = seconds =>
        {
            waits.Add(seconds);
            if (waits.Count == 3) rig.Engine.Stop();
        };
        rig.Sw.Entries["1"] = Entry(10.0);
        Assert.Equal(0, rig.Engine.RunLoop());
        Assert.Equal(3, waits.Count);
        Assert.All(waits, w => Assert.InRange(w, 54, 66));
        Assert.DoesNotContain("sleep", rig.Kinds);
    }

    [Fact]
    public void AnUrgentPlanShortensTheWaitButALaterOneNeverLengthensIt()
    {
        var rig = New();
        double Delay(double plan)
        {
            rig.Sw.Entries["1"] = Entry(10.0, nextPollAt: plan);
            return rig.Engine.Delay(rig.Tick());
        }
        Assert.InRange(Delay(Now + 200), 54, 66);
        Assert.InRange(Delay(Now + 20), 54, 60); // an early plan shortens it, but not below 60
    }

    [Fact]
    public void SleepEventOnlyWhenTheDelayIsLong()
    {
        var rig = New();
        rig.Two(100.0, 100.0);
        rig.Sw.Entries["1"].LastGood!["five_hour"]!["resets_at"] = null;
        rig.Engine.TickWait = _ => rig.Engine.Stop();
        rig.Engine.RunLoop();
        var sleep = rig.Event("sleep").ToJson();
        Assert.Equal(300.0, sleep["seconds"].Num());
        Assert.EndsWith("Z", sleep["until"].Str());
        Assert.Equal($"sleeping 300s (until {sleep["until"].Str()})", rig.Event("sleep").Human());
    }

    [Fact]
    public void ApplyThresholdTakesEffectOnTheNextTick()
    {
        var rig = New();
        rig.Two(80.0, 10.0);
        Assert.Equal(TickOutcome.NoAction, rig.Tick());
        rig.Engine.ApplyThreshold(70.0);
        Assert.Equal(70.0, rig.Sw.Inputs.Threshold);
        Assert.Equal(TickOutcome.Switched, rig.Tick());
    }

    // ---- command line -----------------------------------------------------------------------------

    private (int Code, string Out, string Err) RunAuto(FakeSwitcher sw, params string[] argv)
    {
        _home.ClearOutput();
        var code = AutoSwitch.RunAuto(argv, _ => sw);
        return (code, _home.Stdout, _home.Stderr);
    }

    private static List<JsonObject> Lines(string text) =>
        [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => PyJson.ParseObject(l)!)];

    [Fact]
    public void OnceJsonPrintsPollFirstAndExitsWithTheOutcome()
    {
        var rig = New();
        rig.Two(95.0, 10.0);
        var (code, output, _) = RunAuto(rig.Sw, "auto", "--once", "--json", "--strategy", "best", "--threshold", "80");
        var lines = Lines(output);
        Assert.Equal(0, code);
        Assert.Equal(["poll", "switch"], lines.Select(d => d["event"].Str()));
        Assert.Equal(80.0, lines[0]["threshold"].Num());
        Assert.False(lines[1]["dryRun"].Bool());
        Assert.DoesNotContain(": ", output); // compact
    }

    [Fact]
    public void ExitCodesForOnce()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(10.0);
        Assert.Equal(2, RunAuto(rig.Sw, "--once", "--json").Code);
        rig.Two(100.0, 100.0);
        Assert.Equal(3, RunAuto(rig.Sw, "--once", "--json").Code);
        rig.Sw.CollectError = new InvalidOperationException("x");
        Assert.Equal(1, RunAuto(rig.Sw, "--once", "--json").Code);
    }

    [Fact]
    public void DryRunFlagExitsZeroAndWritesNoState()
    {
        var rig = New();
        rig.Two(95.0, 10.0);
        var (code, output, _) = RunAuto(rig.Sw, "--once", "--json", "--dry-run");
        Assert.Equal(0, code);
        Assert.True(Lines(output)[^1]["dryRun"].Bool());
        Assert.Empty(rig.Sw.Switches);
        Assert.False(File.Exists(rig.Engine.StatePath));
    }

    [Fact]
    public void CliOverridesSettingsAndClamps()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(10.0);
        var (_, output, _) = RunAuto(rig.Sw, "--once", "--json", "--threshold", "5", "--model", "all", "--include-api-key-accounts");
        Assert.Equal(50.0, Lines(output)[0]["threshold"].Num());
        Assert.Equal((50.0, "all"), (rig.Sw.Inputs.Threshold, string.Join(",", rig.Sw.Inputs.Models)));
    }

    private sealed class Broken(string directory) : FakeSwitcher(directory)
    {
        public override string BackupDir => throw new ConfigError("no store");
    }

    [Fact]
    public void StartupFailurePrintsTheErrorEnvelope()
    {
        var (code, output, _) = RunAuto(new Broken(_home.In("x")), "--json");
        Assert.Equal(1, code);
        Assert.Equal("{\"schemaVersion\":1,\"error\":{\"type\":\"ConfigError\",\"message\":\"no store\"}}\n", output);
        var (plain, nothing, error) = RunAuto(new Broken(_home.In("x")));
        Assert.Equal((1, ""), (plain, nothing));
        Assert.Equal("\x1b[31mno store\x1b[0m\n", error);
    }

    [Fact]
    public void HumanModePrintsTimestampedLines()
    {
        var rig = New();
        rig.Sw.Entries["1"] = Entry(40.0);
        var (code, output, _) = RunAuto(rig.Sw, "--once");
        Assert.Equal(2, code);
        Assert.Contains("no switch: below-threshold (40% < 90%)", output);
        Assert.Contains("Account-1 (acct1@example.com): 40% used (switch at 90%) | others: #2: 5h 10% · 7d 0%", output);
        Assert.Equal(':', output.Split('\n')[0][2]);
    }

    [Fact]
    public void CtrlCStopsTheLoopWith130()
    {
        var rig = New();
        _home.World.Interrupt.Cancel();
        var (code, output, error) = RunAuto(rig.Sw);
        Assert.Equal(130, code);
        Assert.Equal("Stopped.\n", error);
        Assert.StartsWith("Auto-switch running: threshold 90%, every 60s — Ctrl-C to stop\n", output);
    }
}
