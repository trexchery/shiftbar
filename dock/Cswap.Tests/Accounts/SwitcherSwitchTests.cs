// tests/test_switcher_switch.py: the switch family: targeted, rotation, strategies, classification of the
// departing login, rollback. Made-up data only.
using System.Text.Json.Nodes;
using static Cswap.Tests.AccountsRig;

namespace Cswap.Tests;

public class SwitcherSwitchTests
{
    private const string A = "a@example.com", B = "b@example.com", C = "c@example.com";

    private static AccountsRig Rig(Platform platform = Platform.Other)
    {
        var rig = new AccountsRig(platform);
        rig.Three();
        return rig;
    }

    private static int? To(JsonObject payload) => (int?)payload["to"].Get("number").Int();
    private static string? Reason(JsonObject payload) => payload["reason"].Str();
    private static List<string> Warnings(JsonObject payload) => [.. payload["warnings"]!.AsArray().Select(w => w.Str()!)];
    private static List<string> Unreadable(AccountsRig rig) =>
        [.. Directory.GetFiles(rig.Home.Home).Select(Path.GetFileName).Where(n => n!.Contains(".unreadable-"))!];

    // ---- targeted -----------------------------------------------------------------------------

    [Fact]
    public void ANormalSwitchBacksUpTheOutgoingLoginAndWritesEverything()
    {
        using var rig = Rig();
        var live = rig.MakeLive(A, text: Creds("a-rot", extra: new() { ["mcpOAuth"] = new JsonObject { ["srv"] = "live-mcp" } }),
            config: new() { ["userID"] = "machine", ["projects"] = new JsonObject { ["p"] = 1 } });
        rig.SetActive(1);
        var before = rig.Home.Read(rig.Sw.SequenceFile);
        rig.Home.Clock.Advance(5);
        var payload = rig.Sw.SwitchTo("2", jsonOutput: true)!;
        Assert.True(payload["switched"].Bool());
        Assert.Equal("switched", Reason(payload));
        Assert.Equal(1, payload["from"].Get("number").Int());
        Assert.True(PyJson.Same(payload["to"], new JsonObject { ["number"] = 2, ["email"] = B }));
        Assert.Empty(Warnings(payload));
        Assert.Equal("2", rig.Active());
        Assert.NotEqual(before, rig.Home.Read(rig.Sw.SequenceFile));
        Assert.Equal("rt-2", rig.LiveRefresh());
        Assert.Equal("live-mcp", rig.LiveJson()["mcpOAuth"].Get("srv").Str()); // machine-shared keys stay
        Assert.Equal(B, rig.LiveEmail());
        Assert.Equal("machine", rig.Config()["userID"].Str());
        Assert.Equal(1, rig.Config()["projects"].Get("p").Int());
        Assert.Equal(live, rig.Backup(1, A)); // the departing login was saved (same family, rotated token)
    }

    [Fact]
    public void ASwitchPreApprovesEveryMoveBetweenRosterLogins()
    {
        using var rig = new AccountsRig();
        var emails = new[] { A, B, C };
        for (var n = 1; n <= 3; n++) rig.Seed(n, emails[n - 1], org: "org-1");
        rig.Seed(4, "personal@example.com"); // no organization: left out
        rig.MakeLive(A, org: "org-1", text: Creds("1"),
            config: new() { ["approvedAccountMoves"] = new JsonObject { ["login:x:o>login:y:o"] = false } });
        rig.SetActive(1);
        Assert.True(rig.Sw.SwitchTo("2", jsonOutput: true)!["switched"].Bool());
        var moves = rig.Config()["approvedAccountMoves"]!.AsObject();
        var logins = emails.Select(e => $"login:uuid-{e}:org-1").ToList();
        var wanted = logins.SelectMany(x => logins.Where(y => y != x).Select(y => $"{x}>{y}")).Order().ToList();
        Assert.Equal(wanted, moves.Where(p => p.Value.Bool() == true).Select(p => p.Key).Order());
        Assert.False(moves["login:x:o>login:y:o"].Bool()); // only adds: an answer the user gave is kept
    }

