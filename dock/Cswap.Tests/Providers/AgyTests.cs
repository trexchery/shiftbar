// tests/test_provider_antigravity.py. The live credential store, HTTP and agy itself are made up.
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class AgyTests : IDisposable
{
    private readonly TestHome _home;
    private readonly IDisposable _use;
    private readonly List<string?> _asked = []; // the profile each question was asked in (null: the live login's)
    private Func<string[], Dictionary<string, string>, ProcessOutcome> _agy;
    private const string Target = "gemini:antigravity";

    private const string Quota = """
        {"groups": [
          {"name": "Claude and GPT models", "buckets": [
             {"id": "3p-weekly", "window": "weekly", "remaining_fraction": 0.75, "reset_time": "2026-12-01T00:00:00Z"},
             {"id": "3p-5h", "window": "5h", "remaining_fraction": 1}]},
          {"name": "Gemini models", "buckets": [{"id": "g-weekly", "window": "weekly", "remaining_fraction": 0}]}],
         "description": "synthetic"}
        """;

    public AgyTests()
    {
        _home = new TestHome(Platform.Windows);
        _use = Sys.Use(_home.World);
        // Never the real agy: a made-up one in the made-up bin folder, answered in this process.
        var exe = Path.Combine(_home.Root, "bin", "agy.exe");
        File.WriteAllText(exe, "made up");
        _home.Processes.Found["agy"] = exe;
        _agy = Answer();
        _home.Processes.Answer = spec => _agy([.. spec.Args], (Dictionary<string, string>)spec.Env!);
        _home.Server.On(Antigravity.UserinfoUrl, _ => new FakeReply(500, []));
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private Func<string[], Dictionary<string, string>, ProcessOutcome> Answer(int code = 0, string? output = null, string error = "") =>
        (args, env) =>
        {
            if (args.Contains("--help")) return new(0, "", "Usage: agy.EXE usage [flags]");
            Assert.Equal(["--no-server", "usage", "--json"], args);
            lock (_asked) _asked.Add(env.ContainsKey(Antigravity.ForceFileEnv) ? env["USERPROFILE"] : null);
            return new(code, output ?? PyJson.Dumps(new JsonObject
            {
                ["status"] = "SUCCESS", ["command"] = new JsonObject { ["name"] = "usage", ["data"] = Kit.Json(Quota) },
            }), error);
        };

    private static JsonObject Blob(string? email, string tag = "a", string expiry = "2099-01-01T00:00:00.1234567-06:00")
    {
        var blob = new JsonObject
        {
            ["token"] = new JsonObject
            {
                ["access_token"] = $"{Kit.Secret}-access-{tag}", ["token_type"] = "Bearer", ["refresh_token"] = $"{Kit.Secret}-refresh-{tag}",
                ["expiry"] = expiry, ["expires_in"] = 3599,
            },
            ["auth_method"] = "consumer",
        };
        if (email is not null) blob["id_token_email"] = email;
        return blob;
    }

    private void Live(JsonNode? blob)
    {
        if (blob is null) _home.WinCredentials.Data.Remove(Target);
        else _home.WinCredentials.Data[Target] = Encoding.UTF8.GetBytes(PyJson.Dumps(blob));
    }

    private JsonNode LiveNow() => Kit.Json(Encoding.UTF8.GetString(_home.WinCredentials.Data[Target]));
    private (int Code, JsonObject Out) Run(params string[] argv) => Kit.Run(_home, Antigravity.Main, argv);
    private static string AccessOf(long n) => Antigravity.Unseal(n)["token"]!["access_token"].Str()!;

    [Fact]
    public void SealStoreRoundTrip()
    {
        var blob = Blob("a@example.com");
        Antigravity.Seal(7, blob);
        var raw = File.ReadAllText(Antigravity.CredPath(7));
        Assert.DoesNotContain(Kit.Secret, raw);
        Assert.True(PyJson.Same(Kit.Json(Dpapi.Unseal(raw)), new JsonObject { ["blob"] = blob.DeepClone() }));
        Assert.True(PyJson.Same(Antigravity.Unseal(7), blob));
    }

    [Fact]
    public void AddCurrentDedupesByEmail()
    {
        Live(Blob("A@example.com"));
        var (code, result) = Run("add-current");
        Assert.Equal(0, code);
        Assert.True(PyJson.Same(result["added"], Kit.Json("""{"number": 1, "email": "A@example.com", "created": true}""")));
        Live(Blob("a@example.com", "refreshed"));
        (_, result) = Run("add-current");
        Assert.False(result.Flag("added", "created"));
        Assert.Single(Antigravity.Roster());
        Assert.EndsWith("refreshed", AccessOf(1));
    }

    [Fact]
    public void AddCurrentSignedOut()
    {
        var (code, result) = Run("add-current");
        Assert.Equal(1, code);
        Assert.True(result.ContainsKey("error"));
    }

    [Fact]
    public void CredentialManagerFailuresAreReported()
    {
        var store = new Failing();
        _home.World.WinCredentials = store;
        var (code, result) = Run("add-current");
        Assert.Equal(1, code);
        Assert.Equal("Credential Manager read failed (error 5)", Kit.ErrorMessage(result));
    }

    private sealed class Failing : IWinCredentials
    {
        public byte[]? Read(string target) => throw new WinCredentialError(5);
        public void Write(string target, string userName, byte[] blob) => throw new WinCredentialError(5);
    }

    [Fact]
    public void EmailFallbacks()
    {
        var blob = Blob(null);
        _home.Server.On(Antigravity.UserinfoUrl, new JsonObject { ["email"] = "u@example.com" });
        Assert.Equal("u@example.com", Antigravity.EmailOf(blob));
        _home.Server.On(Antigravity.UserinfoUrl, _ => new FakeReply(401, []));
        var logs = _home.In("logs");
        _home.Write(Path.Combine(logs, "cli-20261128_000000.log"),
            "I1128 server_oauth.go:226] OAuth: authenticated successfully as l@example.com\n");
        Assert.Equal("l@example.com", Antigravity.EmailOf(blob, logs));
        Assert.Throws<AgyError>(() => Antigravity.EmailOf(blob, _home.In("missing")));
    }

    [Fact]
    public void ExpiryParsesGoNanoseconds()
    {
        Assert.True(Antigravity.Expired(Blob("a@x", expiry: "2000-01-01T00:00:00.123456789Z"), 1e9));
        Assert.False(Antigravity.Expired(Blob("a@x"), 1e9));
    }

    [Fact]
    public void SwitchWritesTheTargetAndPreservesTheLiveLogin()
    {
        Live(Blob("b@example.com", "b"));
        Run("add-current");
        Live(Blob("a@example.com", "a"));
        Run("add-current");
        Live(Blob("a@example.com", "a2")); // agy refreshed it since
        var (code, result) = Run("switch", "1");
        Assert.Equal(0, code);
        Assert.True(result.Flag("switched"));
        Assert.True(PyJson.Same(result["from"], Kit.Json("""{"number": 2, "email": "a@example.com"}""")));
        Assert.Contains("restarted", result.Str("note"));
        var written = LiveNow();
        Assert.Equal("b@example.com", written.Get("id_token_email").Str());
        Assert.EndsWith("-b", written.Get("token").Get("access_token").Str());
        Assert.EndsWith("a2", AccessOf(2)); // refreshed live login kept
        var backup = ProviderCredentials.Read(Antigravity.CredPath("live-backup"), ProviderFiles.AtomicWrite);
        Assert.NotNull(Kit.Json(backup).Get("blob").Get("raw").Str());
        (_, result) = Run("switch", "1");
        Assert.False(result.Flag("switched"));
        Assert.Equal("already active", result.Str("reason"));
    }

    [Fact]
    public void SwitchAndListFollowTheEntryAgyReads()
    {
        // The mark file decides which entry agy 1.6.4 reads; each kind of login stays in its own entry.
        const string unifiedTarget = "gemini:antigravity-unified";
        var mark = _home.In(Antigravity.UnifiedMark);
        var older = Blob("a@example.com", "a");
        var unified = Blob("b@example.com", "b");
        unified["unified"] = true;
        unified["writer_id"] = "w";
        _home.WinCredentials.Data[Target] = Encoding.UTF8.GetBytes(PyJson.Dumps(older));
        _home.WinCredentials.Data[unifiedTarget] = Encoding.UTF8.GetBytes(PyJson.Dumps(unified));
        Run("add-current");
        Directory.CreateDirectory(Path.GetDirectoryName(mark)!);
        File.WriteAllText(mark, "");
        Run("add-current");
        Assert.Equal(2, Run("list").Out.Int("activeAccountNumber"));

        var (code, result) = Run("switch", "1");
        Assert.Equal(0, code);
        Assert.True(result.Flag("switched"));
        Assert.Equal(2, result.Int("from", "number"));
        Assert.False(File.Exists(mark));
        Assert.Equal(1, Run("list").Out.Int("activeAccountNumber"));

        Assert.True(Run("switch", "2").Out.Flag("switched"));
        Assert.True(File.Exists(mark));
        Assert.Equal(2, Run("list").Out.Int("activeAccountNumber"));
        Assert.True(PyJson.Same(Kit.Json(Encoding.UTF8.GetString(_home.WinCredentials.Data[Target])), older));
        Assert.True(PyJson.Same(Kit.Json(Encoding.UTF8.GetString(_home.WinCredentials.Data[unifiedTarget])), unified));
    }

    [Fact]
    public void SwitchEnrollsAnUnknownLiveLogin()
    {
        Live(Blob("b@example.com", "b"));
        Run("add-current");
        Live(Blob("new@example.com", "n")); // never enrolled
        var (code, result) = Run("switch", "1");
        Assert.Equal(0, code);
        Assert.True(PyJson.Same(result["from"], Kit.Json("""{"number": 2, "email": "new@example.com"}""")));
        Assert.EndsWith("-n", AccessOf(2)); // not lost
    }

    [Fact]
    public void AMacLoginIsReadAndWrittenInTheGoKeyringLayout()
    {
        _home.World.Platform = Platform.MacOS;
        _home.Keychain.Data[("gemini", "antigravity")] =
            "go-keyring-base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(PyJson.Dumps(Blob("b@example.com", "b"))));
        Run("add-current");
        _home.Keychain.Data[("gemini", "antigravity")] =
            "go-keyring-base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(PyJson.Dumps(Blob("a@example.com"))));
        var (code, result) = Run("switch", "1");
        Assert.Equal(0, code);
        Assert.True(result.Flag("switched"));
        Assert.StartsWith("go-keyring-base64:", _home.Keychain.Data[("gemini", "antigravity")]);
        _home.Keychain.Fail = (operation, service, _) => { if (service == "gemini") throw new KeychainError("locked"); };
        (code, result) = Run("add-current");
        Assert.Equal(1, code);
        Assert.Equal("Keychain is unavailable; unlock it and retry", Kit.ErrorMessage(result));
    }

    [Fact]
    public void ListEnvelopeAndUsage()
    {
        Live(Blob("b@example.com", "b"));
        Run("add-current");
        Live(Blob("a@example.com"));
        Run("add-current");
        var (code, result) = Run("list");
        Assert.Equal(0, code);
        Assert.Equal(1, result.Int("schemaVersion"));
        Assert.Equal(2, result.Int("activeAccountNumber"));
        var (first, second) = ((JsonObject)result["accounts"]![0]!, (JsonObject)result["accounts"]![1]!);
        Assert.True(second.Flag("active"));
        Assert.False(first.Flag("active"));
        Assert.Equal("ok", first.Str("usageStatus"));
        // every limit is named by its model group
        Assert.Null(Kit.At(first, "usage", "fiveHour"));
        Assert.Null(Kit.At(first, "usage", "sevenDay"));
        var windows = ((JsonArray)Kit.At(first, "usage", "scoped")!).ToDictionary(w => w.Get("name").Str()!, w => (JsonObject)w!);
        Assert.Equal(25.0, windows["Claude and GPT models · weekly"].Num("pct"));
        Assert.Equal("2026-12-01T00:00:00Z", windows["Claude and GPT models · weekly"].Str("resetsAt"));
        Assert.Equal(0.0, windows["Claude and GPT models · 5-hour"].Num("pct"));
        Assert.Equal(100.0, windows["Gemini models · weekly"].Num("pct"));
        // the live login is asked about as it is, the other in a profile of its own, whose plaintext is gone again
        var runHome = Path.Combine(Antigravity.StoreDir(), "homes", "1");
        Assert.Equal(new[] { "", Paths.Normalize(runHome) }.Order(), _asked.Select(a => a ?? "").Order());
        Assert.Empty(Directory.GetFiles(runHome, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void TheGeminiGroupReadsAsItsOwnNamedWindows()
    {
        var usage = Antigravity.ParseUsage(Kit.Json("""
            [{"name": "Gemini Models", "buckets": [
               {"window": "weekly", "remaining_fraction": 0.53638875, "reset_time": "2026-12-05T18:37:27Z"},
               {"window": "5h", "remaining_fraction": 0.16468734, "reset_time": "2026-11-29T04:37:27Z"}]},
             {"name": "Claude and GPT models", "buckets": [{"window": "5h", "remaining_fraction": 1}]}]
            """));
        var windows = ((JsonArray)usage["scoped"]!).ToDictionary(w => w.Get("name").Str()!, w => w.Get("pct").Num()!.Value);
        Assert.Equal(3, windows.Count);
        Assert.Equal(46.4, windows["Gemini Models · weekly"]);
        Assert.Equal(83.5, windows["Gemini Models · 5-hour"]);
        Assert.Equal(0.0, windows["Claude and GPT models · 5-hour"]);
    }

    [Fact]
    public void ParseUsageSkipsUnknownAndDisabled()
    {
        Assert.Empty(Antigravity.ParseUsage(null));
        Assert.Empty(Antigravity.ParseUsage(Kit.Json(
            """[{"buckets": [{"window": "5h"}, {"window": "weekly", "remaining_fraction": 0.5, "disabled": true}]}]""")));
    }

    [Fact]
    public void CacheTtlAndATimeout()
    {
        Live(Blob("a@example.com"));
        Run("add-current");
        _home.Clock.Now = 1_000_000;
        Run("list");
        _home.Clock.Advance(30);
        Run("list", "--refresh");
        Assert.Single(_asked); // a forced refresh is still floored at 60 s
        _home.Clock.Advance(100);
        Run("list");
        Assert.Single(_asked); // 130 s < 180 s TTL
        Run("list", "--refresh");
        Assert.Equal(2, _asked.Count);
        _agy = (_, _) => throw new ProcessTimeout("agy", 45);
        _home.Clock.Advance(200);
        var (code, result) = Run("list");
        var row = (JsonObject)result["accounts"]![0]!;
        Assert.Equal(0, code);
        Assert.Equal("unavailable", row.Str("usageStatus"));
        Assert.Equal("timeout", row.Str("usageError"));
        Assert.Equal(25.0, ((JsonArray)Kit.At(row, "lastGoodUsage", "scoped")!)
            .Single(w => w.Get("name").Str() == "Claude and GPT models · weekly").Get("pct").Num());
        Assert.Equal(200, row.Num("lastGoodAgeSeconds"));
    }

    [Fact]
    public void LoginEnvRedirectsTheProfile()
    {
        var iso = _home.In("iso");
        var (code, result) = Run("login-env", iso);
        Assert.Equal(0, code);
        Assert.Equal(iso, result.Str("env", "USERPROFILE"));
        Assert.Equal("1", result.Str("env", Antigravity.ForceFileEnv));
    }

    [Fact]
    public void EnrollRemoveAndRun()
    {
        var iso = _home.In("iso");
        var tokens = Path.Combine(iso, ".gemini", "antigravity-cli");
        _home.Write(Path.Combine(tokens, "settings.json"), """{"model": "x"}""");
        _home.Write(Path.Combine(tokens, "tokens.json"), PyJson.Dumps(Blob("c@example.com", "c")));
        var (code, result) = Run("enroll", iso);
        Assert.Equal(0, code);
        Assert.Equal("c@example.com", result.Str("added", "email"));
        Assert.True(PyJson.Same(Antigravity.Layout(), Kit.Json("""{"relpath": ".gemini/antigravity-cli/tokens.json", "shape": "stored"}""")));

        string? runHome = null, force = null;
        var had = false;
        _agy = (_, env) =>
        {
            runHome = env["USERPROFILE"];
            force = env[Antigravity.ForceFileEnv];
            var token = Path.Combine(runHome, ".gemini", "antigravity-cli", "tokens.json");
            had = File.Exists(token);
            File.WriteAllText(token, PyJson.Dumps(Blob("c@example.com", "c2")));
            return new(0, "", "");
        };
        (code, _) = Run("run", "1");
        Assert.Equal(0, code);
        Assert.True(had);
        Assert.Equal("1", force);
        Assert.StartsWith(Antigravity.StoreDir(), runHome);
        Assert.False(File.Exists(Path.Combine(runHome!, ".gemini", "antigravity-cli", "tokens.json")));
        Assert.EndsWith("c2", AccessOf(1));

        (code, _) = Run("remove", "1");
        Assert.Equal(0, code);
        Assert.Empty(Antigravity.Roster());
        Assert.False(File.Exists(Antigravity.CredPath(1)));
    }

    [Fact]
    public void EnrollBareOauth2FileAndMissing()
    {
        var iso = _home.In("iso");
        Directory.CreateDirectory(iso);
        var (code, result) = Run("enroll", iso);
        Assert.Equal(1, code);
        Assert.Contains("add-current", Kit.ErrorMessage(result));
        _home.Write(Path.Combine(iso, "tok"), PyJson.Dumps(Blob(null, "d")["token"]));
        (code, _) = Run("enroll", iso);
        Assert.Equal(1, code); // no e-mail anywhere (userinfo fails, no logs)
        _home.Write(Path.Combine(iso, ".gemini", "antigravity-cli", "log", "cli-1.log"), "OAuth: authenticated successfully as d@example.com\n");
        (code, result) = Run("enroll", iso);
        Assert.Equal(0, code);
        Assert.Equal("d@example.com", result.Str("added", "email"));
        Assert.Equal("oauth2", Antigravity.Layout()!["shape"].Str());
    }

    [Fact]
    public void RunNeedsTheLayoutAndRefusesTheLiveLogin()
    {
        Live(Blob("a@example.com"));
        Run("add-current");
        var (code, result) = Run("run", "1");
        Assert.Equal(1, code);
        Assert.Contains("live login", Kit.ErrorMessage(result));
        Live(null);
        (code, result) = Run("run", "1");
        Assert.Equal(1, code);
        Assert.Contains("enroll", Kit.ErrorMessage(result));
    }

    private static void Layout(string relpath) => ProviderFiles.AtomicWrite(Path.Combine(Antigravity.StoreDir(), "layout.json"),
        PyJson.Dumps(new JsonObject { ["relpath"] = relpath, ["shape"] = "stored" }));

    [Fact]
    public void ListSweepsAnOrphanedRunHome()
    {
        Antigravity.Import(Blob("b@example.com", "b"), "b@example.com");
        Layout("t/tok.json");
        var token = Path.Combine(Antigravity.StoreDir(), "homes", "1", "t", "tok.json");
        _home.Write(token, PyJson.Dumps(Blob("b@example.com", "b2")));
        Run("list");
        Assert.False(File.Exists(token));
        Assert.EndsWith("-b2", AccessOf(1));
    }

    [Fact]
    public void RunSignsInEveryReleaseWhateverFileNameEnrollLearned()
    {
        var (current, older) = (Antigravity.TokenFiles[0], Antigravity.TokenFiles[1]);
        Antigravity.Import(Blob("b@example.com", "b"), "b@example.com");
        Layout(older);
        var runHome = Path.Combine(Antigravity.StoreDir(), "homes", "1");
        var seen = new List<string?>();
        _agy = (_, _) =>
        {
            seen.AddRange(Antigravity.TokenFiles.Select(rel =>
                Antigravity.ParseBlob(File.ReadAllText(Path.Combine(runHome, rel)))!["id_token_email"].Str()));
            File.WriteAllText(Path.Combine(runHome, current), PyJson.Dumps(Blob("b@example.com", "b2")));
            return new(0, "", "");
        };
        var (code, _) = Run("run", "1");
        Assert.Equal(0, code);
        Assert.Equal(["b@example.com", "b@example.com"], seen);
        Assert.EndsWith("-b2", AccessOf(1));
        Assert.DoesNotContain(Antigravity.TokenFiles, rel => File.Exists(Path.Combine(runHome, rel)));

        _home.Write(Path.Combine(runHome, current), PyJson.Dumps(Blob("b@example.com", "b3")));
        _agy = Answer();
        Run("list"); // a run that died: the plaintext goes, the refreshed login stays
        Assert.False(File.Exists(Path.Combine(runHome, current)));
        Assert.EndsWith("-b3", AccessOf(1));
    }

    [Fact]
    public void KeychainDecodeGoKeyringPrefixes()
    {
        var text = PyJson.Dumps(Blob("m@example.com"));
        var bytes = Encoding.UTF8.GetBytes(text);
        Assert.Equal(text, Antigravity.KeychainDecode("go-keyring-base64:" + Convert.ToBase64String(bytes)));
        Assert.Equal(text, Antigravity.KeychainDecode("go-keyring-encoded:" + Convert.ToHexString(bytes).ToLowerInvariant()));
        Assert.Equal(text, Antigravity.KeychainDecode(text + "\n"));
    }

    [Fact]
    public void TheCommandLineReachesAgy()
    {
        var run = _home.Run("agy", "list", "--json");
        Assert.Equal(0, run.Code);
        Assert.Empty((JsonArray)run.Json["accounts"]!);
    }

    // -- renewing a dormant account's access token

    private void Two()
    {
        foreach (var name in new[] { "b", "a" })
        {
            Live(Blob($"{name}@example.com", name));
            Run("add-current");
        }
    }

    [Fact]
    public void WhatAgyRenewedForAnIdleAccountIsKept()
    {
        Two();
        _agy = (args, env) =>
        {
            if (env.ContainsKey(Antigravity.ForceFileEnv) && !args.Contains("--help"))
            {
                var path = Path.Combine(env["USERPROFILE"], Antigravity.TokenFiles[0]);
                Assert.EndsWith("-access-b", Kit.ReadJson(path).Get("token").Get("access_token").Str());
                Thread.Sleep(20);
                File.WriteAllText(path, PyJson.Dumps(Blob("b@example.com", "renewed")));
            }
            return Answer()(args, env);
        };
        Run("list");
        Assert.EndsWith("-access-renewed", AccessOf(1));
    }

    [Fact]
    public void ALoginAgyCannotUseIsExpiredAndNothingElseIs()
    {
        Two();
        _agy = Answer(1, "", "Error: Please sign in to view account usage.");
        var (_, result) = Run("list");
        Assert.Equal(["token_expired", "token_expired"], ((JsonArray)result["accounts"]!).Select(a => a.Get("usageStatus").Str()));
        Assert.Contains("sign in again", result.Str("accounts", "0", "usageNote"));
        foreach (var (answer, error) in new[]
                 {
                     (Answer(3, ""), "agy-exit-3"), (Answer(output: "not json"), "unreadable"), (Answer(output: "{}"), "unreadable"),
                 })
        {
            _agy = answer;
            _home.Clock.Advance(1000);
            (_, result) = Run("list");
            Assert.Equal([error], ((JsonArray)result["accounts"]!).Select(a => a.Get("usageError").Str()).Distinct());
        }
    }

    [Fact]
    public void AReleaseWithoutTheCommandIsNeverGivenTheWordAsAPrompt()
    {
        Two();
        var asked = new List<string>();
        _agy = (args, _) =>
        {
            asked.Add(string.Join(" ", args));
            return new(0, "Usage of agy.exe:\n  --print", "");
        };
        Run("list");
        _home.Clock.Advance(1000);
        var (_, result) = Run("list");
        Assert.Equal(["usage --help"], asked); // once per release
        Assert.Contains("update Antigravity", result.Str("accounts", "0", "usageNote"));
    }

    /// <summary>Both engines must name a release alike, or each would ask agy again after the other (.NET sees times in steps of 100 ns).</summary>
    [Fact]
    public void AReleaseIsNamedAsPythonNamesIt()
    {
        Live(Blob("a@example.com"));
        Run("add-current");
        Run("list");
        var named = Kit.ReadJson(Path.Combine(Antigravity.StoreDir(), "cache.json")).Get("agy-release").Get("release").Str();
        var python = Python.Run(["-c", "import os,sys\ns=os.stat(sys.argv[1])\nprint(f'{s.st_size}-{s.st_mtime_ns // 100 * 100}')",
            _home.Processes.Found["agy"]], TestHome.Environment(_home.Root, _home.Home), _home.Cwd);
        Assert.Equal(python.Out.Trim(), named);
    }

    [Fact]
    public void WithoutAgyTheRowsSaySo()
    {
        Two();
        _home.Processes.Found.Clear();
        var (_, result) = Run("list");
        Assert.Equal("agy-not-found", result.Str("accounts", "0", "usageError"));
    }
}
