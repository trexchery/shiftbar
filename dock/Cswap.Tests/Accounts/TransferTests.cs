// tests/test_session_transfer.py (export, import, usage import) and tests/test_dock_engine.py (enroll).
using System.Text.Json.Nodes;
using static Cswap.Tests.AccountsRig;

namespace Cswap.Tests;

public class TransferTests
{
    private const string Alice = "alice@example.com", Bob = "bob@example.com";

    /// <summary>The source machine: slots 1 (alice, alias work) and 3 (bob), slot 1 recorded active.</summary>
    private static AccountsRig Source(Platform platform = Platform.Windows)
    {
        var rig = new AccountsRig(platform);
        rig.Seed(1, Alice, org: "org-a", tag: "a", record: new() { ["alias"] = "work" });
        rig.Seed(3, Bob, org: "org-b", tag: "b");
        rig.SetActive(1);
        return rig;
    }

    private static (JsonObject Doc, string Text) Export(AccountsRig rig, string? account = null, bool full = false)
    {
        var path = Path.Combine(rig.Home.Root, "out.json");
        Transfer.ExportAccounts(rig.Sw, path, account, full);
        var text = File.ReadAllText(path);
        return (PyJson.ParseObject(text)!, text);
    }

    /// <summary>The archive of the source machine; the home is gone when this returns.</summary>
    private static string Archive(Action<AccountsRig>? change = null)
    {
        using var rig = Source();
        change?.Invoke(rig);
        return Export(rig).Text;
    }

    private static List<long> Numbers(JsonObject doc) => [.. doc["accounts"]!.AsArray().Select(a => a.Get("number").Int()!.Value)];

    private static JsonObject Import(AccountsRig rig, string text, bool force = false) =>
        Transfer.ImportAccounts(rig.Sw, "<x>", force, text);

    private static string Counts(int imported, int overwritten, int skipped, int replaced) =>
        $"{{\"imported\": {imported}, \"overwritten\": {overwritten}, \"skipped\": {skipped}, \"replaced\": {replaced}}}";