    [Fact]
    public void TheSwitchIsLoggedForTheMenuWithoutAnAddress()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: Creds("1"));
        rig.Sw.SwitchTo("2", jsonOutput: true);
        var log = rig.Home.Read(Paths.Join(rig.Sw.BackupDir, "claude-swap.log"));
        Assert.Contains("Switched from account 1 to 2", log);
        Assert.DoesNotContain("@example.com", log);
    }

    [Fact]
    public void ASelfSwitchIsANoopUnlessForced()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: rig.Backup(1, A));
        var payload = rig.Sw.SwitchTo("1", jsonOutput: true)!;
        Assert.Equal("already-active", Reason(payload));
        Assert.False(payload["switched"].Bool());
        Assert.True(PyJson.Same(payload["from"], payload["to"]));
        rig.Home.Write(rig.LiveFile, Creds("newer-live"));
        payload = rig.Sw.SwitchTo("1", jsonOutput: true)!; // diverged but the owner cannot be resolved: still a no-op
        Assert.Equal("already-active", Reason(payload));
        Assert.Contains("newer-live", rig.LiveText());
    }

    [Fact]
    public void ForceRewritesTheLiveLoginAndStashesTheDisplacedOne()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: Creds("live-newer"));
        var payload = rig.Sw.SwitchTo("1", jsonOutput: true, force: true)!;
        Assert.Equal("activated", Reason(payload));
        Assert.StartsWith("Activated Account-1", payload["message"].Str());
        Assert.Equal("rt-1", rig.LiveRefresh());
        Assert.Equal(["displaced-live-login"], rig.StashReasons());
    }

    [Fact]
    public void AFailedStashAbortsUnlessForced()
    {
        using var rig = Rig();
        rig.MakeLive("zed@example.com", text: Creds("other")); // unmanaged identity: direct activation
        using (Faults.FailWrites(rig.Home, path => Path.GetFileName(path).StartsWith(".unclaimed-", StringComparison.Ordinal)))
        {
            Assert.Contains("preserve", Assert.Throws<SwitchError>(() => rig.Sw.SwitchTo("2", jsonOutput: true)).Message);
            Assert.Contains("rt-other", rig.LiveText());
            var payload = rig.Sw.SwitchTo("2", jsonOutput: true, force: true)!;
            Assert.NotEmpty(Warnings(payload));
        }
        Assert.Equal("rt-2", rig.LiveRefresh());
    }

    [Fact]
    public void AFreshMachineAndAnUnmanagedLoginActivateDirectly()
    {
        using var rig = Rig();
        var payload = rig.Sw.SwitchTo("3", jsonOutput: true)!;
        Assert.Null(payload["from"]);
        Assert.Equal(3, To(payload));
        Assert.True(payload["switched"].Bool());
        Assert.Equal(C, rig.LiveEmail());
        rig.MakeLive("stranger@example.com", text: Creds("stranger"));
        payload = rig.Sw.SwitchTo("1", jsonOutput: true)!;
        Assert.True(PyJson.Same(payload["from"], new JsonObject { ["number"] = null, ["email"] = "stranger@example.com" }));
        Assert.Equal(["displaced-live-login"], rig.StashReasons());
    }

    [Fact]
    public void ATargetWithoutABackupOrWithAnUnreadableOne()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: Creds("1"));
        rig.Sw.Store.DeleteAccountCredentials("2", B);
        Assert.Contains("no stored credentials",
            Assert.Throws<SwitchError>(() => rig.Sw.SwitchTo("2", jsonOutput: true)).Message);
        Directory.CreateDirectory(Paths.Join(rig.Sw.CredentialsDir, $".creds-2-{B}.enc")); // cannot be read
        Assert.Contains("do not re-add", Assert.Throws<SwitchError>(() => rig.Sw.SwitchTo("2", jsonOutput: true)).Message);
        Assert.Equal(A, rig.LiveEmail());
    }

    [Fact]
    public void AnEmptyLiveReadNeverOverwritesTheBackup()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: Creds("1"));
        rig.Home.Write(rig.LiveFile, "   ");
        Assert.Contains("empty", Assert.Throws<CredentialReadError>(() => rig.Sw.SwitchTo("2", jsonOutput: true)).Message);
        Assert.Contains("rt-1", rig.Backup(1, A));
        Assert.Null(rig.Active());
    }

    [Fact]
    public void AHeldClaudeLockMeansNothingChanged()
    {
        using var rig = Rig();
        var live = rig.MakeLive(A, text: Creds("1"));
        rig.Home.World.ClaudeLockTimeoutS = 1;
        Directory.CreateDirectory(ClaudeLocks.OauthRefreshLockDir());
        Assert.Throws<ClaudeCodeLockTimeout>(() => rig.Sw.SwitchTo("2", jsonOutput: true));
        Assert.Equal(A, rig.LiveEmail());
        Assert.Equal(live, rig.LiveText());
    }

    // ---- what happens to a departing login that differs from the slot's backup ------------------

    private static void Departing(AccountsRig rig, string text)
    {
        rig.MakeLive(A, text: text);
        rig.SetActive(1);
    }

    [Fact]
    public void OwnRotatedWhenTheOracleResolvesToTheSlot()
    {
        using var rig = Rig();
        var data = rig.Sw.GetSequenceData()!;
        data["accounts"]!["1"]!["uuid"] = "";
        rig.Sw.WriteJson(rig.Sw.SequenceFile, data);
        Departing(rig, Creds("a-new"));
        rig.Oracle("uuid-a", A);
        rig.Sw.SwitchTo("2", jsonOutput: true);
        Assert.Contains("rt-a-new", rig.Backup(1, A));
        Assert.Equal("uuid-a", rig.Accounts()["1"].Get("uuid").Str()); // filled from the resolved identity
    }

    [Fact]
    public void AForeignLoginIsStashedAndNeverWrittenIntoTheSlot()
    {
        using var rig = Rig();
        Departing(rig, Creds("whose"));
        rig.Oracle("uuid-" + C, C);
        var payload = rig.Sw.SwitchTo("2", jsonOutput: true)!;
        Assert.Contains("rt-1", rig.Backup(1, A));
        Assert.DoesNotContain("whose", rig.Backup(1, A));
        Assert.Equal(["foreign"], rig.StashReasons());
        Assert.NotEmpty(Warnings(payload));
    }

    [Fact]
    public void AnAlienLoginIsStashed()
    {
        using var rig = Rig();
        Departing(rig, Creds("stranger"));
        rig.Oracle("u-x", "x@example.com", "org-x");
        rig.Sw.SwitchTo("2", jsonOutput: true);
        Assert.Equal(["alien"], rig.StashReasons());
        Assert.Contains("rt-1", rig.Backup(1, A));
    }

    [Fact]
    public void AnUnresolvedLoginFailsOpenLikeARoutineRotation()
    {
        using var rig = Rig();
        Departing(rig, Creds("rotated"));
        rig.Sw.SwitchTo("2", jsonOutput: true);
        Assert.Contains("rt-rotated", rig.Backup(1, A));
        Assert.Empty(rig.StashReasons());
    }

    [Fact]
    public void AWipedLoginKeepsTheBackupAndWarns()
    {
        using var rig = Rig();
        Departing(rig, """{"claudeAiOauth": {"accessToken": "", "refreshToken": ""}}""");
        var payload = rig.Sw.SwitchTo("2", jsonOutput: true)!;
        Assert.Contains("rt-1", rig.Backup(1, A));
        Assert.Contains(Warnings(payload), w => w.Contains("wiped"));
    }

    [Fact]
    public void OwnBytesRefreshOnlyTheConfigBackup()
    {
        using var rig = Rig();
        Departing(rig, rig.Backup(1, A));
        rig.Home.Write(rig.ClaudeJson, AccountConfig(A, extra: new() { ["userID"] = "fresh-copy" }));
        rig.Sw.SwitchTo("2", jsonOutput: true);
        Assert.Contains("fresh-copy", rig.ConfigBackup(1, A));
    }

    // ---- rollback and the config --------------------------------------------------------------

    [Fact]
    public void AFailureAfterTheCredentialWriteRestoresEverything()
    {
        using var rig = Rig();
        var live = rig.MakeLive(A, text: Creds("1"));
        rig.SetActive(1);
        var config = rig.Home.Read(rig.ClaudeJson);
        using (Faults.FailWritesTo(rig.Home, rig.Sw.SequenceFile))
            Assert.Contains("rolled back", Assert.Throws<SwitchError>(() => rig.Sw.SwitchTo("2", jsonOutput: true)).Message);
        Assert.Equal(live, rig.LiveText());
        Assert.Equal(config, rig.Home.Read(rig.ClaudeJson));
        Assert.Equal("1", rig.Active());
    }

    [Fact]
    public void AFailedRollbackSaysSo()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: Creds("1"));
        var writes = 0;
        using (Faults.FailWrites(rig.Home, path => path == rig.Sw.SequenceFile
                   || (path == rig.LiveFile && ++writes > 1))) // the second write of the live login is the rollback
            Assert.Contains("Manual recovery",
                Assert.Throws<SwitchError>(() => rig.Sw.SwitchTo("2", jsonOutput: true)).Message);
    }

    [Fact]
    public void ATornConfigIsCopiedAsideAndReplaced()
    {
        using var rig = Rig();
        rig.MakeLive(C, text: Creds("c"));
        rig.Home.Write(rig.ClaudeJson, "{ torn");
        var payload = rig.Sw.SwitchTo("2", jsonOutput: true)!;
        var copies = Unreadable(rig);
        Assert.Equal("{ torn", rig.Home.Read(Assert.Single(copies)));
        Assert.DoesNotContain(":", copies[0]);
        Assert.Contains(Warnings(payload), w => w.Contains("could not be parsed"));
        Assert.Equal(B, rig.LiveEmail());
        rig.Home.Write(rig.ClaudeJson, "{ torn again");
        rig.Home.Write(rig.LiveFile, Creds("x"));
        rig.Sw.SwitchTo("1", jsonOutput: true);
        Assert.Equal(2, Unreadable(rig).Count); // nothing overwritten
    }

    [Fact]
    public void AReadableEmptyObjectIsSplicedNotSalvaged()
    {
        using var rig = Rig();
        rig.MakeLive(C, text: Creds("c"));
        rig.Home.Write(rig.ClaudeJson, "{}");
        rig.Sw.SwitchTo("2", jsonOutput: true);
        Assert.Empty(Unreadable(rig));
        Assert.Equal(B, rig.LiveEmail());
    }

    // ---- rotation and strategies --------------------------------------------------------------

    [Fact]
    public void RotationWalksInOrderSkippingDisabledAndBroken()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: rig.Backup(1, A));
        rig.SetActive(1);
        rig.Sw.SetAccountDisabled("2", true);
        var payload = rig.Sw.Switch(jsonOutput: true)!;
        Assert.Equal(3, To(payload));
        Assert.Contains("Skipped Account-2 (disabled)", Warnings(payload));
        rig.Sw.Store.DeleteAccountCredentials("1", A);
        payload = rig.Sw.Switch(jsonOutput: true)!; // anchor is now 3; wraps; 1 has no credentials, 2 is disabled
        Assert.Equal("no-valid-target", Reason(payload));
        Assert.True(PyJson.Same(payload["from"], payload["to"]));
    }

    [Fact]
    public void RotationWrapsAndAnUnmanagedLoginIsANoop()
    {
        using var rig = Rig();
        rig.MakeLive(C, text: rig.Backup(3, C));
        rig.SetActive(3);
        Assert.Equal(1, To(rig.Sw.Switch(jsonOutput: true)!));
        rig.MakeLive("stranger@example.com");
        var payload = rig.Sw.Switch(jsonOutput: true)!;
        Assert.Equal("unmanaged-account", Reason(payload));
        Assert.Null(To(payload));
        Assert.Equal("stranger@example.com", rig.LiveEmail());
    }

    [Fact]
    public void OnlyOneAccount()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.MakeLive(A, text: rig.Backup(1, A));
        Assert.Equal("only-one-account", Reason(rig.Sw.Switch(jsonOutput: true)!));
    }

    [Fact]
    public void AFreshMachineWalksPastUnusableSlots()
    {
        using var rig = Rig();
        rig.SetActive(1);
        rig.Sw.SetAccountDisabled("1", true);
        var payload = rig.Sw.Switch(jsonOutput: true)!;
        Assert.Null(payload["from"]);
        Assert.Equal(2, To(payload));
        Assert.Contains("Skipped Account-1 (disabled)", Warnings(payload));
    }

    [Fact]
    public void FreshMachineErrorsTellDisabledFromBroken()
    {
        using var rig = Rig();
        foreach (var n in new[] { "1", "2", "3" }) rig.Sw.SetAccountDisabled(n, true);
        Assert.Contains("No accounts remain in rotation",
            Assert.Throws<ConfigError>(() => rig.Sw.Switch(jsonOutput: true)).Message);
        foreach (var (n, email) in new[] { ("1", A), ("2", B), ("3", C) })
        {
            rig.Sw.SetAccountDisabled(n, false);
            rig.Sw.Store.DeleteAccountCredentials(n, email);
        }
        Assert.Contains("valid stored credentials", Assert.Throws<ConfigError>(() => rig.Sw.Switch(jsonOutput: true)).Message);
    }

    /// <summary>Account 1 live, then `switch --strategy` with these 5h percentages (null: unknown).</summary>
    private static JsonObject Strategy(AccountsRig rig, string strategy, double? one, double? two, double? three)
    {
        rig.MakeLive(A, text: rig.Backup(1, A));
        rig.SetActive(1);
        var cache = Paths.Join(rig.Sw.BackupDir, "cache");
        if (Directory.Exists(cache)) Directory.Delete(cache, true);
        rig.Home.Server.Requests.Clear();
        rig.Usage(("1", one), ("2", two), ("3", three));
        return new ClaudeAccountSwitcher().Switch(strategy, jsonOutput: true)!;
    }

    [Fact]
    public void BestMovesOnlyToStrictlyMoreHeadroom()
    {
        using var rig = Rig();
        var payload = Strategy(rig, "best", 60, 10, 30);
        Assert.Equal(2, To(payload));
        Assert.Equal("best", payload["strategy"].Str());
    }

    [Theory]
    [InlineData(null, 10.0, 10.0, "usage-unavailable")]
    [InlineData(50.0, null, null, "usage-unavailable")]
    [InlineData(50.0, null, 60.0, "usage-unavailable")]
    [InlineData(10.0, 50.0, 60.0, "already-best")]
    [InlineData(100.0, 100.0, 100.0, "candidates-exhausted")]
    public void BestStaysWhenItCannotDoBetter(double? one, double? two, double? three, string reason)
    {
        using var rig = Rig();
        Assert.Equal(reason, Reason(Strategy(rig, "best", one, two, three)));
        Assert.Equal(A, rig.LiveEmail());
    }

    [Fact]
    public void NextAvailableSkipsAccountsAtTheirLimit()
    {
        using var rig = Rig();
        var payload = Strategy(rig, "next-available", 10, 100, null);
        Assert.Equal(3, To(payload));
        Assert.Contains(Warnings(payload), w => w.Contains("Account-2 (at 5h/7d limit)"));
        Assert.Equal("candidates-exhausted", Reason(Strategy(rig, "next-available", 10, 100, 100)));
    }

    [Fact]
    public void BestCountsTheNamedModelWindows()
    {
        using var rig = Rig();
        void Models(params (string Tag, int Five, int Scoped)[] rows) => rig.Home.Server.On(Oauth.UsageUrl, request =>
        {
            foreach (var (tag, five, scoped) in rows)
                if (request.Header("Authorization") == $"Bearer at-{tag}")
                    return FakeReply.Json(new JsonObject
                    {
                        ["five_hour"] = new JsonObject { ["utilization"] = five },
                        ["limits"] = PyJson.Arr([new JsonObject
                        {
                            ["scope"] = new JsonObject { ["model"] = new JsonObject { ["display_name"] = "Fable" } }, ["percent"] = scoped,
                        }]),
                    });
            return null;
        });
        rig.MakeLive(A, text: rig.Backup(1, A));
        rig.SetActive(1);
        Models(("1", 10, 90), ("2", 40, 20), ("3", 50, 20));
        Assert.Equal(2, To(rig.Sw.Switch("best", jsonOutput: true, models: ["Fable"])!));
        rig.MakeLive(A, text: rig.Backup(1, A));
        rig.SetActive(1);
        var payload = rig.Sw.Switch("best", jsonOutput: true, models: ["Typo"])!;
        Assert.Equal("already-best", Reason(payload));
        Assert.Contains(Warnings(payload), w => w.Contains("typo"));
    }

    // ---- sessions around a switch -------------------------------------------------------------

    [Fact]
    public void ALiveWindowOnTheTargetWarnsOrRefuses()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: Creds("1"));
        rig.SessionWindow(2, B);
        var payload = rig.Sw.SwitchTo("2", jsonOutput: true)!;
        Assert.Contains(Warnings(payload), w => w.Contains("4242"));
        rig.MakeLive(A, text: Creds("1"));
        Assert.Contains("in use by a session profile",
            Assert.Throws<SwitchError>(() => rig.Sw.SwitchTo("2", jsonOutput: true, exclusive: true)).Message);
        Assert.Equal(A, rig.LiveEmail());
    }

    [Fact]
    public void ANewerIdleProfileLoginIsAdoptedIntoTheBackupFirst()
    {
        using var rig = Rig();
        rig.MakeLive(A, text: Creds("1"));
        var profile = rig.Sw.SessionDir("2", B);
        rig.Home.Write(Paths.Join(profile, ".credentials.json"), Creds("2-newer", Far + 5000));
        rig.Home.Write(Paths.Join(profile, ".claude.json"), AccountConfig(B));
        var payload = rig.Sw.SwitchTo("2", jsonOutput: true)!;
        Assert.Equal(2, To(payload));
        Assert.Equal("rt-2-newer", rig.LiveRefresh());
        Assert.Contains("rt-2-newer", rig.Backup(2, B));
    }

    [Fact]
    public void ASwitchOnAMacWritesTheKeychain()
    {
        using var rig = Rig(Platform.MacOS);
        rig.Home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = Creds("1");
        rig.Home.Write(rig.ClaudeJson, AccountConfig(A));
        rig.SetActive(1);
        rig.Sw.SwitchTo("2");
        Assert.Contains("rt-2", rig.Home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")]);
        Assert.False(File.Exists(rig.LiveFile));
        Assert.Contains("Switched to", rig.Home.Stdout);
        Assert.Contains("Restart Claude Code to apply immediately", rig.Home.Stdout);
    }
}
