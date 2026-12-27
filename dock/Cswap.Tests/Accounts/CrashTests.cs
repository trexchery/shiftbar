// The order of writes: every command that moves logins is killed before each of its writes in turn (and,
// separately, has each single write fail while the rest works). Afterwards the roster still reads, no login
// is gone, and the same command (or a forced switch) finishes the job.
//
// A "write" is a rename over a file, a deletion, or a Keychain change; see Faults.Writes.
using System.Text;
using System.Text.Json.Nodes;
using static Cswap.Tests.AccountsRig;

namespace Cswap.Tests;

public class CrashTests
{
    private const string A = "a@example.com", B = "b@example.com", C = "c@example.com", Me = "me@example.com";

    /// <param name="Seed">The home before the command.</param>
    /// <param name="Act">The command.</param>
    /// <param name="Keep">Refresh tokens (rt-X) that must be somewhere whatever happens.</param>
    /// <param name="Done">What holds after the command ran to its end.</param>
    /// <param name="Replaced">Tokens the command overwrites on purpose: a kill never loses them, a failing
    /// safety copy may (--force goes on without it, and the previous generation is best effort).</param>
    private sealed record Scenario(Platform Platform, Action<AccountsRig> Seed, Action<ClaudeAccountSwitcher> Act,
        string[] Keep, Action<AccountsRig> Done, Action<ClaudeAccountSwitcher>? Again = null, string[]? Replaced = null);

    private static void SetLive(AccountsRig rig, string email, string credentials, string org = "")
    {
        if (rig.Sw.Platform == Platform.MacOS)
        {
            rig.Home.Keychain.Data[(Credentials.ClaudeCodeKeychainService, "tester")] = credentials;
            rig.Home.Write(rig.ClaudeJson, AccountConfig(email, org));
        }
        else rig.MakeLive(email, org, credentials);
    }

    private static string LiveToken(AccountsRig rig) => PyJson.ParseObject(new ClaudeAccountSwitcher().ReadCredentials())!
        ["claudeAiOauth"].Get("refreshToken").Str()!;

    /// <summary>Three accounts; account 1 is live with a token Claude Code rotated since it was saved.</summary>
    private static void ThreeLive(AccountsRig rig)
    {
        rig.Three();
        SetLive(rig, A, Creds("a-rot"));
        rig.SetActive(1);
    }

    private static void OnAccount(AccountsRig rig, int slot, string email, string token)
    {
        Assert.Equal(email, rig.LiveEmail());
        Assert.Equal(token, LiveToken(rig));
        Assert.Equal(slot.ToString(), rig.Active());
    }

    private static void Holds(AccountsRig rig, int slot, string email, string token)
    {
        Assert.Equal(email, rig.Accounts()[slot.ToString()].Get("email").Str());
        Assert.Contains($"\"{token}\"", rig.Backup(slot, email));
        Assert.NotEqual("", rig.ConfigBackup(slot, email));
    }

