using Xunit;

namespace Shiftbar.Tests;

public class KeptWindowsTests
{
    static readonly Account Work = new(1, "work@example.com", true, "ok", null), Side = new(2, "side@example.com", false, "ok", null);
    static Account[] On(int active) => [Work with { Active = active == 1 }, Side with { Active = active == 2 }];
    static LiveSession Window(Account? own = null) => new(10, "s1", @"C:\code\api", own == null ? ResumeStopped.DefaultDir : ResumeStopped.NewProfileDir(own), own?.Number ?? 1, "idle", DateTime.UtcNow);

    static KeptWindows Store(TempDir t) => new(Path.Combine(t.Path, "kept.json"));

    [Fact]
    public void A_window_follows_the_default_login_until_it_is_kept()
    {
        using var t = new TempDir();
        var kept = Store(t);
        Assert.Null(kept.StaysOn(Window(), On(1)));
        Assert.Null(kept.Move(Window(), On(2)));
        kept.Set("s1", new(KeptWindows.HomeOf(Work), DateTime.UtcNow));
        Assert.Equal(1, kept.StaysOn(Window(), On(1))?.Number);
        Assert.Null(kept.Move(Window(), On(1)));                 // its account is still the default login: left where it is
        Assert.Equal(1, kept.Move(Window(), On(2))?.Number);     // the login went elsewhere: it is reopened on its own account
        Assert.Null(kept.Move(Window(Work), On(2)));             // and stays there
        Assert.Null(kept.Move(Window(Work), On(1)));             // whatever the login does next
    }

    [Fact]
    public void The_choice_goes_along_when_the_window_starts_another_conversation()
    {
        using var t = new TempDir();
        var kept = Store(t);
        kept.Follow([Window()]);
        kept.Set("s1", new(KeptWindows.HomeOf(Work), DateTime.UtcNow));
        kept.Follow([Window() with { SessionId = "s2" }, Window() with { Pid = 11, SessionId = "s3" }]);
        Assert.Equal(1, kept.Move(Window() with { SessionId = "s2" }, On(2))?.Number);
        Assert.Null(kept["s3"]);                                 // another window is not touched
        kept.Follow([], _ => true);                              // its record could not be read just now
        kept.Follow([Window() with { SessionId = "s2b" }]);
        Assert.NotNull(kept["s2b"]);
        kept.Follow([]);
        kept.Follow([Window() with { SessionId = "s4" }]);       // the process ended; its number was given to another
        Assert.Null(kept["s4"]);
    }

    [Fact]
    public void A_window_on_its_own_profile_stays_by_itself_and_can_be_sent_back()
    {
        using var t = new TempDir();
        var kept = Store(t);
        Assert.Equal(2, kept.StaysOn(Window(Side), On(1))?.Number);
        Assert.Null(kept.Move(Window(Side), On(1)));
        kept.Set("s1", new(null, DateTime.UtcNow));
        Assert.Null(kept.StaysOn(Window(Side), On(1)));
        Assert.Equal(1, kept.Move(Window(Side), On(1))?.Number); // back on the default login, whoever's that is now
        Assert.Null(kept.Move(Window(), On(1)));
    }

    [Fact]
    public void The_choice_outlives_a_restart_and_an_account_that_is_gone_moves_nothing()
    {
        using var t = new TempDir();
        Store(t).Set("s1", new(KeptWindows.HomeOf(Side), DateTime.UtcNow));
        Store(t).Set("old", new(KeptWindows.HomeOf(Side), DateTime.UtcNow - KeptWindows.Remembered - TimeSpan.FromDays(1)));
        var kept = Store(t);
        Assert.Equal(2, kept.StaysOn(Window(), On(1))?.Number);
        Assert.Null(kept["old"]);
        Assert.Null(kept.Move(Window(), [Work]));
        kept.Set("s1", null);
        Assert.Null(Store(t)["s1"]);
    }

    [Fact]
    public void Only_options_about_how_a_session_runs_go_along() => Assert.Equal(
        ["--dangerously-skip-permissions", "--model", "opus", "--effort=high"],
        KeptWindows.Options(["claude.exe", "--dangerously-skip-permissions", "--resume", "abc", "--model", "opus", "--effort=high", "--fork-session", "fix the bug", "--", "--chrome"]));

    /// What it was not allowed to do goes along with what it was.
    [Fact]
    public void ItsRestrictionsGoAlong() =>
        Assert.Equal(["--dangerously-skip-permissions", "--disallowedTools", "Bash(git push)", "WebFetch", "--add-dir=C:\\x", "--strict-mcp-config"],
            KeptWindows.Options(["claude.exe", "--dangerously-skip-permissions", "--disallowedTools", "Bash(git push)", "WebFetch", "--resume", "abc", "--add-dir=C:\\x", "--strict-mcp-config"]));
}
