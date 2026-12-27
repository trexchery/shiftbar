// tests/test_usage_store.py: freshness, last-good, leasing, backoff, quarantine, adoption (synthetic data only).
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public sealed class UsageStoreTests : IDisposable
{
    private const double Now = 1_800_000_000.0;

    private static readonly Dictionary<string, Identity> Ident = new()
    {
        ["1"] = new("a@x.com", ""), ["2"] = new("b@x.com", "org-2"),
    };

    private readonly TestHome _home = new();
    private double _now = Now;
    private readonly UsageStore _store;

    public UsageStoreTests()
    {
        _home.Clock.Now = Now;
        _store = new UsageStore(_home.In("cache"), () => _now);
    }

    public void Dispose() => _home.Dispose();

    private static string Iso(double ts) => JsonOutput.IsoZ(ts);

    private static JsonObject Usage(double pct = 10.0, double? reset = null)
    {
        var window = new JsonObject { ["pct"] = pct };
        if (reset is { } at) window["resets_at"] = Iso(at);
        return new JsonObject { ["five_hour"] = window };
    }

    private JsonObject Row(string slot = "1") => (JsonObject)PyJson.Parse(_home.Read(_store.FilePath))!["accounts"]![slot]!;
    private UsageEntry Entry(string slot = "1", IReadOnlyList<string>? models = null) => _store.Entries(Ident, models)[slot];
    private static Dictionary<string, FetchRecord> One(FetchRecord record, string slot = "1") => new() { [slot] = record };
    private void Record(FetchRecord record) => _store.Record(One(record), Ident);
    private static Dictionary<string, Identity> Only(string slot) => new() { [slot] = Ident[slot] };
    private static Dictionary<string, Identity> Other => new() { ["1"] = new("someone@else.com", "") };
    private static string Text(JsonNode? node) => PyJson.Dumps(node);

    private static Dictionary<string, (double NextPollAt, double Interval)> Plan(double next, double interval) =>
        new() { ["1"] = (next, interval) };

    private void Adopt(JsonObject usage, double age, double? hold = null) =>
        _store.Adopt(new Dictionary<string, (JsonObject, double)> { ["1"] = (usage, age) }, Ident, hold);

    [Fact]
    public void UnknownSchemaOrGarbageReadsAsEmpty()
    {
        foreach (var text in new[]
                 {
                     "{not json", "[]", "{\"accounts\": {\"1\": {\"email\": \"a@x.com\"}}}",
                     "{\"schemaVersion\": 1, \"accounts\": {\"1\": {\"email\": \"a@x.com\"}}}",
                 })
        {
            _home.Write(_store.FilePath, text);
            Assert.Null(Entry().LastGood);
        }
        Assert.Equal(new UsageEntry(), new UsageStore(_home.In("missing")).Entries(Ident)["1"]);
    }

    [Fact]
    public void RecordWritesSchema2WithOnDiskNames()
    {
        _store.Record(One(new FetchRecord(Usage(5))), Ident, plans: Plan(Now + 200, 180.0));
        var doc = PyJson.ParseObject(_home.Read(_store.FilePath))!;
        Assert.Equal(2, doc["schemaVersion"].Int());
        var row = Row();
        Assert.Equal(("a@x.com", "", Now), (row["email"].Str()!, row["organizationUuid"].Str()!, row["fetchedAt"].Num()!.Value));
        Assert.Equal(Text(Usage(5)), Text(row["lastGood"]));
        Assert.Equal((Now + 200, 180.0, 0, 0.0), (row["nextPollAt"].Num()!.Value, row["pollIntervalS"].Num()!.Value,
            (int)row["consecutiveFailures"].Int()!.Value, row["claimUntil"].Num()!.Value));
        Assert.Equal(["email", "organizationUuid", "fetchedAt", "lastGood", "lastAttemptAt", "claimId", "claimUntil",
            "consecutiveFailures", "lastError", "backoffUntil", "nextPollAt", "pollIntervalS", "last429At", "authDeadStrikes",
            "struckFingerprint", "rejectedFingerprint"], row.Select(p => p.Key));
    }

    [Fact]
    public void OtherIdentityIsInvisibleAndReplacedOnWrite()
    {
        Record(new FetchRecord(Usage(5)));
        Assert.Null(_store.Entries(Other)["1"].LastGood);
        _store.Record(One(new FetchRecord(Usage(7))), Other);
        Assert.Equal("someone@else.com", Row()["email"].Str());
        Assert.Equal(Text(Usage(7)), Text(Row()["lastGood"]));
    }

    [Fact]
    public void RowsForUnnamedSlotsAreUntouched()
    {
        _store.Record(new Dictionary<string, FetchRecord> { ["1"] = new(Usage(5)), ["2"] = new(Usage(6)) }, Ident);
        _store.Record(One(new FetchRecord(Error: "timeout")), Only("1"));
        Assert.Equal(Text(Usage(6)), Text(Row("2")["lastGood"]));
    }

    [Fact]
    public void FreshWithinServeTtlAndDecisionGradeForFiveMinutes()
    {
        Record(new FetchRecord(Usage(5)));
        _now += 179;
        var e = Entry();
        Assert.True(e.Fresh(_now));
        Assert.Equal(Text(Usage(5)), Text((JsonObject)e.DecisionValue()!));
        _now += 2; // 181 s
        e = Entry();
        Assert.False(e.Fresh(_now));
        Assert.NotNull(e.DecisionValue());
        _now += 120; // 301 s, nothing deliberate about it
        e = Entry();
        Assert.Null(e.DecisionValue());
        Assert.NotNull(e.LastGood); // still shown as last-good
        Assert.Equal(301, e.AgeS!.Value, 3);
    }

    [Fact]
    public void FailureKeepsLastGoodAndExtendsTrustUpToAnHour()
    {
        Record(new FetchRecord(Usage(5)));
        _now += 400;
        Record(new FetchRecord(Error: "timeout"));
        var e = Entry();
        Assert.Equal((Now, 1L, "timeout"), (e.FetchedAt!.Value, e.ConsecutiveFailures, e.LastError!));
        Assert.True(e.TrustExtended);
        Assert.NotNull(e.DecisionValue());
        _now = Now + 3601;
        Assert.Null(Entry().DecisionValue());
    }

    [Fact]
    public void A429ReadingIsTrustedUntilTheSoonestRelevantResetOrTwoHours()
    {
        var usage = Usage(50, Now + 5000);
        usage["scoped"] = new JsonArray((JsonNode)new JsonObject { ["name"] = "Fable", ["pct"] = 10, ["resets_at"] = Iso(Now + 900) });
        Record(new FetchRecord(usage));
        _now += 400;
        Record(new FetchRecord(Error: "http-429"));
        _now = Now + 4000; // past the one-hour ceiling that other errors get
        Assert.NotNull(Entry().DecisionValue());
        _now = Now + 5001; // past the 5h window's reset
        Assert.Null(Entry().DecisionValue());
        _now = Now + 1000; // a scoped reset (900) has passed, but only counts when the model is named
        Assert.NotNull(Entry().DecisionValue());
        Assert.Null(Entry(models: ["fable"]).DecisionValue());
        Assert.Null(Entry(models: ["all"]).DecisionValue());
    }

    [Fact]
    public void A429ReadingWithoutResetInfoIsCappedAtTwoHours()
    {
        Record(new FetchRecord(Usage(50)));
        _now += 400;
        Record(new FetchRecord(Error: "http-429"));
        _now = Now + 7100;
        Assert.NotNull(Entry().DecisionValue());
        _now = Now + 7201;
        Assert.Null(Entry().DecisionValue());
    }

    [Fact]
    public void SuccessWithNoWindowsStoresNullLastGood()
    {
        Record(new FetchRecord(null));
        var e = Entry();
        Assert.Null(e.LastGood);
        Assert.Equal(Now, e.FetchedAt);
        Assert.True(e.Fresh(Now));
    }

    [Fact]
    public void SentinelOverlayWinsAndIsNeverPersisted()
    {
        Record(new FetchRecord(Usage(5)));
        var e = UsageStore.WithSentinel(Entry(), "token expired");
        Assert.Equal("token expired", e.DecisionValue());
        Record(new FetchRecord(Sentinel: "api key", RejectedFp: "fp1"));
        Assert.Equal("fp1", Row()["rejectedFingerprint"].Str());
        Assert.DoesNotContain("sentinel", Text(Row()));
        Assert.Equal(Text(Usage(5)), Text(Row()["lastGood"]));
    }

    [Fact]
    public void BackoffCurve() =>
        Assert.Equal([30, 60, 120, 600, 600], new[] { 1, 2, 3, 6, 40 }.Select(n => UsageStore.BackoffS(n)));

    [Fact]
    public void RetryAfterRules()
    {
        static double F(long n, double r, bool limited = false) => UsageStore.BackoffS(n, r, limited);
        Assert.Equal((300.0, 30.0, 480.0), (F(1, 0, true), F(1, 0), F(5, 0, true)));
        Assert.Equal((120.0, 120.0), (F(1, 120), F(1, 120, true)));
        Assert.Equal((1900.0, 1000.0), (F(1, 1000, true), F(1, 1000))); // 429 gets a 900 s margin
        Assert.Equal((4500.0, 3600.0), (F(1, 99999, true), F(1, 99999)));
        Assert.Equal(600, F(8, 10)); // never below the curve
    }

    [Fact]
    public void FailureSetsBackoffAnd429MarkerAndSuccessClearsEverything()
    {
        Record(new FetchRecord(Error: "http-429", RetryAfterS: 0));
        var row = Row();
        Assert.Equal((Now + 300, Now), (row["backoffUntil"].Num()!.Value, row["last429At"].Num()!.Value));
        Assert.Null(row["lastGood"]);
        _now += 400;
        Record(new FetchRecord(Usage(1)));
        row = Row();
        Assert.Equal(0, row["consecutiveFailures"].Int());
        Assert.Null(row["lastError"]);
        Assert.Null(row["backoffUntil"]);
        Assert.Equal(0, row["authDeadStrikes"].Int());
        Assert.Equal(Now, row["last429At"].Num()); // never cleared by success
    }

    [Fact]
    public void Recent429Window()
    {
        Record(new FetchRecord(Error: "http-429", RetryAfterS: 3600));
        var e = Entry();
        Assert.True(e.Recent429(Now));
        Assert.True(e.Recent429(Now + 4400));
        Assert.False(e.Recent429(Now + 4500 + 3600));
    }

    [Fact]
    public void ReserveStampsALeaseAndBlocksASecondReserve()
    {
        var won = _store.Reserve(["1", "2"], Ident);
        Assert.Equal(["1", "2"], won.Keys);
        Assert.Equal(Now + 90, Row()["claimUntil"].Num());
        Assert.Equal(16, won["1"].Length);
        Assert.Empty(_store.Reserve(["1"], Ident));
        _now += 91;
        Assert.Equal(["1"], _store.Reserve(["1"], Ident).Keys);
    }

    [Fact]
    public void TwoCollectorsRacingReserveOneSlotExactlyOneWins()
    {
        _home.World.Clock = new RealClock(); // the lock's waits must pass in real time here
        var results = new List<int>();
        using var barrier = new Barrier(4);
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            barrier.SignalAndWait();
            var won = _store.Reserve(["1"], Ident).Count;
            lock (results) results.Add(won);
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.Equal(1, results.Sum());
    }

    [Fact]
    public void FencedRecordDropsALateWriter()
    {
        var first = _store.Reserve(["1"], Ident);
        _now += 100; // the lease lapsed; someone else takes over
        var second = _store.Reserve(["1"], Ident);
        Assert.Empty(_store.Record(One(new FetchRecord(Usage(1))), Ident, claims: first));
        Assert.Equal(["1"], _store.Record(One(new FetchRecord(Usage(2))), Ident, claims: second));
        Assert.Equal(Text(Usage(2)), Text(Row()["lastGood"]));
        Assert.Null(Row()["claimId"]);
        var claim = _store.Reserve(["1"], Ident);
        Assert.Empty(_store.Record(One(new FetchRecord(Usage(3))), Other, claims: claim)); // the identity moved
    }

    [Fact]
    public void UnfencedRecordDefersToALiveLeaseButNotAnExpiredOne()
    {
        _store.Reserve(["1"], Ident);
        Assert.Empty(_store.Record(One(new FetchRecord(Usage(1))), Ident));
        _now += 91;
        Assert.Equal(["1"], _store.Record(One(new FetchRecord(Usage(1))), Ident));
    }

    [Fact]
    public void ClaimLeasesUnconditionally()
    {
        Record(new FetchRecord(Usage(1)));
        Assert.Equal(["1"], _store.Claim(["1"], Ident).Keys);
        Assert.True(Entry().Claimed(Now));
    }

    [Fact]
    public void OnDemandNeedsStaleAndDue()
    {
        _store.Record(One(new FetchRecord(Usage(1))), Ident, plans: Plan(Now + 500, 300.0));
        Assert.Empty(_store.Reserve(["1"], Ident)); // fresh
        _now += 200; // stale, plan not due
        Assert.Empty(_store.Reserve(["1"], Ident));
        Assert.Equal(["1"], _store.Reserve(["1"], Ident, respectPlans: false, ttlWins: true).Keys); // --refresh
        _now += 91;
        _store.SetPollPlan(Plan(_now - 1, 300.0), Ident);
        Assert.Equal(["1"], _store.Reserve(["1"], Ident).Keys);
    }

    [Fact]
    public void RefreshNeverBeatsTheServeTtl()
    {
        _store.Record(One(new FetchRecord(Usage(1))), Ident, plans: Plan(Now + 500, 300.0));
        _now += 60;
        Assert.Empty(_store.Reserve(["1"], Ident, respectPlans: false, ttlWins: true));
    }

    [Fact]
    public void AutoModeTakesDueOrStaleAndUrgentPlansBeatTheTtl()
    {
        _store.Record(One(new FetchRecord(Usage(1))), Ident, plans: Plan(Now + 60, 60.0));
        _now += 61; // fresh (61 s) but due
        Assert.Equal(["1"], _store.Reserve(["1"], Ident, respectPlans: false).Keys);
    }

    [Fact]
    public void ScheduledModeRepairsOnlyPlanlessOrOversleptStaleRows()
    {
        _store.Record(One(new FetchRecord(Usage(1))), Ident, plans: Plan(Now + 500, 180.0));
        _now += 200; // stale, plan in the future and plausible
        Assert.Empty(_store.Reserve(["1"], Ident, respectPlans: false, repairOverslept: true));
        _store.SetPollPlan(Plan(_now + 5 * 86400, 180.0), Ident); // parked until a far reset
        Assert.Equal(["1"], _store.Reserve(["1"], Ident, respectPlans: true).Keys); // overslept counts as due
    }

    [Theory]
    [InlineData("backoff")]
    [InlineData("hold")]
    [InlineData("strike")]
    public void QuarantineBackoffAndHoldEachBlockAFetch(string block)
    {
        Record(new FetchRecord(Usage(1)));
        _now += 400;
        if (block == "backoff") Record(new FetchRecord(Error: "timeout"));
        else if (block == "strike")
        {
            Record(new FetchRecord(Error: "invalid_grant", StruckFp: "fp"));
            _now += 700;
        }
        else Adopt(Usage(1), 400, 1000);
        Assert.Empty(_store.Reserve(["1"], Ident));
        Assert.Empty(_store.Reserve(["1"], Ident, respectPlans: false));
    }

    [Fact]
    public void ReplacedIdentityRowIsAlwaysEligible()
    {
        Record(new FetchRecord(Usage(1)));
        Assert.Equal(["1"], _store.Reserve(["1"], new Dictionary<string, Identity> { ["1"] = new("new@x.com", "") }).Keys);
    }

    [Fact]
    public void OneInvalidGrantQuarantinesAndAReplacedCredentialHeals()
    {
        Record(new FetchRecord(Error: "invalid_grant", StruckFp: "fp-old"));
        var e = Entry();
        Assert.Equal(1, e.AuthDeadStrikes);
        Assert.True(e.TokenDead());
        Assert.True(e.TokenDead(storedFp: "fp-old"));
        Assert.True(e.TokenDead(new[] { "fp-old", "other" }));
        Assert.False(e.TokenDead(storedFp: "fp-new"));
        Assert.True(new UsageEntry { AuthDeadStrikes = 1 }.TokenDead(storedFp: "anything")); // struck before fingerprints existed
    }

    [Fact]
    public void ClearDeadTokenAndSuccessResetStrikes()
    {
        Record(new FetchRecord(Error: "no_refresh_token", StruckFp: "x"));
        _store.ClearDeadToken(["1"], Ident);
        var row = Row();
        Assert.Equal((0L, 0L), (row["authDeadStrikes"].Int()!.Value, row["consecutiveFailures"].Int()!.Value));
        Assert.Null(row["struckFingerprint"]);
        Assert.Null(row["backoffUntil"]);
        Record(new FetchRecord(Error: "invalid_grant", StruckFp: "x"));
        Record(new FetchRecord(Usage(1)));
        Assert.Equal(0, Row()["authDeadStrikes"].Int());
    }

    [Fact]
    public void AdoptNewerWinsOlderIsKeptAndFetchStateIsUntouched()
    {
        Record(new FetchRecord(Error: "timeout"));
        HashSet<string> Take(double pct, double age) =>
            _store.Adopt(new Dictionary<string, (JsonObject, double)> { ["1"] = (Usage(pct), age) }, Ident);
        Assert.Equal(["1"], Take(70, 30));
        Assert.Equal(Text(Usage(70)), Text(Row()["lastGood"]));
        Assert.Equal(Now - 30, Row()["fetchedAt"].Num());
        Assert.Equal(1, Row()["consecutiveFailures"].Int());
        Assert.Empty(Take(10, 100)); // older than what is stored
        Assert.Equal(Text(Usage(70)), Text(Row()["lastGood"]));
        Assert.Equal(["1"], Take(20, -50)); // a negative age is now
        Assert.Equal(Now, Row()["fetchedAt"].Num());
    }

    [Fact]
    public void AdoptHoldIsTheMinOfRequestAgeCeilingAndEarliestReset()
    {
        var reset = Now + 600;
        var usage = Usage(5, Now + 9999);
        usage["scoped"] = new JsonArray((JsonNode)new JsonObject { ["name"] = "Fable", ["pct"] = 1, ["resets_at"] = Iso(reset) });
        Adopt(usage, 0, 5000);
        Assert.Equal(reset, Row()["heldUntil"].Num()); // a scoped window counts here
        Adopt(Usage(5), 0);
        Assert.Equal(reset, Row()["heldUntil"].Num()); // null leaves it alone
        Adopt(Usage(5), 3000, 99999);
        Assert.Equal(reset, Row()["heldUntil"].Num()); // the older reading was kept, so its reset still bounds the hold
        Adopt(Usage(5), 0, 0);
        Assert.False(Row().ContainsKey("heldUntil"));
    }

    [Fact]
    public void HoldCapsAtAnHourOfReadingAge()
    {
        Adopt(Usage(5), 3000, 10000);
        Assert.Equal(Now - 3000 + 3600, Row()["heldUntil"].Num());
    }

    [Fact]
    public void HeldSlotKeepsItsOldReadingTrusted()
    {
        Adopt(Usage(5), 400, 1000);
        var e = Entry();
        Assert.True(e.Held(_now));
        Assert.True(e.TrustExtended);
        Assert.NotNull(e.DecisionValue());
        Assert.Equal(400, e.AgeS!.Value, 3);
        _now += 4000;
        Assert.False(Entry().Held(_now));
        Assert.Null(Entry().DecisionValue());
    }

    [Fact]
    public void SetPollPlanWritesDirectly()
    {
        Record(new FetchRecord(Usage(1)));
        _store.SetPollPlan(new Dictionary<string, (double, double)> { ["1"] = (Now + 7, 42.0), ["2"] = (Now, 1.0) }, Ident); // slot 2 has no row
        Assert.Equal((Now + 7, 42.0), (Row()["nextPollAt"].Num()!.Value, Row()["pollIntervalS"].Num()!.Value));
    }

    [Fact]
    public void DueCandidatePicksTheStalestAndSkipsTheBlocked()
    {
        var entries = new Dictionary<string, UsageEntry>
        {
            ["1"] = new() { FetchedAt = Now - 500 }, ["2"] = new() { FetchedAt = Now - 900 }, ["3"] = new(),
            ["4"] = new() { Sentinel = "api key" }, ["5"] = new() { AuthDeadStrikes = 1 }, ["6"] = new() { BackoffUntil = Now + 5 },
            ["7"] = new() { HeldUntil = Now + 5 }, ["8"] = new() { FetchedAt = Now - 2000, NextPollAt = Now + 100 },
        };
        string[] all = ["1", "2", "3", "4", "5", "6", "7", "8"];
        Assert.Equal("3", UsageStore.DueCandidate(all, entries, Now)); // never seen first
        entries.Remove("3");
        Assert.Equal("2", UsageStore.DueCandidate(all.Where(s => s != "3"), entries, Now));
        Assert.Null(UsageStore.DueCandidate(["4", "5", "6", "7", "8"], entries, Now));
        entries["8"] = new() { FetchedAt = Now - 2000, NextPollAt = Now + 5 * 86400, PollIntervalS = 180 };
        Assert.Equal("8", UsageStore.DueCandidate(["8"], entries, Now)); // an overslept plan counts as due
        Assert.Null(UsageStore.DueCandidate([], entries, Now));
    }

    [Fact]
    public void PlanOversleepsInterval()
    {
        Assert.False(UsageStore.PlanOversleepsInterval(new UsageEntry(), Now));
        Assert.False(UsageStore.PlanOversleepsInterval(new UsageEntry { NextPollAt = Now + 600, PollIntervalS = 300 }, Now));
        Assert.True(UsageStore.PlanOversleepsInterval(new UsageEntry { NextPollAt = Now + 3600, PollIntervalS = 300 }, Now));
    }

    [Fact]
    public void TolerantReadingOfADamagedRow()
    {
        _home.Write(_store.FilePath, """
            {"schemaVersion": 2, "accounts": {"1": {"email": "a@x.com", "organizationUuid": "", "fetchedAt": "yesterday",
             "lastGood": "x", "consecutiveFailures": "many", "nextPollAt": true, "backoffUntil": null}, "2": "junk"}}
            """);
        var e = Entry();
        Assert.Null(e.FetchedAt);
        Assert.Null(e.LastGood);
        Assert.Equal(0, e.ConsecutiveFailures);
        Assert.Null(e.NextPollAt);
    }

    [Fact]
    public void ALockedStoreRefusesAsPythonDoes()
    {
        _home.World.Clock = new FakeClock();
        Directory.CreateDirectory(_store.CacheDir);
        using var held = new FileLock(Path.Combine(_store.CacheDir, ".usage.lock"));
        Assert.True(held.Acquire());
        var error = Assert.Throws<LockError>(() => _store.Claim(["1"], Ident));
        Assert.Contains("within 10s; another instance may be running", error.Message);
    }
}
