// A rotating refresh token is spent once, and its successor is not lost: two programs at the same moment, a
// write that fails right after the answer, Ctrl-C.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public sealed class RefreshSafetyTests
{
    private const string Second = "b@example.com";

    private sealed class Shared : IDisposable
    {
        public TestHome Home { get; } = new(Platform.Windows, fixedClock: false);
        /// <summary>Set when the first token request has arrived.</summary>
        public ManualResetEventSlim Asked { get; } = new();
        /// <summary>The answer waits for this.</summary>
        public ManualResetEventSlim Answer { get; } = new(true);
        public Action? Answering { get; set; }

        public Shared()
        {
            Home.Claude.Managed(1, "a@example.com").Managed(2, Second).Live("a@example.com");
            Home.Server.On(Oauth.UsageUrl, new JsonObject { ["five_hour"] = new JsonObject { ["utilization"] = 5 } });
            Home.Server.On(Oauth.TokenUrl, _ =>
            {
                Asked.Set();
                Answer.Wait(TimeSpan.FromSeconds(60));
                Answering?.Invoke();
                return FakeReply.Json(new JsonObject { ["access_token"] = "at-new", ["refresh_token"] = "rt-new", ["expires_in"] = 3600 });
            });
        }

        public string BackupPath(int number, string email) => Home.Store("credentials", $".creds-{number}-{email}.enc");
        public string Backup(int number, string email) => Dpapi.Unseal(Home.Read(BackupPath(number, email)));
        /// <summary>The same on either system: in the file, or in the made-up Keychain.</summary>
        public string Stored(int number, string email) => File.Exists(BackupPath(number, email)) ? Backup(number, email)
            : Home.Keychain.Data[("claude-swap", $"account-{number}-{email}")];
        public string LivePath => Home.In(".claude", ".credentials.json");
        public int TokenRequests { get { lock (Home.Server.Requests) return Home.Server.Requests.Count(r => r.Url == Oauth.TokenUrl); } }

        public void Run() => Assert.Equal(0, Home.Run("list", "--json").Code);

        /// <summary>Lapse every usage lease and reading, so that the next pass asks again itself.</summary>
        public void LapseLeases()
        {
            var path = Home.Store("cache", "usage.json");
            var data = PyJson.ParseObject(Home.Read(path))!;
            foreach (var (_, row) in data["accounts"]!.AsObject())
            {
                row!["claimUntil"] = 0.0;
                row["claimId"] = null;
                row["fetchedAt"] = null;
                row["nextPollAt"] = null;
            }
            Home.Write(path, PyJson.Dumps(data));
        }

        public void ExpireIdle()
        {
            Home.Write(BackupPath(2, Second), Dpapi.Seal(Made.Creds("2", expiresAt: 1000)));
        }

        public void ExpireLive()
        {
            var text = Made.Creds("1", expiresAt: 1000);
            Home.Write(BackupPath(1, "a@example.com"), Dpapi.Seal(text));
            Home.Write(LivePath, text);
        }

        public void Dispose()
        {
            Answer.Set();
            Home.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoProgramsAtOnceSpendTheGrantOnce(bool active)
    {
        using var shared = new Shared();
        if (active) shared.ExpireLive();
        else shared.ExpireIdle();
        shared.Answer.Reset();
        var failures = new List<Exception>();
        Thread Start()
        {
            var thread = new Thread(() =>
            {
                try { shared.Run(); }
                catch (Exception e) { lock (failures) failures.Add(e); }
            });
            thread.Start();
            return thread;
        }
        var holder = Start();
        Assert.True(shared.Asked.Wait(TimeSpan.FromSeconds(60)), "the first one never asked");
        shared.LapseLeases(); // without the lease, only the consume gate keeps the second away
        var other = Start();
        Thread.Sleep(4000); // inside the first request's own time limit of 6 s (active) or 10 s
        shared.Answer.Set();
        holder.Join();
        other.Join();
        Assert.Empty(failures);
        Assert.Equal(1, shared.TokenRequests);
        var (number, email) = active ? (1, "a@example.com") : (2, Second);
        Assert.Contains("rt-new", shared.Stored(number, email));
        if (active) Assert.Contains("rt-new", shared.Home.Read(shared.LivePath));
        shared.LapseLeases();
        shared.Run();
        Assert.Equal(1, shared.TokenRequests);
    }

    [Fact]
    public void ASuccessorThatCannotBeStoredIsKeptAndNotAskedForAgain()
    {
        if (!OperatingSystem.IsWindows()) return; // an open file refuses being replaced only there
        using var shared = new Shared();
        shared.ExpireIdle();
        FileStream? held = null;
        // the answer is on its way: from now on the backup cannot be replaced
        shared.Answering = () => held = new FileStream(shared.BackupPath(2, Second), FileMode.Open, FileAccess.Read, FileShare.Read);
        try { shared.Run(); }
        finally { held?.Dispose(); }
        Assert.DoesNotContain("rt-new", shared.Backup(2, Second));
        Assert.Equal(1, shared.TokenRequests);

        shared.Answering = null;
        shared.LapseLeases();
        shared.Run();
        Assert.Contains("rt-new", shared.Backup(2, Second)); // adopted from the stash
        Assert.Equal(1, shared.TokenRequests);
    }

    [Fact]
    public void AFailedLiveWriteIsHealedFromTheBackupWithoutASecondGrant()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var shared = new Shared();
        shared.ExpireLive();
        FileStream? held = null;
        shared.Answering = () => held = new FileStream(shared.LivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try { shared.Run(); }
        finally { held?.Dispose(); }
        Assert.Contains("rt-new", shared.Backup(1, "a@example.com")); // the backup was written first
        Assert.DoesNotContain("rt-new", shared.Home.Read(shared.LivePath));

        shared.Answering = null;
        shared.LapseLeases();
        shared.Run();
        Assert.Contains("rt-new", shared.Home.Read(shared.LivePath));
        Assert.Equal(1, shared.TokenRequests);
    }

    // ---- Ctrl-C and a full disk at the worst moment -------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CtrlCWhileALoginIsRenewedStillStoresIt(bool active)
    {
        using var shared = new Shared();
        if (active) shared.ExpireLive();
        else shared.ExpireIdle();
        var pressed = 0;
        shared.Answering = () =>
        {
            pressed++;
            Assert.True(Sys.Shielded);
            shared.Home.World.Interrupt.Cancel();
        };
        shared.Home.Run("list", "--json");
        Assert.Equal(1, pressed);
        var (number, email) = active ? (1, "a@example.com") : (2, Second);
        Assert.Contains("rt-new", shared.Stored(number, email));
        if (active) Assert.Contains("rt-new", shared.Home.Read(shared.LivePath));
        Assert.True(SpinWait.SpinUntil(() => !Sys.Shielded, TimeSpan.FromSeconds(30))); // the tests beside this one shield too, for a moment
    }

    [Fact]
    public void ALiveLoginWhoseBackupCannotBeWrittenStillReachesClaudeAndIsKeptAside()
    {
        using var shared = new Shared();
        shared.ExpireLive();
        var seal = shared.Home.World.Crypt;
        var full = 0;
        shared.Answering = () => full = 1;
        shared.Home.World.Crypt = (bytes, protect) =>
            protect && Interlocked.CompareExchange(ref full, 2, 1) == 1 ? throw new IOException("There is not enough space on the disk") : seal(bytes, protect);
        shared.Home.Run("list", "--json");
        Assert.Contains("rt-new", shared.Home.Read(shared.LivePath));
        Assert.Equal(1, shared.TokenRequests);
        Assert.Equal(2, full); // the write did fail
        Assert.Contains("rt-new", shared.Stored(1, "a@example.com")); // the same look at the accounts healed it from there
    }
}
