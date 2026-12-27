// The same commands on both engines: stats-sync, auto, list (--refresh, --token-status, --json), status and
// import-usage, with their failures.
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

/// <summary>Both engines on one made-up home, as during an update.</summary>
internal sealed class BothEngines : IDisposable
{
    private readonly TestHome _home;
    private readonly LocalServer _server;
    private readonly Dictionary<string, string> _env;

    /// <param name="home">Made with fixedClock: false, and seeded.</param>
    public BothEngines(TestHome home)
    {
        _home = home;
        _server = new LocalServer(home.Server);
        _env = TestHome.Environment(home.Root, home.Home);
        _env["CSWAP_TEST_SERVER"] = _server.Url;
        _env["CSWAP_TEST_SECRETS"] = Path.Combine(home.Root, "secrets.json");
        _env["CSWAP_TEST_FORBIDDEN"] = string.Join(Path.PathSeparator, Guard.Forbidden);
        _env["NO_PROXY"] = "127.0.0.1,localhost";
    }

    public (int Code, string Out, string Err) Python(params string[] argv)
    {
        var wrapper = Path.Combine(AppContext.BaseDirectory, "parity", "py_engine.py");
        var (code, output, error) = Tests.Python.Run(new[] { wrapper }.Concat(argv), _env, _home.Cwd);
        return (code, output.Replace("\r\n", "\n"), error.Replace("\r\n", "\n"));
    }

    public void Dispose() => _server.Dispose();
}

/// <summary>stats-sync, and what `auto` says before it looks at any account.</summary>
public sealed class UsageParityTests
{
    private const string Cache = ".claude/stats-cache.json";

    private static string Turn(string ts, string uuid, string? model = null, int tools = 0, bool sidechain = false)
    {
        var entry = new JsonObject { ["type"] = model is null ? "user" : "assistant", ["timestamp"] = ts, ["uuid"] = uuid };
        if (sidechain) entry["isSidechain"] = true;
        if (model is not null)
            entry["message"] = new JsonObject
            {
                ["model"] = model,
                ["usage"] = new JsonObject
                {
                    ["input_tokens"] = 1000, ["output_tokens"] = 2000, ["cache_read_input_tokens"] = 3,
                    ["cache_creation_input_tokens"] = 4.5,
                },
                ["content"] = PyJson.Arr(Enumerable.Range(0, tools).Select(_ => (JsonNode?)new JsonObject { ["type"] = "tool_use" })),
            };
        return PyJson.Dumps(entry);
    }

    private static string Session(string day, string prefix, string model = "claude-x", int tools = 1) => string.Join("\n",
        Turn($"{day}T10:00:00.000Z", prefix + "u"), Turn($"{day}T10:00:30.500Z", prefix + "a", model, tools),
        "{broken", "{\"type\": \"progress\"}", Turn($"{day}T11:30:00+02:00", prefix + "b", "<synthetic>"), "");

    private static void Side(TestHome h, int n, string name, string text) =>
        h.Write($".claude-swap-backup/sessions/{n}-a{n}_x.com/projects/C--w/{name}", text);

    private static void Mine(TestHome h, string name, string text) => h.Write($".claude/projects/C--w/{name}", text);

    private static string Stats(string computed, string extra = "") => """
        {"version": 5, "lastComputedDate": "COMPUTED",
         "dailyActivity": [{"date": "2026-11-01", "messageCount": 5, "sessionCount": 1, "toolCallCount": 0}],
         "dailyModelTokens": [{"date": "2026-11-01", "tokensByModel": {"claude-x": 10}}],
         "dailyModelTokensVersion": 5,
         "modelUsage": {"claude-x": {"inputTokens": 10, "outputTokens": 0, "cacheReadInputTokens": 0, "cacheCreationInputTokens": 0, "costUSD": 1.5}},
         "totalSessions": 1, "totalMessages": 5, "hourCounts": {"9": 1}EXTRA}
        """.Replace("COMPUTED", computed).Replace("EXTRA", extra);

