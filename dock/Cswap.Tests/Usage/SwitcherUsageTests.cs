// tests/test_switcher_usage.py: usage collection, list and status, the consume gate, the active refresh and
// follow_logins, on the real switcher with a made-up home and a fake server.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

/// <summary>tests/_switcher_rig.py, as far as these tests need it.</summary>
internal sealed class UsageRig : IDisposable
{
    public const long Far = 4102444800000; // year 2100, in ms
    public const long Hour = 3_600_000;
    public const string A = "a@example.com", B = "b@example.com";

    public TestHome Home { get; }
    public ClaudeAccountSwitcher Sw { get; }
    /// <summary>Usage by access token; a token not listed gets the usual reading.</summary>
    public Dictionary<string, FakeReply> Usage { get; } = new();
    /// <summary>What the token endpoint answers next; runs inside the request.</summary>
    public Func<FakeReply>? Grant { get; set; }

    public UsageRig(Platform platform = Platform.Other)
    {
        Home = new TestHome(platform, fixedClock: false);
        Sw = new ClaudeAccountSwitcher();
        Sw.SetupDirectories();
        Sw.InitSequenceFile();
        Home.Server.On(Oauth.UsageUrl, r =>
            Usage.GetValueOrDefault(r.Header("Authorization")!["Bearer ".Length..]) ?? FakeReply.Json(Reading()));
        Home.Server.On(Oauth.TokenUrl, _ => Grant?.Invoke() ?? FakeReply.Text("no grant expected", 500));
    }

    public void Dispose() => Home.Dispose();

    public static JsonObject Reading(double five = 12.0) => new()
    {
        ["five_hour"] = new JsonObject { ["utilization"] = five, ["resets_at"] = "2099-01-01T00:00:00Z" },
        ["seven_day"] = new JsonObject { ["utilization"] = 30.0 },
    };

    public static FakeReply Granted(string tag, long seconds = 3600) =>
        FakeReply.Json(new JsonObject { ["access_token"] = "at-" + tag, ["refresh_token"] = "rt-" + tag, ["expires_in"] = seconds });

    public static FakeReply Refused(string error) => FakeReply.Json(new JsonObject { ["error"] = error }, 400);

    public static string Creds(string tag, long expires = Far) => Made.Creds(tag, expires);

    public static long NowMs => Oauth.NowMs();

    public string Seed(int number, string email, string? uuid = null, string? kind = null)
    {
        var text = Creds(number.ToString());
        var data = Sw.GetSequenceData()!;
        var record = new JsonObject
        {
            ["email"] = email, ["uuid"] = uuid ?? "uuid-" + email, ["organizationUuid"] = "", ["organizationName"] = "",
            ["added"] = Made.Added,
        };
        if (kind is not null) record["kind"] = kind;
        data["accounts"]!.AsObject()[number.ToString()] = record;
        Sw.WriteRoster(data);
        Sw.Store.WriteAccountCredentials(number.ToString(), email, text);
        Sw.WriteAccountConfig(number.ToString(), email, Made.AccountConfig(email, "", uuid));
        return text;
    }

    public void Record(int number, Action<JsonObject> change)
    {
        var data = Sw.GetSequenceData()!;
        change(data["accounts"]![number.ToString()]!.AsObject());
        Sw.WriteRoster(data);
    }

    public string LiveFile => Home.In(".claude", ".credentials.json");
    public string LiveText => Home.Read(LiveFile);

    public string MakeLive(string email, string? text = null)
    {
        text ??= Creds("live-" + email);
        Home.Write(LiveFile, text);
        Home.Write(".claude.json", Made.AccountConfig(email));
        return text;
    }

    public string Backup(int number, string email) => Sw.ReadAccountCredentials(number.ToString(), email);
    public void SetBackup(int number, string email, string text) => Sw.Store.WriteAccountCredentials(number.ToString(), email, text);

    public JsonObject List() => Sw.ListAccounts(false, true)!;
    public Dictionary<long, JsonObject> Rows() => List()["accounts"]!.AsArray().ToDictionary(r => r!["number"].Int()!.Value, r => r!.AsObject());