    [Fact]
    public void TheSlimExportShape()
    {
        using var rig = Source();
        var (doc, text) = Export(rig);
        Assert.Equal(1, doc["version"].Int());
        Assert.False(doc["encrypted"].Bool());
        Assert.Equal("windows", doc["exportedFrom"].Str());
        Assert.Equal(1, doc["activeAccountNumber"].Int());
        Assert.Equal([1, 3], Numbers(doc));
        var first = doc["accounts"]![0]!.AsObject();
        Assert.Equal("work", first["alias"].Str());
        Assert.False(doc["accounts"]![1]!.AsObject().ContainsKey("alias"));
        Assert.Equal(["claudeAiOauth"], first["credentials"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["oauthAccount"], first["config"]!.AsObject().Select(p => p.Key));
        Assert.EndsWith("\n", text);
        Assert.Contains("plain-text tokens", rig.Home.Stderr);
        Assert.Contains("Exported 2 account(s)", rig.Home.Stderr);
        Assert.Equal("", rig.Home.Stdout);
    }

    [Fact]
    public void SlimDropsSiblingsAndFullKeepsThem()
    {
        using var rig = Source();
        rig.Sw.Store.WriteAccountCredentials("3", Bob, Creds("b", extra: new() { ["mcpOAuth"] = new JsonObject { ["s"] = 1 } }));
        rig.Sw.WriteAccountConfig("3", Bob, AccountConfig(Bob, "org-b", extra: new() { ["projects"] = new JsonObject() }));
        var (slim, _) = Export(rig);
        var (full, _) = Export(rig, full: true);
        Assert.False(slim["accounts"]![1]!["credentials"]!.AsObject().ContainsKey("mcpOAuth"));
        Assert.False(slim["accounts"]![1]!["config"]!.AsObject().ContainsKey("projects"));
        Assert.Equal(1, full["accounts"]![1]!["credentials"]!["mcpOAuth"].Get("s").Int());
        Assert.True(full["accounts"]![1]!["config"]!.AsObject().ContainsKey("projects"));
    }

    [Fact]
    public void AStdoutExportIsPureJson()
    {
        using var rig = Source();
        Assert.Equal(2, Transfer.ExportAccounts(rig.Sw, "-"));
        Assert.NotEmpty(PyJson.ParseObject(rig.Home.Stdout)!["accounts"]!.AsArray());
        Assert.Contains("plain-text tokens", rig.Home.Stderr);
    }

    [Fact]
    public void TheActiveAccountIsExportedFromTheLiveLogin()
    {
        using var rig = Source();
        rig.MakeLive(Alice, "org-a", Creds("a-live"));
        var (doc, _) = Export(rig);
        Assert.Equal("rt-a-live", doc["accounts"]![0]!["credentials"]!["claudeAiOauth"].Get("refreshToken").Str());
        Assert.Equal("rt-b", doc["accounts"]![1]!["credentials"]!["claudeAiOauth"].Get("refreshToken").Str());
        rig.Home.Write(rig.LiveFile, "");
        Assert.Contains("live login or config is missing", Assert.Throws<TransferError>(() => Export(rig)).Message);
    }

    [Fact]
    public void BrokenSlotsAreSkippedUnlessNamed()
    {
        using var rig = Source();
        rig.Sw.Store.DeleteAccountCredentials("3", Bob);
        var (doc, _) = Export(rig);
        Assert.Equal([1], Numbers(doc));
        Assert.Contains("Skipping Account-3 (bob@example.com)", rig.Home.Stderr);
        Assert.Contains("Account-3", Assert.Throws<TransferError>(() => Export(rig, "3")).Message);
        rig.Sw.Store.DeleteAccountCredentials("1", Alice);
        Assert.Contains("no accounts", Assert.Throws<TransferError>(() => Export(rig)).Message);
        rig.Sw.WriteAccountConfig("1", Alice, "{\"theme\": \"dark\"}");
        rig.Sw.Store.WriteAccountCredentials("1", Alice, Creds("a"));
        Assert.Contains("no oauthAccount", Assert.Throws<TransferError>(() => Export(rig, Alice)).Message);
    }

    [Fact]
    public void ExportRefusesAFolderAsDestination()
    {
        using var rig = Source();
        Assert.Contains("directory", Assert.Throws<TransferError>(() => Transfer.ExportAccounts(rig.Sw, rig.Home.Cwd)).Message);
    }

    [Fact]
    public void ARoundTripKeepsSlotsAliasAndSeedsActive()
    {
        var text = Archive();
        using var rig = new AccountsRig(Platform.MacOS);
        var path = Path.Combine(rig.Home.Cwd, "in.json");
        File.WriteAllText(path, text);
        var counts = Transfer.ImportAccounts(rig.Sw, "in.json"); // relative to the current folder
        Assert.True(PyJson.Same(counts, PyJson.Parse(Counts(2, 0, 0, 0))));
        Assert.Equal("1,3", rig.Keys());
        Assert.Equal("work", rig.Accounts()["1"].Get("alias").Str());
        Assert.Equal("1", rig.Active());
        Assert.Contains("rt-a", rig.Backup(1, Alice));
        Assert.Equal(Bob, PyJson.ParseObject(rig.ConfigBackup(3, Bob))!["oauthAccount"].Get("emailAddress").Str());
        Assert.Equal("org-b", rig.Accounts()["3"].Get("organizationUuid").Str());
    }

    [Fact]
    public void ATakenSlotIsReallocatedAndActiveFollowsIt()
    {
        var text = Archive();
        using var rig = new AccountsRig();
        rig.Seed(1, "other@example.com");
        rig.Seed(2, "third@example.com");
        Import(rig, text);
        var slots = rig.Accounts().ToDictionary(p => p.Value.Get("email").Str()!, p => p.Key);
        Assert.Equal("3", slots[Alice]);
        Assert.Equal("4", slots[Bob]);
        Assert.Equal("3", rig.Active()); // not the envelope's slot 1
    }

    [Fact]
    public void AnAliasHeldByAnotherLocalAccountIsDroppedWithAWarning()
    {
        var text = Archive();
        using var rig = new AccountsRig();
        rig.Seed(5, "local@example.com", record: new() { ["alias"] = "work" });
        Import(rig, text);
        Assert.False(rig.Accounts()["1"]!.AsObject().ContainsKey("alias"));
        Assert.Equal("work", rig.Accounts()["5"].Get("alias").Str());
        Assert.Contains("alias 'work'", rig.Home.Stderr);
    }

    [Fact]
    public void ExistingAccountsAreSkippedWithoutForceAndOverwrittenInPlaceWithIt()
    {
        var text = Archive();
        var newer = Archive(src => src.Sw.Store.WriteAccountCredentials("1", Alice, Creds("a-newer")));
        using var rig = new AccountsRig();
        Import(rig, text);
        rig.SetActive(3);
        rig.Home.ClearOutput();
        var counts = Import(rig, newer);
        Assert.Equal(2, counts["skipped"].Int());
        Assert.Contains("Skipped alice@example.com (already exists, use --force)", rig.Home.Stderr);
        Assert.DoesNotContain("a-newer", rig.Backup(1, Alice));
        rig.SessionWindow(1, Alice);
        rig.Home.ClearOutput();
        counts = Import(rig, newer, force: true);
        Assert.Equal(2, counts["overwritten"].Int());
        Assert.Contains("rt-a-newer", rig.Backup(1, Alice));
        Assert.Equal("3", rig.Active()); // kept
        Assert.Contains("PID 4242", rig.Home.Stderr);
        Assert.Contains("Done: 0 imported, 2 overwritten, 0 skipped", rig.Home.Stderr);
    }

    [Fact]
    public void ADeadTokenSlotIsReplacedWithoutForce()
    {
        var text = Archive();
        var relogin = Archive(src => src.Sw.Store.WriteAccountCredentials("1", Alice, Creds("a-relogin")));
        using var rig = new AccountsRig();
        Import(rig, text);
        // The collector's own verdict: the server rejected exactly this grant.
        rig.Sw.UsageStore.Record(
            new Dictionary<string, FetchRecord>
            {
                ["1"] = new(Error: "invalid_grant", StruckFp: SwitcherGate.Fp(rig.Backup(1, Alice))),
            },
            new Dictionary<string, Identity> { ["1"] = new(Alice, "org-a") });
        Assert.True(rig.Sw.SlotTokenDead("1"));
        rig.Home.ClearOutput();
        var counts = Import(rig, relogin);
        Assert.Equal(1, counts["replaced"].Int());
        Assert.Equal(1, counts["skipped"].Int());
        Assert.Contains("rt-a-relogin", rig.Backup(1, Alice));
        Assert.Contains("replaced (dead token)", rig.Home.Stderr);
        Assert.Contains("Cleared the dead-token strike", rig.Home.Stderr);
        Assert.False(rig.Sw.SlotTokenDead("1"));
    }

    [Fact]
    public void TheLiveLoginNote()
    {
        var text = Archive();
        using var rig = new AccountsRig();
        rig.MakeLive(Alice, "org-a");
        Import(rig, text);
        Assert.Contains("cswap --switch-to 1 --force", rig.Home.Stderr);
    }

    [Fact]
    public void StdinAndInMemoryText()
    {
        var text = Archive();
        using var rig = new AccountsRig();
        rig.Home.World.In = new StringReader(text);
        Assert.Equal(2, Transfer.ImportAccounts(rig.Sw, "-")["imported"].Int());
        Assert.Equal(2, Transfer.ImportAccounts(rig.Sw, "<enroll>", force: true, text: text)["overwritten"].Int());
    }

    [Fact]
    public void ApiKeyAccountsRoundTrip()
    {
        string text;
        using (var source = Source())
        {
            source.Sw.Store.WriteAccountCredentials("3", Bob, "sk-ant-api03-SYNTHETIC\n");
            var data = source.Sw.GetSequenceData()!;
            data["accounts"]!["3"]!["kind"] = "api_key";
            source.Sw.WriteJson(source.Sw.SequenceFile, data);
            var (doc, written) = Export(source);
            Assert.Equal("sk-ant-api03-SYNTHETIC", doc["accounts"]![1].Get("credentials").Str());
            Assert.Equal("api_key", doc["accounts"]![1].Get("kind").Str());
            text = written;
        }
        using var rig = new AccountsRig();
        Import(rig, text);
        Assert.Equal("sk-ant-api03-SYNTHETIC", rig.Backup(3, Bob));
        Assert.Equal("api_key", rig.Accounts()["3"].Get("kind").Str());
    }

    private static JsonObject Entry(string key = "", JsonNode? value = null, int number = 1, string email = "a@example.com")
    {
        var entry = new JsonObject
        {
            ["number"] = number, ["email"] = email, ["credentials"] = PyJson.Parse(Creds("x")),
            ["config"] = PyJson.Parse(AccountConfig(email)),
        };
        if (key.Length > 0) entry[key] = value;
        return entry;
    }

    private static string Envelope(params JsonNode?[] accounts) =>
        PyJson.Dumps(new JsonObject { ["version"] = 1, ["encrypted"] = false, ["accounts"] = PyJson.Arr(accounts) });

    public static TheoryData<string, string> Invalid() => new()
    {
        { "{not json", "not valid JSON" },
        { "[]", "not a JSON object" },
        { "{\"version\": 2, \"accounts\": []}", "unsupported export version" },
        { "{\"version\": 1, \"encrypted\": true, \"accounts\": []}", "encrypted" },
        { Envelope(), "no accounts" },
        { Envelope(Entry(email: "../../evil@example.com")), "invalid email" },
        { Envelope(Entry(email: "a@b")), "invalid email" },
        { Envelope(Entry(number: 0)), "positive integer" },
        { Envelope(Entry("number", true)), "positive integer" },
        { Envelope(Entry("number", "1")), "positive integer" },
        { Envelope(Entry("number", 1.5)), "positive integer" },
        { Envelope(Entry("uuid", 5)), "uuid" },
        { Envelope(Entry("alias", "123")), "alias" },
        { Envelope(Entry("alias", "-x")), "alias" },
        { Envelope(Entry("config", new JsonArray())), "config" },
        { Envelope(Entry("credentials", "not-a-key")), "credentials" },
        { Envelope(Entry("credentials", "sk-ant-oat01-SYNTHETIC")), "credentials" },
        { Envelope(Entry("credentials", 5)), "credentials" },
        { Envelope(Entry(), Entry(number: 2)), "duplicate account" },
        { Envelope(Entry("alias", "x"), Entry("alias", "x", 2, "b@example.com")), "duplicate alias" },
        { Envelope(Entry(), Entry(number: 2, email: "bad")), "invalid email" }, // a later account: nothing is written
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void InvalidArchivesAreRejectedBeforeAnyWrite(string document, string message)
    {
        using var rig = new AccountsRig();
        Assert.Contains(message, Assert.Throws<TransferError>(() => Import(rig, document)).Message);
        Assert.Empty(rig.Accounts());
        Assert.False(Directory.Exists(rig.Sw.CredentialsDir) && Directory.EnumerateFiles(rig.Sw.CredentialsDir).Any());
    }

    [Fact]
    public void AMissingFileAndOtherPlatformsArchives()
    {
        using var rig = new AccountsRig();
        Assert.Contains("not found", Assert.Throws<TransferError>(() => Transfer.ImportAccounts(rig.Sw, "nope.json")).Message);
        var legacy = "{\"version\": 1, \"exportedFrom\": \"linux\", \"swapVersion\": \"0.1\", \"accounts\": [" +
                     PyJson.Dumps(Entry()) + "]}";
        Assert.Equal(1, Import(rig, legacy)["imported"].Int());
    }

    [Fact]
    public void SlimmingAndParsing()
    {
        Assert.True(PyJson.Same(Transfer.SlimCredentials((JsonObject)PyJson.Parse("{\"claudeAiOauth\": {\"a\": 1}, \"mcpOAuth\": {}}")!),
            PyJson.Parse("{\"claudeAiOauth\": {\"a\": 1}}")));
        Assert.True(PyJson.Same(Transfer.SlimCredentials(new JsonObject { ["legacy"] = 1 }), new JsonObject { ["legacy"] = 1 }));
        Assert.True(PyJson.Same(Transfer.SlimConfig((JsonObject)PyJson.Parse("{\"oauthAccount\": {\"e\": 1}, \"projects\": {}}")!, "cfg"),
            PyJson.Parse("{\"oauthAccount\": {\"e\": 1}}")));
        Assert.Contains("x has no oauthAccount", Assert.Throws<TransferError>(() => Transfer.SlimConfig(new JsonObject(), "x")).Message);
        Assert.Contains("y is not valid JSON", Assert.Throws<TransferError>(() => Transfer.ParsePayload("{", "y")).Message);
    }

    // ---- usage import -------------------------------------------------------------------------

    private static JsonObject Row(string email, string org, string status = "ok", JsonNode? age = null, JsonNode? usage = null) => new()
    {
        ["email"] = email, ["organizationUuid"] = org, ["usageStatus"] = status, ["usageAgeSeconds"] = age ?? 12,
        ["usage"] = usage ?? new JsonObject { ["fiveHour"] = new JsonObject { ["pct"] = 100 } },
    };

    private static string UsageDoc(params JsonNode?[] rows) =>
        PyJson.Dumps(new JsonObject { ["schemaVersion"] = 1, ["accounts"] = PyJson.Arr(rows) });

    private static JsonObject ImportUsage(AccountsRig rig, string text, double? holdS = null)
    {
        rig.Home.World.In = new StringReader(text);
        return Transfer.ImportUsage(rig.Sw, "-", holdS);
    }

    private static UsageEntry Stored(AccountsRig rig) =>
        rig.Sw.UsageStore.Entries(new Dictionary<string, Identity> { ["1"] = new(Alice, "org-a") })["1"];

    [Fact]
    public void UsageRowsAreMatchedByIdentity()
    {
        using var rig = Source();
        var result = ImportUsage(rig, UsageDoc(Row(Alice, "org-a"), Row("nobody@example.com", ""), Row(Bob, "org-b", "stale")), 300);
        Assert.True(PyJson.Same(result, PyJson.Parse("{\"adopted\": 1, \"kept\": 0, \"skipped\": 2}")));
        Assert.Equal(100, Stored(rig).LastGood!["five_hour"].Get("pct").Num());
        Assert.True(Stored(rig).Held(rig.Home.World.Clock.Time() + 299));
        Assert.Contains("Adopted usage for alice@example.com -> slot 1", rig.Home.Stderr);
        Assert.Contains("Done: 1 adopted, 0 kept, 2 skipped; fetching held for up to 300s", rig.Home.Stderr);
        rig.Home.ClearOutput();
        ImportUsage(rig, UsageDoc(Row(Alice, "org-a", age: 0)), 0);
        Assert.Contains("holds lifted", rig.Home.Stderr);
    }

    [Fact]
    public void ANewerOwnReadingIsReportedAsKept()
    {
        using var rig = Source();
        ImportUsage(rig, UsageDoc(Row(Alice, "org-a", age: 1)));
        rig.Home.ClearOutput();
        ImportUsage(rig, UsageDoc(Row(Alice, "org-a", age: 100)));
        Assert.Contains("Kept slot 1's own reading", rig.Home.Stderr);
    }

    public static TheoryData<string, string> BadUsage() => new()
    {
        { "{\"schemaVersion\": 9, \"accounts\": []}", "schemaVersion" },
        { "{\"schemaVersion\": 1}", "no accounts list" },
        { UsageDoc("nope"), "not an object" },
        { UsageDoc(new JsonObject { ["organizationUuid"] = "" }), "no email" },
        { UsageDoc(Row(Alice, "org-a", age: true)), "usageAgeSeconds" },
        { UsageDoc(Row(Alice, "org-a", age: -1)), "usageAgeSeconds" },
        { UsageDoc(Row(Alice, "org-a")).Replace("\"usageAgeSeconds\": 12", "\"usageAgeSeconds\": Infinity"), "usageAgeSeconds" },
        { UsageDoc(Row(Alice, "org-a", usage: new JsonObject())), "no windows" },
        { UsageDoc(Row(Alice, "org-a"), Row(Alice, "org-a")), "two usage rows" },
    };

    [Theory]
    [MemberData(nameof(BadUsage))]
    public void ABadUsageDocumentWritesNothing(string document, string message)
    {
        using var rig = Source();
        Assert.Contains(message, Assert.Throws<TransferError>(() => ImportUsage(rig, document)).Message);
        Assert.Null(Stored(rig).LastGood);
    }

    // ---- enroll -------------------------------------------------------------------------------

    private static string LoginFolder(AccountsRig rig, string refresh = "sk-ant-ort01-SYNTHETIC-refresh")
    {
        var folder = Path.Combine(rig.Home.Root, "enroll");
        rig.Home.Write(Path.Combine(folder, ".credentials.json"), PyJson.Dumps(new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject
            {
                ["accessToken"] = "sk-ant-oat01-SYNTHETIC-access", ["refreshToken"] = refresh, ["expiresAt"] = Far,
                ["scopes"] = PyJson.Strings(["user:inference"]),
            },
            ["mcpOAuth"] = new JsonObject { ["some-server"] = new JsonObject { ["accessToken"] = "machine-local" } },
        }));
        rig.Home.Write(Path.Combine(folder, ".claude.json"), PyJson.Dumps(new JsonObject
        {
            ["userID"] = "machine-specific",
            ["oauthAccount"] = new JsonObject
            {
                ["emailAddress"] = "enrolled@example.com", ["accountUuid"] = "acc-uuid-1",
                ["organizationUuid"] = "org-uuid-1", ["organizationName"] = "Synthetic Org",
            },
        }));
        return folder;
    }

    [Fact]
    public void TheEnrollEnvelopeStripsMachineState()
    {
        using var rig = new AccountsRig();
        var envelope = Enroll.BuildEnvelope(LoginFolder(rig), 3);
        var account = envelope["accounts"]![0]!.AsObject();
        Assert.Null(envelope["activeAccountNumber"]);
        Assert.Equal(3, account["number"].Int());
        Assert.Equal("enrolled@example.com", account["email"].Str());
        Assert.Equal("org-uuid-1", account["organizationUuid"].Str());
        Assert.Equal(["claudeAiOauth"], account["credentials"]!.AsObject().Select(p => p.Key));
        Assert.Equal(["oauthAccount"], account["config"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void AMissingLoginIsAClearError()
    {
        using var rig = new AccountsRig();
        Assert.Contains("no login found", Assert.Throws<TransferError>(() => Enroll.BuildEnvelope(rig.Home.Cwd, 1)).Message);
        rig.Home.Write(Path.Combine(rig.Home.Cwd, ".credentials.json"), Creds("x"));
        Assert.Contains("no Claude config found", Assert.Throws<TransferError>(() => Enroll.BuildEnvelope(rig.Home.Cwd, 1)).Message);
    }

    [Fact]
    public void EnrollStoresASealedBackupLeavesTheLiveLoginAloneAndOverwritesTheSameSlot()
    {
        using var rig = new AccountsRig(Platform.Windows);
        rig.Home.Write(rig.LiveFile, "{\"untouched\": true}");
        Assert.Equal("enrolled@example.com", Enroll.Run(rig.Sw, LoginFolder(rig)));
        Assert.Equal("{\"untouched\": true}", rig.LiveText());
        Assert.Equal("enrolled@example.com", rig.Accounts()["1"].Get("email").Str());
        Assert.Null(rig.Active());
        Assert.Contains("sk-ant-ort01-SYNTHETIC-refresh", rig.Backup(1, "enrolled@example.com"));
        if (OperatingSystem.IsWindows())
            foreach (var file in Directory.GetFiles(rig.Sw.CredentialsDir, "*.enc"))
                Assert.StartsWith(Dpapi.Prefix, File.ReadAllText(file));
        Enroll.Run(rig.Sw, LoginFolder(rig, "sk-ant-ort01-SYNTHETIC-rotated"));
        Assert.Equal("1", rig.Keys());
        Assert.Contains("sk-ant-ort01-SYNTHETIC-rotated", rig.Backup(1, "enrolled@example.com"));
    }
}