    private static void Backfill(TestHome h)
    {
        h.Write(Cache, Stats("2026-11-02", ", \"unknown\": [1.0, \"é\"]"));
        Side(h, 1, "s1.jsonl", Session("2026-11-01", "p"));
        Side(h, 1, "s1/subagents/agent-1.jsonl", Turn("2026-11-01T10:05:00.000Z", "s", "mödel", 3, sidechain: true));
    }

    [Fact]
    public void StatsSyncBackfillsOnceThenSaysNothingNew() => Parity.Same(new Case(
        ["stats-sync"], ["stats-sync"], ["stats-sync", "--json"]) { Seed = Backfill });

    [Fact]
    public void StatsSyncAsJson() => Parity.Same(new Case(["stats-sync", "--json"], ["stats-sync", "--dry-run"]) { Seed = Backfill });

    [Fact]
    public void StatsSyncDryRun() => Parity.Same(new Case(
        ["stats-sync", "--dry-run"], ["stats-sync", "--dry-run", "--json"]) { Seed = Backfill });

    [Fact]
    public void StatsSyncWithoutACacheTakesEverything() => Parity.Same(new Case(["stats-sync", "--json"], ["stats-sync"])
    {
        Seed = h =>
        {
            Mine(h, "m.jsonl", Session("2026-10-01", "m"));
            Mine(h, "s.jsonl", Session("2026-10-02", "p"));
            Side(h, 1, "s.jsonl", Session("2026-10-02", "p") + Turn("2026-10-03T10:00:00Z", "q"));
            Side(h, 2, "o.jsonl", Session("2026-10-04", "o", "claude-y"));
            Side(h, 3, "o.jsonl", Session("2026-10-04", "o", "claude-y") + Turn("2026-10-04T12:00:00Z", "r", "claude-y"));
        },
    });

    [Fact]
    public void StatsSyncReadsAProfilesOwnCache() => Parity.Same(new Case(["stats-sync", "--json"])
    {
        Seed = h =>
        {
            h.Write(Cache, Stats("2026-11-02"));
            Side(h, 1, "s1.jsonl", Session("2026-11-01", "p"));
            File.SetLastWriteTimeUtc(h.Store("sessions", "1-a1_x.com", "projects", "C--w", "s1.jsonl"),
                new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc));
            h.Write(".claude-swap-backup/sessions/1-a1_x.com/stats-cache.json", """
                {"version": 5, "dailyModelTokensVersion": 5, "lastComputedDate": "2026-11-01",
                 "dailyActivity": [{"date": "2026-10-20", "messageCount": 30, "sessionCount": 2, "toolCallCount": 4}],
                 "dailyModelTokens": [{"date": "2026-10-20", "tokensByModel": {"claude-y": 300}},
                                      {"date": "2026-11-01", "tokensByModel": {"claude-y": 100}}],
                 "modelUsage": {"claude-y": {"inputTokens": 101, "outputTokens": 205, "cacheReadInputTokens": 0, "cacheCreationInputTokens": 0}},
                 "totalSessions": 3, "totalMessages": 34, "hourCounts": {"8": 3},
                 "longestSession": {"sessionId": "gone", "duration": 9000000.0, "timestamp": "2026-10-20T08:00:00.000Z"},
                 "firstSessionDate": "2026-10-20T08:00:00.000Z"}
                """);
        },
    });

    [Theory]
    [InlineData("{")]
    [InlineData("[1]")]
    [InlineData("{\"version\": 6}")]
    [InlineData("{\"version\": \"five\"}")]
    public void StatsSyncLeavesAnotherCacheAlone(string cache) => Parity.Same(new Case(["stats-sync"], ["stats-sync", "--json"])
    {
        Seed = h =>
        {
            h.Write(Cache, cache);
            Side(h, 1, "s1.jsonl", Session("2026-11-01", "p"));
        },
    });

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"days\": {\"2026-11-01\": {}}}")]
    public void StatsSyncStopsOnADamagedLedger(string ledger) => Parity.Same(new Case(["stats-sync"], ["stats-sync", "--json"])
    {
        Seed = h =>
        {
            Backfill(h);
            h.Write(".claude-swap-backup/stats-merge.json", ledger);
        },
    });

    [Fact]
    public void StatsSyncWithoutProfiles() => Parity.Same(new Case(["stats-sync"], ["stats-sync", "--json"]));

    /// <summary>One lock, held here: the C# engine holds it and both engines must find it taken.</summary>
    [Fact]
    public void StatsSyncStandsBackForARunningOneInEitherEngine()
    {
        using var home = new TestHome(fixedClock: false);
        Backfill(home);
        using var held = new FileLock(home.Store(".stats-sync.lock"));
        Assert.True(held.Acquire());
        using var python = new BothEngines(home);
        foreach (var argv in new[] { new[] { "stats-sync" }, ["stats-sync", "--json"] })
        {
            var mine = home.Run(argv);
            var theirs = python.Python(argv);
            Assert.Equal((theirs.Code, theirs.Out, theirs.Err), (mine.Code, mine.Out, mine.Err));
        }
    }

    [Fact]
    public void StatsSyncHelpAndRefusals() => Parity.Same(new Case(
        ["stats-sync", "--help"], ["stats-sync", "--bogus"], ["stats-sync", "extra"], ["stats-sync", "--dry"]));

    [Fact]
    public void AutoHelpAndRefusals() => Parity.Same(new Case(
        ["auto", "--help"], ["auto", "-h"], ["auto", "--bogus"], ["auto", "--interval", "x"], ["auto", "--threshold"],
        ["auto", "--switch-buffer", "1.5"], ["auto", "--strategy", "worst"], ["auto", "extra"]));
}

