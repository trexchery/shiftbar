// tests/test_provider_grok.py
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class GrokTests : IDisposable
{
    private readonly TestHome _home;
    private readonly IDisposable _use;
    private readonly List<string> _calls = [];
    private readonly string _grok;

    private const string Usage = """
        {"config": {"creditUsagePercent": 37.5, "currentPeriod": {"type": "USAGE_PERIOD_TYPE_WEEKLY",
          "start": "2026-10-13T00:00:00Z", "end": "2026-10-20T00:00:00Z"}, "isUnifiedBillingUser": true},
         "subscriptionTier": "SuperGrok"}
        """;

    public GrokTests()
    {
        _home = new TestHome();
        _use = Sys.Use(_home.World);
        _grok = _home.In("grok_home");
        Directory.CreateDirectory(_grok);
        _home.World.Env["GROK_HOME"] = _grok;
        _home.Server.On(Grok.BillingUrl, request =>
        {
            _calls.Add(request.Header("Authorization")!);
            return FakeReply.Json(Kit.Json(Usage));
        });
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private static JsonObject Record(string email, string user, string tag = "a", string mode = "oidc",
        string expires = "2099-01-01T00:00:00Z") => new()
    {
        ["key"] = $"{Kit.Secret}-access-{tag}", ["refresh_token"] = $"{Kit.Secret}-refresh-{tag}", ["auth_mode"] = mode,
        ["create_time"] = "2026-10-01T00:00:00Z", ["expires_at"] = expires, ["user_id"] = user, ["email"] = email,
        ["coding_data_retention_opt_out"] = false, ["oidc_issuer"] = Grok.Issuer,
    };

    private static JsonObject Store(string email, string user, string tag = "a", string expires = "2099-01-01T00:00:00Z") =>
        new() { [Grok.DefaultScope] = Record(email, user, tag, expires: expires) };

    private void Live(JsonNode store) => File.WriteAllText(Path.Combine(_grok, "auth.json"), PyJson.Dumps(store));
    private (int Code, JsonObject Out) Run(params string[] argv) => Kit.Run(_home, Grok.Main, argv);
    private static string KeyOf(long n) => Grok.Unseal(n).Record["key"].Str()!;

    [Fact]
    public void SealStoreRoundTrip()
    {
        var record = Record("a@example.com", "u1");
        Grok.Seal(7, Grok.DefaultScope, record);
        var raw = File.ReadAllText(Grok.CredPath(7));
        Assert.DoesNotContain(Kit.Secret, raw);
        if (_home.Platform != Platform.MacOS)
            Assert.True(PyJson.Same(Kit.Json(Dpapi.Unseal(raw)), new JsonObject { ["scope"] = Grok.DefaultScope, ["record"] = record.DeepClone() }));
        else Assert.StartsWith(ProviderCredentials.Prefix, raw);
        var (scope, back) = Grok.Unseal(7);
        Assert.Equal(Grok.DefaultScope, scope);
        Assert.True(PyJson.Same(back, record));
    }

    [Fact]
    public void AddCurrentDedupes()
    {
        Live(Store("a@example.com", "u1"));
        var (code, result) = Run("add-current");
        Assert.Equal(0, code);
        Assert.True(PyJson.Same(result["added"], Kit.Json("""{"number": 1, "email": "a@example.com", "created": true}""")));
        Live(Store("a@example.com", "u1", "refreshed"));
        (_, result) = Run("add-current");
        Assert.False(result.Flag("added", "created"));
        Assert.Single(Grok.Roster());
        Assert.EndsWith("refreshed", KeyOf(1));
    }

    [Fact]
    public void AddCurrentIgnoresTheLegacyScope()
    {
        Live(new JsonObject { [Grok.LegacyScope] = Record("old@example.com", "u0") });
        var (code, result) = Run("add-current");
        Assert.Equal(1, code);
        Assert.True(result.ContainsKey("error"));
    }

    [Fact]
    public void SwitchWritesTheTargetAndPreservesTheLiveLogin()
    {
        Live(Store("b@example.com", "u2", "b"));
        Run("add-current");
        Live(Store("a@example.com", "u1", "a"));
        Run("add-current");
        var live = Store("a@example.com", "u1", "a2"); // grok refreshed account 2 (live) since it was enrolled
        live["xai::api_key"] = Record("a@example.com", "u1", "k", "api_key");
        Live(live);
        var (code, result) = Run("switch", "1");
        Assert.Equal(0, code);
        Assert.True(result.Flag("switched"));
        Assert.True(PyJson.Same(result["from"], Kit.Json("""{"number": 2, "email": "a@example.com"}""")));
        Assert.Contains("restarted", result.Str("note"));
        var written = Kit.ReadJson(Path.Combine(_grok, "auth.json"));
        Assert.Equal("u2", written.Get(Grok.DefaultScope).Get("user_id").Str());
        Assert.EndsWith("-b", written.Get(Grok.DefaultScope).Get("key").Str());
        Assert.NotNull(written.Get("xai::api_key")); // unrelated scopes untouched
        Assert.EndsWith("a2", KeyOf(2)); // refreshed live login kept
        (_, result) = Run("switch", "1");
        Assert.False(result.Flag("switched"));
        Assert.Equal("already active", result.Str("reason"));
    }

    [Fact]
    public void SwitchWarnsAboutGrokAuth()
    {
        Live(Store("b@example.com", "u2", "b"));
        Run("add-current");
        Live(Store("a@example.com", "u1"));
        _home.World.Env["GROK_AUTH"] = "x";
        var (_, result) = Run("switch", "1");
        Assert.Contains("GROK_AUTH", result.Str("warning"));
    }

    [Fact]
    public void SwitchRefusesWhileGrokHoldsItsLock()
    {
        Live(Store("b@example.com", "u2", "b"));
        Run("add-current");
        Live(Store("a@example.com", "u1"));
        using var held = new FileLock(Path.Combine(_grok, "auth.json.lock"), 1);
        Assert.True(held.Acquire());
        var (code, result) = Run("switch", "1");
        Assert.Equal(1, code);
        Assert.Equal("grok is updating its login (auth.json.lock held); retry", Kit.ErrorMessage(result));
    }

    [Fact]
    public void SwitchEnrollsAnUnknownLiveLogin()
    {
        Live(Store("b@example.com", "u2", "b"));
        Run("add-current");
        Live(Store("new@example.com", "u9", "n")); // never enrolled
        var (code, result) = Run("switch", "1");
        Assert.Equal(0, code);
        Assert.True(PyJson.Same(result["from"], Kit.Json("""{"number": 2, "email": "new@example.com"}""")));
        Assert.EndsWith("-n", KeyOf(2)); // not lost
    }

    [Fact]
    public void ListEnvelopeAndUsage()
    {
        Live(Store("b@example.com", "u2", "b"));
        Run("add-current");
        Live(Store("a@example.com", "u1"));
        Run("add-current");
        var (code, result) = Run("list");
        Assert.Equal(0, code);
        Assert.Equal(1, result.Int("schemaVersion"));
        Assert.Equal(2, result.Int("activeAccountNumber"));
        var (first, second) = ((JsonObject)result["accounts"]![0]!, (JsonObject)result["accounts"]![1]!);
        Assert.True(second.Flag("active"));
        Assert.False(first.Flag("active"));
        Assert.Equal("ok", first.Str("usageStatus"));
        Assert.Equal(37.5, first.Num("usage", "sevenDay", "pct"));
        Assert.Equal("2026-10-20T00:00:00Z", first.Str("usage", "sevenDay", "resetsAt"));
        Assert.Equal(2, _calls.Count);
    }

    [Fact]
    public void MonthlyAndProto3Zero()
    {
        var usage = Grok.ParseUsage(Kit.Json("""{"config": {"currentPeriod": {"type": "USAGE_PERIOD_TYPE_MONTHLY", "end": "2026-11-01T00:00:00Z"}}}"""));
        Assert.True(PyJson.Same(usage, Kit.Json("""{"scoped": [{"name": "Monthly limit", "pct": 0.0, "resets_at": "2026-11-01T00:00:00Z"}]}""")));
        Assert.Empty(Grok.ParseUsage(new JsonObject()));
    }

    [Fact]
    public void NoUsagePaths()
    {
        Live(new JsonObject { ["xai::api_key"] = Record("k@example.com", "u9", mode: "api_key") });
        Run("add-current");
        Live(Store("x@example.com", "u3", expires: "2000-01-01T00:00:00Z"));
        Run("add-current");
        Live(new JsonObject());
        var (_, result) = Run("list");
        var (api, expired) = ((JsonObject)result["accounts"]![0]!, (JsonObject)result["accounts"]![1]!);
        Assert.Equal("api_key", api.Str("usageStatus"));
        Assert.Null(api["usage"]);
        Assert.Equal("usage not available", api.Str("usageNote"));
        Assert.Equal("token_expired", expired.Str("usageStatus"));
        Assert.Contains("expired", expired.Str("usageNote"));
        Assert.Empty(_calls); // neither path touches the network
    }

    [Fact]
    public void A401MarksTheLoginExpired()
    {
        Live(Store("a@example.com", "u1"));
        Run("add-current");
        _home.Server.On(Grok.BillingUrl, _ => new FakeReply(401, []));
        var (_, result) = Run("list");
        Assert.Equal("token_expired", result.Str("accounts", "0", "usageStatus"));
    }

    [Fact]
    public void CacheTtlAndNetworkFailure()
    {
        Live(Store("a@example.com", "u1"));
        Run("add-current");
        _home.Clock.Now = 1_000_000;
        Run("list");
        _home.Clock.Advance(30);
        Run("list", "--refresh");
        Assert.Single(_calls); // a forced refresh is still floored at 60 s
        _home.Clock.Advance(100);
        Run("list");
        Assert.Single(_calls); // 130 s < 180 s TTL
        Run("list", "--refresh");
        Assert.Equal(2, _calls.Count);
        _home.Http.Offline = true;
        _home.Clock.Advance(200);
        var (code, result) = Run("list");
        var row = (JsonObject)result["accounts"]![0]!;
        Assert.Equal(0, code);
        Assert.Equal("unavailable", row.Str("usageStatus"));
        Assert.Equal("network", row.Str("usageError"));
        Assert.Equal(37.5, row.Num("lastGoodUsage", "sevenDay", "pct"));
        Assert.Equal(200, row.Num("lastGoodAgeSeconds"));
    }

    [Fact]
    public void EnrollRemoveAndRun()
    {
        var iso = _home.In("iso");
        _home.Write(Path.Combine(iso, "auth.json"), PyJson.Dumps(Store("c@example.com", "u4", "c")));
        var (code, result) = Run("enroll", iso);
        Assert.Equal(0, code);
        Assert.Equal("c@example.com", result.Str("added", "email"));

        string? runHome = null;
        var hadAuth = false;
        _home.Processes.Found["grok"] = "grok";
        _home.Processes.Answer = spec =>
        {
            runHome = spec.Env!["GROK_HOME"];
            var auth = Path.Combine(runHome, "auth.json");
            hadAuth = File.Exists(auth);
            File.WriteAllText(auth, PyJson.Dumps(Store("c@example.com", "u4", "c2")));
            return new ProcessOutcome(0, "", "");
        };
        (code, _) = Run("run", "1");
        Assert.Equal(0, code);
        Assert.True(hadAuth);
        Assert.StartsWith(Grok.StoreDir(), runHome);
        Assert.False(File.Exists(Path.Combine(runHome!, "auth.json")));
        Assert.EndsWith("c2", KeyOf(1));

        (code, _) = Run("remove", "1");
        Assert.Equal(0, code);
        Assert.Empty(Grok.Roster());
        Assert.False(File.Exists(Grok.CredPath(1)));
    }

    [Fact]
    public void RunRefusesTheLiveLoginAndAMissingCli()
    {
        Live(Store("a@example.com", "u1"));
        Run("add-current");
        var (code, result) = Run("run", "1");
        Assert.Equal(1, code);
        Assert.Contains("live login", Kit.ErrorMessage(result));
        Live(new JsonObject());
        (_, result) = Run("run", "1");
        Assert.Equal("grok CLI not found on PATH", Kit.ErrorMessage(result));
    }

    [Fact]
    public void ListSweepsAnOrphanedRunHome()
    {
        Grok.Import(Grok.DefaultScope, Record("b@example.com", "user-b", "b"));
        var runHome = Path.Combine(Grok.StoreDir(), "homes", "1");
        _home.Write(Path.Combine(runHome, "auth.json"), PyJson.Dumps(Store("b@example.com", "user-b", "b2")));
        Run("list");
        Assert.False(File.Exists(Path.Combine(runHome, "auth.json")));
        Assert.EndsWith("-b2", KeyOf(1));
    }

    [Fact]
    public void ListPacesNetworkFetches()
    {
        Live(Store("a@example.com", "u1"));
        Run("add-current");
        Live(new JsonObject { ["xai::api_key"] = Record("k@example.com", "u9", mode: "api_key") });
        Run("add-current");
        Live(Store("c@example.com", "u3", "c"));
        Run("add-current");
        var log = new List<string>();
        Kit.Pace(_home, log);
        _home.Server.On(Grok.BillingUrl, _ =>
        {
            log.Add("get");
            return FakeReply.Json(Kit.Json(Usage));
        });
        Run("list");
        Assert.Equal(["get", "7.0", "get"], log); // the API-key row makes no request, so no gap
        Run("list");
        Assert.Equal(3, log.Count); // all cached
    }

    [Fact]
    public void AnExpiredLiveLoginIsRenewedByStartingGrokOnce()
    {
        Live(Store("x@example.com", "u1", "old", "2000-01-01T00:00:00Z"));
        Run("add-current");
        var ran = new List<string>();
        _home.Processes.Found["grok"] = "grok";
        _home.Processes.Answer = spec =>
        {
            ran.Add(string.Join(" ", spec.Args));
            Assert.Equal("", spec.Input);
            Assert.Equal(45, spec.TimeoutS);
            Live(Store("x@example.com", "u1", "new")); // what grok's own refresh leaves behind
            return new ProcessOutcome(0, "", "");
        };
        var (_, result) = Run("list");
        Assert.Equal(["models"], ran); // no model call, no prompt: never a stopped session
        Assert.Equal("ok", result.Str("accounts", "0", "usageStatus"));
        Assert.Equal(37.5, result.Num("accounts", "0", "usage", "sevenDay", "pct"));
        Assert.Equal([$"Bearer {Kit.Secret}-access-new"], _calls);
        Live(Store("x@example.com", "u1", "old", "2000-01-01T00:00:00Z"));
        Run("list");
        Assert.Single(ran); // at most once per half hour
    }

    [Fact]
    public void RemoveKeepsTheRosterWhenKeychainCleanupFails()
    {
        _home.World.Platform = Platform.MacOS;
        Grok.SaveRoster([new JsonObject { ["number"] = 1, ["email"] = "synthetic@example.invalid" }]);
        Grok.Seal(1, "synthetic", new JsonObject { ["key"] = Kit.Secret });
        _home.Keychain.Fail = (operation, _, _) => { if (operation == "delete") throw new KeychainError("denied"); };
        Assert.Throws<ProviderCredentialsError>(() => Grok.CmdRemove(1));
        Assert.Equal(1, Grok.Roster()[0]["number"].Int());
        Assert.True(File.Exists(Grok.CredPath(1)));
    }
}
