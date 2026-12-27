// The commands of credentials, switcher, switcher_gate, enroll and transfer on both engines.
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class AccountsParityTests
{
    private const string A = "a@example.com", B = "b@example.com", C = "c@example.com";

    /// <summary>Python pauses between the requests of one pass; the same order needs a pause here too.</summary>
    private static void Paced(TestHome h) => h.World.UsageGapS = [0.3, 0.3];

    private static void Three(TestHome h)
    {
        Paced(h);
        h.Claude.Managed(1, A, alias: "work", active: true).Managed(2, B, org: "org-2").Managed(3, C)
            .Live(A, credentials: Made.Creds("1"));
    }

    /// <summary>Account 1 is live with a token Claude Code rotated since it was saved.</summary>
    private static void Rotated(TestHome h)
    {
        Three(h);
        h.Write(".claude/.credentials.json", Made.Creds("a-rot"));
    }

    private static JsonObject Identity(string email, string org = "", string? uuid = null) => new()
    {
        ["account"] = new JsonObject { ["uuid"] = uuid ?? "uuid-" + email, ["email"] = email, ["email_address"] = email },
        ["organization"] = new JsonObject { ["uuid"] = org },
    };

    private static void Profile(FakeServer s, string email, string org = "", string? uuid = null) =>
        s.On(Oauth.ProfileUrl, Identity(email, org, uuid));

    private static void Usage(FakeServer s, params (string Tag, int Pct)[] rows) => s.On(Oauth.UsageUrl, request =>
    {
        foreach (var (tag, pct) in rows)
            if (request.Header("Authorization") == $"Bearer at-{tag}")
                return FakeReply.Json(new JsonObject
                {
                    ["five_hour"] = new JsonObject { ["utilization"] = pct },
                    ["limits"] = PyJson.Arr([new JsonObject
                    {
                        ["scope"] = new JsonObject { ["model"] = new JsonObject { ["display_name"] = "Fable" } }, ["percent"] = 100 - pct,
                    }]),
                });
        return FakeReply.Text("down", 500);
    });

    private static string Enrolled(string email, string refresh) => PyJson.Dumps(new JsonObject
    {
        ["claudeAiOauth"] = new JsonObject
        {
            ["accessToken"] = "sk-ant-oat01-e", ["refreshToken"] = refresh, ["expiresAt"] = Made.Far,
            ["scopes"] = PyJson.Strings(["user:inference"]),
        },
        ["mcpOAuth"] = new JsonObject { ["srv"] = 1 },
    });

    private static void LoginFolder(TestHome h, string name, string email)
    {
        h.Write(Path.Combine(h.Cwd, name, ".credentials.json"), Enrolled(email, "sk-ant-ort01-" + name));
        h.Write(Path.Combine(h.Cwd, name, ".claude.json"), Made.AccountConfig(email, "org-e"));
    }

    // ---- list and status ------------------------------------------------------------------------

    [Fact]
    public void ListAndStatusOfOneAccount() => Parity.Same(new Case(
        ["list"], ["list", "--json"], ["ls", "--json"], ["list", "--token-status"], ["list", "--refresh"], ["status"],
        ["status", "--json"], ["list", "--json", "--token-status"])
    {
        Seed = h => h.Claude.Managed(1, A, active: true).Live(A, credentials: Made.Creds("1")),
        Routes = s => Usage(s, ("1", 42)),
    });

    [Fact]
    public void ListWhenTheServerIsDown() => Parity.Same(new Case(["list"], ["list", "--json"], ["status", "--json"])
    {
        Seed = h => h.Claude.Managed(1, A, active: true).Live(A, credentials: Made.Creds("1")),
        Routes = s => s.On(Oauth.UsageUrl, _ => FakeReply.Text("down", 500)),
    });

    [Fact]
    public void StatusWithoutALoginAndOfAnUnmanagedOne() => Parity.Same(new Case(["status"], ["status", "--json"])
    {
        Seed = h => h.Claude.Managed(1, A).Live("stranger@example.com"),
    });

    // ---- add ------------------------------------------------------------------------------------

    [Fact]
    public void AddTheLiveLoginThenRefreshIt() => Parity.Same(new Case(
        ["add", "--alias", "Main"], ["add"], ["add", "--slot", "1"], ["status", "--json"], ["alias"], ["list", "--json"])
    {
        Seed = h => h.Claude.Live(A),
        Routes = s => Profile(s, A),
    });

    [Fact]
    public void AddWhenTheProfileCannotBeAsked() => Parity.Same(new Case(["add"], ["add", "--debug"])
    {
        Seed = h => h.Claude.Live(A),
        Routes = s => s.On(Oauth.ProfileUrl, _ => FakeReply.Text("down", 500)),
    });

    [Fact]
    public void AddWhenTheProfileRefusesTheToken() => Parity.Same(new Case(["add"])
    {
        Seed = h => h.Claude.Live(A),
        Routes = s => s.On(Oauth.ProfileUrl, _ => FakeReply.Text("no", 401)),
    });

    [Fact]
    public void AddRefusesAnotherAccountsCredential() => Parity.Same(new Case(["add"])
    {
        Seed = h => h.Claude.Live(A),
        Routes = s => Profile(s, "other@example.com", uuid: "someone-else"),
    });

    [Fact]
    public void AddRefusesAnotherOrganisationsCredential() => Parity.Same(new Case(["add"])
    {
        Seed = h => h.Claude.Live(A),
        Routes = s => Profile(s, A, org: "org-9"),
    });

    [Fact]
    public void AddIntoAnotherSlotMovesTheAccount() => Parity.Same(new Case(["add", "--slot", "7"], ["status", "--json"])
    {
        Seed = Three,
        Routes = s => Profile(s, A),
    });

    [Fact]
    public void AddOverAnotherAccountAsksAndCancels() => Parity.Same(new Case(["add", "--slot", "2"], ["alias"])
    {
        Seed = Rotated,
        Routes = s => Profile(s, A),
        Stdin = "n\n",
    });

    [Fact]
    public void AddOverAnotherAccountWithoutATerminalCancels() => Parity.Same(new Case(["add", "--slot", "2"])
    {
        Seed = Rotated,
        Routes = s => Profile(s, A),
    });

    [Fact]
    public void AddOverAnotherAccountAfterAYes() => Parity.Same(new Case(["add", "--slot", "2"], ["status", "--json"])
    {
        Seed = h =>
        {
            Three(h);
            h.Claude.Live("new@example.com");
            h.Write(".claude-swap-backup/mappings.json", PyJson.Dumps(new JsonObject
            {
                ["schemaVersion"] = 1,
                ["mappings"] = new JsonObject
                {
                    [MappingStore.NormalizePath(h.Cwd)] = new JsonObject { ["email"] = B, ["organizationUuid"] = "org-2" },
                },
            }, indent: 2));
        },
        Routes = s => Profile(s, "new@example.com"),
        Stdin = "YES\n",
    });

    [Fact]
    public void AddRefusals() => Parity.Same(new Case(["add"], ["add", "--slot", "0"], ["add", "--slot", "x"],
        ["add", "--alias", "123"], ["add", "--alias", ""], ["add", "--help"]));

    [Fact]
    public void AddWithoutCredentials() => Parity.Same(new Case(["add"])
    {
        Seed = h => h.Write(".claude.json", Made.AccountConfig(A)),
    });

    [Fact]
    public void AddWithARawApiKeyLogin() => Parity.Same(new Case(["add"])
    {
        Seed = h => h.Write(".claude.json", PyJson.Dumps(new JsonObject
        {
            ["oauthAccount"] = new JsonObject { ["emailAddress"] = A }, ["primaryApiKey"] = "sk-ant-api03-live",
        })),
    });

    [Fact]
    public void AddWithATornConfig() => Parity.Same(new Case(["add"], ["status"], ["status", "--json"], ["list", "--json"])
    {
        Seed = h =>
        {
            Three(h);
            h.Write(".claude.json", "{ torn");
        },
    });

    [Fact]
    public void AddWithATakenAlias() => Parity.Same(new Case(["add", "--alias", "work"])
    {
        Seed = h =>
        {
            Three(h);
            h.Claude.Live("new@example.com");
        },
        Routes = s => Profile(s, "new@example.com"),
    });

    // ---- add-token ------------------------------------------------------------------------------

    [Fact]
    public void AddTokens() => Parity.Same(new Case(
        ["add-token", "sk-ant-oat01-SYNTH"], ["add-token", "sk-ant-api03-SYNTH"],
        ["add-token", "sk-ant-oat01-TWO", "--email", "setup-token-1@token.local"],
        ["add-token", "sk-ant-oat01-Y", "--email", "y@example.com", "--slot", "9"],
        ["add-token", "sk-ant-api03-Z", "--email", "y@example.com"],
        ["add-token", "sk-ant-oat01-Z", "--email", "nope"], ["add-token", "sk-ant-oat01-Z", "--slot", "0"],
        ["add-token", "   "]));

    [Fact]
    public void AddTokenFromStdin() => Parity.Same(new Case(["add-token", "-", "--email", "p@example.com"])
    {
        Stdin = "  sk-ant-oat01-PIPED  \n",
    });

    [Fact]
    public void AddTokenFromAnEmptyPipe() => Parity.Same(new Case(["add-token", "-"]));

    [Fact]
    public void AddTokenOverAnAccountAsks() => Parity.Same(new Case(["add-token", "sk-ant-oat01-X", "--slot", "2"])
    {
        Seed = Three,
        Stdin = "n\n",
    });

    // ---- remove, disable, enable, alias ---------------------------------------------------------

    [Fact]
    public void Remove() => Parity.Same(new Case(
        ["remove", "2"], ["rm", "work"], ["remove", C], ["remove", "9"], ["remove", "x y"], ["remove", "nobody@example.com"],
        ["status", "--json"])
    {
        Seed = Three,
        Stdin = "y\n",
    });

    [Fact]
    public void RemoveCancelled() => Parity.Same(new Case(["remove", "1"], ["remove", "2"])
    {
        Seed = Three,
        Stdin = "yes\n",
    });

    [Fact]
    public void RemoveAnAmbiguousAddress() => Parity.Same(new Case(["remove", A])
    {
        Seed = h => { Paced(h); h.Claude.Managed(1, A, org: "o1").Managed(2, A, org: "o2"); },
        Stdin = "2\ny\n",
    });

    [Fact]
    public void RemoveUnderALiveWindow() => Parity.Same(new Case(["remove", "1"], ["swap", "1", "2"], ["move", "1", "7"], ["purge"])
    {
        Seed = h =>
        {
            Three(h);
            h.Write($".claude-swap-backup/sessions/1-a_example.com/sessions/{Environment.ProcessId}.json", "{torn");
        },
        Stdin = "y\n",
    });

    [Fact]
    public void DisableAndEnable() => Parity.Same(new Case(
        ["disable", "2"], ["disable", "2"], ["disable", "work"], ["disable", "3"], ["switch"], ["switch", "--json"],
        ["enable", "3"], ["enable", "3"], ["disable", "9"], ["status"])
    {
        Seed = Rotated,
    });

    [Fact]
    public void Aliases() => Parity.Same(new Case(
        ["alias"], ["alias", "2", "Second"], ["alias", "3", "second"], ["alias", "2", "a b"], ["alias", "2", "-x"],
        ["alias", "2", "5"], ["alias", "9", "x"], ["alias", "2"], ["alias", "--unset"], ["alias", "2", "x", "--unset"], ["alias"],
        ["alias", "second", "--unset"], ["alias", "2", "--unset"], ["alias", "work", "--unset"], ["alias"])
    {
        Seed = Three,
    });

    // ---- swap and move --------------------------------------------------------------------------

    [Fact]
    public void SwapAndMove() => Parity.Same(new Case(
        ["swap", "1", "2"], ["swap", "1", "1"], ["swap", "work", "3"], ["move", "1", "05"], ["move", "5", "5"],
        ["move", "5", "2"], ["move", "2", "0"], ["move", "2", "x"], ["move", "2", "100"], ["move", "9", "4"], ["swap", "1"],
        ["status"])
    {
        Seed = Three,
    });

    [Fact]
    public void SwapOneAddressInTwoOrganisations() => Parity.Same(new Case(["swap", "1", "2"], ["status", "--json"])
    {
        Seed = h => { Paced(h); h.Claude.Managed(1, A, org: "o1", tag: "x1", active: true).Managed(2, A, org: "o2", tag: "x2"); },
    });

    // ---- switch ---------------------------------------------------------------------------------

    [Fact]
    public void SwitchToAnAccount() => Parity.Same(new Case(["switch", "2"], ["status"], ["switch", "work"], ["switch", "1"])
    {
        Seed = Rotated,
    });

    [Fact]
    public void SwitchWithJson() => Parity.Same(new Case(
        ["switch", "2", "--json"], ["switch", "2", "--json"], ["switch", "2", "--json", "--force"], ["switch", "c@example.com", "--json"],
        ["switch", "9", "--json"], ["switch", "x y", "--json"], ["status", "--json"])
    {
        Seed = Rotated,
    });

    [Fact]
    public void SwitchForcedAndRefused() => Parity.Same(new Case(
        ["switch", "1"], ["switch", "1", "--force"], ["switch", "--force"], ["switch", "--exclusive"], ["switch", "--auto"],
        ["switch", "2", "--strategy", "best"], ["switch", "--model", "x"], ["switch", "2", "--auto", "--exclusive"])
    {
        Seed = Rotated,
    });

    [Fact]
    public void SwitchRotatesAndKeepsSharedKeys() => Parity.Same(new Case(["switch"], ["switch"], ["switch", "--json"], ["switch"])
    {
        Seed = h =>
        {
            Rotated(h);
            var creds = PyJson.ParseObject(Made.Creds("a-rot"))!;
            creds["mcpOAuth"] = new JsonObject { ["srv"] = "shared" };
            h.Write(".claude/.credentials.json", PyJson.Dumps(creds));
            var config = PyJson.ParseObject(Made.AccountConfig(A))!;
            config["projects"] = new JsonObject { ["p"] = 1.5 };
            config["userID"] = "é machine";
            h.Write(".claude.json", PyJson.Dumps(config));
        },
    });

    [Fact]
    public void SwitchOnAFreshMachine() => Parity.Same(new Case(["switch", "--json"], ["status", "--json"])
    {
        Seed = h => { Paced(h); h.Claude.Managed(1, A, active: true).Managed(2, B); },
    });

    [Fact]
    public void SwitchOnAFreshMachineWithNothingUsable() => Parity.Same(new Case(["disable", "1"], ["disable", "2"], ["switch"],
        ["switch", "--json"])
    {
        Seed = h => { Paced(h); h.Claude.Managed(1, A).Managed(2, B); },
    });

    [Fact]
    public void SwitchFromAnUnmanagedLogin() => Parity.Same(new Case(["switch", "--json"], ["switch", "2", "--json"], ["unclaimed"])
    {
        Seed = h =>
        {
            Three(h);
            h.Claude.Live("stranger@example.com");
        },
    });

    [Fact]
    public void SwitchWithoutAccounts() => Parity.Same(new Case(
        ["switch"], ["switch", "1"], ["switch", "--json"], ["remove", "1"], ["disable", "1"], ["alias", "1", "x"], ["export", "-"],
        ["list"], ["list", "--json"], ["status"], ["swap", "1", "2"], ["move", "1", "2"], ["purge"], ["unclaimed"]));

    [Fact]
    public void SwitchToASlotWithoutCredentials() => Parity.Same(new Case(["switch", "2"], ["switch", "3", "--json"], ["switch"])
    {
        Seed = h =>
        {
            Rotated(h);
            h.Unstored(2, B);
            File.WriteAllText(h.Store("configs", $".claude-config-3-{C}.json"), "{\"nope\": 1}");
        },
    });

    [Fact]
    public void SwitchWithDamagedBackups() => Parity.Same(new Case(["switch", "2"], ["switch", "3"], ["status", "--json"])
    {
        Seed = h =>
        {
            Rotated(h);
            h.Write(".claude-swap-backup/credentials/.creds-2-b@example.com.enc", Dpapi.Seal("{ torn"));
            h.Write(".claude-swap-backup/configs/.claude-config-3-c@example.com.json", "{ torn");
        },
    });

    [Fact]
    public void ADamagedRoster() => Parity.Same(new Case(
        ["switch"], ["switch", "1", "--json"], ["list"], ["list", "--json"], ["status", "--json"], ["remove", "1"],
        ["add-token", "sk-ant-oat01-x"], ["export", "-"], ["alias"], ["unclaimed"], ["purge"])
    {
        Seed = h =>
        {
            Three(h);
            h.Write(".claude-swap-backup/sequence.json", "{not json");
        },
        Stdin = "n\n",
    });

    [Fact]
    public void ARosterThatIsNoObject() => Parity.Same(new Case(["switch"], ["list", "--json"], ["add"])
    {
        Seed = h =>
        {
            Three(h);
            h.Write(".claude-swap-backup/sequence.json", "{\"accounts\": [1]}");
        },
    });

    [Fact]
    public void SwitchWithAnEmptyLiveLogin() => Parity.Same(new Case(["switch", "2"], ["switch", "2", "--json"])
    {
        Seed = h =>
        {
            Three(h);
            h.Write(".claude/.credentials.json", "   ");
        },
    });

    [Fact]
    public void SwitchOverATornConfig() => Parity.Same(new Case(["switch", "2"], ["switch", "1", "--json"])
    {
        Seed = h =>
        {
            Rotated(h);
            h.Write(".claude.json", "{ torn");
        },
    });

    [Fact]
    public void SwitchWithAWipedLogin() => Parity.Same(new Case(["switch", "2"], ["status", "--json"])
    {
        Seed = h =>
        {
            Three(h);
            h.Write(".claude/.credentials.json", "{\"claudeAiOauth\": {\"accessToken\": \"\", \"refreshToken\": \"\"}}");
        },
    });

    [Theory]
    [InlineData(A, "", "uuid-a@example.com")] // its own, rotated
    [InlineData(C, "", "uuid-c@example.com")] // another managed account
    [InlineData("x@example.com", "org-x", "u-x")] // nobody we manage
    public void SwitchFromALoginTheProfileNames(string email, string org, string uuid) =>
        Parity.Same(new Case(["switch", "2"], ["unclaimed"], ["status", "--json"])
        {
            Seed = Rotated,
            Routes = s => Profile(s, email, org, uuid),
        });

    [Theory]
    [InlineData("best", 60, 10, 30)]
    [InlineData("best", 10, 50, 60)]
    [InlineData("best", 100, 100, 100)]
    [InlineData("next-available", 10, 100, 30)]
    [InlineData("next-available", 10, 100, 100)]
    public void SwitchByStrategy(string strategy, int one, int two, int three) =>
        Parity.Same(new Case(["switch", "--strategy", strategy, "--json"])
        {
            Seed = h => { Paced(h); h.Claude.Managed(1, A, active: true).Managed(2, B).Managed(3, C).Live(A, credentials: Made.Creds("1")); },
            Routes = s => Usage(s, ("1", one), ("2", two), ("3", three)),
        });

    [Theory]
    [InlineData("Fable")]
    [InlineData("all")]
    [InlineData("Typo")]
    public void SwitchByStrategyWithModelLimits(string model) =>
        Parity.Same(new Case(["switch", "--strategy", "best", "--model", model])
        {
            Seed = h => { Paced(h); h.Claude.Managed(1, A, active: true).Managed(2, B).Managed(3, C).Live(A, credentials: Made.Creds("1")); },
            Routes = s => Usage(s, ("1", 10), ("2", 40), ("3", 50)),
        });

    [Fact]
    public void SwitchByStrategyWhenTheServerIsDown() => Parity.Same(new Case(
        ["switch", "--strategy", "best"], ["switch", "--strategy", "next-available", "--json"])
    {
        Seed = Rotated,
        Routes = s => s.On(Oauth.UsageUrl, _ => FakeReply.Text("down", 500)),
    });

    [Fact]
    public void SwitchWhileClaudeHoldsItsLock() => Parity.Same(new Case(["switch", "2"], ["switch", "2", "--json"])
    {
        Seed = h =>
        {
            Rotated(h);
            Directory.CreateDirectory(h.In(".claude", ".oauth_refresh.lock"));
        },
    });

    [Fact]
    public void ChangesInsideASessionShell() => Parity.Same(new Case(
        ["switch", "2"], ["switch"], ["add"], ["add-token", "sk-ant-oat01-x"], ["remove", "1"], ["alias", "2", "x"],
        ["alias", "2", "--unset"], ["swap", "1", "2"], ["move", "1", "7"], ["purge"], ["enroll", "nowhere"], ["disable", "2"],
        ["export", "-"])
    {
        Seed = Three,
        Env = new() { ["CLAUDE_CONFIG_DIR"] = "../home/.claude-swap-backup/sessions/1-a_example.com" },
    });

    [Fact]
    public void CommandHelp() => Parity.Same(new Case(
        ["switch", "--help"], ["list", "--help"], ["status", "--help"], ["remove", "--help"], ["export", "--help"],
        ["import", "--help"], ["import-usage", "--help"], ["alias", "--help"], ["enroll", "--help"], ["swap", "--help"],
        ["move", "--help"], ["unclaimed", "--help"], ["purge", "--help"], ["add-token", "--help"], ["disable", "--help"],
        ["list", "--json", "--token-status"], ["switch", "--strategy", "worst"]));

    // ---- unclaimed and purge --------------------------------------------------------------------

    private static void Stashed(TestHome h)
    {
        Three(h);
        var folder = h.Store("credentials");
        h.Write(Path.Combine(folder, ".unclaimed-20260101T000000-aaaaaaaaaaaa-bbbbbb.enc"), Dpapi.Seal(Made.Creds("s")));
        h.Write(Path.Combine(folder, ".unclaimed-orphan.enc"), Dpapi.Seal(Made.Creds("o")));
        h.Write(Path.Combine(folder, ".unclaimed-manifest.json"), PyJson.Dumps(new JsonObject
        {
            ["schemaVersion"] = 1,
            ["entries"] = new JsonObject
            {
                ["20260101T000000-aaaaaaaaaaaa-bbbbbb"] = new JsonObject
                {
                    ["createdAt"] = "2026-01-01T00:00:00Z", ["reason"] = "foreign", ["configSlot"] = "2",
                },
            },
        }, indent: 2));
    }

    [Fact]
    public void Unclaimed() => Parity.Same(new Case(
        ["unclaimed"], ["unclaimed", "--purge", "nope"], ["unclaimed", "--purge", "../x"],
        ["unclaimed", "--purge", "orphan"], ["unclaimed", "--purge", "20260101T000000-aaaaaaaaaaaa-bbbbbb"], ["unclaimed"])
    {
        Seed = Stashed,
    });

    [Fact]
    public void UnclaimedWithACorruptManifest() => Parity.Same(new Case(["unclaimed"], ["switch", "1", "--force", "--json"], ["unclaimed"])
    {
        Seed = h =>
        {
            Stashed(h);
            h.Write(".claude-swap-backup/credentials/.unclaimed-manifest.json", "{broken");
            h.Write(".claude/.credentials.json", Made.Creds("newer"));
        },
    });

    [Theory]
    [InlineData("y\n")]
    [InlineData("n\n")]
    public void Purge(string answer) => Parity.Same(new Case(["purge"], ["status", "--json"])
    {
        Seed = Stashed,
        Stdin = answer,
    });

    // ---- export, import, enroll -----------------------------------------------------------------

    [Fact]
    public void Export() => Parity.Same(new Case(
        ["export", "-"], ["export", "out.json"], ["export", "full.json", "--full"], ["export", "one.json", "--account", "work"],
        ["export", "-", "--account", "9"], ["export", "."])
    {
        Seed = h =>
        {
            Rotated(h);
            h.Claude.Managed(4, "key@example.com");
            h.Write(".claude-swap-backup/credentials/.creds-4-key@example.com.enc", Dpapi.Seal("sk-ant-api03-EXPORT"));
        },
    });

    [Fact]
    public void ExportSkipsABrokenSlot() => Parity.Same(new Case(
        ["export", "-"], ["export", "-", "--account", "2"])
    {
        Seed = h =>
        {
            Three(h);
            h.Unstored(2, B);
        },
    });

    private static string Archive(string version = "1", string email = "d@example.com", int number = 2) => """
        {"version": VERSION, "encrypted": false, "activeAccountNumber": NUMBER, "accounts": [
          {"number": 1, "email": "a@example.com", "uuid": "uuid-a@example.com", "added": "2026-01-01T00:00:00Z", "alias": "work",
           "credentials": {"claudeAiOauth": {"accessToken": "at-new", "refreshToken": "rt-new", "expiresAt": 4102444800000}},
           "config": {"oauthAccount": {"emailAddress": "a@example.com"}}},
          {"number": NUMBER, "email": "EMAIL", "credentials": "sk-ant-api03-IMPORT", "alias": "Key",
           "config": {"oauthAccount": {"emailAddress": "EMAIL"}, "theme": "é"}}
        ]}
        """.Replace("VERSION", version).Replace("NUMBER", number.ToString()).Replace("EMAIL", email);

    [Fact]
    public void Import() => Parity.Same(new Case(
        ["import", "in.json"], ["import", "in.json"], ["import", "in.json", "--force"], ["import", "-"], ["status", "--json"])
    {
        Seed = h =>
        {
            Three(h);
            h.Write(Path.Combine(h.Cwd, "in.json"), Archive());
        },
        Stdin = Archive(email: "e@example.com", number: 7),
    });

    [Fact]
    public void ImportIntoAnEmptyHome() => Parity.Same(new Case(["import", "-"], ["switch", "--json"])
    {
        Stdin = Archive(),
    });

    [Theory]
    [InlineData("")]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"version\": 2}")]
    [InlineData("{\"version\": \"1\"}")]
    [InlineData("{\"version\": 1, \"encrypted\": true}")]
    [InlineData("{\"version\": 1, \"accounts\": []}")]
    [InlineData("{\"version\": 1, \"accounts\": [1]}")]
    [InlineData("{\"version\": 1, \"accounts\": [{\"email\": \"../x@example.com\"}]}")]
    [InlineData("{\"version\": 1, \"accounts\": [{\"email\": \"a@example.com\", \"number\": 1.0}]}")]
    [InlineData("{\"version\": 1, \"accounts\": [{\"email\": \"a@example.com\", \"number\": 1, \"uuid\": 5}]}")]
    [InlineData("{\"version\": 1, \"accounts\": [{\"email\": \"a@example.com\", \"number\": 1, \"alias\": \"12\"}]}")]
    [InlineData("{\"version\": 1, \"accounts\": [{\"email\": \"a@example.com\", \"number\": 1, \"config\": {}, \"credentials\": 4}]}")]
    public void ImportRefusesABadArchive(string document) => Parity.Same(new Case(["import", "-"], ["import", "nope.json"],
        ["import", "."])
    {
        Stdin = document,
    });

    [Fact]
    public void ImportUsage() => Parity.Same(new Case(
        ["import-usage", "-", "--hold", "300"], ["status", "--json"], ["import-usage", "-"], ["import-usage", "-", "--hold", "0"],
        ["import-usage", "-", "--hold", "-1"], ["import-usage", "-", "--hold", "x"], ["import-usage", "nope.json"])
    {
        Seed = Three,
        Stdin = """
            {"schemaVersion": 1, "accounts": [
              {"email": "a@example.com", "organizationUuid": "", "usageStatus": "ok", "usageAgeSeconds": 5,
               "usage": {"fiveHour": {"pct": 42, "resetsAt": "2099-01-01T00:00:00Z"}}},
              {"email": "nobody@example.com", "usageStatus": "ok", "usageAgeSeconds": 5, "usage": {"sevenDay": {"pct": 1}}},
              {"email": "c@example.com", "usageStatus": "token_expired"}
            ]}
            """,
    });

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\": 1}")]
    [InlineData("{\"schemaVersion\": 1, \"accounts\": [{\"email\": \"a@example.com\", \"usageStatus\": \"ok\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"accounts\": [{\"email\": \"a@example.com\", \"usageStatus\": \"ok\", \"usageAgeSeconds\": 1, \"usage\": {}}]}")]
    public void ImportUsageRefusesABadDocument(string document) => Parity.Same(new Case(["import-usage", "-"])
    {
        Seed = Three,
        Stdin = document,
    });

    [Fact]
    public void Enroll() => Parity.Same(new Case(
        ["enroll", "one"], ["enroll", "two"], ["enroll", "one"], ["enroll", "empty"], ["enroll", "bare"], ["status", "--json"])
    {
        Seed = h =>
        {
            Three(h);
            LoginFolder(h, "one", "new@example.com");
            LoginFolder(h, "two", A);
            Directory.CreateDirectory(Path.Combine(h.Cwd, "empty"));
            h.Write(Path.Combine(h.Cwd, "bare", ".credentials.json"), Enrolled(A, "r"));
        },
    });

    // ---- both engines on one home at once ---------------------------------------------------------

    private static Dictionary<string, string> EnvironmentOf(TestHome home) => TestHome.Environment(home.Root, home.Home);

    /// <summary>The Python engine holding one of its locks until told to let go.</summary>
    private static Task HoldWithPython(TestHome home, string what, string ready, string release)
    {
        var code = $"import time, pathlib\nfrom claude_swap.locking import FileLock\nfrom claude_swap import claude_locks\n" +
                   $"with {what}:\n    pathlib.Path(r'{ready}').write_text('')\n" +
                   $"    while not pathlib.Path(r'{release}').exists():\n        time.sleep(0.05)\n";
        var environment = EnvironmentOf(home);
        return Task.Run(() =>
        {
            var (exit, _, error) = Python.Run(["-c", code], environment, home.Cwd);
            Assert.True(exit == 0, error);
        });
    }

    [Theory]
    [InlineData("FileLock(pathlib.Path.home() / '.claude-swap-backup' / '.lock')", "LockError")]
    [InlineData("claude_locks.claude_credentials_lock()", "ClaudeCodeLockTimeout")]
    public async Task ASwitchHereWaitsForThePythonEnginesLock(string what, string refused)
    {
        using var home = new TestHome(fixedClock: false);
        Rotated(home);
        var (ready, release) = (Path.Combine(home.Root, "ready"), Path.Combine(home.Root, "release"));
        var holder = HoldWithPython(home, what, ready, release);
        while (!File.Exists(ready) && !holder.IsCompleted) Thread.Sleep(20);
        Assert.False(holder.IsCompleted);
        var run = home.Run("switch", "2", "--json"); // the store lock waits 10 s, Claude's 9 s, as there
        File.WriteAllText(release, "");
        await holder.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(1, run.Code);
        Assert.Equal(refused, run.Json["error"].Get("type").Str());
        if (refused == "LockError")
            Assert.Equal($"Could not acquire {home.Store(".lock")} within 10s; another instance may be running",
                run.Json["error"].Get("message").Str());
        Assert.Equal("switched", home.Run("switch", "2", "--json").Json["reason"].Str());
    }

    [WindowsFact("its accounts lie in this process's Keychain")]
    public void ThePythonEngineWaitsForALockHeldHere()
    {
        using var home = new TestHome(fixedClock: false);
        Rotated(home);
        var wrapper = Path.Combine(AppContext.BaseDirectory, "parity", "py_engine.py");
        var environment = EnvironmentOf(home);
        using var server = new LocalServer(home.Server);
        environment["CSWAP_TEST_SERVER"] = server.Url;
        environment["CSWAP_TEST_SECRETS"] = Path.Combine(home.Root, "secrets.json");
        environment["CSWAP_TEST_FORBIDDEN"] = string.Join(Path.PathSeparator, Guard.Forbidden);
        using (new FileLock(home.Store(".lock")).Enter())
        {
            var (exit, output, _) = Python.Run([wrapper, "switch", "2", "--json"], environment, home.Cwd);
            Assert.Equal(1, exit);
            var refusal = PyJson.ParseObject(output)!["error"];
            Assert.Equal("LockError", refusal.Get("type").Str());
            Assert.Equal($"Could not acquire {home.Store(".lock")} within 10s; another instance may be running",
                refusal.Get("message").Str());
        }
        var (after, moved, error) = Python.Run([wrapper, "switch", "2", "--json"], environment, home.Cwd);
        Assert.True(after == 0, error);
        Assert.Equal("switched", PyJson.ParseObject(moved)!["reason"].Str());
    }

    [WindowsFact("its accounts lie in this process's Keychain")]
    public async Task BothEnginesSwitchingAtOnceLeaveOneWholeAccount()
    {
        using var home = new TestHome(fixedClock: false);
        Rotated(home);
        var wrapper = Path.Combine(AppContext.BaseDirectory, "parity", "py_engine.py");
        var environment = EnvironmentOf(home);
        using var server = new LocalServer(home.Server);
        environment["CSWAP_TEST_SERVER"] = server.Url;
        environment["CSWAP_TEST_SECRETS"] = Path.Combine(home.Root, "secrets.json");
        environment["CSWAP_TEST_FORBIDDEN"] = string.Join(Path.PathSeparator, Guard.Forbidden);
        for (var round = 0; round < 3; round++)
        {
            var other = Task.Run(() => Python.Run([wrapper, "switch", "2", "--json"], environment, home.Cwd));
            var mine = home.Run("switch", "3", "--json");
            var (exit, _, error) = await other;
            Assert.True(mine.Code == 0, mine.Out + mine.Err);
            Assert.True(exit == 0, error);
            var config = PyJson.ParseObject(home.Read(".claude.json"))!["oauthAccount"].Get("emailAddress").Str();
            var live = PyJson.ParseObject(home.Read(".claude/.credentials.json"))!["claudeAiOauth"].Get("refreshToken").Str();
            var active = PyJson.ParseObject(home.Read(".claude-swap-backup/sequence.json"))!["activeAccountNumber"].Int();
            Assert.Contains((config, live, active), new (string?, string?, long?)[] { (B, "rt-2", 2), (C, "rt-3", 3) });
            foreach (var (slot, email, token) in new[] { (1, A, "rt-a-rot"), (2, B, "rt-2"), (3, C, "rt-3") })
                Assert.Contains($"\"{token}\"",
                    Dpapi.Unseal(home.Read(home.Store("credentials", $".creds-{slot}-{email}.enc"))));
        }
    }
}