/// <summary>The commands that collect usage.</summary>
public sealed class UsageCommandParityTests
{
    // Ten days and 2678 s ahead: the countdown stays "10d 0h" and the pace's expected percent stays in the
    // middle of a rounding step while both engines run.
    private static readonly string Soon = JsonOutput.IsoZ(new RealClock().Time() + 10 * 86400 + 2678);

    // A weekly window at 0 or 100 keeps every projected time either absent or "now", which the comparison forgives.
    private static JsonObject Usage(double five, double seven = 0) => new()
    {
        ["five_hour"] = new JsonObject { ["utilization"] = five, ["resets_at"] = Soon },
        ["seven_day"] = new JsonObject { ["utilization"] = seven, ["resets_at"] = Soon },
        ["extra_usage"] = new JsonObject
        {
            ["is_enabled"] = true, ["used_credits"] = 250, ["monthly_limit"] = 1000, ["utilization"] = 25, ["currency"] = "EUR",
        },
        ["limits"] = new JsonArray(new JsonObject
        {
            ["percent"] = 100, ["resets_at"] = Soon,
            ["scope"] = new JsonObject { ["model"] = new JsonObject { ["display_name"] = "Opus" } },
        }),
    };

    private static void Two(TestHome h)
    {
        // Python pauses between the requests of one pass; the same order needs a pause here too.
        h.World.UsageGapS = [0.7, 0.7];
        h.Claude.Managed(1, "a@example.com", alias: "work", tag: "live-a@example.com").Managed(2, "b@example.com", org: "org-2")
            .Live("a@example.com");
    }

    /// <summary>Usage by account: the answer depends on the bearer token.</summary>
    private static Action<FakeServer> Answers(double first = 40, double second = 10, int status = 200) => s =>
        s.On(Oauth.UsageUrl, r => status != 200
            ? FakeReply.Json(new JsonObject { ["error"] = "no" }, status)
            : FakeReply.Json(Usage(r.Header("Authorization") == "Bearer at-2" ? second : first)));

    private static readonly string[][] Every =
    [
        ["list"], ["list", "--json"], ["list", "--refresh"], ["list", "--token-status"], ["list", "--refresh", "--token-status"],
        ["ls", "--json", "--refresh"], ["status"], ["status", "--json"],
    ];

    [SwitcherFact]
    public void ListAndStatusInEveryForm() => Parity.Same(new Case(Every) { Seed = Two, Routes = Answers() });

    [SwitcherFact]
    public void ListWithoutAccounts() => Parity.Same(new Case(["list"], ["list", "--json"], ["list", "--token-status"],
        ["list", "--refresh"], ["status"], ["status", "--json"]) { Stdin = "n\n" });