    public string[] StashReasons() => [.. Sw.ListUnclaimedCredentials().Select(p => p.Value.Get("reason").Str()!).Order()];

    public int Grants => Home.Server.Requests.Count(r => r.Url == Oauth.TokenUrl);

    public List<string> Asked => [.. Home.Server.Requests.Where(r => r.Url == Oauth.UsageUrl)
        .Select(r => r.Header("Authorization")!["Bearer ".Length..])];

    /// <summary>A `cswap run` profile of a slot, with its own login.</summary>
    public string Profile(int number, string email, string text, string? identity = null)
    {
        var profile = Sw.SessionDir(number.ToString(), email);
        Home.Write(Paths.Join(profile, ".credentials.json"), text);
        Home.Write(Paths.Join(profile, ".claude.json"), Made.AccountConfig(identity ?? email));
        return profile;
    }

    /// <summary>A Claude process working in that profile.</summary>
    public void Window(string profile)
    {
        Home.World.Pids = new OneProcess(4242);
        Home.Write(Paths.Join(profile, "sessions", "4242.json"), PyJson.Dumps(new JsonObject
        {
            ["pid"] = 4242, ["sessionId"] = "s", ["cwd"] = Home.Cwd, ["startedAt"] = 1,
        }));
    }

    private sealed class OneProcess(long pid) : IPidProbe
    {
        public bool IsAlive(long id) => id == pid;
        public long? Created(long id) => null;
        public double? StartedAt(long id) => null;
        public bool IsClaude(long id) => true;
    }

    /// <summary>Every reading and lease becomes old, so that the next pass asks again.</summary>
    public void Age()
    {
        var path = Home.Store("cache", "usage.json");
        var data = PyJson.ParseObject(Home.Read(path))!;
        foreach (var (_, row) in data["accounts"]!.AsObject())
            foreach (var key in new[] { "fetchedAt", "nextPollAt", "claimUntil", "backoffUntil", "lastAttemptAt" })
                row![key] = null;
        Home.Write(path, PyJson.Dumps(data));
    }
}

public sealed class SwitcherUsageTests
{
    private const string A = UsageRig.A, B = UsageRig.B;

    private static UsageRig Two(Platform platform = Platform.Other)
    {
        var rig = new UsageRig(platform);
        rig.Seed(1, A);
        rig.Seed(2, B);
        return rig;
    }

    private static string Status(JsonObject row) => row["usageStatus"].Str()!;

    // ---- list and status ------------------------------------------------------------------------

    [SwitcherFact]
    public void ListJsonRows()
    {
        using var rig = Two();
        rig.MakeLive(A, rig.Backup(1, A));
        rig.Record(2, r =>
        {
            r["alias"] = "second";
            r["disabled"] = true;
        });
        var payload = rig.List();
        Assert.Equal((1L, 1L), (payload["schemaVersion"].Int()!.Value, payload["activeAccountNumber"].Int()!.Value));
        var first = payload["accounts"]![0]!.AsObject();
        var second = payload["accounts"]![1]!.AsObject();
        Assert.True(first["active"].Bool());
        Assert.Equal("ok", Status(first));
        Assert.Equal(12.0, first["usage"]!["fiveHour"]!["pct"].Num());
        Assert.Equal("2099-01-01T00:00:00Z", first["usage"]!["fiveHour"]!["resetsAt"].Str());
        Assert.True(first.ContainsKey("usageFetchedAt"));
        Assert.Equal("second", second["alias"].Str());
        Assert.True(second["disabled"].Bool());
        Assert.False(first.ContainsKey("disabled"));
        Assert.Equal(["at-1", "at-2"], rig.Asked.Order());
    }

    [SwitcherFact]
    public void EmptyRosterJsonAndNoPrompt()
    {
        using var rig = new UsageRig();
        Assert.Equal("{\"schemaVersion\": 1, \"activeAccountNumber\": null, \"accounts\": []}", PyJson.Dumps(rig.List()));
    }