    private static readonly Dictionary<string, Func<Platform, Scenario>> Scenarios = new()
    {
        ["switch"] = p => new(p, ThreeLive, sw => sw.SwitchTo("2", jsonOutput: true), ["rt-a-rot", "rt-2", "rt-3"],
            rig => { OnAccount(rig, 2, B, "rt-2"); },
            sw => sw.SwitchTo("2", jsonOutput: true, force: true)),
        ["switch from an unmanaged login"] = p => new(p,
            rig => { rig.Three(); SetLive(rig, "zed@example.com", Creds("other")); },
            sw => sw.SwitchTo("2", jsonOutput: true), ["rt-other", "rt-1", "rt-2", "rt-3"],
            rig => OnAccount(rig, 2, B, "rt-2"),
            sw => sw.SwitchTo("2", jsonOutput: true, force: true)),
        ["forced activation"] = p => new(p, ThreeLive, sw => sw.SwitchTo("1", jsonOutput: true, force: true),
            ["rt-1", "rt-2", "rt-3"], rig => OnAccount(rig, 1, A, "rt-1"), Replaced: ["rt-a-rot"]),
        ["switch on a fresh machine"] = p => new(p, rig => rig.Three(), sw => sw.SwitchTo("3", jsonOutput: true),
            ["rt-1", "rt-2", "rt-3"], rig => OnAccount(rig, 3, C, "rt-3")),
        ["add"] = p => new(p, rig => { rig.Three(); SetLive(rig, Me, Creds("me")); }, sw => sw.AddAccount(),
            ["rt-me", "rt-1", "rt-2", "rt-3"], rig => { Holds(rig, 4, Me, "rt-me"); Assert.Equal("4", rig.Active()); }),
        ["add again"] = p => new(p, ThreeLive, sw => sw.AddAccount(), ["rt-a-rot", "rt-2", "rt-3"],
            rig => Holds(rig, 1, A, "rt-a-rot")),
        ["add into another slot"] = p => new(p,
            rig => { rig.Three(); SetLive(rig, B, Creds("b-new")); }, sw => sw.AddAccount(slot: 5),
            ["rt-b-new", "rt-1", "rt-3"],
            rig => { Holds(rig, 5, B, "rt-b-new"); Assert.Equal("1,3,5", rig.Keys()); }),
        ["add over another account"] = p => new(p, rig => { rig.Three(); SetLive(rig, Me, Creds("me")); },
            sw => sw.AddAccount(slot: 2, assumeYes: true), ["rt-me", "rt-1", "rt-3"], rig => Holds(rig, 2, Me, "rt-me")),
        ["add-token"] = p => new(p, ThreeLive, sw => sw.AddAccountFromToken("sk-ant-oat01-NEW", "t@example.com"),
            ["rt-a-rot", "rt-1", "rt-2", "rt-3"],
            rig => Assert.Contains("sk-ant-oat01-NEW", rig.Backup(4, "t@example.com"))),
        ["remove"] = p => new(p, ThreeLive, sw => sw.RemoveAccount("2", assumeYes: true), ["rt-a-rot", "rt-1", "rt-3"],
            rig => Assert.Equal("1,3", rig.Keys()),
            sw => { if (sw.GetSequenceData()!["accounts"]!.AsObject().ContainsKey("2")) sw.RemoveAccount("2", assumeYes: true); }),
        ["swap"] = p => new(p, ThreeLive, sw => sw.SwapAccounts("1", "2"), ["rt-a-rot", "rt-1", "rt-2", "rt-3"],
            rig => { Holds(rig, 1, B, "rt-2"); Holds(rig, 2, A, "rt-1"); Assert.Equal("2", rig.Active()); }),
        // Both slots' files carry the same address. Killed between the two writes, one login is only in .enc.prev,
        // and swapping again deletes that .prev after its commit: the Python engine's behaviour, so only the
        // kill and the failing write are checked here, not a second swap.
        ["swap one email in two organisations"] = p => new(p,
            rig => { rig.Seed(1, A, org: "o1", tag: "x1"); rig.Seed(2, A, org: "o2", tag: "x2"); },
            sw => sw.SwapAccounts("1", "2"), ["rt-x1", "rt-x2"], _ => { }, _ => { }),
        ["move to a free slot"] = p => new(p, ThreeLive, sw => sw.MoveAccount("1", "7"), ["rt-a-rot", "rt-1", "rt-2", "rt-3"],
            rig => { Holds(rig, 7, A, "rt-1"); Assert.Equal("2,3,7", rig.Keys()); Assert.Equal("7", rig.Active()); },
            sw => { if (sw.GetSequenceData()!["accounts"]!.AsObject().ContainsKey("1")) sw.MoveAccount("1", "7"); }),
        ["move onto an account"] = p => new(p, ThreeLive, sw => sw.MoveAccount("1", "3"), ["rt-a-rot", "rt-1", "rt-2", "rt-3"],
            rig => Assert.Equal("1,2,3", rig.Keys()), _ => { }),
        ["import over existing accounts"] = p => new(p, ThreeLive,
            sw => Transfer.ImportAccounts(sw, "<x>", force: true, text: Archive()), ["rt-2", "rt-3", "rt-a-rot"],
            rig => { Holds(rig, 1, A, "rt-a-new"); Holds(rig, 4, "d@example.com", "rt-d-new"); }, Replaced: ["rt-1"]),
    };

    private static string Archive()
    {
        static JsonObject Entry(int number, string email, string tag) => new()
        {
            ["number"] = number, ["email"] = email, ["uuid"] = "uuid-" + email, ["credentials"] = PyJson.Parse(Creds(tag)),
            ["config"] = PyJson.Parse(AccountConfig(email)),
        };
        return PyJson.Dumps(new JsonObject
        {
            ["version"] = 1, ["accounts"] = PyJson.Arr([Entry(1, A, "a-new"), Entry(4, "d@example.com", "d-new")]),
        });
    }

    private static Platform Of(bool mac) => mac ? Platform.MacOS : Platform.Windows;

