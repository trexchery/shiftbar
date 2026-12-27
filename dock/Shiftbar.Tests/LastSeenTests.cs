using Shiftbar;
using Xunit;

namespace Shiftbar.Tests;

public class LastSeenTests
{
    [Fact]
    public void The_accounts_of_the_last_reading_come_back_each_with_its_app()
    {
        var path = Path.Combine(Path.GetTempPath(), $"last-seen-{Guid.NewGuid():N}.json");
        try
        {
            var claude = Fly.Three(34);
            var codex = claude with { Accounts = [claude.Accounts[1] with { Provider = "codex", Email = "me@example.com" }] };
            LastSeen.Save([("claude", claude), ("codex", codex)], path);
            var back = LastSeen.Load(path);
            Assert.Equal(claude.Accounts.Select(a => (a.Number, a.Email, a.Active, a.Provider, a.Usage?.FiveHour?.Pct)), back["claude"].Accounts.Select(a => (a.Number, a.Email, a.Active, a.Provider, a.Usage?.FiveHour?.Pct)));
            Assert.Equal(("codex", "me@example.com"), (back["codex"].Accounts[0].Provider, back["codex"].Accounts[0].Email));
            File.WriteAllText(path, "{ not json");
            Assert.Empty(LastSeen.Load(path));
        }
        finally { File.Delete(path); }
        Assert.Empty(LastSeen.Load(path));
    }
}