    [SwitcherFact]
    public void SentinelsNeverFetch()
    {
        using var rig = Two();
        rig.Seed(3, "k@example.com", kind: "api_key");
        rig.Sw.Store.WriteAccountCredentials("3", "k@example.com", "sk-ant-api03-KEY");
        rig.Sw.Store.DeleteAccountCredentials("2", B);
        var rows = rig.Rows();
        Assert.Equal("api_key", Status(rows[3]));
        Assert.Equal("no_credentials", Status(rows[2]));
        Assert.Equal(["at-1"], rig.Asked);
    }

    [SwitcherFact]
    public void FailedFetchIsUnavailableWithItsError()
    {
        using var rig = Two();
        rig.Usage["at-1"] = FakeReply.Json(new JsonObject(), 429) with { Headers = new() { ["Retry-After"] = "120" } };
        var row = rig.Rows()[1];
        Assert.Equal(("unavailable", "http-429"), (Status(row), row["usageError"].Str()!));
        Assert.True(row.ContainsKey("usageRetryAt"));
    }

    [SwitcherFact]
    public void DuplicateCredentialsWarn()
    {
        using var rig = Two();
        rig.SetBackup(2, B, rig.Backup(1, A));
        var warnings = rig.List()["duplicateAccountWarnings"]!.AsArray();
        Assert.Equal("Account-1 and Account-2 hold the same credential.", Assert.Single(warnings).Str());
    }

    [SwitcherFact]
    public void HumanListPrintsAccountsAndUsage()
    {
        using var rig = Two();
        rig.Home.ClearOutput();
        Assert.Null(rig.Sw.ListAccounts(showTokenStatus: true));
        var output = rig.Home.Stdout;
        Assert.Contains("Accounts:", output);
        Assert.Contains("  1: a@example.com [personal]", output);
        Assert.Contains("      ├ 5h       12%   resets ", output);
        Assert.Contains("• stored backup: oauth: fresh, refresh token yes, expires ", output);
    }

    [SwitcherFact]
    public void StatusShapes()
    {
        using var rig = Two();
        Assert.Equal("{\"schemaVersion\": 1, \"active\": null}", PyJson.Dumps(rig.Sw.Status(true)));
        rig.MakeLive("zed@example.com");
        Assert.Equal("{\"email\": \"zed@example.com\", \"managed\": false}", PyJson.Dumps(rig.Sw.Status(true)!["active"]));
        rig.MakeLive(A, rig.Backup(1, A));
        var payload = rig.Sw.Status(true)!;
        var active = payload["active"]!.AsObject();
        Assert.Equal(2, payload["totalManagedAccounts"].Int());
        Assert.Equal((1L, true, "ok"), (active["number"].Int()!.Value, active["managed"].Bool()!.Value, Status(active)));
        Assert.False(active.ContainsKey("active"));
    }

    [SwitcherFact]
    public void SnapshotAndStamps()
    {
        using var rig = Two();
        rig.MakeLive(A, rig.Backup(1, A));
        var snapshot = rig.Sw.AccountsSnapshot();
        Assert.Equal("1", snapshot.ActiveNumber);
        Assert.Equal(["1", "2"], snapshot.Accounts.Select(a => a.Number));
        Assert.True(snapshot.Accounts[0].IsActive);
        Assert.True(snapshot.Accounts[1].Switchable);
        Assert.Equal("oauth", snapshot.Accounts[0].Kind);
        var stamps = rig.Sw.UsageFetchStamps();
        Assert.Equal(["1", "2"], stamps.Select(p => p.Key));
        Assert.NotNull(stamps["1"]);
    }

    // ---- session profiles -----------------------------------------------------------------------

    [SwitcherFact]
    public void LiveSessionIsReadOnlyAndA401IsRemembered()
    {
        using var rig = Two();
        rig.Window(rig.Profile(2, B, UsageRig.Creds("2-live")));
        rig.Usage["at-2-live"] = FakeReply.Json(new JsonObject(), 401);
        Assert.Equal("token_expired", Status(rig.Rows()[2]));
        Assert.Contains("at-2-live", rig.Asked); // the profile's own login, never refreshed
        Assert.Equal(0, rig.Grants);
        rig.Age();
        rig.Home.Server.Requests.Clear();
        rig.List();
        Assert.DoesNotContain("at-2-live", rig.Asked); // not asked again until the credential changes
    }

