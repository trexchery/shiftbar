// tests/test_switcher_accounts.py: roster, identifiers, aliases, add / add-token / remove / enable /
// swap / move / purge. Made-up data only.
using System.Text.Json.Nodes;
using static Cswap.Tests.AccountsRig;

namespace Cswap.Tests;

public class SwitcherAccountsTests
{
    private const string A = "a@example.com", B = "b@example.com";

    private static void Answer(AccountsRig rig, string answer) => rig.Home.World.In = new StringReader(answer + "\n");

    // ---- roster -------------------------------------------------------------------------------

    [Fact]
    public void AnAbsentRosterReadsAsNoneAndATornOneThrows()
    {
        using var rig = new AccountsRig();
        File.Delete(rig.Sw.SequenceFile);
        Assert.Null(rig.Sw.GetSequenceData());
        rig.Home.Write(rig.Sw.SequenceFile, "{not json");
        Assert.Throws<ConfigError>(() => rig.Sw.GetSequenceData());
        Assert.Equal("{not json", rig.Home.Read(rig.Sw.SequenceFile)); // never rewritten as empty
    }

    [Fact]
    public void AWriteIsAtomicStampsAndSorts()
    {
        using var rig = new AccountsRig();
        rig.Seed(3, "c@example.com");
        rig.Seed(1, A);
        var data = rig.Roster();
        Assert.Equal("[1,3]", data["sequence"]!.ToJsonString());
        Assert.EndsWith("Z", data.Get("lastUpdated").Str());
        Assert.Empty(Directory.GetFiles(rig.Sw.BackupDir, "*.tmp"));
    }

    [Fact]
    public void ANewSlotIsMaxPlusOneEvenWithGaps()
    {
        using var rig = new AccountsRig();
        Assert.Equal("1", rig.Sw.GetNextAccountNumber());
        rig.Seed(2, B);
        rig.Seed(5, "e@example.com");
        Assert.Equal("6", rig.Sw.GetNextAccountNumber());
    }

    // ---- resolution ---------------------------------------------------------------------------