    public static TheoryData<string, bool> All()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in Scenarios.Keys)
        foreach (var mac in new[] { false, true })
            data.Add(name, mac);
        return data;
    }

    /// <summary>Every text the engine could read a login back from.</summary>
    private static string Everything(AccountsRig rig)
    {
        var all = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(rig.Home.Home, "*", SearchOption.AllDirectories))
        {
            if (file.EndsWith(".lock", StringComparison.Ordinal)) continue; // held, and holds no login
            var text = File.ReadAllText(file);
            if (file.Contains(".enc", StringComparison.Ordinal))
                try { text = Dpapi.Unseal(text); }
                catch (ValueError) { }
            all.AppendLine(text);
        }
        foreach (var value in rig.Home.Keychain.Data.Values) all.AppendLine(value);
        return all.ToString();
    }

    private static void NothingLost(AccountsRig rig, Scenario scenario, string when, bool killed)
    {
        var all = Everything(rig);
        foreach (var token in killed ? [.. scenario.Keep, .. scenario.Replaced ?? []] : scenario.Keep)
            Assert.True(all.Contains($"\"{token}\"", StringComparison.Ordinal), $"{when}: the login {token} is gone");
        Assert.NotNull(new ClaudeAccountSwitcher().GetSequenceData()); // never torn
        var live = rig.Home.In(".claude.json");
        if (File.Exists(live)) Assert.NotNull(PyJson.ParseObject(File.ReadAllText(live)));
    }

    private static AccountsRig Start(Scenario scenario)
    {
        var rig = new AccountsRig(scenario.Platform);
        scenario.Seed(rig);
        return rig;
    }

    private static int Count(Scenario scenario)
    {
        using var rig = Start(scenario);
        var writes = 0;
        using (Faults.Writes(rig.Home, _ => writes++)) scenario.Act(new ClaudeAccountSwitcher());
        scenario.Done(rig);
        return writes;
    }

    [Theory]
    [MemberData(nameof(All))]
    public void KilledBeforeEachWrite(string name, bool mac)
    {
        var scenario = Scenarios[name](Of(mac));
        var writes = Count(scenario);
        Assert.True(writes >= 2, "nothing was written");
        for (var at = 1; at <= writes; at++)
        {
            using var rig = Start(scenario);
            var seen = 0;
            using (Faults.Writes(rig.Home, _ =>
                   {
                       if (++seen >= at) throw new Killed(); // the process is gone: nothing else gets written
                   }))
            {
                try { scenario.Act(new ClaudeAccountSwitcher()); }
                catch (Exception e) when (e is Killed or ClaudeSwitchError or InvalidOperationException) { }
            }
            NothingLost(rig, scenario, $"{name}: killed before write {at} of {writes}", killed: true);
            // Claude's lock folders a killed process leaves are taken over once stale; here they are released.
            (scenario.Again ?? scenario.Act).Invoke(new ClaudeAccountSwitcher());
            NothingLost(rig, scenario, $"{name}: run again after write {at} of {writes}", killed: false);
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void EachWriteFailingAlone(string name, bool mac)
    {
        var scenario = Scenarios[name](Of(mac));
        var writes = Count(scenario);
        for (var at = 1; at <= writes; at++)
        {
            using var rig = Start(scenario);
            var seen = 0;
            using (Faults.Writes(rig.Home, keychain =>
                   {
                       if (++seen != at) return;
                       if (keychain) throw new KeychainError("locked");
                       throw new IOException("disk full");
                   }))
            {
                try { scenario.Act(new ClaudeAccountSwitcher()); }
                catch (Exception e) when (e is IOException or ClaudeSwitchError) { }
            }
            NothingLost(rig, scenario, $"{name}: write {at} of {writes} failed", killed: false);
            // a switch that failed leaves the live login and the account it names in step
            if (name.StartsWith("switch", StringComparison.Ordinal) && rig.LiveEmailOrNull() is { } email)
            {
                var token = LiveToken(rig);
                var expected = email == A ? new[] { "rt-a-rot", "rt-1" } : email == B ? ["rt-2"] : email == C ? ["rt-3"] : ["rt-other"];
                Assert.True(expected.Contains(token), $"write {at} failed: {email} is signed in with {token}");
            }
            (scenario.Again ?? scenario.Act).Invoke(new ClaudeAccountSwitcher());
            NothingLost(rig, scenario, $"{name}: run again after write {at} of {writes} failed", killed: false);
        }
    }

    private sealed class Killed : Exception;

    // ---- a refresh token being spent ------------------------------------------------------------

    private static readonly JsonObject Grant = new() { ["access_token"] = "at-n", ["refresh_token"] = "rt-n", ["expires_in"] = 3600 };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASpentGrantsSuccessorSurvivesAFailingWrite(bool mac)
    {
        var platform = Of(mac);
        static AccountsRig Make(Platform platform)
        {
            var rig = new AccountsRig(platform);
            rig.Three();
            rig.Sw.Store.WriteAccountCredentials("2", B, Creds("2", 1000));
            rig.Home.Server.On(Oauth.TokenUrl, Grant.DeepClone());
            return rig;
        }

        int writes;
        using (var rig = Make(platform))
        {
            var seen = 0;
            using (Faults.Writes(rig.Home, _ => seen++))
                Assert.Null(new ClaudeAccountSwitcher().ConsumeBackupGrant("2", B, Creds("2", 1000)).Error);
            Assert.Contains("rt-n", rig.Backup(2, B));
            writes = seen;
        }
        for (var at = 1; at <= writes; at++)
        {
            using var rig = Make(platform);
            var seen = 0;
            RefreshOutcome outcome;
            using (Faults.Writes(rig.Home, keychain =>
                   {
                       if (++seen != at) return;
                       if (keychain) throw new KeychainError("locked");
                       throw new IOException("disk full");
                   }))
                outcome = new ClaudeAccountSwitcher().ConsumeBackupGrant("2", B, Creds("2", 1000));
            if (rig.Home.Server.Requests.Count == 0) continue; // refused before anything was spent
            Assert.Contains("\"rt-n\"", Everything(rig));
            Assert.NotEqual("unpersisted", outcome.Error);
        }
    }

    [Fact]
    public void ASuccessorThatCannotGoIntoTheSlotIsStashedAndAdoptedLater()
    {
        using var rig = new AccountsRig();
        rig.Three();
        rig.Sw.Store.WriteAccountCredentials("2", B, Creds("2", 1000));
        rig.Home.Server.On(Oauth.TokenUrl, Grant.DeepClone());
        RefreshOutcome outcome;
        using (Faults.FailWrites(rig.Home, path => Path.GetFileName(path) == $".creds-2-{B}.enc"))
            outcome = rig.Sw.ConsumeBackupGrant("2", B, Creds("2", 1000));
        Assert.Equal("transient", outcome.Error);
        Assert.True(outcome.Stashed);
        Assert.Equal(["consume-gate-persist-failed"], rig.StashReasons());
        var again = new ClaudeAccountSwitcher().ConsumeBackupGrant("2", B, Creds("2", 1000));
        Assert.Null(again.Error);
        Assert.Contains("rt-n", again.Credentials);
        Assert.Contains("rt-n", rig.Backup(2, B));
        Assert.Empty(rig.StashReasons());
        Assert.Single(rig.Home.Server.Requests); // no second grant spent
    }

    // ---- two at once ----------------------------------------------------------------------------

    [Fact]
    public void TwoSwitchesAtOnceEndOnOneAccountWithEveryLoginKept()
    {
        using var rig = new AccountsRig(fixedClock: false);
        ThreeLive(rig);
        var failures = new List<Exception>();
        var threads = new[] { "2", "3" }.Select(target => new Thread(() =>
        {
            try { new ClaudeAccountSwitcher().SwitchTo(target, jsonOutput: true); }
            catch (Exception e) { lock (failures) failures.Add(e); }
        })).ToList();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) Assert.True(thread.Join(60_000));
        Assert.Empty(failures);
        var active = rig.Active();
        Assert.Contains(active, new[] { "2", "3" });
        Assert.Equal(active == "2" ? B : C, rig.LiveEmail());
        Assert.Equal("rt-" + active, rig.LiveRefresh());
        foreach (var token in new[] { "rt-a-rot", "rt-2", "rt-3" }) Assert.Contains($"\"{token}\"", Everything(rig));
    }

    [Fact]
    public void ACommandWaitsForTheStoreLockAndThenGivesUp()
    {
        using var rig = new AccountsRig();
        ThreeLive(rig);
        using var other = new FileLock(rig.Sw.LockFile).Enter();
        var before = Everything(rig);
        foreach (var call in new Action[]
                 {
                     () => rig.Sw.SwitchTo("2", jsonOutput: true), () => rig.Sw.SwapAccounts("1", "2"),
                     () => rig.Sw.MoveAccount("1", "5"), () => rig.Sw.SetAlias("1", "x"),
                     () => rig.Sw.RemoveAccount("2", assumeYes: true), () => rig.Sw.SetAccountDisabled("2", true),
                     () => rig.Sw.AddAccount(),
                 })
            Assert.Throws<LockError>(call);
        Assert.Equal(before.Split('\n').Where(l => l.Contains("rt-")), Everything(rig).Split('\n').Where(l => l.Contains("rt-")));
    }
}
