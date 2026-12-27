// tests/test_stats_merge.py: side profiles' usage folded into the default /stats cache, once.
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public sealed class StatsMergeTests : IDisposable
{
    private static readonly double Now = At("2026-11-03T12:00:00Z"); // yesterday: 2026-11-02

    private readonly TestHome _home = new();

    public StatsMergeTests() => Directory.CreateDirectory(_home.Store("sessions"));
    public void Dispose() => _home.Dispose();

    private static double At(string iso) => PyCompat.FromIsoFormat(iso)!.Value.Timestamp;
    private static DateTime Utc(string iso) => PyCompat.UtcFromUnix(At(iso));

    private string Cache => _home.In(".claude", "stats-cache.json");
    private string Ledger => _home.Store("stats-merge.json");

    private static JsonObject Entry(string ts, string kind = "user", string? uid = null, string model = "claude-x",
        int[]? tokens = null, int tools = 0, bool sidechain = false)
    {
        var e = new JsonObject { ["type"] = kind, ["timestamp"] = ts, ["uuid"] = uid ?? Guid.NewGuid().ToString() };
        if (sidechain) e["isSidechain"] = true;
        if (kind != "assistant") return e;
        var usage = new JsonObject();
        foreach (var (key, n) in new[] { "input_tokens", "output_tokens", "cache_read_input_tokens", "cache_creation_input_tokens" }
                     .Zip(tokens ?? [1, 2, 3, 4])) usage[key] = n;
        var content = PyJson.Arr(Enumerable.Range(0, tools).Select(_ => (JsonNode?)new JsonObject { ["type"] = "tool_use" })
            .Append(new JsonObject { ["type"] = "text" }));
        e["message"] = new JsonObject { ["model"] = model, ["usage"] = usage, ["content"] = content };
        return e;
    }

    private static string Write(string path, IEnumerable<JsonObject> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Concat(entries.Select(e => PyJson.Dumps(e) + "\n")), new UTF8Encoding(false));
        return path;
    }

    /// <summary>n user/assistant turns on day d, uuids prefix0..</summary>
    private static List<JsonObject> Session(string d, int n = 2, string prefix = "", int tools = 1) =>
        [.. Enumerable.Range(0, n).SelectMany(i => new[]
        {
            Entry($"{d}T10:0{i}:00.000Z", uid: $"{prefix}u{i}"),
            Entry($"{d}T10:0{i}:30.000Z", "assistant", uid: $"{prefix}a{i}", tools: tools),
        })];

    private string Main(string name, IEnumerable<JsonObject> entries) =>
        Write(_home.In(".claude", "projects", "C--w", name), entries);

    private string Profile(int n) => _home.Store("sessions", $"{n}-a{n}_x.com");

    private string Side(int n, string name, IEnumerable<JsonObject> entries) =>
        Write(Path.Combine(Profile(n), "projects", "C--w", name), entries);

    private static JsonObject Empty() => PyJson.ParseObject("""
        {"version": 5, "lastComputedDate": null, "dailyActivity": [], "dailyModelTokens": [], "dailyModelTokensVersion": 5,
         "modelUsage": {}, "totalSessions": 0, "totalMessages": 0, "longestSession": null, "firstSessionDate": null,
         "hourCounts": {}}
        """)!;

    private void Seed(string over = "{}")
    {
        var c = Empty();
        var seed = PyJson.ParseObject("""
            {"lastComputedDate": "2026-11-02",
             "dailyActivity": [{"date": "2026-11-01", "messageCount": 5, "sessionCount": 1, "toolCallCount": 0}],
             "dailyModelTokens": [{"date": "2026-11-01", "tokensByModel": {"claude-x": 10}}],
             "modelUsage": {"claude-x": {"inputTokens": 10, "outputTokens": 0, "cacheReadInputTokens": 0,
                "cacheCreationInputTokens": 0, "webSearchRequests": 0, "costUSD": 0, "contextWindow": 0, "maxOutputTokens": 0}},
             "totalSessions": 1, "totalMessages": 5, "hourCounts": {"9": 1}}
            """)!;
        foreach (var (k, v) in seed.Concat(PyJson.ParseObject(over)!)) c[k] = v?.DeepClone();
        _home.Write(Cache, PyJson.Dumps(c, indent: 2));
    }

    private JsonObject Read() => PyJson.ParseObject(_home.Read(Cache))!;

    private static (string Activity, string Tokens) Day(JsonObject cache, string d)
    {
        var a = cache["dailyActivity"]!.AsArray().FirstOrDefault(e => e.Get("date").Str() == d);
        var t = cache["dailyModelTokens"]!.AsArray().FirstOrDefault(e => e.Get("date").Str() == d);
        return (PyJson.Dumps(a, compact: true), PyJson.Dumps(t.Get("tokensByModel"), compact: true));
    }

    private static JsonObject Sync(bool dryRun = false, double? now = null) => StatsMerge.Sync(dryRun, now ?? Now);
    private static string Status(JsonObject result) => result["status"].Str()!;
    private static long N(JsonNode? node) => node.Int()!.Value;

    private static string Activity(string d, int messages, int sessions, int tools) =>
        $"{{\"date\":\"{d}\",\"messageCount\":{messages},\"sessionCount\":{sessions},\"toolCallCount\":{tools}}}";

    private const string Zeroed =
        "{\"dailyActivity\": [], \"dailyModelTokens\": [], \"totalSessions\": 0, \"totalMessages\": 0, \"modelUsage\": {}, \"hourCounts\": {}}";

    [Fact]
    public void BackfillsSideDaysOnce()
    {
        Seed();
        Side(1, "s1.jsonl", Session("2026-11-01"));
        Write(Path.Combine(Profile(1), "projects", "C--w", "s1", "subagents", "agent-1.jsonl"),
            [Entry("2026-11-01T10:05:00.000Z", "assistant", tools: 3, sidechain: true)]);

        var r = Sync();

        Assert.Equal(("merged", 1L, 1L, 4L), (Status(r), N(r["days"]), N(r["sessions"]), N(r["messages"])));
        var c = Read();
        var (a, t) = Day(c, "2026-11-01");
        // 4 messages and 2 tool calls from the session; the subagent adds tokens (and its tool calls: the day is active)
        Assert.Equal(Activity("2026-11-01", 9, 2, 5), a);
        Assert.Equal("{\"claude-x\":40}", t);
        Assert.Equal((2L, 9L, "2026-11-02"), (N(c["totalSessions"]), N(c["totalMessages"]), c["lastComputedDate"].Str()!));
        Assert.Equal(13, N(c["modelUsage"]!["claude-x"]!["inputTokens"]));
        Assert.Equal(2, c["hourCounts"]!.AsObject().Sum(p => N(p.Value)));
        Assert.Equal("s1", c["longestSession"]!["sessionId"].Str());
        Assert.Equal("2026-11-01T10:00:00.000Z", c["firstSessionDate"].Str());

        var before = File.ReadAllBytes(Cache);
        Assert.Equal("current", Status(Sync()));
        Assert.Equal(before, File.ReadAllBytes(Cache)); // nothing added twice
        Assert.True(File.Exists(_home.Store("stats-cache.pre-merge.json")));
    }

    [Fact]
    public void AdvancesTheWatermarkWithTheDefaultsOwnDays()
    {
        Seed("{\"lastComputedDate\": \"2026-10-31\", " + Zeroed[1..]);
        Main("m1.jsonl", Session("2026-11-01", prefix: "m").Concat(Session("2026-11-03", prefix: "t"))); // 11-03 is today
        Side(1, "s1.jsonl", Session("2026-11-02", n: 1));

        Assert.Equal("2026-11-02", Sync()["watermark"].Str());
        var c = Read();
        Assert.Equal(Activity("2026-11-01", 4, 1, 2), Day(c, "2026-11-01").Activity); // the default's own day
        Assert.Equal(2, N(c["dailyActivity"]![1]!["messageCount"])); // the side's
        Assert.Equal(("null", "null"), Day(c, "2026-11-03")); // today stays live
        Assert.Equal(("2026-11-02", 2L, 6L), (c["lastComputedDate"].Str()!, N(c["totalSessions"]), N(c["totalMessages"])));
    }

    [Fact]
    public void NoCacheYetGetsTheFullHistory()
    {
        Main("m1.jsonl", Session("2026-10-01", prefix: "m"));
        Side(1, "s1.jsonl", Session("2026-10-02"));
        Assert.Equal("merged", Status(Sync()));
        var c = Read();
        Assert.Equal((5L, "2026-11-02", 8L, 2L),
            (N(c["version"]), c["lastComputedDate"].Str()!, N(c["totalMessages"]), N(c["totalSessions"])));
    }

    [Fact]
    public void AStatsWriteThatCrossedOursIsReaddedNotDoubled()
    {
        Seed();
        Side(1, "s1.jsonl", Session("2026-11-01"));
        var pre = _home.Read(Cache);
        Sync();
        var merged = Read();

        // Claude read the cache before our write and saved after it: our day is gone, its own new day is there.
        var lost = PyJson.ParseObject(pre)!;
        lost["dailyActivity"]!.AsArray().Add((JsonNode)PyJson.Parse(Activity("2026-11-02", 7, 1, 0))!);
        lost["totalMessages"] = N(lost["totalMessages"]) + 7;
        lost["totalSessions"] = N(lost["totalSessions"]) + 1;
        _home.Write(Cache, PyJson.Dumps(lost));

        Assert.Equal(1, N(Sync()["reapplied"]));
        var c = Read();
        Assert.Equal(Day(merged, "2026-11-01"), Day(c, "2026-11-01"));
        Assert.Equal((N(merged["totalMessages"]) + 7, N(merged["totalSessions"]) + 1), (N(c["totalMessages"]), N(c["totalSessions"])));
        Assert.Equal("current", Status(Sync()));
    }

    [Fact]
    public void ACrashBetweenLedgerAndCacheRepeatsTheWorkOnce()
    {
        Seed();
        Side(1, "s1.jsonl", Session("2026-11-01"));
        var tuning = Sys.World.Local<StatsMerge.Tuning>();
        tuning.BeforeCacheWrite = () => throw new IOException("killed");
        Assert.Throws<IOException>(() => Sync());
        Assert.True(File.Exists(Ledger));
        Assert.Equal(5, N(Read()["totalMessages"]));
        tuning.BeforeCacheWrite = null;
        Assert.Equal(1, N(Sync()["reapplied"]));
        Assert.Equal(9, N(Read()["totalMessages"]));
        Assert.Equal("current", Status(Sync()));
    }

    [Fact]
    public void AWipedCacheGetsTheSideDaysBack()
    {
        Seed();
        Side(1, "s1.jsonl", Session("2026-11-01"));
        Sync();
        Seed(); // /stats rebuilt the cache from the default's own transcripts
        Sync();
        Assert.Equal(9, N(Read()["totalMessages"]));
    }

    [Fact]
    public void CopiedTranscriptsCountOnce()
    {
        var shared = Session("2026-11-01", prefix: "p");
        Main("s.jsonl", shared); // Claude counts this copy itself
        Side(1, "s.jsonl", shared.Concat(Session("2026-11-02", n: 1, prefix: "q"))); // the window went on on account 1
        var only = Session("2026-11-01", prefix: "o");
        Side(2, "o.jsonl", only); // reopened twice: an early copy on 2, the fuller one on 3
        Side(3, "o.jsonl", only.Concat(Session("2026-11-01", n: 1, prefix: "r")));
        Seed(Zeroed);
        File.SetLastWriteTimeUtc(Cache, File.GetLastWriteTimeUtc(Cache).AddSeconds(60)); // cached after the default's copy existed

        var r = Sync();

        var c = Read();
        Assert.Equal(Activity("2026-11-01", 6, 1, 3), Day(c, "2026-11-01").Activity);
        Assert.Equal(Activity("2026-11-02", 2, 0, 1), Day(c, "2026-11-02").Activity);
        Assert.Equal((1L, 8L), (N(r["sessions"]), N(r["messages"])));
    }

    [Fact]
    public void ACopyThatReachedTheDefaultAfterItsDayWasCachedCountsOnTheSide()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())) return; // needs file birth times
        Seed(Zeroed);
        File.SetLastWriteTimeUtc(Cache, Utc("2026-11-02T01:00:00Z")); // Claude cached 11-01 before the copy below existed
        var shared = Session("2026-11-01", prefix: "p");
        Side(1, "s.jsonl", shared);
        Main("s.jsonl", shared);
        Assert.Equal(4, N(Sync()["messages"]));
    }

    [Fact]
    public void ANewDayReadsOnlyFilesWrittenSince()
    {
        static void Stamp(string path, string day) => File.SetLastWriteTimeUtc(path, Utc($"{day}T12:00:00+00:00"));
        Seed();
        Stamp(Side(1, "s1.jsonl", Session("2026-11-01")), "2026-11-01");
        Stamp(Main("s1.jsonl", Session("2026-11-01")), "2026-11-01"); // an old copy shared with the default
        Stamp(Side(2, "s2.jsonl", Session("2026-11-03")), "2026-11-03");
        Sync();
        var reads = new List<string>();
        Sys.World.Local<StatsMerge.Tuning>().OnRead = p => reads.Add(Path.GetFileName(p));
        Assert.Equal(1, N(Sync(now: At("2026-11-04T12:00:00Z"))["days"]));
        Assert.Equal(["s2.jsonl"], reads);
    }

    [Fact]
    public void UnknownCacheFormatIsLeftAlone()
    {
        Seed("{\"version\": 6}");
        Side(1, "s1.jsonl", Session("2026-11-01"));
        var before = File.ReadAllBytes(Cache);
        var r = Sync();
        Assert.Equal("skipped", Status(r));
        Assert.EndsWith("is format 6, not 5: left alone", r["reason"].Str());
        Assert.Equal(before, File.ReadAllBytes(Cache));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public void ADamagedCacheIsLeftAlone()
    {
        Side(1, "s1.jsonl", Session("2026-11-01"));
        _home.Write(Cache, "{");
        var r = Sync();
        Assert.EndsWith("is not valid JSON (Claude rebuilds it on the next /stats)", r["reason"].Str());
        _home.Write(Cache, "[1]");
        Assert.EndsWith("is format None, not 5: left alone", Sync()["reason"].Str());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"days\": {\"2026-11-01\": {}}}")]
    [InlineData("{\"days\": {}, \"mergedThrough\": \"soon\"}")]
    public void AnUnreadableLedgerStopsTheMerge(string text)
    {
        Seed();
        Side(1, "s1.jsonl", Session("2026-11-01"));
        _home.Write(Ledger, text);
        var before = File.ReadAllBytes(Cache);
        var run = _home.Run("stats-sync", "--json");
        Assert.Equal(1, run.Code);
        Assert.Equal("error", run.Json["status"].Str());
        Assert.Contains("count every day twice", run.Json["reason"].Str());
        Assert.Equal(before, File.ReadAllBytes(Cache));
    }

    [Fact]
    public void DryRunWritesNothing()
    {
        Seed();
        Side(1, "s1.jsonl", Session("2026-11-01"));
        var before = File.ReadAllBytes(Cache);
        var r = Sync(dryRun: true);
        Assert.Equal(4, N(r["messages"]));
        Assert.True(r["dryRun"].Bool());
        Assert.Equal(before, File.ReadAllBytes(Cache));
        Assert.False(File.Exists(Ledger));
    }

    [Fact]
    public void CleanedUpDaysComeFromTheProfilesOwnCache()
    {
        Seed();
        var t = Side(1, "s1.jsonl", Session("2026-11-01"));
        File.SetLastWriteTimeUtc(t, Utc("2026-11-01T12:00:00Z")); // the profile's oldest surviving transcript
        var own = Empty();
        foreach (var (k, v) in PyJson.ParseObject("""
            {"lastComputedDate": "2026-11-01",
             "dailyActivity": [{"date": "2026-10-20", "messageCount": 30, "sessionCount": 2, "toolCallCount": 4},
                               {"date": "2026-11-01", "messageCount": 4, "sessionCount": 1, "toolCallCount": 2}],
             "dailyModelTokens": [{"date": "2026-10-20", "tokensByModel": {"claude-y": 300}},
                                  {"date": "2026-11-01", "tokensByModel": {"claude-x": 40}}],
             "modelUsage": {"claude-y": {"inputTokens": 100, "outputTokens": 200, "cacheReadInputTokens": 0, "cacheCreationInputTokens": 0},
                            "claude-x": {"inputTokens": 4, "outputTokens": 8, "cacheReadInputTokens": 12, "cacheCreationInputTokens": 16}},
             "totalSessions": 3, "totalMessages": 34, "hourCounts": {"8": 3},
             "longestSession": {"sessionId": "gone", "duration": 9000000.0, "messageCount": 30, "timestamp": "2026-10-20T08:00:00.000Z"},
             "firstSessionDate": "2026-10-20T08:00:00.000Z"}
            """)!) own[k] = v?.DeepClone();
        _home.Write(Path.Combine(Profile(1), "stats-cache.json"), PyJson.Dumps(own));

        Sync();

        var c = Read();
        Assert.Equal((Activity("2026-10-20", 30, 2, 4), "{\"claude-y\":300}"), Day(c, "2026-10-20"));
        Assert.Contains("\"messageCount\":9", Day(c, "2026-11-01").Activity); // the transcripts', not the cache's copy
        Assert.Equal(200, N(c["modelUsage"]!["claude-y"]!["outputTokens"]));
        Assert.Equal(2, N(c["hourCounts"]!["8"])); // two of the cache's three sessions came before its transcripts
        Assert.Equal("gone", c["longestSession"]!["sessionId"].Str());
        Assert.Equal("2026-10-20T08:00:00.000Z", c["firstSessionDate"].Str());
    }

    [Fact]
    public void AProfileLinkedToTheDefaultProjectsIsNotRead()
    {
        Seed();
        Main("m.jsonl", Session("2026-11-01"));
        Directory.CreateDirectory(Profile(1));
        try { Directory.CreateSymbolicLink(Path.Combine(Profile(1), "projects"), _home.In(".claude", "projects")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; } // links not permitted here
        Assert.Equal("{\"status\": \"current\", \"watermark\": \"2026-11-02\", \"mergedThrough\": \"2026-11-02\", \"profiles\": 0}",
            PyJson.Dumps(Sync()));
    }

    [Fact]
    public void ScanReadsTranscriptsAsClaudeDoes()
    {
        var root = _home.In("scan");
        var p = Write(Path.Combine(root, "proj", "s.jsonl"),
        [
            Entry("2026-11-01T10:00:00.000Z"),
            Entry("2026-11-01T10:00:01.000Z", sidechain: true), // a sidechain line in a main transcript: not counted
            Entry("2026-11-01T10:00:02.000Z", "assistant", model: "<synthetic>"), // a message, no tokens
            Entry("2026-11-01T10:00:03.000Z", "progress"), // not an entry /stats reads
            Entry("2026-11-02T10:00:00.000Z", "assistant", tools: 2, tokens: [0, 0, 0, 0]),
        ]);
        File.AppendAllText(p, "{not json\n{\"type\": \"user\", \"x\": NaN}\n");
        var s = new StatsMerge.Scan(null, "2026-11-02");
        s.Add(p);
        Assert.Equal(2, N(s.Days.Find("2026-11-01")!["messages"]));
        Assert.Equal("{}", PyJson.Dumps(s.Days.Find("2026-11-01")!["tokens"]));
        var d2 = s.Days.Find("2026-11-02")!;
        Assert.Equal((1L, 2L, "{}", "{\"claude-x\": [0, 0, 0, 0]}"),
            (N(d2["messages"]), N(d2["tools"]), PyJson.Dumps(d2["tokens"]), PyJson.Dumps(d2["usage"])));
        Assert.Equal(86_400_000, N(s.Days.Find("2026-11-01")!["longest"]!["duration"]));

        // A subagent's tool calls count only on a day a main transcript made active.
        var sub = Write(Path.Combine(root, "proj", "s", "subagents", "agent-1.jsonl"),
            [Entry("2026-11-02T11:00:00.000Z", "assistant", tools: 1), Entry("2026-11-05T11:00:00.000Z", "assistant", tools: 1)]);
        s = new StatsMerge.Scan(null, null);
        s.Add(p);
        s.Add(sub);
        Assert.Equal((3L, 0L), (N(s.Days.Find("2026-11-02")!["tools"]), N(s.Days.Find("2026-11-05")!["tools"])));
        Assert.Equal("{\"claude-x\": 10}", PyJson.Dumps(s.Days.Find("2026-11-05")!["tokens"]));
        Assert.False(s.Days.Find("2026-11-05")!["active"].Bool());
        Assert.Equal([(Paths.Normalize(p), "s.jsonl"), (Paths.Normalize(sub), "s/subagents/agent-1.jsonl")],
            StatsMerge.Transcripts(root));

        // Past the limit only the tail is read, from its first whole line: here the session starts on 11-02.
        var data = File.ReadAllBytes(p);
        var at = Encoding.UTF8.GetString(data).IndexOf("\"2026-11-02T10:00:00.000Z\"", StringComparison.Ordinal);
        var last = Array.LastIndexOf(data, (byte)'\n', at) + 1;
        Sys.World.Local<StatsMerge.Tuning>().Tail = data.Length - last + 3; // cut 3 bytes into the line before it
        s = new StatsMerge.Scan(null, null);
        s.Add(p);
        Assert.Null(s.Days.Find("2026-11-01"));
        Assert.Equal(1, N(s.Days.Find("2026-11-02")!["sessions"]));

        // A window skips files last written before it starts.
        File.SetLastWriteTimeUtc(p, Utc("2026-10-01T00:00:00Z"));
        s = new StatsMerge.Scan("2026-11-01", null);
        s.Add(p);
        Assert.Equal(0, s.Days.Count);
    }

    [Fact]
    public void YesterdayIsALocalDayBackInUtc()
    {
        Assert.Equal("2026-11-02", StatsMerge.Yesterday(Now));
        Assert.Equal("2026-11-02", StatsMerge.Yesterday(At("2026-11-03T00:30:00Z")));
    }

    [Fact]
    public void CliDispatchesStatsSyncAndSaysWhatItDid()
    {
        Seed();
        Side(1, "s1.jsonl", Session("2026-11-01"));
        var run = _home.Run("stats-sync", "--json", "--dry-run");
        Assert.Equal(0, run.Code);
        Assert.Contains(run.Json["status"].Str(), new[] { "current", "merged" });
        run = _home.Run("stats-sync");
        Assert.Equal(0, run.Code);
        Assert.StartsWith("Added 1 day(s) from 1 profile(s): 1 sessions, 4 messages, 20 tokens; /stats now runs through ", run.Out);
    }

    [Fact]
    public void ARunningSyncMakesASecondOneStandBack()
    {
        Side(1, "s1.jsonl", Session("2026-11-01"));
        using var held = new FileLock(_home.Store(".stats-sync.lock"));
        Assert.True(held.Acquire());
        Assert.Equal("busy", Status(Sync()));
        var run = _home.Run("stats-sync");
        Assert.Equal((0, "busy: another stats-sync is running\n"), (run.Code, run.Err));
    }
}