    [SwitcherFact]
    public void IdleProfileWithANewerLoginIsAdoptedIntoTheBackup()
    {
        using var rig = Two();
        rig.Profile(2, B, UsageRig.Creds("2-new", UsageRig.Far + 9000));
        rig.List();
        Assert.Contains("rt-2-new", rig.Backup(2, B));
    }

    [SwitcherFact]
    public void DriftedProfileIsIgnored()
    {
        using var rig = Two();
        rig.Window(rig.Profile(2, B, UsageRig.Creds("2-live"), identity: "other@example.com"));
        rig.List();
        Assert.Contains("at-2", rig.Asked);
        Assert.DoesNotContain("at-2-live", rig.Asked);
    }

    // ---- dead tokens ----------------------------------------------------------------------------

    [SwitcherFact]
    public void PermanentRejectionStrikesAndQuarantinesUntilTheSlotIsRewritten()
    {
        using var rig = Two();
        rig.SetBackup(2, B, UsageRig.Creds("2", 1000));
        rig.Grant = () => UsageRig.Refused("invalid_grant");
        Assert.Equal("relogin_required", Status(rig.Rows()[2]));
        Assert.True(rig.Sw.SlotTokenDead("2"));
        Assert.False(rig.Sw.SlotTokenDead("1"));
        rig.Age();
        rig.Home.Server.Requests.Clear();
        rig.List();
        Assert.Equal(["at-1"], rig.Asked); // quarantined: no fetching
        Assert.Equal(0, rig.Grants);
        rig.SetBackup(2, B, UsageRig.Creds("2-relogin")); // a re-login lands
        Assert.Equal("ok", Status(rig.Rows()[2]));
        Assert.False(rig.Sw.SlotTokenDead("2"));
    }

    // ---- the active login -------------------------------------------------------------------------

    private static string ExpiredLive(UsageRig rig)
    {
        var text = UsageRig.Creds("1", UsageRig.NowMs - 60_000);
        rig.SetBackup(1, A, text);
        rig.MakeLive(A, text);
        return text;
    }

    [SwitcherFact]
    public void ExpiredActiveTokenIsRefreshedAndReachesBothStores()
    {
        using var rig = Two();
        ExpiredLive(rig);
        rig.Grant = () => UsageRig.Granted("1-fresh");
        Assert.Equal("ok", Status(rig.Rows()[1]));
        Assert.Equal(1, rig.Grants);
        Assert.Contains("rt-1-fresh", rig.LiveText);
        Assert.Contains("rt-1-fresh", rig.Backup(1, A));
        Assert.Contains("at-1-fresh", rig.Asked);
    }

    [SwitcherFact]
    public void ADegradedReadNeverSpendsTheGrant()
    {
        using var rig = Two(Platform.MacOS);
        var text = UsageRig.Creds("1", UsageRig.NowMs - 60_000);
        rig.SetBackup(1, A, text);
        // Claude Code's own Keychain item cannot be read, so the live login comes from the file: degraded.
        rig.Home.Write(rig.LiveFile, text);
        rig.Home.Write(".claude.json", Made.AccountConfig(A));
        rig.Home.Keychain.Fail = (operation, service, _) =>
        {
            if (operation == "get" && service == "Claude Code-credentials") throw new KeychainError("locked");
        };
        rig.Grant = () => UsageRig.Granted("1-fresh");
        Assert.Equal("token_expired", Status(rig.Rows()[1]));
        Assert.Equal(0, rig.Grants);
    }

