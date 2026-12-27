// The provider commands, hand-off and transplant on both engines: every command and flag, and the failures.
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class ProviderParityTests
{
    private const string Far = "2100-01-01T00:00:00Z";

    private static void Script(TestHome h, string name, string text) =>
        File.WriteAllText(Path.Combine(h.Root, "bin", name), "@echo off\r\n" + text.Replace("\n", "\r\n"), new UTF8Encoding(false));

    /// <summary>A made-up CLI in the made-up bin folder for Python, and the same behaviour for C#.</summary>
    private static void Cli(TestHome h, string name, string script, Func<ProcessSpec, ProcessOutcome> answer)
    {
        Script(h, name + ".cmd", script);
        h.Processes.Found[name] = Path.Combine(h.Root, "bin", name + ".cmd");
        h.Processes.Answer = answer;
    }

    // ---- codex ---------------------------------------------------------------------------------

    private static void Codex(TestHome h) =>
        h.Codex.Managed(1, "a@example.com").Managed(2, "b@example.com", "acct-b").Live("a@example.com");

    private static JsonObject CodexUsage(double five, double week) => new()
    {
        ["rate_limit"] = new JsonObject
        {
            ["allowed"] = true, ["limit_reached"] = false,
            ["primary_window"] = new JsonObject { ["used_percent"] = five, ["limit_window_seconds"] = 18000, ["reset_at"] = 1900000000 },
            ["secondary_window"] = new JsonObject { ["used_percent"] = week, ["limit_window_seconds"] = 604800, ["reset_at"] = 1900500000 },
        },
    };

    private static void CodexRoutes(FakeServer s) => s.On(Cswap.Codex.UsageUrl, request =>
        FakeReply.Json(request.Header("Authorization")!.Contains("a@example.com") ? CodexUsage(97, 40) : CodexUsage(3, 11.5)));

    [Fact]
    public void CodexListAndCache() => Parity.Same(new Case(
        ["codex", "list", "--json"], ["codex", "list"], ["codex", "--json", "list", "--refresh"]) { Seed = Codex, Routes = CodexRoutes });

    [Fact]
    public void CodexListEmpty() => Parity.Same(new Case(["codex", "list", "--json"], ["codex", "list", "--refresh"]));

    [Theory]
    [InlineData(401, "")]
    [InlineData(500, "oops")]
    [InlineData(200, "not json")]
    [InlineData(200, "{}")]
    [InlineData(200, "[1]")]
    public void CodexListWhenTheServerFails(int status, string body) => Parity.Same(new Case(["codex", "list", "--json"])
    {
        Seed = Codex, Routes = s => s.On(Cswap.Codex.UsageUrl, _ => FakeReply.Text(body, status)),
    });

    [Fact]
    public void CodexSwitchRemoveAndTheirRefusals() => Parity.Same(new Case(
        ["codex", "switch", "2", "--json"], ["codex", "switch", "2", "--json"], ["codex", "switch", "9"], ["codex", "switch", "1"],
        ["codex", "remove", "2", "--json"], ["codex", "remove", "2"], ["codex", "add-current", "--json"]) { Seed = Codex });

    [Fact]
    public void CodexSwitchWithoutStoredCredentials() => Parity.Same(new Case(["codex", "switch", "2"], ["codex", "list"])
    {
        Seed = h =>
        {
            Codex(h);
            File.Delete(h.Store("providers", "codex", "creds", "2.enc"));
            h.Server.On(Cswap.Codex.UsageUrl, _ => new FakeReply(500, []));
        },
    });

    [Fact]
    public void CodexDamagedFiles() => Parity.Same(new Case(
        ["codex", "list", "--json"], ["codex", "switch", "2"], ["codex", "add-current"])
    {
        Seed = h =>
        {
            Codex(h);
            h.Write(h.Store("providers", "codex", "cache.json"), "{broken");
            h.Write(h.Store("providers", "codex", "creds", "2.enc"), "garbage!");
            h.Write(".codex/auth.json", "{not json");
        },
    });

    [Fact]
    public void CodexDamagedRoster() => Parity.Same(new Case(
        ["codex", "list"], ["codex", "switch", "1"], ["codex", "add-current"], ["codex", "remove", "1"], ["codex", "run", "1"])
    {
        Seed = h =>
        {
            h.Codex.Live("a@example.com");
            h.Write(h.Store("providers", "codex", "accounts.json"), "{\"accounts\": [");
        },
    });

    [Fact]
    public void CodexWithoutALoginOrWithAnApiKey() => Parity.Same(new Case(
        ["codex", "add-current", "--json"], ["codex", "switch", "1"], ["codex", "token"])
    {
        Seed = h => h.Codex.Managed(1, "a@example.com"),
    });

    [Fact]
    public void CodexAnApiKeyLoginIsNotLost() => Parity.Same(new Case(
        ["codex", "add-current"], ["codex", "switch", "1"], ["codex", "token"])
    {
        Seed = h =>
        {
            h.Codex.Managed(1, "a@example.com");
            h.Write(".codex/auth.json", "{\"OPENAI_API_KEY\": \"made-up\", \"tokens\": null}");
        },
    });

    [Fact]
    public void CodexEnroll() => Parity.Same(new Case(
        ["codex", "enroll", "{work}/iso", "--json"], ["codex", "enroll", "{work}/none"], ["codex", "enroll", "{work}/empty"])
    {
        Seed = h =>
        {
            h.Write(Path.Combine(h.Cwd, "iso", "auth.json"), PyJson.Dumps(CodexRig.Auth("e@example.com")));
            Directory.CreateDirectory(Path.Combine(h.Cwd, "empty"));
        },
    });

    [Fact]
    public void CodexToken() => Parity.Same(new Case(["codex", "token"], ["codex", "token", "--json", "extra"]) { Seed = Codex });

    [Fact]
    public void CodexTokenExpired() => Parity.Same(new Case(["codex", "token"])
    {
        Seed = h => h.Write(".codex/auth.json", PyJson.Dumps(new JsonObject
        {
            ["tokens"] = new JsonObject { ["access_token"] = Made.Jwt(new JsonObject { ["exp"] = 1000 }) },
        })),
    });

    [Fact]
    public void CodexSeamless() => Parity.Same(new Case(
        ["codex", "seamless", "status", "--json"], ["codex", "seamless", "on"], ["codex", "seamless", "on"],
        ["codex", "seamless", "status"], ["codex", "seamless", "off"], ["codex", "seamless", "off"])
    {
        Seed = h => h.Write(".codex/config.toml", "model = \"m\"\n\n[projects.\"C:/w\"]\ntrust_level = \"trusted\""),
    });

    [Fact]
    public void CodexSeamlessWithoutAConfigOrWithAnOwnProvider() => Parity.Same(new Case(
        ["codex", "seamless", "off"], ["codex", "seamless", "on"], ["codex", "seamless", "off"])
    {
        Seed = h => Directory.CreateDirectory(h.In(".codex")),
    });

    [Fact]
    public void CodexSeamlessLeavesTheUsersProvider() => Parity.Same(new Case(["codex", "seamless", "on"], ["codex", "seamless", "status"])
    {
        Seed = h => h.Write(".codex/config.toml", "model_provider = \"ollama\"\n"),
    });

    [WindowsFact]
    public void CodexRun()
    {
        const string refreshed = "{\"tokens\": {\"access_token\": \"new\", \"account_id\": \"acct-b\"}}";
        Parity.Same(new Case(["codex", "run", "2", "--json"], ["codex", "run", "1"], ["codex", "run", "7"])
        {
            Seed = h =>
            {
                Codex(h);
                File.WriteAllText(Path.Combine(h.Root, "bin", "new.json"), refreshed);
                Cli(h, "codex", "echo ran %*\n> \"%CODEX_HOME%\\..\\..\\args.txt\" echo %*\ncopy /y \"%~dp0new.json\" \"%CODEX_HOME%\\auth.json\" >nul\nexit /b 3\n",
                    spec =>
                    {
                        File.WriteAllText(Path.Combine(spec.Env!["CODEX_HOME"], "..", "..", "args.txt"), string.Join(" ", spec.Args) + "\r\n");
                        File.WriteAllText(Path.Combine(spec.Env!["CODEX_HOME"], "auth.json"), refreshed);
                        h.World.Out.Write("ran " + string.Join(" ", spec.Args) + "\n");
                        return new ProcessOutcome(3, "", "");
                    });
            },
        });
    }

    [Fact]
    public void CodexRunWithoutTheCli() => Parity.Same(new Case(["codex", "run", "2"]) { Seed = Codex });

    [Theory]
    [InlineData("codex")]
    [InlineData("grok")]
    [InlineData("agy")]
    public void ArgumentErrorsAndHelp(string provider) => Parity.Same(new Case(
        [provider], [provider, "--help"], [provider, "-h"], [provider, "list", "--help"], [provider, "frobnicate"],
        [provider, "switch"], [provider, "switch", "x", "--json"], [provider, "remove", "1", "2"], [provider, "enroll"],
        [provider, "list", "--bogus"], [provider, "run", "--help"], [provider, "auto", "--threshold", "x"],
        [provider, "auto", "--help"], [provider, "enable"], [provider, "disable", "x"], [provider, "enable", "--help"]));

    [Fact]
    public void AutoEnableDisableOnCodex() => Parity.Same(new Case(
        ["codex", "auto", "--json", "--dry-run"], ["codex", "disable", "2", "--json"], ["codex", "list", "--json"],
        ["codex", "auto", "--json"], ["codex", "enable", "2"], ["codex", "auto", "--threshold", "99", "--json"],
        ["codex", "auto", "--threshold", "90", "--hysteresis", "5"], ["codex", "auto", "--threshold", "1", "--hysteresis", "0"],
        ["codex", "switch", "1"], ["codex", "auto"], ["codex", "disable", "1"], ["codex", "remove", "1"])
    {
        Seed = Codex, Routes = CodexRoutes,
    });

    [Fact]
    public void AutoWithoutAccountsAndWithSettings() => Parity.Same(new Case(
        ["codex", "auto", "--json"], ["grok", "auto"], ["agy", "auto", "--dry-run"])
    {
        Seed = h => h.Write(".claude-swap-backup/settings.json", "{\"autoswitch\": {\"threshold\": 55, \"hysteresisPct\": 3}}"),
    });

    [Fact]
    public void AutoWithADamagedRosterAndState() => Parity.Same(new Case(
        ["codex", "auto", "--json"], ["grok", "auto", "--json"], ["codex", "disable", "3"])
    {
        Seed = h =>
        {
            h.Write(h.Store("providers", "codex", "accounts.json"), "nonsense");
            h.Write(h.Store("providers", "grok", "accounts.json"), "{}");
            h.Write(h.Store("providers", "codex", "auto.json"), "[broken");
        },
    });

    [Fact]
    public void AnAccountALiveRunHoldsIsLeftAlone() => Parity.Same(new Case(["codex", "auto", "--json"])
    {
        Seed = h =>
        {
            Codex(h);
            h.Write(h.Store("providers", "codex", "homes", "2", ".pid"), Environment.ProcessId.ToString());
        },
        Routes = CodexRoutes,
    });

    // ---- grok ----------------------------------------------------------------------------------

    private static void Grok(TestHome h) => h.Grok.Managed(1, "a@example.com").Managed(2, "b@example.com", "user-2").Live("a@example.com");

    private static JsonObject GrokUsage(double pct, string type = "USAGE_PERIOD_TYPE_WEEKLY") => new()
    {
        ["config"] = new JsonObject
        {
            ["creditUsagePercent"] = pct, ["currentPeriod"] = new JsonObject { ["type"] = type, ["end"] = Far },
        },
    };

    private static void GrokRoutes(FakeServer s) => s.On(Cswap.Grok.BillingUrl, request =>
        FakeReply.Json(request.Header("Authorization")!.EndsWith("user-1") ? GrokUsage(97.25) : GrokUsage(3, "MONTHLY")));

    [Fact]
    public void GrokListAndCache() => Parity.Same(new Case(
        ["grok", "list", "--json"], ["grok", "list"], ["grok", "list", "--refresh", "--json"]) { Seed = Grok, Routes = GrokRoutes });

    [Theory]
    [InlineData(401, "")]
    [InlineData(403, "")]
    [InlineData(503, "x")]
    [InlineData(200, "<html>")]
    [InlineData(200, "{\"config\": {}}")]
    [InlineData(200, "{\"config\": {\"creditUsagePercent\": null}}")]
    public void GrokListWhenTheServerFails(int status, string body) => Parity.Same(new Case(["grok", "list", "--json"])
    {
        Seed = Grok, Routes = s => s.On(Cswap.Grok.BillingUrl, _ => FakeReply.Text(body, status)),
    });

    [Fact]
    public void GrokExpiredAndApiKeyLogins() => Parity.Same(new Case(["grok", "list", "--json"], ["grok", "list"])
    {
        Seed = h =>
        {
            h.Write(".grok/auth.json", PyJson.Dumps(new JsonObject
            {
                ["xai::api_key"] = new JsonObject { ["key"] = "made-up", ["user_id"] = 7, ["auth_mode"] = "api_key" },
            }));
            h.Grok.Managed(1, "a@example.com");
            Made.Roster(h, "grok", new JsonObject { ["number"] = 2, ["email"] = "k@example.com", ["userId"] = "7", ["alias"] = "key" });
        },
    });

    [WindowsFact]
    public void GrokRenewsAnExpiredLiveLogin()
    {
        static JsonObject Store(string tag, string expires) => new()
        {
            [Cswap.Grok.DefaultScope] = new JsonObject
            {
                ["key"] = tag, ["user_id"] = "user-1", ["email"] = "a@example.com", ["expires_at"] = expires, ["auth_mode"] = "oidc",
            },
        };
        Parity.Same(new Case(["grok", "list", "--json"], ["grok", "list", "--json"])
        {
            Seed = h =>
            {
                h.Grok.Managed(1, "a@example.com");
                h.Write(".grok/auth.json", PyJson.Dumps(Store("old", "2000-01-01T00:00:00Z")));
                File.WriteAllText(Path.Combine(h.Root, "bin", "new.json"), PyJson.Dumps(Store("new", Far)));
                Cli(h, "grok", "copy /y \"%~dp0new.json\" \"%USERPROFILE%\\.grok\\auth.json\" >nul\n", _ =>
                {
                    h.Write(".grok/auth.json", PyJson.Dumps(Store("new", Far)));
                    return new ProcessOutcome(0, "", "");
                });
            },
            Routes = s => s.On(Cswap.Grok.BillingUrl, GrokUsage(5)),
        });
    }

    [Fact]
    public void GrokSwitchRemoveAndTheirRefusals() => Parity.Same(new Case(
        ["grok", "switch", "2", "--json"], ["grok", "switch", "2"], ["grok", "switch", "9"], ["grok", "switch", "1"],
        ["grok", "remove", "2", "--json"], ["grok", "remove", "2"], ["grok", "add-current"]) { Seed = Grok });

    [Fact]
    public void GrokSwitchWarnsAboutGrokAuth() => Parity.Same(new Case(["grok", "switch", "2"])
    {
        Seed = Grok, Env = new() { ["GROK_AUTH"] = "made-up" },
    });

    /// <summary>Two at once: grok holds its lock while a switch wants it.</summary>
    [Fact]
    public void GrokSwitchWhileGrokHoldsTheLock()
    {
        var held = new List<FileLock>();
        try
        {
            Parity.Same(new Case(["grok", "switch", "2", "--json"])
            {
                Env = new() { ["GROK_AUTH_PATH"] = "../elsewhere/auth.json" },
                Seed = h =>
                {
                    Grok(h);
                    var file = new FileLock(Path.Combine(h.Root, "elsewhere", "auth.json.lock"), 1);
                    Assert.True(file.Acquire());
                    held.Add(file);
                },
            });
        }
        finally
        {
            foreach (var file in held) file.Dispose();
        }
    }

    [Fact]
    public void GrokDamagedFiles() => Parity.Same(new Case(
        ["grok", "list", "--json"], ["grok", "switch", "2"], ["grok", "add-current"])
    {
        Seed = h =>
        {
            Grok(h);
            h.Write(h.Store("providers", "grok", "creds", "2.enc"), "garbage!");
            h.Write(".grok/auth.json", "[1, 2]");
        },
    });

    [Fact]
    public void GrokDamagedRosterAndCache() => Parity.Same(new Case(["grok", "list", "--json"], ["grok", "switch", "1"])
    {
        Seed = h =>
        {
            h.Write(h.Store("providers", "grok", "accounts.json"), "{\"nothing\": 1}");
            h.Write(h.Store("providers", "grok", "cache.json"), "");
        },
    });

    [Fact]
    public void GrokEnroll() => Parity.Same(new Case(
        ["grok", "enroll", "{work}/iso", "--json"], ["grok", "enroll", "{work}/none"], ["grok", "enroll", "{work}/legacy"],
        ["grok", "add-current"])
    {
        Seed = h =>
        {
            h.Write(Path.Combine(h.Cwd, "iso", "auth.json"),
                PyJson.Dumps(new JsonObject { [Cswap.Grok.DefaultScope] = GrokRig.Login("c@example.com", "user-c") }));
            h.Write(Path.Combine(h.Cwd, "legacy", "auth.json"),
                PyJson.Dumps(new JsonObject { [Cswap.Grok.LegacyScope] = GrokRig.Login("l@example.com", "user-l") }));
        },
    });

    [WindowsFact]
    public void GrokRun()
    {
        Parity.Same(new Case(["grok", "run", "2", "--json"], ["grok", "run", "1"], ["grok", "run", "7"])
        {
            Seed = h =>
            {
                Grok(h);
                var refreshed = PyJson.Dumps(new JsonObject { [Cswap.Grok.DefaultScope] = GrokRig.Login("b@example.com", "user-2") });
                File.WriteAllText(Path.Combine(h.Root, "bin", "new.json"), refreshed);
                Cli(h, "grok", "copy /y \"%~dp0new.json\" \"%GROK_HOME%\\auth.json\" >nul\nexit /b 4\n", spec =>
                {
                    File.WriteAllText(Path.Combine(spec.Env!["GROK_HOME"], "auth.json"), refreshed);
                    return new ProcessOutcome(4, "", "");
                });
            },
        });
    }

    [Fact]
    public void GrokRunWithoutTheCli() => Parity.Same(new Case(["grok", "run", "2"]) { Seed = Grok });

    [WindowsFact]
    public void AutoOnGrok() => Parity.Same(new Case(
        ["grok", "auto", "--json"], ["grok", "list", "--json"], ["grok", "disable", "1"], ["grok", "enable", "1"])
    {
        Seed = Grok, Routes = GrokRoutes,
    });

    // ---- agy -----------------------------------------------------------------------------------

    private static string Quota(double fraction) => PyJson.Dumps(new JsonObject
    {
        ["command"] = new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["groups"] = new JsonArray((JsonNode)new JsonObject
                {
                    ["name"] = "Gemini Models",
                    ["buckets"] = new JsonArray(
                        new JsonObject { ["window"] = "5h", ["remaining_fraction"] = fraction, ["reset_time"] = Far },
                        new JsonObject { ["window"] = "weekly", ["remaining_fraction"] = 0.987654 }),
                }),
            },
        },
    });

    /// <summary>A made-up agy: the live login has little room, every other account much.</summary>
    private static void FakeAgy(TestHome h, string script = "", Func<ProcessSpec, ProcessOutcome>? answer = null)
    {
        File.WriteAllText(Path.Combine(h.Root, "bin", "live.json"), Quota(0.02));
        File.WriteAllText(Path.Combine(h.Root, "bin", "idle.json"), Quota(0.9));
        Cli(h, "agy", script.Length > 0 ? script :
            "if \"%~1\"==\"usage\" (echo Usage: agy.EXE usage [flags] 1>&2\nexit /b 0)\n"
            + "if defined AGY_CLI_FORCE_FILE_TOKEN_STORAGE (type \"%~dp0idle.json\") else (type \"%~dp0live.json\")\n",
            answer ?? (spec => spec.Args[0] == "usage"
                ? new ProcessOutcome(0, "", "Usage: agy.EXE usage [flags] \n")
                : new ProcessOutcome(0, Quota(spec.Env!.ContainsKey(Antigravity.ForceFileEnv) ? 0.9 : 0.02), "")));
    }

    private static void Agy(TestHome h)
    {
        h.Agy.Managed(1, "a@example.com").Managed(2, "b@example.com").Live("a@example.com");
        FakeAgy(h);
    }

    [WindowsFact]
    public void AgyListAndCache() => Parity.Same(new Case(
        ["agy", "list", "--json"], ["agy", "list"], ["agy", "list", "--refresh", "--json"]) { Seed = Agy });

    [WindowsTheory]
    [InlineData("echo Please sign in 1>&2\nexit /b 1\n", 1, "Please sign in \n")]
    [InlineData("exit /b 7\n", 7, "")]
    public void AgyListWhenAgyFails(string fails, int code, string error) => Parity.Same(new Case(["agy", "list", "--json"])
    {
        Seed = h =>
        {
            Agy(h);
            FakeAgy(h, "if \"%~1\"==\"usage\" (echo agy usage\nexit /b 0)\n" + fails,
                spec => spec.Args[0] == "usage" ? new(0, "agy usage\n", "") : new(code, "", error));
        },
    });

    [WindowsFact]
    public void AgyTooOldAndMissing() => Parity.Same(new Case(["agy", "list", "--json"], ["agy", "list"])
    {
        Seed = h =>
        {
            Agy(h);
            FakeAgy(h, "echo Usage of agy.exe:\n", _ => new(0, "Usage of agy.exe:\n", ""));
        },
    });

    [Fact]
    public void AgyWithoutTheProgram() => Parity.Same(new Case(["agy", "list", "--json"], ["agy", "run", "2"])
    {
        Seed = h => h.Agy.Managed(1, "a@example.com").Managed(2, "b@example.com").Live("a@example.com"),
    });

    [WindowsFact]
    public void AgySwitchRemoveAndTheirRefusals() => Parity.Same(new Case(
        ["agy", "switch", "2", "--json"], ["agy", "switch", "2"], ["agy", "switch", "9"], ["agy", "switch", "1"],
        ["agy", "remove", "2", "--json"], ["agy", "remove", "2"], ["agy", "add-current"]) { Seed = Agy });

    [Fact]
    public void AgySignedOutAndDamaged() => Parity.Same(new Case(
        ["agy", "add-current", "--json"], ["agy", "switch", "2"], ["agy", "list"], ["agy", "switch", "1"])
    {
        Seed = h =>
        {
            h.Agy.Managed(1, "a@example.com").Managed(2, "b@example.com");
            h.Write(h.Store("providers", "agy", "creds", "2.enc"), "garbage!");
        },
    });

    [Fact]
    public void AgyDamagedRosterCacheAndLayout() => Parity.Same(new Case(
        ["agy", "list"], ["agy", "add-current"], ["agy", "run", "1"])
    {
        Seed = h =>
        {
            h.Agy.Live("a@example.com");
            h.Write(h.Store("providers", "agy", "accounts.json"), "{\"accounts\": [1,]}");
        },
    });

    [WindowsFact]
    public void AgyLoginEnvAndEnroll() => Parity.Same(new Case(
        ["agy", "login-env", "{work}/iso", "--json"], ["agy", "login-env", "~/x"], ["agy", "enroll", "{work}/iso"],
        ["agy", "enroll", "{work}/bare"], ["agy", "enroll", "{work}/none"], ["agy", "enroll", "{work}/mute"],
        ["agy", "run", "1"], ["agy", "run", "2"], ["agy", "run", "9"])
    {
        Seed = h =>
        {
            var tokens = Path.Combine(h.Cwd, "iso", ".gemini", "antigravity-cli");
            h.Write(Path.Combine(tokens, "tokens.json"), PyJson.Dumps(AgyRig.Blob("c@example.com")));
            h.Write(Path.Combine(tokens, "settings.json"), "{\"model\": \"x\"}");
            var bare = (JsonObject)AgyRig.Blob("d@example.com")["token"]!.DeepClone();
            h.Write(Path.Combine(h.Cwd, "bare", "tok"), PyJson.Dumps(bare));
            h.Write(Path.Combine(h.Cwd, "mute", "tok"), PyJson.Dumps(bare));
            h.Write(Path.Combine(h.Cwd, "bare", ".gemini", "antigravity-cli", "log", "cli-1.log"),
                "OAuth: authenticated successfully as d@example.com\n");
            FakeAgy(h, "> \"%USERPROFILE%\\ran.txt\" echo ran\nexit /b 0\n", spec =>
            {
                File.WriteAllText(Path.Combine(spec.Env!["USERPROFILE"], "ran.txt"), "ran\r\n");
                return new(0, "", "");
            });
            h.Server.On(Antigravity.UserinfoUrl, _ => new FakeReply(500, []));
        },
        Routes = s => s.On(Antigravity.UserinfoUrl, _ => new FakeReply(500, [])),
    });

    [WindowsFact("its login lies in the Windows Credential Manager")]
    public void AgyAsksGoogleWhoTheLoginIs() => Parity.Same(new Case(["agy", "add-current", "--json"])
    {
        Seed = h =>
        {
            var blob = AgyRig.Blob("x");
            blob.Remove("id_token_email");
            h.WinCredentials.Data["gemini:antigravity"] = Encoding.UTF8.GetBytes(PyJson.Dumps(blob));
        },
        Routes = s => s.On(Antigravity.UserinfoUrl, new JsonObject { ["email"] = "g@example.com" }),
    });

    [WindowsFact]
    public void AutoOnAgy() => Parity.Same(new Case(
        ["agy", "auto", "--json"], ["agy", "list", "--json"], ["agy", "disable", "1"], ["agy", "auto"]) { Seed = Agy });

    // ---- stops ---------------------------------------------------------------------------------

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Stops()
    {
        var held = new List<FileStream>();
        string Glog(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, TestHome.Zone).ToString("'W'MMdd HH:mm:ss'.000000'", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            Parity.Same(new Case(
                ["codex", "stops", "--json"], ["codex", "stops", "--since", "9999999999"], ["codex", "stops", "--since"],
                ["codex", "stops", "--since", "x"], ["grok", "stops", "--json"], ["agy", "stops", "--json"], ["agy", "stops", "--since", "1"])
            {
                Seed = h =>
                {
                    var now = DateTimeOffset.FromUnixTimeSeconds((long)Parity.Now);
                    h.Processes.Answer = _ => new ProcessOutcome(0, "", "");
                    Kit.Jsonl(h.In(".codex", "sessions", "2026", "11", "28", "rollout-x.jsonl"),
                    [
                        new JsonObject { ["type"] = "session_meta", ["payload"] = new JsonObject { ["id"] = "s-1", ["cwd"] = h.Cwd } },
                        new JsonObject
                        {
                            ["timestamp"] = Iso(now.AddSeconds(-90)), ["type"] = "event_msg",
                            ["payload"] = new JsonObject
                            {
                                ["type"] = "task_complete", ["error"] = new JsonObject { ["codex_error_info"] = "usage_limit_exceeded" },
                            },
                        },
                    ]);
                    Kit.Jsonl(h.In(".grok", "logs", "unified.jsonl"),
                    [
                        new JsonObject
                        {
                            ["ts"] = Iso(now.AddSeconds(-50)), ["sid"] = "g-1", ["pid"] = 999999999, ["msg"] = "shell.turn.inference_failed",
                            ["ctx"] = new JsonObject { ["status_code"] = 402 },
                        },
                        new JsonObject
                        {
                            ["ts"] = Iso(now.AddSeconds(-70)), ["sid"] = "g-2", ["msg"] = "shell.turn.inference_failed",
                            ["ctx"] = new JsonObject { ["message"] = "balance Exhausted", ["cwd"] = "C:/w" },
                        },
                    ]);
                    h.Write(h.In(".grok", "sessions", Uri.EscapeDataString(h.Cwd), "g-1", "chat_history.jsonl"), "{}\n");
                    var day = TimeZoneInfo.ConvertTime(now, TestHome.Zone).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
                    const string one = "0b1c2d3e-0000-4000-8000-00000000abcd", two = "0b1c2d3e-0000-4000-8000-00000000abce";
                    h.Write(h.In(".gemini", "antigravity-cli", "log", $"cli-{day}_000000.log"),
                        $"{Glog(now.AddSeconds(-400))} 1 x.go:1] workspace C:\\work\\a\n"
                        + $"{Glog(now.AddSeconds(-400))} 1 x.go:1] cascade_id:{one}\n"
                        + $"{Glog(now.AddSeconds(-300))} 1 x.go:1] RESOURCE_EXHAUSTED: quota. Resets in 2h1m5s.\n"
                        + $"{Glog(now.AddSeconds(-200))} 1 x.go:1] cascade=\"{two}\"\n"
                        + $"{Glog(now.AddSeconds(-200))} 1 x.go:1] ResourceExhausted\n");
                    h.Write(h.In(".gemini", "antigravity-cli", "presence", $"{one}.lock"), "");
                    h.Write(h.In(".gemini", "antigravity-cli", "conversations", $"{one}.db"), "made up");
                    held.Add(new FileStream(h.In(".gemini", "antigravity-cli", "presence", $"{one}.lock"),
                        FileMode.Open, FileAccess.Read, FileShare.Read));
                },
            });
        }
        finally
        {
            foreach (var file in held) file.Dispose();
        }
    }

    [Fact]
    public void StopsWithNothingRecorded() => Parity.Same(new Case(["codex", "stops"], ["grok", "stops"], ["agy", "stops"]));

    // ---- hand-off and transplant ---------------------------------------------------------------

    private const string Secrets = "sk-ant-oat01-SYNTHETICabcdef123456 password = \"hunter two\" Bearer SYNTHETICtoken1234567890";

    private static string Project(TestHome h) => Path.Combine(h.Cwd, "my.proj");

    /// <summary>One session of each CLI for the same project folder.</summary>
    private static void Sessions(TestHome h)
    {
        var project = Project(h);
        Directory.CreateDirectory(project);
        var long_text = string.Concat(Enumerable.Repeat("wörd 🙂 ", 900));
        static JsonObject Text(string type, string text) => new() { ["type"] = type, ["text"] = text };
        JsonObject Claude(string type, JsonNode content) => new() { ["type"] = type, ["message"] = new JsonObject { ["content"] = content } };
        Kit.Jsonl(h.In(".claude", "projects", System.Text.RegularExpressions.Regex.Replace(project, "[^A-Za-z0-9]", "-"), "s.jsonl"),
        [
            Claude("user", "Build the parser " + Secrets),
            Claude("assistant", new JsonArray(Text("text", "Reading it. " + long_text),
                new JsonObject { ["type"] = "tool_use", ["name"] = "Edit", ["input"] = new JsonObject { ["file_path"] = "p.py", ["n"] = 1.5 } })),
            Claude("user", new JsonArray((JsonNode)new JsonObject { ["type"] = "tool_result", ["content"] = new JsonArray((JsonNode)Text("text", "done é")) })),
            Claude("user", "then " + long_text),
            Claude("assistant", new JsonArray((JsonNode)Text("text", "Next: the CLI flag.\nSecond line."))),
        ]);
        JsonObject Item(JsonObject payload) => new() { ["type"] = "response_item", ["payload"] = payload };
        Kit.Jsonl(h.In(".codex", "sessions", "2026", "10", "01", "rollout-a.jsonl"),
        [
            new JsonObject { ["type"] = "session_meta", ["payload"] = new JsonObject { ["id"] = "x", ["cwd"] = project } },
            Item(new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray((JsonNode)Text("input_text", "Fix the bug " + Secrets)) }),
            Item(new JsonObject { ["type"] = "function_call", ["name"] = "shell", ["arguments"] = "{\"command\": [\"git\", \"status\"]}" }),
            Item(new JsonObject { ["type"] = "local_shell_call", ["action"] = new JsonObject { ["command"] = new JsonArray("ls", 2, true, null) } }),
            Item(new JsonObject { ["type"] = "function_call_output", ["output"] = new JsonObject { ["content"] = "clean", ["ok"] = true } }),
            Item(new JsonObject { ["type"] = "custom_tool_call_output", ["output"] = new JsonObject { ["exit"] = 0, ["note"] = "é" } }),
            Item(new JsonObject { ["type"] = "message", ["role"] = "assistant", ["content"] = new JsonArray((JsonNode)Text("output_text", "Fixed.")) }),
        ]);
        Kit.Jsonl(h.In(".grok", "sessions", Uri.EscapeDataString(project), "g", "chat_history.jsonl"),
        [
            new JsonObject { ["type"] = "user", ["content"] = new JsonArray((JsonNode)Text("text", "<user_query>\nShip the fix " + Secrets + "\n</user_query>")) },
            new JsonObject
            {
                ["type"] = "assistant", ["content"] = "Shipping.",
                ["tool_calls"] = new JsonArray((JsonNode)new JsonObject { ["name"] = "run_command", ["arguments"] = "npm test" }),
            },
            new JsonObject { ["type"] = "tool_result", ["content"] = "ok" },
        ]);
        h.Write(h.In(".gemini", "antigravity-cli", "history.jsonl"),
            PyJson.Dumps(new JsonObject { ["display"] = "Port it " + Secrets, ["workspace"] = project, ["conversationId"] = "c1" }) + "\n");
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("grok")]
    [InlineData("agy")]
    public void HandoffFromEachSource(string source) => Parity.Same(new Case(
        ["handoff", "--from", source, "--dir", "{work}/my.proj", "--json"], ["handoff", "--from", source, "--dir", "my.proj"])
    {
        Seed = Sessions,
    });

    [Fact]
    public void HandoffOfAGivenTranscript() => Parity.Same(new Case(
        ["handoff", "--from", "claude", "--dir", "{work}/my.proj", "--transcript", "t.jsonl", "--json"],
        ["handoff", "--from", "agy", "--dir", "{work}/my.proj", "--transcript", "{work}/conversations/c1.db", "--json"],
        ["handoff", "--from", "codex", "--dir", "{work}/my.proj", "--transcript", "{work}/nothing.jsonl", "--json"],
        ["handoff", "--from", "grok", "--dir", "{work}/my.proj", "--transcript", "{work}/nothing.jsonl"])
    {
        Seed = h =>
        {
            Sessions(h);
            h.Write(Path.Combine(h.Cwd, "t.jsonl"), "{broken\n[1]\n");
            h.Write(h.In(".gemini", "antigravity-cli", "conversation_summaries.db"), "not a database");
        },
    });

    [Fact]
    public void HandoffRefusals() => Parity.Same(new Case(
        ["handoff", "--from", "claude", "--dir", "{work}/gone", "--json"], ["handoff", "--from", "claude", "--dir", "{work}/gone"],
        ["handoff", "--from", "claude", "--dir", "{work}", "--json"], ["handoff", "--from", "codex", "--dir", "{work}"],
        ["handoff", "--from", "nope", "--dir", "x"], ["handoff", "--from", "claude"], ["handoff"], ["handoff", "--help"]));

    /// <summary>With a real git on both sides: the working-tree part of the notes.</summary>
    [Fact]
    public void HandoffShowsTheWorkingTree()
    {
        var git = (Guard.OriginalEnv["PATH"].Split(Path.PathSeparator)).Select(d => Path.Combine(d, OperatingSystem.IsWindows() ? "git.exe" : "git")).FirstOrDefault(File.Exists);
        Assert.True(git is not null, "git is not installed");
        void Git(TestHome h, params string[] args)
        {
            var info = new ProcessStartInfo(git!) { WorkingDirectory = Project(h), RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "init.defaultBranch=main" }.Concat(args))
                info.ArgumentList.Add(a);
            info.Environment["HOME"] = info.Environment["USERPROFILE"] = h.Home;
            info.Environment["GIT_AUTHOR_DATE"] = info.Environment["GIT_COMMITTER_DATE"] = "2026-01-01T00:00:00Z";
            using var process = Process.Start(info)!;
            var error = process.StandardError.ReadToEndAsync();
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error.Result);
        }
        Parity.Same(new Case(["handoff", "--from", "claude", "--dir", "{work}/my.proj", "--json"])
        {
            Env = new() { ["PATH"] = Path.GetDirectoryName(git)! },
            Seed = h =>
            {
                Sessions(h);
                Git(h, "init", "-q");
                File.WriteAllText(Path.Combine(Project(h), "a.txt"), "one\n");
                Git(h, "add", "a.txt");
                Git(h, "commit", "-qm", "first");
                File.WriteAllText(Path.Combine(Project(h), "a.txt"), "two\n");
                h.Processes.Answer = spec => new RealProcesses().Run(spec);
            },
        });
    }

    [Theory]
    [InlineData("claude", "claude")]
    [InlineData("claude", "codex")]
    [InlineData("claude", "grok")]
    [InlineData("claude", "agy")]
    [InlineData("codex", "claude")]
    [InlineData("codex", "grok")]
    [InlineData("grok", "codex")]
    [InlineData("grok", "claude")]
    [InlineData("agy", "claude")]
    [InlineData("agy", "grok")]
    public void TransplantEachWay(string source, string target) => Parity.Same(new Case(
        ["transplant", "--from", source, "--to", target, "--dir", "{work}/my.proj", "--json"])
    {
        Seed = Sessions,
    });

    [Fact]
    public void TransplantPrintsThePathAndCutsOneHugeTurn() => Parity.Same(new Case(
        ["transplant", "--from", "grok", "--to", "codex", "--dir", "my.proj", "--transcript", "huge.jsonl"])
    {
        Seed = h =>
        {
            Sessions(h);
            var huge = new string('y', 39000);
            Kit.Jsonl(Path.Combine(h.Cwd, "huge.jsonl"),
            [
                new JsonObject { ["type"] = "user", ["content"] = "first" },
                .. Enumerable.Range(0, 14).Select(i => new JsonObject { ["type"] = "assistant", ["content"] = i + " " + huge }),
            ]);
        },
    });

    [Fact]
    public void TransplantForTheActiveAccountAndAnUnknownOne() => Parity.Same(new Case(
        ["transplant", "--from", "codex", "--to", "claude", "--dir", "{work}/my.proj", "--account", "1", "--json"],
        ["transplant", "--from", "codex", "--to", "claude", "--dir", "{work}/my.proj", "--account", "9", "--json"],
        ["transplant", "--from", "codex", "--to", "claude", "--dir", "{work}/my.proj", "--account", "nobody@example.com"])
    {
        Seed = h =>
        {
            Sessions(h);
            h.Claude.Managed(1, "a@example.com").Live("a@example.com");
        },
    });

    [Fact]
    public void TransplantFailuresFallBackOrFail() => Parity.Same(new Case(
        ["transplant", "--from", "claude", "--to", "codex", "--dir", "{work}/gone", "--json"],
        ["transplant", "--from", "claude", "--to", "codex", "--dir", "{work}", "--json"],
        ["transplant", "--from", "claude", "--to", "grok", "--dir", "{work}/my.proj", "--transcript", "empty.jsonl", "--json"],
        ["transplant", "--from", "codex", "--to", "claude", "--dir", "{work}/my.proj", "--transcript", "gone.jsonl"],
        ["transplant", "--from", "nope", "--to", "codex", "--dir", "x"], ["transplant", "--from", "claude", "--to", "x", "--dir", "x"],
        ["transplant"], ["transplant", "--help"])
    {
        Seed = h =>
        {
            Sessions(h);
            h.Write(Path.Combine(h.Cwd, "empty.jsonl"), "");
        },
    });
}
