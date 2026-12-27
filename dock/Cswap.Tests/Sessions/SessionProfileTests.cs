// tests/test_session_profile.py: names, markers, credential reads, Remote Control restore, bootstrap and sharing.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class SessionProfileTests
{
    private static readonly (string Email, string Org) Alice = FakeSessionSwitcher.Alice;
    private static readonly (string Email, string Org) Bob = FakeSessionSwitcher.Bob;

    private static void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private static JsonObject Json(string path) => PyJson.ParseObject(File.ReadAllText(path))!;

    [Fact]
    public void SlugAndProfilePath()
    {
        using var home = new TestHome();
        Assert.Equal("Alice_tag_Example.com", Session.SlugifyEmail("Alice+tag@Example.com"));
        Assert.Equal("jos__x.com", Session.SlugifyEmail("jos\u00e9@x.com"));
        Assert.Equal("jos__x.com", Session.SlugifyEmail("jose\u0301@x.com"));
        Assert.Equal("a__b", Session.SlugifyEmail("a\U0001F600 b"));
        Assert.Equal(Paths.Join("/b", "sessions", "2-a_x.io"), Session.SessionDirFor("/b", "2", "a@x.io"));
    }

    [Fact]
    public void KeychainServiceNameHashesTheExactNfcString()
    {
        var expected = "Claude Code-credentials-" + Convert.ToHexString(SHA256.HashData("/tmp/p/"u8.ToArray())).ToLowerInvariant()[..8];
        Assert.Equal(expected, Session.KeychainServiceName("/tmp/p/")); // the trailing slash is kept
        Assert.NotEqual(expected, Session.KeychainServiceName("/tmp/p"));
        Assert.Equal(Session.KeychainServiceName("/t/\u00e9"), Session.KeychainServiceName("/t/e\u0301"));
    }

    [Fact]
    public void StaleMarkerSitsBesideTheProfileAndTheLegacyChildStillCounts()
    {
        using var home = new TestHome();
        var profile = home.In("sessions", "1-a");
        Directory.CreateDirectory(profile);
        Assert.False(Session.IsSessionStale(profile));
        Assert.True(Session.MarkSessionStale(profile));
        Assert.Equal(home.In("sessions", ".1-a.cswap-stale-credentials"), Session.StaleMarkerFor(profile));
        Assert.True(Session.IsSessionStale(profile));
        Assert.False(File.Exists(Path.Combine(profile, ".cswap-stale-credentials")));
        Assert.True(Session.ClearSessionStale(profile));
        File.WriteAllText(Path.Combine(profile, ".cswap-stale-credentials"), "");
        Assert.True(Session.IsSessionStale(profile));
        Assert.True(Session.ClearSessionStale(profile));
        Assert.False(Session.IsSessionStale(profile));
    }

    [Fact]
    public void IdentityAndDrift()
    {
        using var home = new TestHome();
        var profile = home.In("p");
        Assert.Null(Session.ReadSessionIdentity(profile));
        Directory.CreateDirectory(profile);
        var config = Path.Combine(profile, ".claude.json");
        File.WriteAllBytes(config, [0xff, 0xfe]);
        Assert.Null(Session.ReadSessionIdentity(profile));
        Assert.False(Session.SessionIdentityDrifted(profile, Alice.Email, Alice.Org));
        foreach (var odd in new[] { "[1]", "{\"oauthAccount\": []}", "{\"oauthAccount\": {\"emailAddress\": 5}}" })
        {
            File.WriteAllText(config, odd);
            Assert.Null(Session.ReadSessionIdentity(profile));
        }
        File.WriteAllText(config, FakeSessionSwitcher.Config(Alice));
        Assert.Equal(Alice, Session.ReadSessionIdentity(profile));
        Assert.False(Session.SessionIdentityDrifted(profile, Alice.Email, "")); // an empty org is lenient
        Assert.True(Session.SessionIdentityDrifted(profile, Bob.Email, "org-b"));
        Assert.True(Session.SessionIdentityDrifted(profile, Alice.Email, "org-z"));
    }

    // ---- credential reads (macOS Keychain aware) ------------------------------------------------------

    private static TestHome Mac()
    {
        var home = new TestHome(Platform.MacOS);
        home.World.Env["USER"] = "tester";
        return home;
    }

    [Fact]
    public void KeychainItemShadowsThePlaintextFileAndAbsenceFallsBack()
    {
        using var home = Mac();
        var profile = home.In("p");
        Put(Path.Combine(profile, ".credentials.json"), "from-file");
        Assert.Equal("from-file", Session.ReadConfigDirCredentials(profile));
        home.Keychain.Data[(Session.KeychainServiceName(profile), "tester")] = "from-keychain";
        Assert.Equal("from-keychain", Session.ReadConfigDirCredentials(profile));
        Assert.Equal("from-keychain", Session.ReadSessionCredentials(profile));
        Assert.Equal("from-file", Session.ReadConfigDirCredentials(profile, keychainService: "Claude Code-credentials"));
        Assert.Null(Session.ReadConfigDirCredentials(home.In("gone")));
    }

    [Fact]
    public void StrictKeychainRetriesOnceThenThrowsButLenientFallsBack()
    {
        using var home = Mac();
        var calls = 0;
        home.Keychain.Fail = (_, _, _) =>
        {
            calls++;
            throw new KeychainError("locked");
        };
        var profile = home.In("p");
        var file = Path.Combine(profile, ".credentials.json");
        Put(file, "stale-seed");
        Assert.Throws<CredentialReadError>(() => Session.ReadConfigDirCredentials(profile, strictKeychain: true));
        Assert.Equal(2, calls);
        Assert.Equal("stale-seed", Session.ReadConfigDirCredentials(profile));
        Assert.True(Session.MayHaveCredentialMaterial(profile));
        File.Delete(file);
        Assert.True(Session.MayHaveCredentialMaterial(profile)); // unreadable leans present
    }

    [Fact]
    public void NoMaterialOnlyWhenEverythingIsPositivelyEmpty()
    {
        using var home = Mac();
        var profile = home.In("p");
        Directory.CreateDirectory(profile);
        Assert.False(Session.MayHaveCredentialMaterial(profile));
        File.WriteAllText(Path.Combine(profile, ".credentials.json"), "  ");
        Assert.False(Session.MayHaveCredentialMaterial(profile));
    }

    [Fact]
    public void DeleteMacosKeychainEntry()
    {
        using var home = Mac();
        var profile = home.In("p");
        home.Keychain.Data[(Session.KeychainServiceName(profile), "tester")] = "x";
        Session.DeleteMacosKeychainEntry(profile);
        Assert.Empty(home.Keychain.Data);
        home.World.Platform = Platform.Windows;
        home.Keychain.Data[("k", "a")] = "x";
        Session.DeleteMacosKeychainEntry(profile); // no-op off macOS
        Assert.NotEmpty(home.Keychain.Data);
    }

    // ---- restore Remote Control -----------------------------------------------------------------------

    private const string Bridge = "{\"type\": \"bridge-session\", \"id\": \"x\"}";

    private static string Transcript(string root, string cwd, string[] lines, string name = "s.jsonl", double age = 0)
    {
        var path = Path.Combine(root, "projects", Session.ProjectDirName(cwd), name);
        Put(path, string.Join("\n", lines) + "\n");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(-age));
        return path;
    }

    [Fact]
    public void ProjectDirNameReplacesEveryNonAlphanumeric()
    {
        using var home = new TestHome();
        var folder = home.In("a b.c_d");
        var name = Session.ProjectDirName(folder);
        Assert.EndsWith("a-b-c-d", name);
        Assert.All(name, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-'));
        Assert.Equal(folder.Length, name.Length);
        Assert.Equal(name, Session.ProjectDirName(folder + Path.DirectorySeparatorChar));
        Assert.Equal(name, Session.ProjectDirName(Path.Combine(folder, "x", "..")));
    }

    [Fact]
    public void RemoteControlIsRestoredFromTheNewestTranscriptOfThisFolder()
    {
        using var home = new TestHome();
        var (cwd, root) = (home.In("proj"), home.In("profile"));
        Transcript(root, cwd, ["not json", Bridge], age: 60);
        Assert.True(Session.LastSessionUsedRemoteControl(root, cwd));
        Assert.True(Session.LastSessionUsedRemoteControl(root, home.In("elsewhere"))); // the newest anywhere
        Transcript(root, cwd, ["{\"type\": \"user\"}"], name: "newer.jsonl");
        Assert.False(Session.LastSessionUsedRemoteControl(root, cwd));
        Assert.False(Session.LastSessionUsedRemoteControl(home.In("nothing"), cwd));
    }

    [Fact]
    public void RemoteControlFlagRules()
    {
        using var home = new TestHome();
        var root = home.In("profile");
        Transcript(root, home.Cwd, [Bridge]);
        Assert.Equal(["--resume", "1", "--remote-control"], Session.WithRestoredRc(["--resume", "1"], root, true));
        Assert.Equal(["--resume", "1"], Session.WithRestoredRc(["--resume", "1"], root, false));
        foreach (var present in new[] { "--remote-control", "--rc", "--rc=x", "--remote-control=y" })
            Assert.Equal([present], Session.WithRestoredRc([present], root, true));
        Put(Path.Combine(root, "settings.json"), "{\"remoteControlAtStartup\": true}");
        Assert.Empty(Session.WithRestoredRc([], root, true)); // claude starts it itself
        Put(Path.Combine(root, "settings.json"), "{broken");
        Assert.Equal(["--remote-control"], Session.WithRestoredRc([], root, true));
    }

    [Fact]
    public void OnlyTheHeadAndTailOfAHugeTranscriptAreRead()
    {
        using var home = new TestHome();
        var (cwd, root) = (home.In("proj"), home.In("profile"));
        var path = Transcript(root, cwd, []);
        var window = Session.ScanWindow;
        void Fill(int before, int after)
        {
            using var file = File.Create(path);
            file.Write(Enumerable.Repeat((byte)'x', before).ToArray());
            file.Write(Encoding.UTF8.GetBytes("\n" + Bridge + "\n"));
            file.Write(Enumerable.Repeat((byte)'y', after).ToArray());
        }
        Fill(3 * window, 10);
        Assert.True(Session.LastSessionUsedRemoteControl(root, cwd)); // inside the tail
        Fill(window, 3 * window);
        Assert.False(Session.LastSessionUsedRemoteControl(root, cwd)); // beyond the head window
    }

    // ---- bootstrap ---------------------------------------------------------------------------------

    private static SessionManager Manager(FakeSessionSwitcher sw) => new(sw);

    [Fact]
    public void FirstRunSeedsTheBackupByteForByte()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var (profile, num, email) = Manager(sw).SetupSession("1", share: true);
        Assert.Equal(("1", Alice.Email), (num, email));
        Assert.Equal(sw.Profile(1), profile);
        Assert.Equal(Encoding.UTF8.GetBytes(sw.Backups[("1", Alice.Email)]), File.ReadAllBytes(Path.Combine(profile, ".credentials.json")));
        var config = Json(Path.Combine(profile, ".claude.json"));
        Assert.Equal(Alice.Email, config["oauthAccount"]!["emailAddress"].Str());
        Assert.True(config["hasCompletedOnboarding"].Bool());
        Assert.Equal("dark", config["theme"].Str());
        Assert.Equal([("1", Alice.Email)], sw.ConsumeCalls);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(FsUtil.Private, File.GetUnixFileMode(Path.Combine(profile, ".credentials.json")));
            Assert.Equal(FsUtil.PrivateDir, File.GetUnixFileMode(profile));
        }
    }

    [Fact]
    public void ReseedKeepsTheProfilesOwnConfigKeys()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var profile = Manager(sw).SetupSession("1", share: false).Profile;
        var path = Path.Combine(profile, ".claude.json");
        var config = Json(path);
        config["theme"] = "light";
        config["projects"] = new JsonObject { ["/w"] = new JsonObject { ["hasTrustDialogAccepted"] = true } };
        File.WriteAllText(path, PyJson.Dumps(config));
        File.Delete(Path.Combine(profile, ".credentials.json")); // e.g. sealed
        Manager(sw).SetupSession("1", share: false);
        var again = Json(path);
        Assert.Equal("light", again["theme"].Str());
        Assert.True(again["projects"]!["/w"]!["hasTrustDialogAccepted"].Bool());
        Assert.True(File.Exists(Path.Combine(profile, ".credentials.json")));
    }

    [Fact]
    public void AValidProfileIsReusedWithoutLockRefreshOrWrites()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var profile = Manager(sw).SetupSession("1", share: false).Profile;
        var credentials = Path.Combine(profile, ".credentials.json");
        var before = File.GetLastWriteTimeUtc(credentials);
        sw.ConsumeCalls.Clear();
        using var held = new FileLock(sw.LockFile).Enter(); // the hot path takes no lock
        Manager(sw).SetupSession("1", share: false);
        Assert.Empty(sw.ConsumeCalls);
        Assert.Equal(before, File.GetLastWriteTimeUtc(credentials));
    }

    [Fact]
    public void ApiKeyAndUnknownAccountsAreRefused()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        sw.Accounts["2"]["kind"] = "api_key";
        Assert.Contains("API-key", Assert.Throws<SessionError>(() => Manager(sw).SetupSession("2", share: true)).Message);
        Assert.Throws<AccountNotFoundError>(() => Manager(sw).SetupSession("9", share: true));
    }

    [Fact]
    public void StaleProfileIsReseededOnlyWhileQuiescent()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var profile = Manager(sw).SetupSession("1", share: false).Profile;
        var credentials = Path.Combine(profile, ".credentials.json");
        sw.Backups[("1", Alice.Email)] = FakeSessionSwitcher.Creds("a-new");
        Session.MarkSessionStale(profile);
        var record = SessionRig.Occupy(profile); // a claude is live in it
        Manager(sw).SetupSession("1", share: false);
        Assert.True(Session.IsSessionStale(profile));
        Assert.DoesNotContain("a-new", File.ReadAllText(credentials));
        File.Delete(record);
        Manager(sw).SetupSession("1", share: false);
        Assert.False(Session.IsSessionStale(profile));
        Assert.Contains("a-new", File.ReadAllText(credentials));
    }

    [Fact]
    public void ALiveProfileIsNeverReseededOrDeleted()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var profile = Manager(sw).SetupSession("1", share: false).Profile;
        var credentials = Path.Combine(profile, ".credentials.json");
        File.Delete(credentials); // the probe now says invalid
        SessionRig.Occupy(profile);
        var error = Assert.Throws<SessionError>(() => Manager(sw).SetupSession("1", share: false));
        Assert.Contains("running Claude Code session", error.Message);
        Assert.True(Directory.Exists(profile));
        Assert.False(File.Exists(credentials));
    }

    [Fact]
    public void FailedValidationCleansUpOnlyTheProfile()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        home.Processes.Answer = _ => new ProcessOutcome(1, "{\"loggedIn\": false}", "");
        var error = Assert.Throws<SessionError>(() => Manager(sw).SetupSession("1", share: false));
        Assert.Contains("failed validation", error.Message);
        Assert.Contains("cswap add --slot 1", error.Message);
        Assert.False(Directory.Exists(sw.Profile(1)));
        Assert.False(Session.IsSessionStale(sw.Profile(1)));

        var talk = Path.Combine(sw.Profile(1), "projects", "p", "talk.jsonl");
        Put(talk, "{}\n");
        Assert.Throws<SessionError>(() => Manager(sw).SetupSession("1", share: false));
        Assert.True(File.Exists(talk)); // it exists nowhere else
        Assert.False(File.Exists(Path.Combine(sw.Profile(1), ".credentials.json")));
    }

    /// <summary>A half-finished update of Claude Code fails every command: that says nothing about the login.</summary>
    [Fact]
    public void AProbeThatFailsWithoutAnAnswerIsNotASignedOutLogin()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        home.Processes.Answer = _ => new ProcessOutcome(1, "", "Cannot find module");
        var profile = Manager(sw).SetupSession("1", share: false).Profile;
        Assert.True(File.Exists(Path.Combine(profile, ".credentials.json")));
        Assert.Equal("unknown", SessionManager.SessionValidity(profile, Alice.Email, Alice.Org));
    }

    [Fact]
    public void SharingHistoryLosesNeitherSide()
    {
        using var home = new TestHome();
        string Mine(string name) => home.In("profile", "projects", name);
        string Shared(string name) => home.In("shared", "projects", name);
        Put(Mine("p/MEMORY.md"), "of the profile");
        Put(Shared("p/MEMORY.md"), "of the person");
        Put(Mine("p/more.jsonl"), "1\n2\n");
        Put(Shared("p/more.jsonl"), "1\n");
        Put(Mine("p/less.jsonl"), "1\n");
        Put(Shared("p/less.jsonl"), "1\n2\n");
        Put(Mine("p/same.md"), "x");
        Put(Shared("p/same.md"), "x");
        Put(Mine("p/new.md"), "n");
        for (var i = 0; i < 2; i++) SessionManager.MergeHistory(home.In("profile", "projects"), home.In("shared", "projects"));
        Assert.Equal("of the person", File.ReadAllText(Shared("p/MEMORY.md")));
        Assert.Equal("of the profile", File.ReadAllText(Shared("p/MEMORY.other.md")));
        Assert.Equal("1\n2\n", File.ReadAllText(Shared("p/more.jsonl")));
        Assert.Equal("1\n2\n", File.ReadAllText(Shared("p/less.jsonl")));
        Assert.Equal("n", File.ReadAllText(Shared("p/new.md")));
        Assert.Equal(["MEMORY.md", "MEMORY.other.md", "less.jsonl", "more.jsonl", "new.md", "same.md"],
            Directory.GetFiles(home.In("shared", "projects", "p")).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ProbeVerdicts()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var profile = Manager(sw).SetupSession("1", share: false).Profile;

        string Status(string field = "", JsonNode? value = null)
        {
            var body = new JsonObject { ["loggedIn"] = true, ["authMethod"] = "claude.ai", ["email"] = Alice.Email, ["orgId"] = "org-a" };
            if (field.Length > 0) body[field] = value;
            home.Processes.Answer = _ => new ProcessOutcome(0, PyJson.Dumps(body), "");
            return SessionManager.SessionValidity(profile, Alice.Email, Alice.Org);
        }

        Assert.Equal("valid", Status());
        Assert.Equal("invalid", Status("email", "x@example.com"));
        Assert.Equal("invalid", Status("orgId", "org-z"));
        Assert.Equal("valid", Status("orgId")); // lenient when either side has no org
        Assert.Equal("invalid", Status("authMethod", "api_key"));
        Assert.Equal("invalid", Status("loggedIn", "true"));

        (string, string) Raising(Exception thrown)
        {
            home.Processes.Answer = _ => throw thrown;
            return (SessionManager.SessionValidity(profile, Alice.Email, Alice.Org), SessionManager.SessionVerdict(profile, Alice.Email, Alice.Org));
        }

        Assert.Equal(("unknown", "valid"), Raising(new ProcessTimeout("claude", 10))); // material present, no drift
        File.Delete(Path.Combine(profile, ".credentials.json"));
        Assert.Equal(("unknown", "unknown"), Raising(new ProcessTimeout("claude", 10)));
        Assert.Equal(("unreachable", "unreachable"), Raising(new FileNotFoundException()));
        home.Processes.Answer = _ => new ProcessOutcome(0, "[1]", "");
        Assert.Equal("unknown", SessionManager.SessionValidity(profile, Alice.Email, Alice.Org));
        Assert.Equal("invalid", SessionManager.SessionValidity(Path.Combine(profile, "nope"), Alice.Email, Alice.Org));
    }

    [Fact]
    public void ProbeDropsAuthOverridesAndPointsAtTheProfile()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        ProcessSpec? seen = null;
        home.Processes.Answer = spec =>
        {
            seen = spec;
            return new ProcessOutcome(1, "", "");
        };
        home.World.Env["ANTHROPIC_API_KEY"] = "synthetic";
        home.Processes.Found["claude"] = @"C:\bin\claude.cmd";
        Directory.CreateDirectory(home.In("p"));
        SessionManager.SessionValidity(home.In("p"), Alice.Email, Alice.Org);
        Assert.Equal(@"C:\bin\claude.cmd", seen!.FileName);
        Assert.Equal(["auth", "status", "--json"], seen.Args);
        Assert.Equal(10, seen.TimeoutS);
        Assert.Equal("", seen.Input);
        Assert.False(seen.Env!.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.Equal(home.In("p"), seen.Env["CLAUDE_CONFIG_DIR"]);
    }

    [Fact]
    public void RefreshBeforeSeeding()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        sw.ConsumeResult = new RefreshOutcome(null, "transient");
        Manager(sw).SetupSession("1", share: false); // warns and continues
        Assert.NotEmpty(sw.ConsumeCalls);
        Assert.Contains("Could not refresh the token for Account-1", home.Stdout);
        sw.ConsumeCalls.Clear();
        sw.Backups[("2", Bob.Email)] = "{\"claudeAiOauth\": {\"accessToken\": \"setup-token-only\"}}";
        Manager(sw).SetupSession("2", share: false);
        Assert.Empty(sw.ConsumeCalls); // no refresh token: nothing to rotate
        Session.InvalidateProfile(sw.Profile(1));
        foreach (var (stashed, text) in new[] { (true, "stashed"), (false, "neither stored nor stashed") })
        {
            sw.ConsumeResult = new RefreshOutcome(FakeSessionSwitcher.Creds("spent"), "consume-gate-unpersisted", Stashed: stashed);
            Assert.Contains(text, Assert.Throws<SessionError>(() => Manager(sw).SetupSession("1", share: false)).Message);
        }
        Assert.False(File.Exists(Path.Combine(sw.Profile(1), ".credentials.json"))); // nothing seeded
    }

    [Fact]
    public void NoRefreshUnderAPeerOrLiveClaude()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        var profile = sw.Profile(1);
        SessionRig.Occupy(profile);
        Manager(sw).RefreshBeforeLock("1", Alice.Email, profile);
        Assert.Empty(sw.ConsumeCalls);
    }

    [Fact]
    public void MissingStoredLoginIsReportedWithTheRemedy()
    {
        using var home = new TestHome();
        var sw = SessionRig.Set(home);
        sw.Backups.Remove(("1", Alice.Email));
        var error = Assert.Throws<SessionError>(() => Manager(sw).SetupSession("1", share: false));
        Assert.Contains("no stored credentials", error.Message);
        Assert.Contains("--slot 1", error.Message);
        sw.ReadEx = (_, _) => ("", true);
        Assert.Contains("unreadable right now", Assert.Throws<SessionError>(() => Manager(sw).SetupSession("1", share: false)).Message);
        sw.ReadEx = null;
        sw.Backups[("1", Alice.Email)] = FakeSessionSwitcher.Creds("a");
        sw.Configs.Remove(("1", Alice.Email));
        Assert.Contains("no stored config backup", Assert.Throws<SessionError>(() => Manager(sw).SetupSession("1", share: false)).Message);
    }

    // ---- sharing (copy mode: the Windows path works everywhere) ---------------------------------------

    private static (FakeSessionSwitcher, string Default) Win(TestHome home)
    {
        var sw = SessionRig.Set(home);
        sw.Platform = Platform.Windows;
        return (sw, home.In(".claude"));
    }

    [Fact]
    public void CustomizationsAreMirroredPrunedAndNeverOverwriteUserFiles()
    {
        using var home = new TestHome();
        var (sw, standard) = Win(home);
        Put(Path.Combine(standard, "settings.json"), "{\"a\": 1}");
        Put(Path.Combine(standard, "skills", "s.md"), "skill");
        var profile = Manager(sw).SetupSession("1", share: true).Profile;
        string Own(params string[] parts) => Path.Combine([profile, .. parts]);
        Assert.Equal("{\"a\": 1}", File.ReadAllText(Own("settings.json")));
        Assert.Equal("skill", File.ReadAllText(Own("skills", "s.md")));
        Assert.Equal("{\n  \"items\": [\n    \"settings.json\",\n    \"skills\"\n  ],\n  \"mode\": \"copy\"\n}\n",
            File.ReadAllText(Own(".cswap-shared.json")));

        File.WriteAllText(Path.Combine(standard, "settings.json"), "{\"a\": 22}");
        Manager(sw).SetupSession("1", share: true);
        Assert.Equal("{\"a\": 22}", File.ReadAllText(Own("settings.json")));

        Directory.Delete(Path.Combine(standard, "skills"), true);
        Manager(sw).SetupSession("1", share: true); // the source vanished: our copy goes
        Assert.False(Directory.Exists(Own("skills")));

        File.WriteAllText(Own("keybindings.json"), "mine");
        File.WriteAllText(Path.Combine(standard, "keybindings.json"), "theirs");
        Manager(sw).SetupSession("1", share: true);
        Assert.Equal("mine", File.ReadAllText(Own("keybindings.json")));
        Assert.Contains("Not sharing keybindings.json: the session profile already has its own copy.", home.Stdout);
        Manager(sw).SetupSession("1", share: false); // --no-share removes only what the manifest lists
        Assert.False(File.Exists(Own("settings.json")));
        Assert.Equal("mine", File.ReadAllText(Own("keybindings.json")));
        Assert.False(File.Exists(Own(".cswap-shared.json")));
    }

    [Fact]
    public void HistoryIsNeverSharedOnWindows()
    {
        using var home = new TestHome();
        var (sw, standard) = Win(home);
        Put(Path.Combine(standard, "history.jsonl"), "x\n");
        var profile = Manager(sw).SetupSession("1", share: true, shareHistory: true).Profile;
        Assert.False(File.Exists(Path.Combine(profile, "history.jsonl")));
    }

    [Fact]
    public void HistoryIsLinkedAndMergedOnPosix()
    {
        if (OperatingSystem.IsWindows()) return; // symlinks need privileges on Windows
        using var home = new TestHome(Platform.Other);
        var sw = SessionRig.Set(home);
        sw.Platform = Platform.MacOS;
        var standard = home.In(".claude");
        Put(Path.Combine(standard, "history.jsonl"), "one\ntwo\n");
        var profile = Manager(sw).SetupSession("1", share: true).Profile;
        Put(Path.Combine(profile, "history.jsonl"), "two\nmine\n"); // the profile grew its own history
        Put(Path.Combine(profile, "projects", "p.jsonl"), "own");
        Manager(sw).SetupSession("1", share: true, shareHistory: true);
        Assert.NotNull(new FileInfo(Path.Combine(profile, "history.jsonl")).LinkTarget);
        Assert.NotNull(new DirectoryInfo(Path.Combine(profile, "projects")).LinkTarget);
        Assert.Equal("one\ntwo\nmine\n", File.ReadAllText(Path.Combine(standard, "history.jsonl")));
        Assert.Equal("own", File.ReadAllText(Path.Combine(standard, "projects", "p.jsonl")));
        Manager(sw).SetupSession("1", share: true, shareHistory: false);
        Assert.False(File.Exists(Path.Combine(profile, "history.jsonl")));
    }

    private static string Servers(string profile) => PyJson.Dumps(Json(Path.Combine(profile, ".claude.json"))["mcpServers"], compact: true);

    [Fact]
    public void McpServersMirrorWithAOneTimeStash()
    {
        using var home = new TestHome();
        var (sw, _) = Win(home);
        var source = home.In(".claude.json");
        File.WriteAllText(source, "{\"mcpServers\": {\"a\": {\"command\": \"x\"}}, \"other\": 1}");
        var profile = Manager(sw).SetupSession("1", share: true).Profile;
        var config = Json(Path.Combine(profile, ".claude.json"));
        Assert.Equal("{\"a\":{\"command\":\"x\"}}", Servers(profile));
        Assert.False(config.ContainsKey("other"));
        Assert.True(config.ContainsKey("oauthAccount"));
        Assert.True(File.Exists(Path.Combine(profile, Session.McpMarker)));
        Assert.False(File.Exists(Path.Combine(profile, Session.McpStash)));

        File.WriteAllText(source, "{\"mcpServers\": {\"a\": {\"command\": \"y\"}, \"b\": {}}}");
        Manager(sw).SetupSession("1", share: true);
        Assert.Equal("{\"a\":{\"command\":\"y\"},\"b\":{}}", Servers(profile));
        File.WriteAllText(source, "{\"theme\": \"dark\"}"); // readable without the key: the mirror empties
        Manager(sw).SetupSession("1", share: true);
        Assert.False(Json(Path.Combine(profile, ".claude.json")).ContainsKey("mcpServers"));
        File.WriteAllText(source, "{\"mcpServers\": {\"keep\": {}}}");
        Manager(sw).SetupSession("1", share: true);
        File.WriteAllText(source, "{corrupt"); // unreadable source: leave the profile alone
        Manager(sw).SetupSession("1", share: true);
        Assert.Equal("{\"keep\":{}}", Servers(profile));
    }

    [Fact]
    public void FirstMcpAdoptionStashesSessionLocalServersOnce()
    {
        using var home = new TestHome();
        var (sw, _) = Win(home);
        File.WriteAllText(home.In(".claude.json"), "{\"mcpServers\": {\"shared\": {}}}");
        var profile = sw.Profile(1);
        var path = Path.Combine(profile, ".claude.json");
        Manager(sw).SetupSession("1", share: false);
        var config = Json(path);
        config["mcpServers"] = new JsonObject { ["local"] = new JsonObject { ["command"] = "mine" }, ["shared"] = new JsonObject() };
        File.WriteAllText(path, PyJson.Dumps(config));
        Manager(sw).SetupSession("1", share: false); // never adopted: left alone
        Assert.Contains("local", Servers(profile));
        Manager(sw).SetupSession("1", share: true);
        Assert.True(PyJson.Same(PyJson.Parse("{\"schemaVersion\": 1, \"mcpServers\": {\"local\": {\"command\": \"mine\"}}}"),
            Json(Path.Combine(profile, Session.McpStash))));
        Assert.Equal("{\"shared\":{}}", Servers(profile));
        Assert.Contains("Saved this profile's own MCP servers to .cswap-mcp-displaced.json", home.Stdout);
        Manager(sw).SetupSession("1", share: false); // after adoption --no-share removes the key
        Assert.False(Json(path).ContainsKey("mcpServers"));
    }

    [Fact]
    public void AnInvalidStashBlocksTheMcpReset()
    {
        using var home = new TestHome();
        var (sw, _) = Win(home);
        File.WriteAllText(home.In(".claude.json"), "{\"mcpServers\": {\"shared\": {}}}");
        var profile = Manager(sw).SetupSession("1", share: false).Profile;
        var path = Path.Combine(profile, ".claude.json");
        var config = Json(path);
        config["mcpServers"] = new JsonObject { ["local"] = new JsonObject() };
        File.WriteAllText(path, PyJson.Dumps(config));
        Directory.CreateDirectory(Path.Combine(profile, Session.McpStash)); // a squatter
        Manager(sw).SetupSession("1", share: true);
        Assert.Equal("{\"local\":{}}", Servers(profile));
        Assert.False(File.Exists(Path.Combine(profile, Session.McpMarker)));
    }

    [Fact]
    public void FolderTrustCarriesOverFromTheDefaultProfileOrASibling()
    {
        using var home = new TestHome();
        var (sw, _) = Win(home);
        var work = Path.Combine(home.Root, "work", "sub");
        Directory.CreateDirectory(work);
        home.Cwd = work;
        var parent = Path.GetDirectoryName(work)!.Replace('\\', '/');
        File.WriteAllText(home.In(".claude.json"),
            PyJson.Dumps(new JsonObject { ["projects"] = new JsonObject { [parent] = new JsonObject { ["hasTrustDialogAccepted"] = true } } }));
        var profile = Manager(sw).SetupSession("1", share: true).Profile;
        var key = work.Replace('\\', '/');
        Assert.True(Json(Path.Combine(profile, ".claude.json"))["projects"]![key]!["hasTrustDialogAccepted"].Bool());

        File.WriteAllText(home.In(".claude.json"), "{}");
        var other = Manager(sw).SetupSession("2", share: true).Profile; // trusted by the sibling profile now
        Assert.True(Json(Path.Combine(other, ".claude.json"))["projects"]![key]!["hasTrustDialogAccepted"].Bool());
        var unrelated = Path.Combine(home.Root, "unrelated");
        Directory.CreateDirectory(unrelated);
        home.Cwd = unrelated;
        Manager(sw).SetupSession("1", share: true);
        Assert.False(((JsonObject)Json(Path.Combine(profile, ".claude.json"))["projects"]!).ContainsKey(unrelated.Replace('\\', '/')));
    }
}