    [SwitcherFact]
    public void ListWithoutALoginOrWithAStranger() => Parity.Same(new Case(["list"], ["status"], ["status", "--json"])
    {
        Seed = h =>
        {
            h.World.UsageGapS = [0.7, 0.7];
            h.Claude.Managed(1, "a@example.com").Managed(2, "b@example.com");
        },
        Routes = Answers(),
    });

    [SwitcherFact]
    public void StatusOfAnUnmanagedLogin() => Parity.Same(new Case(["status"], ["status", "--json"], ["list", "--json"])
    {
        Seed = h => h.Claude.Managed(1, "a@example.com").Live("zed@example.com"), Routes = Answers(),
    });

    [Theory]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(401)]
    public void ServerErrors(int status)
    {
        if (Built.Missing() is { Length: > 0 }) return; // waits for the switcher, as the other cases here say
        Parity.Same(new Case(["list", "--json"], ["list"], ["status"]) { Seed = Two, Routes = Answers(status: status) });
    }

    [SwitcherFact]
    public void AnExpiredIdleLoginIsRefreshedOnce() => Parity.Same(new Case(["list", "--json"], ["list", "--token-status"])
    {
        Seed = h =>
        {
            Two(h);
            Expire(h, 2, "b@example.com");
        },
        Routes = s =>
        {
            Answers()(s);
            s.On(Oauth.TokenUrl, new JsonObject { ["access_token"] = "at-2", ["refresh_token"] = "rt-2b", ["expires_in"] = 600 });
        },
    });

    [Theory]
    [InlineData(400, "invalid_grant")]
    [InlineData(400, "invalid_client")]
    [InlineData(503, "busy")]
    public void ARefusedRefresh(int status, string error)
    {
        if (Built.Missing() is { Length: > 0 }) return;
        Parity.Same(new Case(["list", "--json"], ["list"], ["list", "--refresh"])
        {
            Seed = h =>
            {
                Two(h);
                Expire(h, 2, "b@example.com");
            },
            Routes = s =>
            {
                Answers()(s);
                s.On(Oauth.TokenUrl, new JsonObject { ["error"] = error }, status);
            },
        });
    }

    private static void Expire(TestHome h, int number, string email)
    {
        var text = Made.Creds(number.ToString(), expiresAt: 1000);
        if (h.Platform == Platform.MacOS) h.Keychain.Data[("claude-swap", $"account-{number}-{email}")] = text;
        else h.Write(h.Store("credentials", $".creds-{number}-{email}.enc"), Dpapi.Seal(text));
    }

    /// <summary>One command a case: a new process each time, as far as the log's first lines go.</summary>
    [Theory]
    [InlineData("list")]
    [InlineData("status")]
    public void DamagedFiles(string command)
    {
        if (Built.Missing() is { Length: > 0 }) return;
        Parity.Same(new Case([command, "--json"])
        {
            Seed = h =>
            {
                Two(h);
                h.Write(".claude-swap-backup/cache/usage.json", "{broken");
                h.Write(".claude-swap-backup/settings.json", "[1]");
            },
            Routes = Answers(),
        });
    }

    [SwitcherFact]
    public void ADamagedRoster() => Parity.Same(new Case(["list"], ["list", "--json"], ["status"], ["status", "--json"],
        ["list", "--refresh"], ["auto", "--once", "--json"])
    {
        Seed = h => h.Write(".claude-swap-backup/sequence.json", "{broken"),
    });

    [SwitcherFact]
    public void ALockedUsageCacheStopsBothEngines()
    {
        using var home = new TestHome(fixedClock: false);
        Two(home);
        Answers()(home.Server);
        using var held = new FileLock(home.Store("cache", ".usage.lock"));
        Assert.True(held.Acquire());
        using var python = new BothEngines(home);
        var mine = home.Run("list", "--json");
        var theirs = python.Python("list", "--json");
        Assert.Equal(theirs.Code, mine.Code);
        var normalize = new Normalize(home.Root, new RealClock().Time());
        Assert.Equal(normalize.Content(theirs.Out), normalize.Content(mine.Out));
        Assert.Empty(home.Server.Requests); // neither asked without a lease
    }

    private static readonly double Started = Math.Floor(new RealClock().Time());

    /// <summary>A stored reading: fetched `age` seconds before now, next poll `due` seconds from now.</summary>
    private static JsonObject Stored(string email, string org, double age, double due, double pct, JsonObject? more = null)
    {
        var now = Started; // one moment for both sides' seeds
        var row = new JsonObject
        {
            ["email"] = email, ["organizationUuid"] = org, ["fetchedAt"] = now - age,
            ["lastGood"] = new JsonObject { ["five_hour"] = new JsonObject { ["pct"] = pct, ["resets_at"] = Soon } },
            ["nextPollAt"] = now + due, ["pollIntervalS"] = 300.0,
        };
        foreach (var (key, value) in more ?? []) row[key] = value?.DeepClone();
        return row;
    }

    private static void Readings(TestHome h, JsonObject first, JsonObject second) => h.Write(".claude-swap-backup/cache/usage.json",
        PyJson.Dumps(new JsonObject { ["schemaVersion"] = 2, ["accounts"] = new JsonObject { ["1"] = first, ["2"] = second } }));

    [SwitcherFact]
    public void RefreshBeatsThePlanButNotABackoff() => Parity.Same(new Case(["list", "--json"], ["list", "--refresh", "--json"])
    {
        Seed = h =>
        {
            Two(h);
            Readings(h, Stored("a@example.com", "", 200, 500, 30),
                Stored("b@example.com", "org-2", 4000, 500, 60, new JsonObject
                {
                    ["consecutiveFailures"] = 2, ["lastError"] = "http-500",
                    ["backoffUntil"] = Started + 500,
                }));
        },
        Routes = Answers(),
    });

    [SwitcherFact]
    public void EveryNoteARowCanCarry() => Parity.Same(new Case(["list"], ["list", "--json"], ["status"])
    {
        Seed = h =>
        {
            h.World.UsageGapS = [0.7, 0.7];
            h.Claude.Managed(1, "a@example.com", tag: "live-a@example.com").Managed(2, "b@example.com").Managed(3, "c@example.com", tag: "2")
                .Live("a@example.com");
            Readings(h, Stored("a@example.com", "", 100_000, 500, 30, new JsonObject { ["lastError"] = "consume-busy",
                    ["consecutiveFailures"] = 1, ["backoffUntil"] = Started + 500 }),
                Stored("b@example.com", "", 100_000, 500, 55, new JsonObject { ["authDeadStrikes"] = 1,
                    ["struckFingerprint"] = Oauth.CredentialFingerprint(Made.Creds("2")) }));
            File.Delete(h.Store("configs", ".claude-config-3-c@example.com.json"));
            h.Write($".claude/sessions/{Environment.ProcessId}.json", PyJson.Dumps(new JsonObject
            {
                ["pid"] = Environment.ProcessId, ["sessionId"] = "s", ["cwd"] = h.Cwd, ["startedAt"] = 1, ["entrypoint"] = "claude-vscode",
            }));
            h.Write(".claude/ide/1234.lock", PyJson.Dumps(new JsonObject
            {
                ["pid"] = Environment.ProcessId, ["ideName"] = "Visual Studio Code", ["workspaceFolders"] = PyJson.Strings([h.Home]),
            }));
        },
        Routes = Answers(),
    });

    private static readonly string[] Once = ["auto", "--once", "--json"];

    [SwitchingFact]
    public void AutoBelowTheLine() => Parity.Same(new Case(Once, ["auto", "--once", "--json", "--debug"])
    {
        Seed = Two, Routes = Answers(40, 10),
    });

    [SwitchingFact]
    public void AutoDryRun() => Parity.Same(new Case(["auto", "--once", "--json", "--dry-run", "--threshold", "70", "--model", "opus"])
    {
        Seed = Two, Routes = Answers(95, 10),
    });

    [SwitchingFact]
    public void AutoSwitchesThenHolds() => Parity.Same(new Case(Once, Once,
        ["auto", "--once", "--json", "--cooldown", "3600", "--switch-buffer", "0", "--interval", "15", "--no-include-api-key-accounts"])
    {
        Seed = Two, Routes = Answers(95, 10),
    });

    [SwitchingFact]
    public void AutoConsumeFirstAndAllExhausted() => Parity.Same(new Case(
        ["auto", "--once", "--json", "--strategy", "consume-first"], ["auto", "--once", "--json", "--threshold", "99.9"])
    {
        Seed = Two, Routes = Answers(40, 100),
    });

    [SwitchingFact]
    public void AutoWithoutALogin() => Parity.Same(new Case(Once)
    {
        Seed = h => h.Claude.Managed(1, "a@example.com").Managed(2, "b@example.com"),
    });

    [SwitchingFact]
    public void AutoWhenTheServerFails() => Parity.Same(new Case(Once, Once, Once, Once)
    {
        Seed = Two, Routes = Answers(status: 500),
    });

    [SwitchingFact]
    public void AutoWithADamagedState() => Parity.Same(new Case(Once)
    {
        Seed = h =>
        {
            Two(h);
            h.Write(".claude-swap-backup/autoswitch_state.json", "{broken");
        },
        Routes = Answers(95, 10),
    });

    [SwitchingFact]
    public void AutoWithAHandPickedAccount() => Parity.Same(new Case(Once)
    {
        Seed = h =>
        {
            Two(h);
            h.Write(".claude-swap-backup/autoswitch_state.json", "{\"manualPin\": 1, \"unknown\": [1.0, \"é\"]}");
        },
        Routes = Answers(95, 10),
    });

    [SwitchingFact]
    public void AutoReleasesAndKeepsQuarantines() => Parity.Same(new Case(Once)
    {
        Seed = h =>
        {
            Two(h);
            h.Write(".claude-swap-backup/autoswitch_state.json",
                "{\"quarantine\": {\"2\": {\"email\": \"old@example.com\"}, \"7\": {\"email\": \"gone@example.com\"}}}");
        },
        Routes = Answers(95, 10),
    });

    [SwitchingFact]
    public void AutoQuarantinesARejectedLogin() => Parity.Same(new Case(Once, Once)
    {
        Seed = h =>
        {
            Two(h);
            Expire(h, 2, "b@example.com");
        },
        Routes = s =>
        {
            Answers(95, 10)(s);
            s.On(Oauth.TokenUrl, new JsonObject { ["error"] = "invalid_grant" }, 400);
        },
    });

    [SwitchingFact]
    public void AutoRefusesBadSettingsOverrides() => Parity.Same(new Case(
        ["auto", "--once", "--json", "--threshold", "5"], ["auto", "--once", "--json", "--threshold", "nan", "--interval", "inf"])
    {
        Seed = Two, Routes = Answers(40, 10),
    });

    private static readonly string Rows = """
        {"schemaVersion": 1, "accounts": [
          {"email": "a@example.com", "organizationUuid": "", "usageStatus": "ok", "usageAgeSeconds": 12.5,
           "usage": {"fiveHour": {"pct": 61}, "sevenDay": {"pct": 5, "resetsAt": "2099-01-01T00:00:00Z"}}},
          {"email": "b@example.com", "organizationUuid": "org-2", "usageStatus": "unavailable"},
          {"email": "nobody@example.com", "usageStatus": "ok", "usageAgeSeconds": 1, "usage": {"fiveHour": {"pct": 1}}}]}
        """;

    [TransferFact]
    public void ImportUsage() => Parity.Same(new Case(
        ["import-usage", "{work}/rows.json"], ["import-usage", "{work}/rows.json", "--hold", "600"],
        ["import-usage", "-", "--hold", "0"], ["import-usage", "{work}/missing.json"], ["import-usage", "{work}/bad.json"])
    {
        Stdin = Rows,
        Seed = h =>
        {
            Two(h);
            h.Write(Path.Combine(h.Cwd, "rows.json"), Rows);
            h.Write(Path.Combine(h.Cwd, "bad.json"), "{\"schemaVersion\": 9}");
        },
    });
}
