// tests/test_provider_codex.py
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class CodexTests : IDisposable
{
    private readonly TestHome _home;
    private readonly IDisposable _use;
    private readonly List<string> _calls = [];
    private readonly string _codex;
    private JsonNode _usage = Kit.Json(Usage);
    private int _status = 200;

    private const string Usage = """
        {"plan_type": "plus", "rate_limit": {"allowed": true, "limit_reached": false,
          "primary_window": {"used_percent": 40, "limit_window_seconds": 604800, "reset_at": 1900000000},
          "secondary_window": {"used_percent": 12, "limit_window_seconds": 18000, "reset_after_seconds": 600}}}
        """;

    public CodexTests()
    {
        _home = new TestHome();
        _use = Sys.Use(_home.World);
        _codex = _home.In("codex_home");
        Directory.CreateDirectory(_codex);
        _home.World.Env["CODEX_HOME"] = _codex;
        _home.Server.On(Codex.UsageUrl, request =>
        {
            _calls.Add(request.Header("Authorization")!);
            return FakeReply.Json(_usage.DeepClone(), _status);
        });
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private static JsonObject Auth(string email, string account = "acct-1", string tag = "a") => new()
    {
        ["auth_mode"] = "chatgpt", ["OPENAI_API_KEY"] = null,
        ["tokens"] = new JsonObject
        {
            ["id_token"] = Made.Jwt(new JsonObject
            {
                ["email"] = email, ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_plan_type"] = "plus" },
            }),
            ["access_token"] = $"{Kit.Secret}-access-{tag}", ["refresh_token"] = $"{Kit.Secret}-refresh-{tag}", ["account_id"] = account,
        },
        ["last_refresh"] = "2026-10-01T00:00:00Z",
    };

    private void Live(JsonNode auth) => File.WriteAllText(Path.Combine(_codex, "auth.json"), PyJson.Dumps(auth));
    private (int Code, JsonObject Out) Run(params string[] argv) => Kit.Run(_home, Codex.Main, argv);
    private static string AccessOf(long n) => Codex.UnsealAuth(n).Get("tokens").Get("access_token").Str()!;
    private JsonNode LiveFile() => Kit.ReadJson(Path.Combine(_codex, "auth.json"));

    [Fact]
    public void SealRoundTrip()
    {
        var auth = Auth("a@example.com");
        Codex.SealAuth(3, auth);
        var raw = File.ReadAllText(Codex.CredPath(3));
        Assert.DoesNotContain(Kit.Secret, raw);
        if (_home.Platform != Platform.MacOS) Assert.True(PyJson.Same(Kit.Json(Dpapi.Unseal(raw)), auth));
        else Assert.StartsWith(ProviderCredentials.Prefix, raw);
        Assert.True(PyJson.Same(Codex.UnsealAuth(3), auth));
    }

    [Fact]
    public void AddCurrentDedupes()
    {
        Live(Auth("a@example.com"));
        var (code, result) = Run("add-current");
        Assert.Equal(0, code);
        Assert.True(PyJson.Same(result["added"], Kit.Json("""{"number": 1, "email": "a@example.com", "created": true}""")));
        Live(Auth("A@example.com", tag: "b"));
        (_, result) = Run("add-current");
        Assert.Equal(1, result.Int("added", "number"));
        Assert.False(result.Flag("added", "created"));
        Assert.Single(Codex.Roster());
        Assert.EndsWith("-b", AccessOf(1));
        Live(Auth("a@example.com", "acct-2")); // same e-mail, other workspace = different identity
        (_, result) = Run("add-current");
        Assert.Equal(2, result.Int("added", "number"));
    }

    [Fact]
    public void Enroll()
    {
        var iso = _home.In("iso");
        _home.Write(Path.Combine(iso, "auth.json"), PyJson.Dumps(Auth("e@example.com")));
        var (code, result) = Run("enroll", iso);
        Assert.Equal(0, code);
        Assert.Equal("e@example.com", result.Str("added", "email"));
        (code, result) = Run("enroll", _home.In("missing"));
        Assert.Equal(1, code);
        Assert.True(result.ContainsKey("error"));
    }

    [Fact]
    public void SwitchPreservesTheLiveLogin()
    {
        Live(Auth("a@example.com", tag: "a"));
        Run("add-current");
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        Live(Auth("a@example.com", tag: "a2")); // live codex refreshed its tokens since enrollment
        var (code, result) = Run("switch", "2");
        Assert.Equal(0, code);
        Assert.True(result.Flag("switched"));
        Assert.Equal(1, result.Int("from", "number"));
        Assert.Equal(2, result.Int("to", "number"));
        Assert.Contains("restart", result.Str("note"));
        Assert.EndsWith("-b", LiveFile().Get("tokens").Get("access_token").Str());
        Assert.EndsWith("-a2", AccessOf(1));
        Assert.Empty(Directory.GetFiles(_codex, "*.tmp"));
        (_, result) = Run("switch", "2");
        Assert.False(result.Flag("switched"));
    }

    [Fact]
    public void ListShapeAndUsage()
    {
        Live(Auth("a@example.com"));
        Run("add-current");
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        var (code, result) = Run("list");
        Assert.Equal(0, code);
        Assert.Equal(1, result.Int("schemaVersion"));
        Assert.Equal(1, result.Int("activeAccountNumber"));
        var (a, b) = ((JsonObject)result["accounts"]![0]!, (JsonObject)result["accounts"]![1]!);
        Assert.True(a.Flag("active"));
        Assert.False(b.Flag("active"));
        Assert.Equal("ok", a.Str("usageStatus"));
        Assert.Equal(12.0, a.Num("usage", "fiveHour", "pct"));
        Assert.NotNull(Kit.At(a, "usage", "fiveHour", "resetsAt"));
        Assert.Equal(40.0, a.Num("usage", "sevenDay", "pct"));
        Assert.StartsWith("2030-03-17", a.Str("usage", "sevenDay", "resetsAt"));
        Assert.Equal("plus", a.Str("plan"));
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public void CacheTtl()
    {
        Live(Auth("a@example.com"));
        Run("add-current");
        _home.Clock.Now = 1000;
        Run("list");
        _home.Clock.Advance(30);
        Run("list");
        Run("list", "--refresh");
        Assert.Single(_calls); // inside both the 180 s TTL and the 60 s floor
        _home.Clock.Advance(40);
        Run("list", "--refresh");
        Assert.Equal(2, _calls.Count);
        _home.Clock.Advance(100);
        var (_, result) = Run("list");
        Assert.Equal(2, _calls.Count);
        Assert.Equal(100, result.Num("accounts", "0", "usageAgeSeconds"));
        _home.Clock.Advance(200);
        Run("list");
        Assert.Equal(3, _calls.Count);
    }

    [Fact]
    public void NetworkFailureDegradesToTheCache()
    {
        Live(Auth("a@example.com"));
        Run("add-current");
        Run("list");
        _home.Http.Offline = true;
        var (code, result) = Run("list", "--refresh");
        Assert.Equal(0, code); // 60 s floor: served from the cache, no call
        Assert.Equal("ok", result.Str("accounts", "0", "usageStatus"));
        _home.Clock.Advance(61);
        (code, result) = Run("list", "--refresh");
        var row = (JsonObject)result["accounts"]![0]!;
        Assert.Equal(0, code);
        Assert.Equal("unavailable", row.Str("usageStatus"));
        Assert.Null(row["usage"]);
        Assert.Equal(12.0, row.Num("lastGoodUsage", "fiveHour", "pct"));
        Assert.Equal("network", row.Str("usageError"));
    }

    [Fact]
    public void NoUsageAndExpired()
    {
        Live(Auth("a@example.com"));
        Run("add-current");
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        _home.Server.On(Codex.UsageUrl, request => request.Header("Authorization")!.EndsWith("-b")
            ? new FakeReply(401, []) : FakeReply.Json(new JsonObject()));
        var (_, result) = Run("list");
        var (a, b) = ((JsonObject)result["accounts"]![0]!, (JsonObject)result["accounts"]![1]!);
        Assert.Equal("unavailable", a.Str("usageStatus"));
        Assert.Null(a["usage"]);
        Assert.Equal("usage not available", a.Str("usageNote"));
        Assert.Equal("token_expired", b.Str("usageStatus"));
        Assert.Contains("expired", b.Str("usageNote"));
    }

    [Fact]
    public void RemoveAndRun()
    {
        Live(Auth("a@example.com"));
        Run("add-current");
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        var (code, result) = Run("run", "1");
        Assert.Equal(1, code);
        Assert.Contains("live login", Kit.ErrorMessage(result));

        _home.World.Env["CODEX_API_KEY"] = Kit.Secret + "-key";
        var hadAuth = false;
        _home.Processes.Found["codex"] = "codex";
        _home.Processes.Answer = spec =>
        {
            var auth = Path.Combine(spec.Env!["CODEX_HOME"], "auth.json");
            hadAuth = File.Exists(auth);
            // The shared daemon and an API key in the environment would each override account 2's own login.
            Assert.Equal("codex", spec.FileName);
            Assert.Equal(["--no-daemon"], spec.Args);
            Assert.False(spec.Env.ContainsKey("CODEX_API_KEY"));
            Assert.False(spec.CaptureOutput);
            File.WriteAllText(auth, PyJson.Dumps(Auth("b@example.com", "acct-b", "b2")));
            return new ProcessOutcome(0, "", "");
        };
        (code, result) = Run("run", "2");
        Assert.Equal(0, code);
        Assert.True(hadAuth);
        Assert.False(File.Exists(Path.Combine(Codex.StoreDir(), "homes", "2", "auth.json")));
        Assert.EndsWith("-b2", AccessOf(2));

        (code, result) = Run("remove", "2");
        Assert.Equal(0, code);
        Assert.Equal([1], Codex.Roster().Select(a => a["number"].Int()!.Value));
        Assert.False(File.Exists(Codex.CredPath(2)));
        (code, _) = Run("remove", "9");
        Assert.Equal(1, code);
    }

    [Fact]
    public void RunWithoutTheCli()
    {
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        var (code, result) = Run("run", "1");
        Assert.Equal(1, code);
        Assert.Equal("codex CLI not found on PATH", Kit.ErrorMessage(result));
    }

    [Fact]
    public void SwitchEnrollsAnUnknownLiveLogin()
    {
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        Live(Auth("x@example.com", "acct-x", "x"));
        var (code, result) = Run("switch", "1");
        Assert.Equal(0, code);
        Assert.Equal("x@example.com", result.Str("from", "email"));
        Assert.EndsWith("-x", AccessOf(result.Int("from", "number")));
        Live(new JsonObject { ["OPENAI_API_KEY"] = Kit.Secret + "-key", ["tokens"] = null });
        (code, result) = Run("switch", "2");
        Assert.Equal(1, code);
        Assert.Contains("would be lost", Kit.ErrorMessage(result));
    }

    [Fact]
    public void ListSweepsAnOrphanedRunHome()
    {
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        var runHome = Path.Combine(Codex.StoreDir(), "homes", "1");
        Directory.CreateDirectory(runHome);
        File.WriteAllText(Path.Combine(runHome, ".pid"), "1"); // pid <= 1 is never alive
        File.WriteAllText(Path.Combine(runHome, "auth.json"), PyJson.Dumps(Auth("b@example.com", "acct-b", "b2")));
        Run("list");
        Assert.False(File.Exists(Path.Combine(runHome, "auth.json")));
        Assert.EndsWith("-b2", AccessOf(1));
    }

    [Fact]
    public void ListPacesNetworkFetches()
    {
        Live(Auth("a@example.com"));
        Run("add-current");
        Codex.Import(Auth("b@example.com", "acct-b", "b"));
        Codex.Import(Auth("c@example.com", "acct-c", "c"));
        var log = new List<string>();
        Kit.Pace(_home, log);
        _home.Server.On(Codex.UsageUrl, _ =>
        {
            log.Add("get");
            return FakeReply.Json(_usage.DeepClone());
        });
        _home.Clock.Now = 1000;
        Run("list");
        Assert.Equal(["get", "7.0", "get", "7.0", "get"], log); // the first goes at once
        Run("list");
        Assert.Equal(5, log.Count); // all cached: no request, no wait
        _home.Clock.Advance(200);
        var cachePath = Path.Combine(Codex.StoreDir(), "cache.json");
        var cache = (JsonObject)Kit.ReadJson(cachePath);
        cache["b@example.com|acct-b"]!["attemptAt"] = _home.Clock.Now; // b fresh, a and c due
        File.WriteAllText(cachePath, PyJson.Dumps(cache));
        log.Clear();
        Run("list");
        Assert.Equal(["get", "7.0", "get"], log); // b's cache hit neither waits nor counts
    }

    [Fact]
    public void ARefusedAccountReadsAsAtItsLimitWhateverTheMetersSay()
    {
        var usage = Codex.ParseUsage(Kit.Json("""
            {"rate_limit": {"allowed": false, "limit_reached": true,
              "primary_window": {"used_percent": 92, "limit_window_seconds": 18000, "reset_at": 1795929590},
              "secondary_window": {"used_percent": 46, "limit_window_seconds": 604800, "reset_at": 1796420943}},
             "rate_limit_reached_type": {"type": "workspace_owner_credits_depleted"},
             "rate_limit_upsell": {"reset_at": 1795929600}}
            """));
        Assert.Equal(92, usage.Num("five_hour", "pct"));
        Assert.Equal(46, usage.Num("seven_day", "pct")); // the meters keep their own values
        Assert.True(PyJson.Same(usage["scoped"],
            Kit.Json("""[{"name": "Workspace credits", "pct": 100.0, "resets_at": "2026-11-29T05:20:00+00:00"}]""")));
    }

    [Theory]
    [InlineData("""{"rate_limit": {"allowed": false, "limit_reached": true, "primary_window": {"used_percent": 100, "limit_window_seconds": 18000, "reset_at": 1795929590}}}""")]
    [InlineData("""{"rate_limit": {"allowed": true, "limit_reached": false, "primary_window": {"used_percent": 92, "limit_window_seconds": 18000, "reset_at": 1795929590}}}""")]
    public void NoExtraBlockWithoutNeed(string payload) => Assert.False(Codex.ParseUsage(Kit.Json(payload)).ContainsKey("scoped"));

    // -- live swap

    private static readonly (string, string[]) Command = ("C:/engine/cswap.exe", ["codex", "token"]);

    [Fact]
    public void TokenPrintsTheActiveLoginAndNothingElse()
    {
        foreach (var tag in new[] { "one", "two" }) // a switch rewrote auth.json: the next ask gets the new login
        {
            Live(Auth("a@example.com", tag: tag));
            _home.ClearOutput();
            Assert.Equal(0, Codex.Main(["token"]));
            Assert.Equal($"{Kit.Secret}-access-{tag}", _home.Stdout);
        }
    }

    [Fact]
    public void TokenRefusesAnExpiredOrMissingLogin()
    {
        _home.ClearOutput();
        Assert.Equal(1, Codex.Main(["token"]));
        var auth = Auth("a@example.com");
        auth["tokens"]!["access_token"] = Made.Jwt(new JsonObject { ["exp"] = 1000 });
        Live(auth);
        Assert.Equal(1, Codex.Main(["token"]));
        Assert.Empty(_home.Stdout);
        Assert.Contains("expired", _home.Stderr);
    }

    [Fact]
    public void SeamlessPutsTheProviderInAndTakesItOutAgain()
    {
        const string original = "model = \"gpt-6.1-sol\"\n\n[projects.\"C:/w\"]\ntrust_level = \"trusted\"\n";
        var (on, reason) = Codex.SeamlessConfig(original, true, Command);
        Assert.Null(reason);
        Assert.True(Codex.SeamlessState(on));
        Assert.True(on.IndexOf("model_provider = \"shiftbar\"", StringComparison.Ordinal) < on.IndexOf("[projects", StringComparison.Ordinal));
        foreach (var line in new[]
                 {
                     $"base_url = \"{Codex.BackendUrl}\"", "requires_openai_auth = false", "command = \"C:/engine/cswap.exe\"",
                     "args = [\"codex\", \"token\"]", "timeout_ms = 15000", "refresh_interval_ms = 30000",
                     "[model_providers.shiftbar.auth]", "model = \"gpt-6.1-sol\"", "trust_level = \"trusted\"",
                 })
            Assert.Contains(line + "\n", on);
        Assert.Equal(on, Codex.SeamlessConfig(on, true, Command).Text); // on twice: one copy
        var off = Codex.SeamlessConfig(on, false).Text;
        Assert.Equal(original, off);
        Assert.False(Codex.SeamlessState(off));
    }

    [Fact]
    public void SeamlessLeavesAProviderTheUserChoseAlone()
    {
        var (text, reason) = Codex.SeamlessConfig("model_provider = \"ollama\"\n", true, Command);
        Assert.Equal("model_provider = \"ollama\"\n", text);
        Assert.Equal("own-provider:ollama", reason);
    }

    /// <summary>What an older Shiftbar wrote may name a program that is gone.</summary>
    [Fact]
    public void LiveSwapFollowsTheEngine()
    {
        var engine = Path.Combine(_codex, "cswap.exe");
        File.WriteAllText(engine, "");
        string Config(string program, params string[] args) => Codex.SeamlessConfig("model = \"m\"\n", true, (program, args)).Text;
        Assert.False(Codex.Outdated(Config(engine, "codex", "token"), engine));
        Assert.True(Codex.Outdated(Config(engine + "/gone/cswap", "codex", "token"), engine));
        File.WriteAllText(Path.Combine(_codex, "python"), "");
        Assert.True(Codex.Outdated(Config(Path.Combine(_codex, "python"), "-m", "claude_swap", "codex", "token"), engine));
        Assert.False(Codex.Outdated("model = \"m\"\n", engine)); // live swap is off
        Assert.False(Codex.Outdated(Config("gone", "codex", "token"), "dotnet")); // an engine run from its source
    }

    [Fact]
    public void SeamlessCommandWritesABackupOnce()
    {
        var config = Path.Combine(_codex, "config.toml");
        File.WriteAllText(config, "model = \"m\"\n");
        var (code, result) = Run("seamless", "on");
        Assert.Equal(0, code);
        Assert.True(result.Flag("seamless"));
        Assert.True(result.Flag("changed"));
        Assert.Contains("\"codex\", \"token\"]", File.ReadAllText(config));
        Assert.Equal("model = \"m\"\n", FsUtil.ReadText(config + ".shiftbar-backup"));
        (_, result) = Run("seamless", "status");
        Assert.True(result.Flag("seamless"));
        (_, result) = Run("seamless", "off");
        Assert.True(result.Flag("changed"));
        Assert.Equal("model = \"m\"\n", FsUtil.ReadText(config));
    }

    [Theory]
    [InlineData]
    [InlineData("frobnicate")]
    [InlineData("switch", "x")]
    [InlineData("seamless", "maybe")]
    public void InvalidArgumentsGiveAnEnvelope(params string[] argv)
    {
        _home.ClearOutput();
        Assert.Equal(1, Codex.Main(argv));
        Assert.Equal("invalid arguments", Kit.ErrorMessage(PyJson.ParseObject(_home.Stdout)!));
        Assert.StartsWith("usage: cswap codex", _home.Stderr);
    }

    [Fact] // tests/test_provider_macos_credentials.py
    public void RemoveKeepsTheRosterWhenKeychainCleanupFails()
    {
        _home.World.Platform = Platform.MacOS;
        Codex.SaveRoster([new JsonObject { ["number"] = 1, ["email"] = "synthetic@example.invalid" }]);
        Codex.SealAuth(1, new JsonObject { ["access_token"] = Kit.Secret });
        _home.Keychain.Fail = (operation, _, _) => { if (operation == "delete") throw new KeychainError("denied"); };
        Assert.Throws<ProviderCredentialsError>(() => Codex.CmdRemove(1));
        Assert.Equal(1, Codex.Roster()[0]["number"].Int());
        Assert.True(File.Exists(Codex.CredPath(1)));
    }
}
