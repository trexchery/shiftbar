// tests/test_usage_pace_json.py: pace, the JSON usage object, account rows and the poll policy.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class PaceAndJsonTests
{
    private const double Day = 86400.0, Fetched = 1_800_000_000.0, Now = 1_000_000.0;
    private static string Iso(double ts, bool fraction = false) =>
        fraction ? PyCompat.IsoFormatUtc(PyCompat.UtcFromUnix(ts)) : JsonOutput.IsoZ(ts);

    private static JsonObject Week(double pct, double elapsed, double fetched = Fetched) =>
        new() { ["pct"] = pct, ["resets_at"] = Iso(fetched + Pace.WeeklyPeriodS - elapsed) };

    [Fact]
    public void OneDayInExpectsAbout14()
    {
        var p = Pace.ComputePace(Week(20, Day), Fetched)!;
        Assert.Equal(100.0 / 7, p.Expected, 6);
        Assert.False(p.Ahead);
    }

    [Fact]
    public void SuppressedInsideTheFirstDayButNotAtExactlyOneDay()
    {
        Assert.Null(Pace.ComputePace(Week(50, Day - 1), Fetched));
        Assert.NotNull(Pace.ComputePace(Week(50, Day), Fetched));
        Assert.Null(Pace.ComputePace(Week(50, 0), Fetched));
    }

    [Fact]
    public void StaleResetManyCyclesOldStillResolves()
    {
        var w = new JsonObject { ["pct"] = 10, ["resets_at"] = Iso(Fetched + 2 * Day - 3 * Pace.WeeklyPeriodS) };
        Assert.Equal(5 * Day, Pace.ComputePace(w, Fetched)!.Elapsed, 3);
    }

    [Fact]
    public void UncomputableInputsGiveNone()
    {
        Assert.Null(Pace.ComputePace(null, Fetched));
        Assert.Null(Pace.ComputePace(new JsonObject { ["pct"] = 5 }, Fetched));
        Assert.Null(Pace.ComputePace(new JsonObject { ["pct"] = "x", ["resets_at"] = Iso(Fetched + Day) }, Fetched));
        Assert.Null(Pace.ComputePace(new JsonObject { ["pct"] = 5, ["resets_at"] = "garbage" }, Fetched));
        Assert.Null(Pace.ComputePace(new JsonObject { ["pct"] = 5, ["resets_at"] = Iso(Fetched + Day) }, null));
    }

    [Fact]
    public void AheadFlagFlipsAtExpectedPlus15()
    {
        var expected = 100.0 * 3 / 7;
        Assert.False(Pace.ComputePace(Week(expected + 14.9, 3 * Day), Fetched)!.Ahead);
        Assert.True(Pace.ComputePace(Week(expected + 15, 3 * Day), Fetched)!.Ahead);
        var behind = Pace.ComputePace(Week(1, 3 * Day), Fetched)!;
        Assert.Equal((false, 1.0), (behind.Ahead, behind.Actual));
    }

    [Fact]
    public void ProjectionIsLinearAndPinsAtFetchTimeWhenFull()
    {
        Assert.Equal(Fetched + 2 * Day, Pace.ProjectedExhaustionTs(Pace.ComputePace(Week(50, 2 * Day), Fetched)!, Fetched)!.Value, 2);
        Assert.Equal(Fetched, Pace.ProjectedExhaustionTs(Pace.ComputePace(Week(100, 2 * Day), Fetched)!, Fetched));
        var idle = Pace.ComputePace(Week(0, 2 * Day), Fetched)!;
        Assert.Null(Pace.ProjectedExhaustionTs(idle, Fetched));
        Assert.True(Pace.WillLastToReset(idle));
    }

    [Fact]
    public void WillLastFlipsExactlyAtExpectedAndCanDifferFromAhead()
    {
        var expected = 100.0 * 2 / 7;
        Assert.True(Pace.WillLastToReset(Pace.ComputePace(Week(expected, 2 * Day), Fetched)!));
        var slightly = Pace.ComputePace(Week(expected + 1, 2 * Day), Fetched)!;
        Assert.False(Pace.WillLastToReset(slightly));
        Assert.False(slightly.Ahead);
    }

    private static string ClockOf(double ts, double now)
    {
        var at = PyCompat.LocalFromUnix(ts);
        return at.Date == PyCompat.LocalFromUnix(now).Date
            ? at.ToString("HH:mm", CultureInfo.InvariantCulture)
            : at.ToString("MMM", CultureInfo.InvariantCulture) + $" {at.Day} " + at.ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    [Fact]
    public void WindowRecomputesCountdownAndClockFromResetsAt()
    {
        var reset = Fetched + 3 * 3600 + 5 * 60 + 30;
        var usage = new JsonObject
        {
            ["five_hour"] = new JsonObject { ["pct"] = 12.5, ["resets_at"] = Iso(reset, true), ["countdown"] = "OLD", ["clock"] = "OLD" },
        };
        var w = JsonOutput.UsageToJson(usage, now: Fetched)["fiveHour"]!;
        Assert.Equal(12.5, w["pct"].Num());
        Assert.Equal(usage["five_hour"]!["resets_at"].Str(), w["resetsAt"].Str());
        Assert.Equal("3h 5m", w["countdown"].Str());
        Assert.Equal(ClockOf(reset, Fetched), w["clock"].Str());
    }

    [Theory]
    [InlineData(2 * 86400 + 3 * 3600 + 59, "2d 3h")]
    [InlineData(59 * 60 + 59, "59m")]
    [InlineData(-500, "0m")]
    public void CountdownFormats(int seconds, string expected)
    {
        var usage = new JsonObject { ["five_hour"] = new JsonObject { ["pct"] = 1, ["resets_at"] = Iso(Fetched + seconds) } };
        Assert.Equal(expected, JsonOutput.UsageToJson(usage, now: Fetched)["fiveHour"]!["countdown"].Str());
    }

    [Fact]
    public void ClockUsesMonthDayForAnotherDate()
    {
        var reset = Fetched + 5 * Day;
        var usage = new JsonObject { ["five_hour"] = new JsonObject { ["pct"] = 1, ["resets_at"] = Iso(reset) } };
        Assert.Equal(ClockOf(reset, Fetched), JsonOutput.UsageToJson(usage, now: Fetched)["fiveHour"]!["clock"].Str());
    }

    [Fact]
    public void MissingResetFallsBackToCachedStringsOrOmits()
    {
        var cached = JsonOutput.UsageToJson(PyJson.Parse("{\"five_hour\": {\"pct\": 1, \"countdown\": \"1h 0m\", \"clock\": \"10:00\"}}"));
        Assert.Equal("{\"fiveHour\": {\"pct\": 1, \"countdown\": \"1h 0m\", \"clock\": \"10:00\"}}", PyJson.Dumps(cached));
        Assert.Equal("{\"fiveHour\": {\"pct\": 1}}", PyJson.Dumps(JsonOutput.UsageToJson(PyJson.Parse("{\"five_hour\": {\"pct\": 1}}"))));
        Assert.Equal("{}", PyJson.Dumps(JsonOutput.UsageToJson(new JsonObject())));
    }

    [Fact]
    public void PaceOnlyOnWeeklyWindowsAndOnlyWithAFetchTime()
    {
        var scoped = Week(10, 3 * Day);
        scoped["name"] = "Fable";
        var usage = new JsonObject
        {
            ["five_hour"] = new JsonObject { ["pct"] = 90, ["resets_at"] = Iso(Fetched + 3600) },
            ["seven_day"] = Week(60, 3 * Day),
            ["scoped"] = new JsonArray((JsonNode)scoped),
            ["spend"] = new JsonObject { ["used"] = 12.5, ["limit"] = 50.0, ["pct"] = 25.0, ["currency"] = "EUR" },
        };
        var result = JsonOutput.UsageToJson(usage, Fetched, now: Fetched);
        var seven = result["sevenDay"]!.AsObject();
        Assert.True(seven.ContainsKey("expectedPct") && seven.ContainsKey("aheadOfPace") && seven.ContainsKey("willLastToReset"));
        Assert.Equal(PyCompat.Round(100.0 * 3 / 7, 1), seven["expectedPct"].Num());
        Assert.True(seven["aheadOfPace"].Bool());
        Assert.Equal("Fable", result["scoped"]![0]!["name"].Str());
        Assert.True(result["scoped"]![0]!.AsObject().ContainsKey("aheadOfPace"));
        Assert.False(result["fiveHour"]!.AsObject().ContainsKey("aheadOfPace"));
        Assert.False(result["spend"]!.AsObject().ContainsKey("aheadOfPace"));
        Assert.Equal((12.5, "EUR"), (result["spend"]!["used"].Num(), result["spend"]!["currency"].Str()));
        Assert.False(JsonOutput.UsageToJson(usage, now: Fetched)["sevenDay"]!.AsObject().ContainsKey("aheadOfPace"));
        var soon = new JsonObject { ["seven_day"] = Week(60, Day / 2) };
        Assert.False(JsonOutput.UsageToJson(soon, Fetched)["sevenDay"]!.AsObject().ContainsKey("aheadOfPace"));
    }

    [Fact]
    public void ProjectedExhaustionIsIsoZAndOmittedWithoutBurn()
    {
        var full = JsonOutput.UsageToJson(new JsonObject { ["seven_day"] = Week(50, 2 * Day) }, Fetched)["sevenDay"]!;
        Assert.Equal(Iso(Fetched + 2 * Day), full["projectedExhaustionAt"].Str());
        var idle = JsonOutput.UsageToJson(new JsonObject { ["seven_day"] = Week(0, 2 * Day) }, Fetched)["sevenDay"]!.AsObject();
        Assert.False(idle.ContainsKey("projectedExhaustionAt"));
    }

    [Fact]
    public void UsageFromJsonRoundTripsMeasuredFieldsOnly()
    {
        var usage = new JsonObject
        {
            ["five_hour"] = new JsonObject { ["pct"] = 5, ["resets_at"] = Iso(Fetched + 100) },
            ["scoped"] = new JsonArray((JsonNode)new JsonObject { ["name"] = "Opus", ["pct"] = 3 }),
        };
        var document = JsonOutput.UsageToJson(usage, Fetched);
        var back = JsonOutput.UsageFromJson(document);
        Assert.Equal(5.0, back["five_hour"]!["pct"].Num());
        Assert.Equal(document["fiveHour"]!["resetsAt"].Str(), back["five_hour"]!["resets_at"].Str());
        Assert.Equal("Opus", back["scoped"]![0]!["name"].Str());
        Assert.False(back["scoped"]![0]!.AsObject().ContainsKey("expectedPct"));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"fiveHour\": null}")]
    [InlineData("{\"fiveHour\": {\"pct\": -1}}")]
    [InlineData("{\"fiveHour\": {\"pct\": true}}")]
    [InlineData("{\"fiveHour\": {\"pct\": Infinity}}")]
    [InlineData("{\"fiveHour\": {\"pct\": 1, \"resetsAt\": \"nope\"}}")]
    [InlineData("{\"fiveHour\": {\"pct\": 1, \"resetsAt\": 5}}")]
    [InlineData("{\"scoped\": {\"a\": 1}}")]
    [InlineData("{\"scoped\": [{\"pct\": 1, \"name\": \"\"}]}")]
    [InlineData("{\"spend\": {\"pct\": 1, \"used\": 1}}")]
    [InlineData("{\"spend\": {\"pct\": 1, \"used\": 1, \"limit\": 2}}")]
    public void UsageFromJsonRejects(string bad) => Assert.Throws<ValueError>(() => JsonOutput.UsageFromJson(PyJson.Parse(bad)));

    [Fact]
    public void UsageFromJsonAcceptsNullResetAndZ()
    {
        var result = JsonOutput.UsageFromJson(PyJson.Parse(
            "{\"fiveHour\": {\"pct\": 1, \"resetsAt\": null}, \"sevenDay\": {\"pct\": 2, \"resetsAt\": \"2030-01-01T00:00:00Z\"}}"));
        Assert.False(result["five_hour"]!.AsObject().ContainsKey("resets_at"));
        Assert.EndsWith("Z", result["seven_day"]!["resets_at"].Str());
    }

    [Fact]
    public void UsageFieldsStatusMapping()
    {
        var cases = new (object? Entry, string Status)[]
        {
            (new JsonObject { ["five_hour"] = new JsonObject { ["pct"] = 1 } }, "ok"),
            (JsonOutput.UsageTokenExpired, "token_expired"), (JsonOutput.UsageApiKey, "api_key"),
            (JsonOutput.UsageKeychainUnavailable, "keychain_unavailable"), (JsonOutput.UsageReloginRequired, "relogin_required"),
            (JsonOutput.UsageForeignCredential, "foreign_credential"), (JsonOutput.UsageNoCredentials, "no_credentials"),
            ("something else", "no_credentials"), (null, "unavailable"),
        };
        foreach (var (entry, status) in cases)
        {
            var (s, usage) = JsonOutput.UsageFields(entry, Fetched);
            Assert.Equal(status, s);
            Assert.Equal(status == "ok", usage is not null);
        }
    }

    private static JsonObject Ok() => new() { ["five_hour"] = new JsonObject { ["pct"] = 1 } };

    [Fact]
    public void AccountRowOptionalKeysOnlyWhenSet()
    {
        var plain = JsonOutput.AccountRow(1, "a@x.com", "", "", true, Ok(), usageFetchedAt: Fetched, usageAgeS: 12.34);
        Assert.False(plain["isOrganization"].Bool());
        Assert.Equal(12.3, plain["usageAgeSeconds"].Num());
        Assert.Equal(Iso(Fetched), plain["usageFetchedAt"].Str());
        foreach (var key in new[] { "alias", "disabled", "loginExpiresAt", "lastGoodUsage" }) Assert.False(plain.ContainsKey(key));
        var full = JsonOutput.AccountRow(2, "b@x.com", "Org", "uuid-1", false, Ok(), usageFetchedAt: Fetched, usageAgeS: 1,
            alias: "work", disabled: true, loginExpiresAt: 1_900_000_000_000);
        Assert.True(full["isOrganization"].Bool());
        Assert.Equal("work", full["alias"].Str());
        Assert.True(full["disabled"].Bool());
        Assert.Equal(Iso(1_900_000_000), full["loginExpiresAt"].Str());
    }

    [Fact]
    public void UnavailableRowCarriesLastGoodAndErrorWithRetryOnlyWhileBackingOff()
    {
        var good = new JsonObject { ["five_hour"] = new JsonObject { ["pct"] = 40 } };
        JsonObject Row(object? entry, double until) => JsonOutput.AccountRow(1, "a@x.com", "", "", true, entry,
            usageFetchedAt: Fetched - 4000, usageAgeS: 4000, lastGoodUsage: good, lastError: "http-429", now: Fetched, backoffUntil: until);
        var live = Row(null, Fetched + 60);
        Assert.Equal("unavailable", live["usageStatus"].Str());
        Assert.True(live.ContainsKey("usage") && live["usage"] is null);
        Assert.Equal(40, live["lastGoodUsage"]!["fiveHour"]!["pct"].Num());
        Assert.Equal(4000.0, live["lastGoodAgeSeconds"].Num());
        Assert.Equal(("http-429", Iso(Fetched + 60)), (live["usageError"].Str(), live["usageRetryAt"].Str()));
        var lapsed = Row(null, Fetched - 1);
        Assert.False(lapsed.ContainsKey("usageRetryAt"));
        Assert.Equal("http-429", lapsed["usageError"].Str());
        var explained = Row(JsonOutput.UsageTokenExpired, Fetched + 60);
        Assert.False(explained.ContainsKey("usageError"));
        Assert.True(explained.ContainsKey("lastGoodUsage"));
        Assert.Empty(JsonOutput.LastGoodUsageFields(null, Fetched, 1));
        Assert.Empty(JsonOutput.LastGoodUsageFields(good, null, 1));
    }

    [Fact]
    public void StatusSwitchListAndErrorShapes()
    {
        var row = JsonOutput.StatusActive(1, "a@x.com", "", "", Ok(), usageFetchedAt: Fetched, usageAgeS: 0);
        Assert.True(row["managed"].Bool());
        foreach (var key in new[] { "active", "disabled", "loginExpiresAt" }) Assert.False(row.ContainsKey(key));
        Assert.Equal("{\"schemaVersion\": 1, \"active\": null}", PyJson.Dumps(JsonOutput.StatusPayload(null)));
        Assert.Equal(3, JsonOutput.StatusPayload(row, 3)["totalManagedAccounts"].Int());
        var a = JsonOutput.AccountRef(1, "a@x.com");
        var b = JsonOutput.AccountRef(2, "b@x.com");
        Assert.True(JsonOutput.SwitchPayload(a, b, "best", "switched", "m")["switched"].Bool());
        var noop = JsonOutput.SwitchPayload(a, a, "best", "already-best", "m");
        Assert.False(noop["switched"].Bool());
        Assert.Empty(noop["warnings"]!.AsArray());
        Assert.Equal("{\"schemaVersion\": 1, \"activeAccountNumber\": null, \"accounts\": []}", PyJson.Dumps(JsonOutput.ListPayload(null, [])));
        Assert.Equal("[\"a\", \"b\"]", PyJson.Dumps(JsonOutput.ListPayload(1, [], unclaimed: ["b", "a"])["unclaimedCredentials"]));
        var envelope = JsonOutput.ErrorEnvelope(new ValueError("boom"));
        Assert.Equal("{\"schemaVersion\": 1, \"error\": {\"type\": \"ValueError\", \"message\": \"boom\"}}", PyJson.Dumps(envelope));
        Assert.DoesNotContain("\n", JsonOutput.Dumps(envelope, compact: true));
        Assert.True(JsonOutput.Dumps(envelope).Count(c => c == '\n') > 1);
    }

    // ---- poll policy --------------------------------------------------------------------------

    private static JsonObject U5(double pct, double? reset = null)
    {
        var w = new JsonObject { ["pct"] = pct };
        if (reset is { } r) w["resets_at"] = Iso(r);
        return new JsonObject { ["five_hour"] = w };
    }

    private static (double Next, double Interval) Plan(double? previous, JsonNode? before, JsonNode? after, bool active = true,
        bool recent = false) =>
        PollPolicy.PlanAfterFetch(previous, before, after, active, 90, [], recent, Now, () => 0.5);

    [Fact]
    public void FirstFetchUsesDefaultsAndUnknownPctDoesToo()
    {
        Assert.Equal((Now + 180, 180), Plan(null, null, U5(10)));
        Assert.Equal((Now + 300, 300), Plan(null, null, U5(10), active: false));
        Assert.Equal(300, Plan(240, U5(10), new JsonObject(), active: false).Interval);
    }

    [Fact]
    public void UnmovedDecaysToTheCeilingAndMovementHalvesWithAFloor()
    {
        Assert.Equal(270, Plan(180, U5(10), U5(10.5)).Interval);
        Assert.Equal(300, Plan(270, U5(10), U5(10)).Interval);
        Assert.Equal(600, Plan(600, U5(10), U5(10), active: false).Interval);
        Assert.Equal(180, Plan(300, U5(10), U5(20)).Interval);
        Assert.Equal(300, Plan(600, U5(10), U5(20), active: false).Interval);
    }

    [Fact]
    public void UrgentOnlyForTheActiveInTheBandWithoutARecent429()
    {
        Assert.Equal(60, Plan(180, U5(80), U5(81)).Interval);
        Assert.Equal(180, Plan(180, U5(60), U5(61)).Interval);
        Assert.NotEqual(60, Plan(180, U5(80), U5(81), active: false).Interval);
        Assert.NotEqual(60, Plan(180, U5(80), U5(81), recent: true).Interval);
        Assert.Equal(180, Plan(60, U5(81), U5(81)).Interval);
    }

    [Fact]
    public void Recent429FloorsGrowsAndCaps()
    {
        Assert.Equal(360, Plan(180, U5(10), U5(10), recent: true).Interval);
        Assert.Equal(540, Plan(360, U5(10), U5(10), recent: true).Interval);
        Assert.Equal(1800, Plan(1500, U5(10), U5(10), recent: true).Interval);
    }

    [Fact]
    public void ExhaustedKeepsAProbeButIsPulledToAnImminentReset()
    {
        Assert.Equal(600, Plan(180, U5(100), U5(100)).Interval);
        Assert.Equal(Now + 600, Plan(180, U5(100), U5(100, Now + 5000)).Next);
        Assert.Equal(Now + 160, Plan(180, U5(100), U5(100, Now + 100)).Next);
    }

    [Fact]
    public void NextPollNeverLaterThanResetPlusSlack()
    {
        Assert.Equal(Now + 90, Plan(180, U5(10), U5(10, Now + 30)).Next);
        Assert.Equal(Now + 270, Plan(180, U5(10), U5(10, Now - 30)).Next);
        Assert.Equal(Now + 180, Plan(null, null, U5(10, Now - 30)).Next);
    }

    [Fact]
    public void ScopedModelsCountOnlyWhenNamed()
    {
        var usage = PyJson.Parse("{\"five_hour\": {\"pct\": 10}, \"scoped\": [{\"name\": \"Fable\", \"pct\": 70}]}");
        Assert.Equal(10, PollPolicy.BindingPct(usage));
        Assert.Equal(70, PollPolicy.BindingPct(usage, ["fable"]));
        Assert.Equal(70, PollPolicy.BindingPct(usage, ["all"]));
        Assert.Null(PollPolicy.BindingPct(new JsonObject()));
    }

    [Fact]
    public void JitterStaysWithinTenPercent()
    {
        var low = PollPolicy.PlanAfterFetch(null, null, U5(1), true, 90, [], false, Now, () => 0.0);
        var high = PollPolicy.PlanAfterFetch(null, null, U5(1), true, 90, [], false, Now, () => 1.0);
        Assert.Equal(Now + 162, low.NextPollAt, 6);
        Assert.Equal(Now + 198, high.NextPollAt, 6);
    }

    [Fact]
    public void BudgetSustainedFloorStaysUnderTheHourlyCap()
    {
        double? interval = null;
        var polls = 0;
        for (var t = 0.0; t < 3600; polls++)
        {
            interval = PollPolicy.PlanAfterFetch(interval, U5(50), U5(50), true, 90, [], false, t, () => 0.0).Interval;
            t += interval.Value * 0.9;
        }
        Assert.True(polls <= 28);
    }

    [Fact]
    public void PacerSleepsBetweenCallsAndStopsAfterTheSpread()
    {
        using var home = new TestHome();
        home.World.UsageGapS = [7.0, 7.0];
        var pace = PollPolicy.Pacer();
        for (var i = 0; i < 8; i++) pace();
        Assert.Equal([7.0, 7.0, 7.0, 7.0, 2.0], home.Clock.Sleeps);
        home.World.UsageGapS = [];
        home.Clock.Sleeps.Clear();
        var other = PollPolicy.Pacer();
        other();
        other();
        Assert.Empty(home.Clock.Sleeps);
    }
}
