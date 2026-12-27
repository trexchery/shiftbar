// tests/test_storage_credentials.py: made-up credentials, in-memory Keychain, made-up homes.
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class CredentialStoreTests
{
    private const string Oauth1 = """{"claudeAiOauth": {"accessToken": "sk-ant-oat01-SYN", "refreshToken": "sk-ant-ort01-SYN"}}""";
    private const string Oauth2 = """{"claudeAiOauth": {"accessToken": "sk-ant-oat01-TWO", "refreshToken": "sk-ant-ort01-TWO"}}""";
    private const string ApiKey = "sk-ant-api03-SYNTHETICKEY0123456789";
    private const string Email = "a@example.com";

    private static (TestHome Home, CredentialStore Store) Make(Platform platform)
    {
        var home = new TestHome(platform);
        return (home, new CredentialStore(new ClaudeAccountSwitcher()));
    }

    private static string Enc(TestHome home, string num = "1") => home.Store("credentials", $".creds-{num}-{Email}.enc");
    private static string Manifest(TestHome home) => home.Store("credentials", ".unclaimed-manifest.json");

    private static void Break(TestHome home, params string[] operations) => home.Keychain.Fail = (op, _, _) =>
    {
        if (operations.Length == 0 || operations.Contains(op)) throw new KeychainError("synthetic failure");
    };

    [Fact]
    public void LooksLikeApiKey()
    {
        Assert.True(Credentials.LooksLikeApiKey("  " + ApiKey + "\n"));
        foreach (var text in new[] { "sk-ant-oat01-x", "sk-ant-ort01-x", Oauth1, "{", "", null, "plain", "sk-other-1" })
            Assert.False(Credentials.LooksLikeApiKey(text));
        Assert.Equal(new string('k', 20), Credentials.ApprovedForm("  " + new string('k', 30) + "\n"));
    }

    [Fact]
    public void SharedFieldsExtractAndMerge()
    {
        var live = """{"claudeAiOauth": {"a": 1}, "mcpOAuth": {"s": 1}, "pluginSecrets": {"p": 2}, "x": 9}""";
        var shared = Credentials.SharedCredentialFields(live)!;
        Assert.True(PyJson.Same(shared, PyJson.Parse("""{"mcpOAuth": {"s": 1}, "pluginSecrets": {"p": 2}}""")));
        Assert.Null(Credentials.SharedCredentialFields(ApiKey));
        Assert.Null(Credentials.SharedCredentialFields("[1]"));
        var target = """{"claudeAiOauth": {"b": 2}, "mcpOAuth": {"old": 1}, "mcpXaaIdp": {"gone": 1}, "trustedDeviceToken": "t", "unknown": 5}""";
        var merged = PyJson.Parse(Credentials.MergeSharedCredentialFields(target, shared));
        Assert.True(PyJson.Same(merged, PyJson.Parse(
            """{"claudeAiOauth": {"b": 2}, "trustedDeviceToken": "t", "unknown": 5, "mcpOAuth": {"s": 1}, "pluginSecrets": {"p": 2}}""")));
        var emptied = PyJson.ParseObject(Credentials.MergeSharedCredentialFields(target, new JsonObject()))!;
        Assert.False(emptied.ContainsKey("mcpOAuth")); // absence follows the live side
        foreach (var through in new[] { ApiKey, "not json", """{"other": 1}""" })
            Assert.Equal(through, Credentials.MergeSharedCredentialFields(through, shared));
    }

    [Fact]
    public void HashedServiceName()
    {
        using var home = new TestHome();
        var service = Credentials.KeychainServiceForConfigDir("/some/dir");
        Assert.StartsWith("Claude Code-credentials-", service);
        Assert.Equal("Claude Code-credentials-".Length + 8, service.Length);
        // The same folder name composed and decomposed is one item (Claude normalises to NFC).
        Assert.Equal(Credentials.KeychainServiceForConfigDir("/caf\u00e9"), Credentials.KeychainServiceForConfigDir("/cafe\u0301"));
    }

    // ---- backups (file mode) ------------------------------------------------------------------

    [Fact]
    public void BackupRoundTripSealed()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        store.WriteAccountCredentials("1", Email, Oauth1);
        var raw = home.Read(Enc(home));
        Assert.DoesNotContain("-SYN", raw); // the dash: sealed, it is base64, which has none
        if (OperatingSystem.IsWindows()) Assert.StartsWith(Dpapi.Prefix, raw);
        Assert.Equal(Oauth1, store.ReadAccountCredentials("1", Email));
        Assert.Equal("", store.ReadAccountCredentials("2", Email));
        Assert.Equal(("", false), store.ReadAccountCredentialsEx("2", Email));
    }

    [Fact]
    public void LegacyBase64ReadableAndJunkRejected()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        store.WriteAccountCredentials("1", Email, "seed");
        home.Write(Enc(home), Convert.ToBase64String(Encoding.UTF8.GetBytes(Oauth1)));
        Assert.Equal(Oauth1, store.ReadAccountCredentials("1", Email));
        home.Write(Enc(home), "!!!!");
        Assert.Equal(("", false), store.ReadAccountCredentialsEx("1", Email)); // corrupt is not a failure
    }

    [Fact]
    public void AnUnreadableEncIsReported()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        Directory.CreateDirectory(Enc(home)); // a folder cannot be read as a file
        var failed = new List<string>();
        Assert.Equal("", store.ReadAccountCredentials("1", Email, failed));
        Assert.NotEmpty(failed);
        Assert.Equal(("", true), store.ReadAccountCredentialsEx("1", Email));
    }

    [Fact]
    public void ThePreviousGenerationIsKeptOncePerChange()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        store.WriteAccountCredentials("1", Email, Oauth1);
        Assert.Equal("", store.ReadPreviousBackup("1", Email));
        store.WriteAccountCredentials("1", Email, Oauth1); // unchanged: no .prev
        Assert.Equal("", store.ReadPreviousBackup("1", Email));
        store.WriteAccountCredentials("1", Email, Oauth2);
        Assert.Equal(Oauth1, store.ReadPreviousBackup("1", Email));
        home.Write(Enc(home), "!!!!"); // unreadable current: keep the old prev
        store.WriteAccountCredentials("1", Email, Oauth1);
        Assert.Equal(Oauth1, store.ReadPreviousBackup("1", Email));
        store.DeletePreviousBackup("1", Email);
        Assert.Equal("", store.ReadPreviousBackup("1", Email));
    }

    [Fact]
    public void DeleteSweepsFilesAndTheLegacyAlias()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        foreach (var slot in new[] { "1", "None" })
        {
            store.WriteAccountCredentials(slot, Email, Oauth1);
            store.WriteAccountCredentials(slot, Email, Oauth2);
        }
        store.DeleteAccountCredentials("1", Email);
        Assert.Empty(Directory.GetFiles(home.Store("credentials"), ".creds-*"));
    }

    [Fact]
    public void StrictDeleteFailsClosed()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        store.WriteAccountCredentials("1", Email, Oauth1);
        store.DeleteAccountCredentialsStrict("1", Email);
        Assert.Equal(("", false), store.ReadAccountCredentialsEx("1", Email));
        store.DeleteAccountCredentialsStrict("1", Email); // already gone is fine
        Directory.CreateDirectory(Enc(home)); // cannot be unlinked
        Assert.Throws<CredentialError>(() => store.DeleteAccountCredentialsStrict("1", Email));
    }

    // ---- backups (macOS Keychain) -------------------------------------------------------------

    [Fact]
    public void KeychainBackupRemovesTheEncAndTheEncWinsOnRead()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Write(Enc(home), Dpapi.Seal("stale-file"));
        store.WriteAccountCredentials("1", Email, Oauth1);
        Assert.Equal(Oauth1, home.Keychain.Data[("claude-swap", "account-1-" + Email)]);
        Assert.False(File.Exists(Enc(home)));
        Assert.Equal(Oauth1, store.ReadAccountCredentials("1", Email));
        home.Write(Enc(home), Dpapi.Seal(Oauth2)); // a fallback file shadows the item
        Assert.Equal(Oauth2, store.ReadAccountCredentials("1", Email));
    }

    [Fact]
    public void ACorruptEncFallsThroughToTheKeychain()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Keychain.Data[("claude-swap", "account-1-" + Email)] = Oauth1;
        home.Write(Enc(home), "!!!!");
        Assert.Equal((Oauth1, false), store.ReadAccountCredentialsEx("1", Email));
    }

    [Fact]
    public void AKeychainReadErrorIsAFailureButAMissIsNot()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        Assert.Equal(("", false), store.ReadAccountCredentialsEx("1", Email));
        Break(home, "get");
        Assert.Equal(("", true), store.ReadAccountCredentialsEx("1", Email));
    }

    [Fact]
    public void AKeychainWriteFailureFallsBackToTheFile()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Keychain.Data[("claude-swap", "account-1-" + Email)] = "old";
        Break(home, "set");
        store.WriteAccountCredentials("1", Email, Oauth1);
        Assert.True(File.Exists(Enc(home)));
        Assert.DoesNotContain(("claude-swap", "account-1-" + Email), home.Keychain.Data.Keys); // residue deleted
        Assert.Equal(Oauth1, store.ReadAccountCredentials("1", Email));
        Assert.True(store.ReadActiveCredentials().KeychainUnavailable);
    }

    [Fact]
    public void TheKeychainIsProbedAgainAfterTheCooldown()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        Break(home, "get");
        store.ReadAccountCredentialsEx("1", Email);
        home.Keychain.Fail = null;
        home.Keychain.Data[("claude-swap", "account-1-" + Email)] = Oauth1;
        Assert.Equal("", store.ReadAccountCredentials("1", Email)); // inside the cooldown it is not asked
        home.Clock.Advance(Credentials.KeychainRecheckCooldownS + 1);
        Assert.Equal(Oauth1, store.ReadAccountCredentials("1", Email));
    }

    [Fact]
    public void KeychainPreviousAndStrictDelete()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        store.WriteAccountCredentials("1", Email, Oauth1);
        store.WriteAccountCredentials("1", Email, Oauth2);
        Assert.Equal(Oauth1, home.Keychain.Data[("claude-swap", $"account-1-{Email}.prev")]);
        Assert.Equal(Oauth1, store.ReadPreviousBackup("1", Email));
        store.DeleteAccountCredentialsStrict("1", Email);
        Assert.Empty(home.Keychain.Data);
    }

    // ---- unclaimed stash ----------------------------------------------------------------------

    [Fact]
    public void StashWriteListReadRemove()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        var first = store.WriteUnclaimedCredential(Oauth1, new JsonObject { ["reason"] = "test" });
        var second = store.WriteUnclaimedCredential(Oauth1, new JsonObject());
        Assert.NotEqual(first, second); // unique even for identical bytes
        var listing = store.ListUnclaimedCredentials();
        Assert.Equal(new[] { first, second }.Order(), listing.Select(p => p.Key).Order());
        Assert.Equal("test", listing[first].Get("reason").Str());
        Assert.EndsWith("Z", listing[first].Get("createdAt").Str());
        Assert.Equal((Oauth1, false), store.ReadUnclaimedCredential(first));
        Assert.Equal(("", false), store.ReadUnclaimedCredential("missing"));
        store.RemoveUnclaimedCredential(first);
        Assert.Equal([second], store.ListUnclaimedCredentials().Select(p => p.Key));
        store.RemoveUnclaimedCredential(first); // idempotent
    }

    [Fact]
    public void StashEntryFilesWithoutARowAreListed()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        home.Write(home.Store("credentials", ".unclaimed-orphan.enc"), Dpapi.Seal(Oauth1));
        Assert.True(PyJson.Same(store.ListUnclaimedCredentials(), PyJson.Parse("""{"orphan": {"createdAt": null}}""")));
        Assert.True(store.HasUnclaimedFiles());
    }

    [Fact]
    public void StashManifestVerdicts()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        Assert.Equal("ok", store.ReadStashManifestEx().Verdict);
        home.Write(Manifest(home), "{broken");
        Assert.Equal("corrupt", store.ReadStashManifestEx().Verdict);
        File.WriteAllBytes(Manifest(home), [0xff, 0xfe]);
        Assert.Equal("corrupt", store.ReadStashManifestEx().Verdict);
        home.Write(Manifest(home), "{\"entries\": []}");
        Assert.Equal("corrupt", store.ReadStashManifestEx().Verdict);
        File.Delete(Manifest(home));
        Directory.CreateDirectory(Manifest(home)); // there but cannot be read
        Assert.Equal("unreadable", store.ReadStashManifestEx().Verdict);
        Assert.Throws<CredentialReadError>(() => store.WriteUnclaimedCredential(Oauth1, new JsonObject()));
    }

    [Fact]
    public void ACorruptManifestIsSetAsideThenReplaced()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        home.Write(Manifest(home), "{broken");
        var entry = store.WriteUnclaimedCredential(Oauth1, new JsonObject());
        Assert.NotEmpty(Directory.GetFiles(home.Store("credentials"), ".unclaimed-manifest.json.corrupt-*"));
        Assert.Equal([entry], PyJson.ParseObject(home.Read(Manifest(home)))!["entries"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void ConcurrentWritersLoseNoRows()
    {
        using var home = new TestHome(fixedClock: false);
        var store = new CredentialStore(new ClaudeAccountSwitcher());
        var ids = new string[12];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 6 };
        Parallel.For(0, 12, options, i => ids[i] = store.WriteUnclaimedCredential($"cred-{i}", new JsonObject { ["i"] = i }));
        Assert.Equal(ids.Order(), store.ListUnclaimedCredentials().Select(p => p.Key).Order());
    }

    [Fact]
    public void StashRejectsPathLikeIds()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        Assert.Throws<CredentialError>(() => store.ReadUnclaimedCredential("../x"));
    }

    // ---- active credential: read --------------------------------------------------------------

    private static void WriteConfig(TestHome home, JsonObject config) => home.Write(".claude.json", PyJson.Dumps(config));
    private static string Live(TestHome home) => home.In(".claude", ".credentials.json");
    private static JsonObject Config(TestHome home) => PyJson.ParseObject(home.Read(".claude.json"))!;

    [Fact]
    public void ReadOrderFileThenManagedKey()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        Assert.Equal(new ActiveCredentials("", false, false), store.ReadActiveCredentials());
        WriteConfig(home, new JsonObject { ["primaryApiKey"] = ApiKey });
        Assert.Equal(new ActiveCredentials(ApiKey, false, false), store.ReadActiveCredentials());
        home.Write(Live(home), Oauth1);
        Assert.Equal(Oauth1, store.ReadCredentials()); // the file beats the managed key
    }

    [Fact]
    public void AnUnreadableCredentialsFileGivesNull()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        Directory.CreateDirectory(Live(home));
        Assert.Null(store.ReadActiveCredentials().Value);
    }

    [Fact]
    public void KeychainFirstThenFile()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Write(Live(home), Oauth2);
        Assert.Equal(Oauth2, store.ReadActiveCredentials().Value);
        home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = Oauth1;
        Assert.Equal(new ActiveCredentials(Oauth1, false, false), store.ReadActiveCredentials());
    }

    [Fact]
    public void AKeychainErrorIsRetriedOnceThenFlagged()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = Oauth1;
        var calls = 0;
        home.Keychain.Fail = (op, _, _) =>
        {
            if (op == "get" && ++calls == 1) throw new KeychainError("flaky");
        };
        Assert.Equal(new ActiveCredentials(Oauth1, false, false), store.ReadActiveCredentials());
        Assert.Equal(2, calls);
        Break(home, "get");
        var second = new CredentialStore(new ClaudeAccountSwitcher());
        Assert.Equal(new ActiveCredentials("", true, true), second.ReadActiveCredentials()); // nothing else supplied
        home.Write(Live(home), Oauth2);
        Assert.Equal(new ActiveCredentials(Oauth2, false, true), second.ReadActiveCredentials()); // degraded fallback
    }

    [Fact]
    public void ACustomProfileUsesTheHashedServiceAndNoPlainFallback()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        var profile = Path.Combine(home.Root, "prof");
        Directory.CreateDirectory(profile);
        home.World.Env["CLAUDE_CONFIG_DIR"] = profile;
        home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = Oauth1;
        Assert.Equal("", store.ReadActiveCredentials().Value); // the plain item belongs to the default profile
        home.Keychain.Data[(Credentials.KeychainServiceForConfigDir(profile), "tester")] = Oauth2;
        Assert.Equal(Oauth2, store.ReadActiveCredentials().Value);
    }

    [Fact]
    public void TheExplicitDefaultFolderFallsBackToThePlainService()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.World.Env["CLAUDE_CONFIG_DIR"] = home.In(".claude");
        home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = Oauth1;
        Assert.Equal(Oauth1, store.ReadActiveCredentials().Value);
    }

    [Fact]
    public void TheSecureStorageOverrideHasNoFallback()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = Oauth1;
        home.World.Env["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = "/elsewhere";
        Assert.Equal("", store.ReadActiveCredentials().Value);
        home.World.Env["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = ""; // defined but empty: plain service
        Assert.Equal(Oauth1, store.ReadActiveCredentials().Value);
    }

    [Fact]
    public void TheManagedKeyInTheKeychainIsOnlyForTheDefaultProfile()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Keychain.Data[(Credentials.ClaudeCodeManagedKeychainService, "tester")] = ApiKey;
        Assert.Equal(ApiKey, store.ReadActiveCredentials().Value);
        home.World.Env["CLAUDE_CONFIG_DIR"] = Path.Combine(home.Root, "prof");
        Assert.Equal("", store.ReadActiveCredentials().Value);
    }

    // ---- active credential: write -------------------------------------------------------------

    [Fact]
    public void AnOauthWriteInFileModeClearsTheManagedKey()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        WriteConfig(home, (JsonObject)PyJson.Parse("{\"primaryApiKey\": \"" + ApiKey +
            "\", \"projects\": {\"p\": 1}, \"customApiKeyResponses\": {\"approved\": [\"x\"], \"rejected\": []}}")!);
        store.WriteCredentials(Oauth1);
        Assert.Equal(Oauth1, home.Read(Live(home)));
        Assert.Equal("file", store.LastActiveCredentialsBackend);
        var kept = Config(home);
        Assert.False(kept.ContainsKey("primaryApiKey"));
        Assert.Equal(1, kept["projects"].Get("p").Int());
        Assert.Equal("x", kept["customApiKeyResponses"]!["approved"]![0].Str());
    }

    [Fact]
    public void AnApiKeyWriteRecordsTheApprovalOnceAndClearsOauth()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        home.Write(Live(home), Oauth1);
        store.WriteCredentials(ApiKey + "\n");
        store.WriteCredentials(ApiKey);
        var config = Config(home);
        Assert.Equal(ApiKey, config["primaryApiKey"].Str());
        Assert.True(PyJson.Same(config["customApiKeyResponses"],
            PyJson.Parse("{\"approved\": [\"" + ApiKey[^20..] + "\"], \"rejected\": []}")));
        Assert.False(File.Exists(Live(home)));
    }

    [Fact]
    public void AMacOauthWriteGoesToTheKeychainAndBumpsAnExistingFile()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        store.WriteCredentials(Oauth1);
        Assert.Equal(Oauth1, home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")]);
        Assert.False(File.Exists(Live(home)));
        Assert.Equal("keychain", store.LastActiveCredentialsBackend);
        home.Write(Live(home), "old");
        store.WriteCredentials(Oauth2);
        Assert.Equal(Oauth2, home.Read(Live(home)));
    }

    [Fact]
    public void AMacKeychainFailureFallsBackToTheFileAndPins()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = "stale";
        Break(home, "set");
        store.WriteCredentials(Oauth1);
        Assert.Equal(Oauth1, home.Read(Live(home)));
        Assert.Equal("file", store.LastActiveCredentialsBackend);
        Assert.Empty(home.Keychain.Data); // residue removed so it cannot shadow the file
        Assert.Equal(new ActiveCredentials(Oauth1, false, false), store.ReadActiveCredentials()); // delete confirmed: clean pin
    }

    [Fact]
    public void AMacFailedDeleteLeavesTheStoreDegraded()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        Break(home);
        store.WriteCredentials(Oauth1);
        Assert.True(store.ReadActiveCredentials().Degraded);
    }

    [Fact]
    public void AMacApiKeyWriteUsesTheKeychainItem()
    {
        var (home, store) = Make(Platform.MacOS);
        using var _ = home;
        home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = Oauth1;
        home.Write(Live(home), Oauth1);
        WriteConfig(home, new JsonObject { ["primaryApiKey"] = "old" });
        store.WriteCredentials(ApiKey);
        Assert.Equal([KeyValuePair.Create((Credentials.ClaudeCodeManagedKeychainService, "tester"), ApiKey)], home.Keychain.Data);
        var config = Config(home);
        Assert.False(config.ContainsKey("primaryApiKey"));
        Assert.Equal(ApiKey[^20..], config["customApiKeyResponses"]!["approved"]![0].Str());
        Assert.False(File.Exists(Live(home)));
    }

    [Fact]
    public void ATornGlobalConfigIsNeverOverwritten()
    {
        var (home, store) = Make(Platform.Windows);
        using var _ = home;
        const string torn = "{\"projects\": {\"torn\"";
        home.Write(".claude.json", torn);
        Assert.Throws<CredentialWriteError>(() => store.WriteCredentials(ApiKey));
        Assert.Equal(torn, home.Read(".claude.json"));
        store.WriteCredentials(Oauth1); // the OAuth axis still works; the torn file is left alone
        Assert.Equal(torn, home.Read(".claude.json"));
        Assert.Equal(Oauth1, home.Read(Live(home)));
    }
}