    [SwitcherFact]
    public void UnmirroredStoreConsumesNothing()
    {
        using var rig = Two();
        ExpiredLive(rig);
        rig.Home.World.Env["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = "";
        var row = rig.Rows()[1];
        Assert.Equal("store-unmirrored", row["usageError"].Str());
        Assert.Equal(0, rig.Grants);
    }

    [SwitcherFact]
    public void UnattributableLiveBytesAreNotPosted()
    {
        using var rig = Two();
        ExpiredLive(rig);
        rig.MakeLive(A, UsageRig.Creds("someone-else", UsageRig.NowMs - 60_000));
        // the collector had read something else: another actor is at work
        var result = rig.Sw.RefreshActive("1", A, "", UsageRig.Creds("older", 1));
        Assert.Equal((null, "token expired"), (result.Used, result.Sentinel!));
        Assert.Equal(0, rig.Grants);
    }

    [SwitcherFact]
    public void ALiveClaudeThatAlreadyRotatedIsAdoptedWithoutAPost()
    {
        using var rig = Two();
        var old = ExpiredLive(rig);
        var now = UsageRig.Creds("1-fresh", UsageRig.NowMs + UsageRig.Hour);
        rig.MakeLive(A, now);
        var result = rig.Sw.RefreshActive("1", A, "", old);
        Assert.Equal(now, result.Used);
        Assert.Null(result.Sentinel);
        Assert.Equal(0, rig.Grants);
    }

    [SwitcherFact]
    public void InvalidGrantStrikesThePostedGeneration()
    {
        using var rig = Two();
        var text = ExpiredLive(rig);
        rig.Grant = () => UsageRig.Refused("invalid_grant");
        Assert.Equal("relogin_required", Status(rig.Rows()[1]));
        var entry = rig.Sw.UsageStore.Entries(new Dictionary<string, Identity> { ["1"] = new(A, "") })["1"];
        Assert.Equal(Oauth.CredentialFingerprint(text), entry.StruckFingerprint);
    }

    // ---- the consume gate -------------------------------------------------------------------------

    [SwitcherFact]
    public void SuccessPersistsAndMarksTheLineageOurs()
    {
        using var rig = Two();
        var old = rig.Backup(1, A);
        rig.Grant = () => UsageRig.Granted("1-new");
        var outcome = rig.Sw.ConsumeBackupGrant("1", A, old);
        Assert.Null(outcome.Error);
        Assert.Contains("rt-1-new", rig.Backup(1, A));
        Assert.Equal(Oauth.CredentialFingerprint(old), outcome.ConsumedFp);
    }

    [SwitcherFact]
    public void TheWorldAlreadyMovedPostsNothing()
    {
        using var rig = Two();
        var outcome = rig.Sw.ConsumeBackupGrant("1", A, UsageRig.Creds("1-old"));
        Assert.Equal(0, rig.Grants);
        Assert.Equal(rig.Backup(1, A), outcome.Credentials);
    }

    [SwitcherFact]
    public void FailuresComeBackAsOutcomes()
    {
        using var rig = Two();
        var old = rig.Backup(1, A);
        rig.Grant = () => UsageRig.Refused("invalid_grant");
        Assert.Equal("invalid_grant", rig.Sw.ConsumeBackupGrant("1", A, old).Error);
        Assert.Equal("transient", rig.Sw.ConsumeBackupGrant("9", "z@example.com", old).Error); // slot gone: nothing spent
        using var gate = new FileLock(Paths.Join(rig.Sw.CredentialsDir, ".consume-1.lock"));
        Assert.True(gate.Acquire());
        Assert.Equal("consume-busy", rig.Sw.ConsumeBackupGrant("1", A, old).Error);
        Assert.Equal(1, rig.Grants);
    }

    [SwitcherFact]
    public void CasConflictStashesOursAndAdoptsTheNewerLineage()
    {
        using var rig = Two();
        var old = rig.Backup(1, A);
        rig.Grant = () =>
        {
            rig.SetBackup(1, A, UsageRig.Creds("1-other-lineage"));
            return UsageRig.Granted("1-ours");
        };
        var outcome = rig.Sw.ConsumeBackupGrant("1", A, old);
        Assert.Contains("rt-1-other-lineage", outcome.Credentials);
        Assert.Null(outcome.Error);
        Assert.True(outcome.Stashed);
        Assert.Equal(["consume-gate-cas-conflict"], rig.StashReasons());
    }

    [SwitcherFact]
    public void SlotRemovedMidPostStashesInsteadOfResurrecting()
    {
        using var rig = Two();
        var old = rig.Backup(1, A);
        rig.Grant = () =>
        {
            rig.Sw.Store.DeleteAccountCredentials("1", A);
            return UsageRig.Granted("1-ours");
        };
        var outcome = rig.Sw.ConsumeBackupGrant("1", A, old);
        Assert.Equal("", rig.Backup(1, A));
        Assert.Equal(["consume-gate-slot-removed"], rig.StashReasons());
        Assert.NotNull(outcome.Credentials);
        Assert.True(outcome.Stashed);
    }

    /// <summary>Makes the backup of slot 1 impossible to replace from the moment the grant is answered.</summary>
    private static void BlockBackup(UsageRig rig) => rig.Grant = () =>
    {
        var path = Directory.GetFiles(rig.Sw.CredentialsDir, ".creds-1-*").Single(p => !p.EndsWith(".prev"));
        rig.Home.World.Local<List<IDisposable>>().Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
        return UsageRig.Granted("1-new");
    };

    private static void Release(UsageRig rig)
    {
        var held = rig.Home.World.Local<List<IDisposable>>();
        held.ForEach(h => h.Dispose());
        held.Clear();
    }

    [SwitcherFact]
    public void PersistFailureStashesAndIsDemotedToTransient()
    {
        if (!OperatingSystem.IsWindows()) return; // an open file refuses being replaced only there
        using var rig = Two();
        var old = rig.Backup(1, A);
        BlockBackup(rig);
        var outcome = rig.Sw.ConsumeBackupGrant("1", A, old);
        Release(rig);
        Assert.Equal("transient", outcome.Error);
        Assert.True(outcome.Stashed);
        Assert.Contains("rt-1-new", outcome.Credentials);
        Assert.Equal(["consume-gate-persist-failed"], rig.StashReasons());
    }

    [SwitcherFact]
    public void AStashedSuccessorIsAdoptedOnTheNextPass()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var rig = Two();
        var old = rig.Backup(1, A);
        BlockBackup(rig);
        rig.Sw.ConsumeBackupGrant("1", A, old);
        Release(rig);
        rig.Grant = null;
        var outcome = rig.Sw.ConsumeBackupGrant("1", A, old);
        Assert.Null(outcome.Error);
        Assert.Contains("rt-1-new", outcome.Credentials);
        Assert.Contains("rt-1-new", rig.Backup(1, A));
        Assert.Equal(1, rig.Grants); // the spent grant is never posted again; the stashed successor is the result
        Assert.Empty(rig.StashReasons());
    }

