// tests/test_follow_logins_race.py: follow_logins under a concurrent switch, and after a post-refresh
// write that timed out.
using System.Text.Json.Nodes;
using static Cswap.Tests.AccountsRig;

namespace Cswap.Tests;

public class FollowLoginsTests
{
    private const long Hour = 3_600_000;
    private const string A = "a@example.com", B = "b@example.com";

    private static long NowMs(AccountsRig rig) => (long)(rig.Home.World.Clock.Time() * 1000);

    private static string Login(string tag, long expires) => PyJson.Dumps(new JsonObject
    {
        ["claudeAiOauth"] = new JsonObject { ["accessToken"] = "at-" + tag, ["refreshToken"] = "rt-" + tag, ["expiresAt"] = expires },
    });

    /// <summary>Account 1 live with a live window; account 2 with a later-expiring login.</summary>
    private static (AccountsRig Rig, string Default, string Profile) Make(long left, bool fixedClock = true)
    {
        var rig = new AccountsRig(fixedClock: fixedClock);
        var expires = NowMs(rig) + left;
        rig.Seed(1, A);
        rig.Seed(2, B);
        rig.Sw.Store.WriteAccountCredentials("1", A, Creds("1", expires));
        rig.MakeLive(A, text: Login("a", expires));
        var profile = rig.SessionWindow(1, A);
        var copy = Paths.Join(profile, ".credentials.json");
        rig.Home.Write(copy, Login("p", expires + 60_000));
        return (rig, rig.LiveFile, copy);
    }

    private static string? Refresh(string path) =>
        PyJson.ParseObject(File.ReadAllText(path))!["claudeAiOauth"].Get("refreshToken").Str();

    private static JsonObject TokenReply() => new()
    {
        ["access_token"] = "at-f", ["refresh_token"] = "rt-f", ["expires_in"] = 8 * 3600,
    };

    [Fact]
    public void ASwitchBetweenReadAndWriteNeverCopiesTheOtherAccountsLogin()
    {
        var (rig, _, profile) = Make(3 * Hour, fixedClock: false); // the other thread really waits for the lock
        using var _1 = rig;
        var sw = rig.Sw;
        var guard = rig.Home.World.PathGuard;
        Thread? switching = null;
        Exception? failure = null;
        rig.Home.World.PathGuard = path =>
        {
            guard?.Invoke(path);
            // The tray's `cswap switch 2` runs right after FollowLogins resolved account 1.
            if (switching is null && path == profile)
            {
                switching = new Thread(() =>
                {
                    try { new ClaudeAccountSwitcher().SwitchTo("2", jsonOutput: true); }
                    catch (Exception e) { failure = e; }
                });
                switching.Start();
                switching.Join(1000);
            }
        };
        sw.FollowLogins();
        Assert.NotNull(switching);
        Assert.True(switching.Join(30_000));
        Assert.Null(failure);
        rig.Home.World.PathGuard = guard;
        Assert.Equal("2", rig.Active()); // the switch did land
        Assert.Contains(Refresh(profile), new[] { "rt-a", "rt-p" }); // never account 2's login in account 1's window
        Assert.DoesNotContain("rt-2", rig.Backup(1, A));
    }

    [Fact]
    public void ATimedOutWriteAfterARefreshIsHealedByTheNextTick()
    {
        var (rig, live, profile) = Make(10 * 60_000); // inside the refresh window
        using var _ = rig;
        rig.Home.World.ClaudeLockTimeoutS = 1;
        var held = Paths.Join(Paths.Parent(profile), ".oauth_refresh.lock");
        var grants = 0;
        rig.Home.Server.On(Oauth.TokenUrl, _ =>
        {
            grants++;
            Directory.CreateDirectory(held); // Claude Code takes its lock while we are away
            return FakeReply.Json(TokenReply());
        });
        Assert.Equal("busy", rig.Sw.FollowLogins().Get("status").Str());
        Assert.Equal("rt-p", Refresh(profile)); // the used generation: only the backup holds rt-f
        Directory.Delete(held);
        Assert.Equal("synced", rig.Sw.FollowLogins().Get("status").Str());
        Assert.Equal(1, grants); // healed from the backup, no second grant consumed
        Assert.Equal("rt-f", Refresh(live));
        Assert.Equal("rt-f", Refresh(profile));
        Assert.False(Session.IsSessionStale(Paths.Parent(profile)));
        // A later tick never writes the older copies back over the backup's generation.
        Assert.Equal("synced", rig.Sw.FollowLogins().Get("status").Str());
        Assert.Contains("rt-f", rig.Backup(1, A));
    }