    [Fact]
    public void NumberThenAliasThenEmail()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A, record: new() { ["alias"] = "work" });
        rig.Seed(2, B);
        Assert.Equal(("2", B, ""), rig.Sw.ResolveAccount("2"));
        Assert.Equal("1", rig.Sw.ResolveAccount("WORK").Slot);
        Assert.Equal("2", rig.Sw.ResolveAccount(B).Slot);
        Assert.Throws<AccountNotFoundError>(() => rig.Sw.ResolveAccount("9"));
        Assert.Throws<AccountNotFoundError>(() => rig.Sw.ResolveAccount("nobody@example.com"));
    }

    [Fact]
    public void TheSameEmailInTwoOrganisationsIsAmbiguous()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A, org: "org-1", record: new() { ["organizationName"] = "Acme" });
        rig.Seed(2, A, org: "org-2");
        Assert.Contains("ambiguous", Assert.Throws<ConfigError>(() => rig.Sw.ResolveAccount(A)).Message);
    }

    [Fact]
    public void AnAmbiguousEmailMayBeChosenFromAList()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A, org: "org-1");
        rig.Seed(2, A, org: "org-2");
        Answer(rig, "2");
        rig.Sw.RemoveAccount(A, assumeYes: true);
        Assert.Equal("1", rig.Keys());
        rig.Seed(2, A, org: "org-2");
        Answer(rig, "7");
        rig.Sw.RemoveAccount(A, assumeYes: true);
        Assert.Contains("Cancelled", rig.Home.Stdout);
        Assert.Equal("1,2", rig.Keys());
        Assert.Throws<ValidationError>(() => rig.Sw.RemoveAccount("not an id", assumeYes: true));
    }

    [Fact]
    public void AliasRules()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.Seed(2, B);
        Assert.Equal(("1", "work"), rig.Sw.SetAlias("1", " Work "));
        Assert.Equal(("1", "work"), rig.Sw.SetAlias("1", "work")); // the owner may set it again
        Assert.Contains("already used", Assert.Throws<ConfigError>(() => rig.Sw.SetAlias("2", "work")).Message);
        foreach (var bad in new[] { "", "123", "-x", "a b" })
            Assert.Throws<ValidationError>(() => rig.Sw.SetAlias("2", bad));
        Assert.Equal([("1", "work", A)], rig.Sw.ListAliases());
        rig.Sw.UnsetAlias("2"); // idempotent
        rig.Sw.UnsetAlias("1");
        Assert.Empty(rig.Sw.ListAliases());
    }

    [Fact]
    public void ChangesRefuseInsideASessionShell()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.Seed(2, B);
        rig.Home.World.Env["CLAUDE_CONFIG_DIR"] = Path.Combine(rig.Sw.BackupDir, "sessions", "1-a_example.com");
        foreach (var call in new Action[]
                 {
                     () => rig.Sw.SetAlias("1", "x"), () => rig.Sw.UnsetAlias("1"), () => rig.Sw.RemoveAccount("1", true),
                     () => rig.Sw.SwitchTo("1", jsonOutput: true), () => rig.Sw.Switch(jsonOutput: true), () => rig.Sw.Purge(),
                     () => rig.Sw.AddAccount(), () => rig.Sw.AddAccountFromToken("sk-ant-oat01-x"),
                     () => rig.Sw.SwapAccounts("1", "2"), () => rig.Sw.MoveAccount("1", "5"),
                 })
            Assert.Contains("session", Assert.Throws<SwitchError>(call).Message);
        Assert.Equal("1,2", rig.Keys());
    }

    // ---- add-token ----------------------------------------------------------------------------

    [Fact]
    public void ASetupTokenAndAnApiKey()
    {
        using var rig = new AccountsRig();
        rig.Sw.AddAccountFromToken("sk-ant-oat01-SYNTH");
        rig.Sw.AddAccountFromToken("sk-ant-api03-SYNTH");
        var data = rig.Roster();
        Assert.Equal("setup-token-1@token.local", data["accounts"]!["1"].Get("email").Str());
        Assert.Equal("api-key-2@token.local", data["accounts"]!["2"].Get("email").Str());
        Assert.Equal("api_key", data["accounts"]!["2"].Get("kind").Str());
        Assert.Null(data["activeAccountNumber"]); // tokens never become the recorded active one
        Assert.Equal("sk-ant-oat01-SYNTH",
            PyJson.ParseObject(rig.Backup(1, "setup-token-1@token.local"))!["claudeAiOauth"].Get("accessToken").Str());
        Assert.Equal("sk-ant-api03-SYNTH", rig.Backup(2, "api-key-2@token.local"));
        Assert.Equal("api_key", rig.Sw.AccountKind("2"));
    }

    [Fact]
    public void ATokenIsReadFromStdinOrTheHiddenPrompt()
    {
        using var rig = new AccountsRig();
        Answer(rig, "  sk-ant-oat01-PIPED  ");
        rig.Sw.AddAccountFromToken("-", email: "p@example.com");
        Assert.Contains("sk-ant-oat01-PIPED", rig.Backup(1, "p@example.com"));
        rig.Home.World.Local<SecretPrompt>().Ask = prompt => prompt == "Token: " ? "sk-ant-oat01-TYPED" : null;
        rig.Sw.AddAccountFromToken("", email: "t@example.com");
        Assert.Contains("sk-ant-oat01-TYPED", rig.Backup(2, "t@example.com"));
        Assert.DoesNotContain("sk-ant", rig.Home.Stdout + rig.Home.Stderr);
    }

    [Fact]
    public void TokenValidation()
    {
        using var rig = new AccountsRig();
        Assert.Contains("empty", Assert.Throws<ValidationError>(() => rig.Sw.AddAccountFromToken("   ")).Message);
        Assert.Contains("email", Assert.Throws<ValidationError>(() => rig.Sw.AddAccountFromToken("sk-ant-oat01-X", "nope")).Message);
        Assert.Throws<ConfigError>(() => rig.Sw.AddAccountFromToken("sk-ant-oat01-X", slot: 0));
        rig.Sw.AddAccountFromToken("sk-ant-oat01-X", "t@example.com");
        Assert.Contains("already exists as an OAuth",
            Assert.Throws<ValidationError>(() => rig.Sw.AddAccountFromToken("sk-ant-api03-Y", "t@example.com")).Message);
    }

    [Fact]
    public void AnExistingEmailIsRefreshedInPlace()
    {
        using var rig = new AccountsRig();
        rig.Sw.AddAccountFromToken("sk-ant-oat01-ONE", "t@example.com");
        rig.Sw.AddAccountFromToken("sk-ant-oat01-TWO", "t@example.com");
        Assert.Equal("1", rig.Keys());
        Assert.Contains("sk-ant-oat01-TWO", rig.Backup(1, "t@example.com"));
    }

    [Fact]
    public void AnOccupiedSlotAsksFirst()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        Answer(rig, "n");
        rig.Sw.AddAccountFromToken("sk-ant-oat01-X", "t@example.com", slot: 1);
        Assert.Equal(A, rig.Accounts()["1"].Get("email").Str());
        rig.Sw.Mappings.Set(rig.Home.Home, A, "");
        rig.Sw.AddAccountFromToken("sk-ant-oat01-X", "t@example.com", slot: 1, assumeYes: true);
        Assert.Equal("t@example.com", rig.Accounts()["1"].Get("email").Str());
        Assert.Empty(rig.Sw.Mappings.Load()); // the displaced identity's mappings go with it
    }

    // ---- add ----------------------------------------------------------------------------------

    [Fact]
    public void AddsTheLiveLoginThenRefreshesInPlace()
    {
        using var rig = new AccountsRig();
        rig.MakeLive("me@example.com", text: Creds("me"));
        rig.Sw.AddAccount(alias: "Main");
        var data = rig.Roster();
        Assert.Equal("me@example.com", data["accounts"]!["1"].Get("email").Str());
        Assert.Equal("main", data["accounts"]!["1"].Get("alias").Str());
        Assert.Equal("1", rig.Active());
        rig.Home.Write(rig.LiveFile, Creds("me2"));
        rig.Sw.AddAccount();
        Assert.Equal("1", rig.Keys());
        Assert.Equal("main", rig.Accounts()["1"].Get("alias").Str());
        Assert.Contains("rt-me2", rig.Backup(1, "me@example.com"));
    }

    [Fact]
    public void AddRefusesWithoutALoginAndForARawApiKey()
    {
        using var rig = new AccountsRig();
        Assert.Contains("No active Claude account", Assert.Throws<ConfigError>(() => rig.Sw.AddAccount()).Message);
        rig.MakeLive("me@example.com", text: "sk-ant-api03-RAW");
        Assert.Contains("add-token", Assert.Throws<ValidationError>(() => rig.Sw.AddAccount()).Message);
        rig.MakeLive("me@example.com", text: "  ");
        Assert.Contains("No credentials", Assert.Throws<CredentialReadError>(() => rig.Sw.AddAccount()).Message);
    }

    [Fact]
    public void AddRefusesACredentialTheOracleGivesToSomeoneElse()
    {
        using var rig = new AccountsRig();
        rig.MakeLive("me@example.com", text: Creds("me"));
        rig.Oracle("someone-else", "other@example.com");
        Assert.Contains("does not belong", Assert.Throws<ConfigError>(() => rig.Sw.AddAccount()).Message);
        Assert.Empty(rig.Accounts());
    }

    [Fact]
    public void AnUnverifiableCredentialOnlyNotices()
    {
        using var rig = new AccountsRig();
        rig.MakeLive("me@example.com", text: Creds("me"));
        rig.Sw.AddAccount(); // the fake endpoint answers nothing
        Assert.Contains("could not verify", rig.Home.Stdout);
        Assert.Equal("me@example.com", rig.Accounts()["1"].Get("email").Str());
    }

    [Fact]
    public void TheSameIdentityInAnotherSlotIsMigrated()
    {
        using var rig = new AccountsRig();
        rig.Seed(2, "me@example.com", record: new() { ["alias"] = "keep" });
        rig.MakeLive("me@example.com", text: Creds("me"));
        rig.Sw.AddAccount(slot: 4, assumeYes: true);
        Assert.Equal("4", rig.Keys());
        Assert.Equal("keep", rig.Accounts()["4"].Get("alias").Str());
        Assert.Equal("", rig.Backup(2, "me@example.com"));
    }

    // ---- remove / enable ----------------------------------------------------------------------

    [Fact]
    public void RemoveDeletesEverythingButKeepsTheLogin()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.Seed(2, B);
        rig.MakeLive(A, text: Creds("live"));
        rig.Sw.Mappings.Set(rig.Home.Home, B, "");
        Answer(rig, "y");
        rig.Sw.RemoveAccount(B);
        Assert.Equal("1", rig.Keys());
        Assert.Equal("", rig.Backup(2, B));
        Assert.False(File.Exists(rig.Sw.ConfigPath("2", B)));
        Assert.Empty(rig.Sw.Mappings.Load());
        Assert.Equal(Creds("live"), rig.LiveText());
    }

    [Fact]
    public void RemoveCancelsUnlessConfirmedAndRefusesUnderALiveWindow()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        Answer(rig, "n");
        rig.Sw.RemoveAccount("1");
        Assert.Equal("1", rig.Keys());
        rig.SessionWindow(1, A);
        Assert.Contains("4242", Assert.Throws<SessionError>(() => rig.Sw.RemoveAccount("1", assumeYes: true)).Message);
        Assert.Equal("1", rig.Keys());
        Assert.NotEqual("", rig.Backup(1, A));
    }

    [Fact]
    public void UnreadableSessionRecordsRefuseToo()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        var profile = rig.Sw.SessionDir("1", A);
        rig.Home.Write(Paths.Join(profile, "sessions", "4242.json"), "{torn");
        rig.Home.World.Pids = new OnlyPids(4242);
        Assert.Contains("could not be read", Assert.Throws<SessionError>(() => rig.Sw.RemoveAccount("1", assumeYes: true)).Message);
    }

    [Fact]
    public void WhatWasSaidInAProfileOutlivesItsAccountAndMovesWithIt()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        var talk = Paths.Join("projects", "p", "talk.jsonl");
        rig.Home.Write(Paths.Join(rig.Sw.SessionDir("1", A), talk), "said");
        rig.Home.Write(Paths.Join(rig.Sw.SessionDir("1", A), ".credentials.json"), "{}");
        rig.MakeLive(A);
        rig.Sw.AddAccount(slot: 3);
        Assert.False(Directory.Exists(rig.Sw.SessionDir("1", A)));
        Assert.Equal("said", rig.Home.Read(Paths.Join(rig.Sw.SessionDir("3", A), talk)));
        rig.Home.Write(Paths.Join(rig.Sw.SessionDir("3", A), ".credentials.json"), "{}");
        rig.Sw.RemoveAccount("3", assumeYes: true);
        Assert.Equal("said", rig.Home.Read(Paths.Join(rig.Sw.SessionDir("3", A), talk)));
        Assert.False(File.Exists(Paths.Join(rig.Sw.SessionDir("3", A), ".credentials.json")));
    }

    [Fact]
    public void RemovingAProfileNeverFollowsItsLinksIntoTheSharedFolder()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        var shared = rig.Home.In(".claude", "projects");
        rig.Home.Write(Paths.Join(shared, "history.jsonl"), "keep me");
        var profile = rig.Sw.SessionDir("1", A);
        Directory.CreateDirectory(profile);
        Junction(Paths.Join(profile, "projects"), shared);
        rig.Sw.RemoveAccount("1", assumeYes: true);
        Assert.False(Directory.Exists(profile));
        Assert.Equal("keep me", rig.Home.Read(Paths.Join(shared, "history.jsonl")));
    }

    /// <summary>A folder link that needs no privilege: a junction on Windows, a symbolic link elsewhere.</summary>
    private static void Junction(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var info = new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Guard.OriginalEnv["SystemRoot"], "System32", "cmd.exe"), ["/c", "mklink", "/J", link, target])
        {
            RedirectStandardOutput = true, UseShellExecute = false,
        };
        using var process = System.Diagnostics.Process.Start(info)!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public void DisableAndEnableAreIdempotentAndLeaveTheRotation()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.Seed(2, B);
        Assert.Equal(["1", "2"], rig.Sw.SwitchableAccountNumbers());
        rig.Sw.SetAccountDisabled("2", true);
        Assert.True(rig.Accounts()["2"].Get("disabled").Bool());
        Assert.Equal(["1"], rig.Sw.SwitchableAccountNumbers());
        Assert.Equal(["2"], rig.Sw.DisabledAccountNumbers());
        Assert.True(rig.Sw.IsAccountDisabled("2"));
        var before = File.ReadAllText(rig.Sw.SequenceFile);
        rig.Home.Clock.Advance(5);
        rig.Sw.SetAccountDisabled("2", true);
        Assert.Contains("already disabled", rig.Home.Stdout);
        Assert.Equal(before, File.ReadAllText(rig.Sw.SequenceFile));
        rig.Sw.SetAccountDisabled("2", false);
        Assert.False(rig.Accounts()["2"]!.AsObject().ContainsKey("disabled"));
        Assert.Equal(["1", "2"], rig.Sw.SwitchableAccountNumbers());
    }

    // ---- swap / move --------------------------------------------------------------------------

    [Fact]
    public void SwapExchangesRecordsMaterialAndActive()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A, record: new() { ["alias"] = "first" });
        rig.Seed(2, B);
        rig.SetActive(1);
        Assert.Equal((1L, 2L), rig.Sw.SwapAccounts("1", "2"));
        var data = rig.Roster();
        Assert.Equal(B, data["accounts"]!["1"].Get("email").Str());
        Assert.Equal("first", data["accounts"]!["2"].Get("alias").Str());
        Assert.Equal("2", rig.Active());
        Assert.Contains("rt-2", rig.Backup(1, B));
        Assert.Contains("rt-1", rig.Backup(2, A));
        Assert.Equal("", rig.Backup(1, A));
        Assert.Equal(B, PyJson.ParseObject(rig.ConfigBackup(1, B))!["oauthAccount"].Get("emailAddress").Str());
    }

    [Fact]
    public void ASwapOfOneEmailInTwoOrganisations()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A, org: "o1", tag: "x1");
        rig.Seed(2, A, org: "o2", tag: "x2");
        rig.Sw.SwapAccounts("1", "2");
        Assert.Contains("rt-x2", rig.Backup(1, A));
        Assert.Contains("rt-x1", rig.Backup(2, A));
        Assert.Equal("o2", rig.Accounts()["1"].Get("organizationUuid").Str());
    }

    [Fact]
    public void AFailedSwapRestoresBothSlots()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.Seed(2, B);
        using (Faults.FailWritesTo(rig.Home, rig.Sw.SequenceFile))
            Assert.ThrowsAny<IOException>(() => rig.Sw.SwapAccounts("1", "2"));
        Assert.Contains("rt-1", rig.Backup(1, A));
        Assert.Contains("rt-2", rig.Backup(2, B));
        Assert.Equal("", rig.Backup(1, B));
        Assert.Equal(A, rig.Accounts()["1"].Get("email").Str());
    }

    [Fact]
    public void SwapRefusals()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.Seed(2, B);
        Assert.Contains("itself", Assert.Throws<ValidationError>(() => rig.Sw.SwapAccounts("1", A)).Message);
        rig.SessionWindow(2, B, 7);
        Assert.Throws<SessionError>(() => rig.Sw.SwapAccounts("1", "2"));
        Assert.Equal(A, rig.Accounts()["1"].Get("email").Str());
    }

    [Fact]
    public void MoveToAnEmptyAnOccupiedTheSameAndAnInvalidSlot()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.Seed(2, B);
        rig.SetActive(1);
        Assert.Equal((1L, 5L, false), rig.Sw.MoveAccount("1", "05"));
        Assert.Equal("2,5", rig.Keys());
        Assert.Equal("5", rig.Active());
        Assert.Contains("rt-1", rig.Backup(5, A));
        Assert.Equal("", rig.Backup(1, A));
        Assert.Equal((5L, 5L, false), rig.Sw.MoveAccount("5", "5"));
        Assert.Equal((5L, 2L, true), rig.Sw.MoveAccount("5", "2"));
        Assert.Equal(A, rig.Accounts()["2"].Get("email").Str());
        foreach (var bad in new[] { "0", "x", "100" })
            Assert.Throws<ValidationError>(() => rig.Sw.MoveAccount("2", bad));
    }

    // ---- purge --------------------------------------------------------------------------------

    [Fact]
    public void PurgeNeedsAYesAndSparesTheLiveLogin()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.MakeLive(A, text: Creds("live"));
        Answer(rig, "n");
        rig.Sw.Purge();
        Assert.True(Directory.Exists(rig.Sw.BackupDir));
        Answer(rig, "y");
        rig.Sw.Purge();
        Assert.False(Directory.Exists(rig.Sw.BackupDir));
        Assert.Equal(Creds("live"), rig.LiveText());
    }

    [Fact]
    public void PurgeRefusesWhileASessionRuns()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        rig.SessionWindow(1, A);
        Answer(rig, "y");
        Assert.Contains("Live session", Assert.Throws<SessionError>(() => rig.Sw.Purge()).Message);
        Assert.NotEqual("", rig.Backup(1, A));
    }

    [Fact]
    public void PurgeRefusesWhileAnotherCliIsOpenAsOneAccount()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A);
        var home = Path.Combine(rig.Sw.BackupDir, "providers", "codex", "homes", "2");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".pid"), Environment.ProcessId.ToString());
        File.WriteAllText(Path.Combine(home, "auth.json"), "{}");
        Answer(rig, "y");
        Assert.Contains("codex 2", Assert.Throws<SessionError>(() => rig.Sw.Purge()).Message);
        Assert.True(File.Exists(Path.Combine(home, "auth.json")));
        Assert.NotEqual("", rig.Backup(1, A));
        File.WriteAllText(Path.Combine(home, ".pid"), "0"); // one that ended without cleaning up holds nothing back
        rig.Sw.Purge();
        Assert.False(Directory.Exists(rig.Sw.BackupDir));
    }

    // ---- unclaimed, mappings and accessors ------------------------------------------------------

    [Fact]
    public void UnclaimedListsAndDeletesOneEntry()
    {
        using var rig = new AccountsRig();
        Assert.True(rig.Sw.Unclaimed());
        Assert.Contains("No unclaimed credential entries", rig.Home.Stdout);
        var id = rig.Sw.Stash(Creds("x"), "foreign", "2");
        rig.Home.ClearOutput();
        rig.Sw.Unclaimed();
        Assert.Equal($"{id}  slot 2  foreign\n", rig.Home.Stdout);
        Assert.False(rig.Sw.Unclaimed("nope"));
        Assert.Contains("Error: no unclaimed entry nope", rig.Home.Stderr);
        Assert.True(rig.Sw.Unclaimed(id));
        Assert.Empty(rig.Sw.ListUnclaimedCredentials());
    }

    [Fact]
    public void SlotForDirectory()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A, org: "o1");
        rig.Sw.Mappings.Set(rig.Home.Cwd, A, "o1");
        Assert.Equal(("1", A), rig.Sw.SlotForDirectory(Path.Combine(rig.Home.Cwd, "sub")));
        Assert.Equal((null, null), rig.Sw.SlotForDirectory(rig.Home.Root));
        rig.Sw.Mappings.Set(rig.Home.Cwd, "gone@example.com", "");
        Assert.Equal((null, "gone@example.com"), rig.Sw.SlotForDirectory(rig.Home.Cwd));
    }

    [Fact]
    public void IdentityAccessors()
    {
        using var rig = new AccountsRig();
        rig.Seed(1, A, org: "o1", record: new() { ["kind"] = "api_key" });
        Assert.True(PyJson.Same(rig.Sw.AccountIdentity("1"),
            new JsonObject { ["email"] = A, ["organizationUuid"] = "o1", ["uuid"] = "uuid-" + A }));
        Assert.Equal("api_key", rig.Sw.AccountKind("1"));
        Assert.Equal("", rig.Sw.AccountEmail("9"));
        Assert.False(rig.Sw.HasLiveLogin());
        rig.MakeLive(A, "o1");
        Assert.True(rig.Sw.HasLiveLogin());
        Assert.Equal("1", rig.Sw.CurrentAccountNumber());
    }

    [Fact]
    public void TheFirstRunOffersToAddTheLogin()
    {
        using var rig = new AccountsRig();
        rig.Sw.FirstRunPrompt(); // no login: no question
        Assert.Equal("", rig.Home.Stdout);
        rig.MakeLive(A);
        Answer(rig, "n");
        rig.Sw.FirstRunPrompt();
        Assert.Empty(rig.Accounts());
        Answer(rig, "");
        rig.Sw.FirstRunPrompt();
        Assert.Equal("1", rig.Keys());
    }
}