    [SwitcherFact]
    public void UnreadableStashDefers()
    {
        using var rig = Two();
        var old = rig.Backup(1, A);
        rig.Home.Write(Paths.Join(rig.Sw.CredentialsDir, ".unclaimed-manifest.json"), "{broken");
        rig.Home.Write(Paths.Join(rig.Sw.CredentialsDir, ".unclaimed-x.enc"), "junk");
        Assert.Equal("stash-unreadable", rig.Sw.ConsumeBackupGrant("1", A, old).Error);
        Assert.Equal(0, rig.Grants);
    }

    [SwitcherFact]
    public void BackfillFillsOnlyAnEmptyUuidOfTheExpectedIdentity()
    {
        using var rig = Two();
        rig.Seed(3, "c@example.com", uuid: "");
        Assert.False(rig.Sw.BackfillAccountUuid("3", "u-3", "other@example.com"));
        Assert.True(rig.Sw.BackfillAccountUuid("3", "u-3", "c@example.com", ""));
        Assert.False(rig.Sw.BackfillAccountUuid("3", "u-changed"));
        Assert.Equal("u-3", rig.Sw.GetSequenceData()!["accounts"]!["3"]!["uuid"].Str());
    }

    // ---- follow_logins --------------------------------------------------------------------------

    private static string Login(string tag, long expires) => PyJson.Dumps(new JsonObject
    {
        ["claudeAiOauth"] = new JsonObject { ["accessToken"] = "at-" + tag, ["refreshToken"] = "rt-" + tag, ["expiresAt"] = expires },
    });