    [Fact]
    public void ASwitchDuringTheRefreshNeverWritesIntoTheNewAccountsLogin()
    {
        var (rig, live, _) = Make(10 * 60_000);
        using var _1 = rig;
        var switched = false;
        rig.Home.Server.On(Oauth.TokenUrl, _ =>
        {
            // No lock of ours is held during the network refresh: the tray's `cswap switch 2` lands here.
            if (!switched)
            {
                switched = true;
                new ClaudeAccountSwitcher().SwitchTo("2", jsonOutput: true);
            }
            return FakeReply.Json(TokenReply());
        });
        Assert.Equal("alone", rig.Sw.FollowLogins().Get("status").Str());
        Assert.True(switched);
        Assert.Equal("2", rig.Active());
        Assert.NotEqual("rt-f", Refresh(live)); // account 1's new generation never lands in account 2's default login
        Assert.Contains("rt-f", rig.Backup(1, A)); // and is not lost
    }

    /// <summary>Every text the engine could read a login back from.</summary>
    private static string Logins(AccountsRig rig) => string.Join("\n", Directory
        .EnumerateFiles(rig.Home.Home, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".lock", StringComparison.Ordinal))
        .Select(f => f.Contains(".enc", StringComparison.Ordinal) ? Dpapi.Unseal(File.ReadAllText(f)) : File.ReadAllText(f)));

    [Fact]
    public void ARefreshedLoginSurvivesEachWriteOfTheFollowFailing()
    {
        int writes;
        {
            var (rig, _, _) = Make(10 * 60_000);
            using var keep = rig;
            rig.Home.Server.On(Oauth.TokenUrl, TokenReply());
            var seen = 0;
            using (Faults.Writes(rig.Home, _ => seen++)) Assert.Equal("refreshed", rig.Sw.FollowLogins().Get("status").Str());
            writes = seen;
        }
        Assert.True(writes >= 4);
        for (var at = 1; at <= writes; at++)
        {
            var (rig, live, profile) = Make(10 * 60_000);
            using var keep = rig;
            var grants = 0;
            rig.Home.Server.On(Oauth.TokenUrl, _ =>
            {
                grants++;
                return FakeReply.Json(TokenReply());
            });
            var seen = 0;
            using (Faults.Writes(rig.Home, _ =>
                   {
                       if (++seen == at) throw new IOException("disk full");
                   }))
            {
                try { rig.Sw.FollowLogins(); }
                catch (Exception e) when (e is IOException or ClaudeSwitchError) { }
            }
            if (grants > 0) Assert.True(Logins(rig).Contains("\"rt-f\"", StringComparison.Ordinal), $"write {at}: rt-f is gone");
            rig.Sw.FollowLogins(); // the next tick
            rig.Sw.FollowLogins();
            Assert.True(grants <= 1, $"write {at}: {grants} grants");
            Assert.Equal("rt-f", Refresh(live));
            Assert.Equal("rt-f", Refresh(profile));
        }
    }

    [Fact]
    public void AnActiveRefreshWhoseLiveWriteFailsKeepsTheSuccessorAndSpendsNoSecondGrant()
    {
        using var rig = new AccountsRig();
        rig.Three();
        var expired = Creds("1", 1000);
        rig.Sw.Store.WriteAccountCredentials("1", A, expired);
        rig.MakeLive(A, text: expired);
        rig.Home.Server.On(Oauth.TokenUrl, TokenReply());
        using (Faults.FailWritesTo(rig.Home, rig.LiveFile))
        {
            var deferred = rig.Sw.RefreshActive("1", A, "", expired);
            Assert.Null(deferred.Used);
            Assert.Equal(JsonOutput.UsageTokenExpired, deferred.Sentinel);
        }
        Assert.Contains("rt-f", rig.Backup(1, A));
        Assert.Equal("rt-1", rig.LiveRefresh());
        var again = new ClaudeAccountSwitcher().RefreshActive("1", A, "", expired);
        Assert.Contains("rt-f", again.Used);
        Assert.Equal("rt-f", rig.LiveRefresh());
        Assert.Single(rig.Home.Server.Requests);
    }

    [Fact]
    public void AnActiveRefreshTheServerRejectsNamesTheStruckGrantAndTouchesNothing()
    {
        using var rig = new AccountsRig();
        rig.Three();
        var expired = Creds("1", 1000);
        rig.Sw.Store.WriteAccountCredentials("1", A, expired);
        rig.MakeLive(A, text: expired);
        rig.Home.Server.On(Oauth.TokenUrl, new JsonObject { ["error"] = "invalid_grant" }, 400);
        var rejected = rig.Sw.RefreshActive("1", A, "", expired);
        Assert.Equal("invalid_grant", rejected.Error);
        Assert.Equal(SwitcherGate.Fp(expired), rejected.StruckFp);
        Assert.Equal(expired, rig.LiveText());
        Assert.Equal(expired, rig.Backup(1, A));
    }

    [Fact]
    public void AMacFollowsNothing()
    {
        using var rig = new AccountsRig(Platform.MacOS);
        Assert.False(rig.Sw.FollowsLogins());
        Assert.Equal("alone", rig.Sw.FollowLogins().Get("status").Str());
    }
}