    private static string Refresh(string path) => PyJson.Parse(File.ReadAllText(path))!["claudeAiOauth"]!["refreshToken"].Str()!;

    /// <summary>Account 1 live by default and in a profile with a login a minute newer.</summary>
    private static string Followed(UsageRig rig, long expires)
    {
        rig.SetBackup(1, A, UsageRig.Creds("b", expires - 1000));
        rig.MakeLive(A, Login("d", expires));
        var profile = rig.Profile(1, A, Login("p", expires + 60_000));
        return Paths.Join(profile, ".credentials.json");
    }

    [SwitcherFact]
    public void AloneWithoutALiveWindowAndOnMacos()
    {
        using var rig = Two();
        Followed(rig, UsageRig.NowMs + 5 * UsageRig.Hour);
        Assert.Equal("{\"status\": \"alone\"}", PyJson.Dumps(rig.Sw.FollowLogins()));
        rig.Sw.Platform = Platform.MacOS;
        Assert.False(rig.Sw.FollowsLogins());
        Assert.Equal("{\"status\": \"alone\"}", PyJson.Dumps(rig.Sw.FollowLogins()));
    }

    [SwitcherFact]
    public void TheNewestLoginWinsInBothCopiesAndTheBackup()
    {
        using var rig = Two();
        Followed(rig, UsageRig.NowMs + 5 * UsageRig.Hour);
        rig.Window(rig.Sw.SessionDir("1", A));
        Assert.Equal("{\"status\": \"synced\"}", PyJson.Dumps(rig.Sw.FollowLogins()));
        Assert.Equal("rt-p", Refresh(rig.LiveFile));
        Assert.Contains("rt-p", rig.Backup(1, A));
    }

    [SwitcherFact]
    public void ExpiringLoginIsRefreshedOnceForBothWindows()
    {
        using var rig = Two();
        var mine = Followed(rig, UsageRig.NowMs + 10 * 60_000);
        rig.Window(rig.Sw.SessionDir("1", A));
        rig.Grant = () => UsageRig.Granted("f", 8 * 3600);
        Assert.Equal("{\"status\": \"refreshed\"}", PyJson.Dumps(rig.Sw.FollowLogins()));
        Assert.Equal(1, rig.Grants);
        Assert.Equal(("rt-f", "rt-f"), (Refresh(rig.LiveFile), Refresh(mine)));
        Assert.Contains("rt-f", rig.Backup(1, A));
        Assert.False(Session.IsSessionStale(rig.Sw.SessionDir("1", A)));
    }

    [SwitchingFact]
    public void ASwitchDuringTheGrantLeavesTheNewDefaultLoginAlone()
    {
        using var rig = Two();
        Followed(rig, UsageRig.NowMs + 10 * 60_000);
        rig.Window(rig.Sw.SessionDir("1", A));
        rig.Grant = () =>
        {
            rig.Sw.SwitchTo("2", jsonOutput: true);
            return UsageRig.Granted("f", 8 * 3600);
        };
        Assert.Equal("{\"status\": \"alone\"}", PyJson.Dumps(rig.Sw.FollowLogins()));
        Assert.Equal(2, rig.Sw.GetSequenceData()!["activeAccountNumber"].Int());
        Assert.NotEqual("rt-f", Refresh(rig.LiveFile));
    }

    [SwitcherFact]
    public void AFailedRefreshIsReported()
    {
        using var rig = Two();
        Followed(rig, UsageRig.NowMs + 10 * 60_000);
        rig.Window(rig.Sw.SessionDir("1", A));
        rig.Grant = () => UsageRig.Refused("invalid_grant");
        Assert.Equal("{\"status\": \"refresh-failed\", \"error\": \"invalid_grant\"}", PyJson.Dumps(rig.Sw.FollowLogins()));
    }
}
