using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public sealed class BackendSetupTests
{
    [Fact]
    public void The_menu_is_told_what_to_ask_and_only_when_it_is_something_else()
    {
        var said = new List<BackendEvent>();
        var settings = new DockSettings { TakeTurns = true, SetUp = true };
        IReadOnlyList<SetupAccount> accounts = [];
        using var s = new BackendSetup(null!, settings, () => accounts, () => null, () => [], (_, _) => { }, () => { }, () => { }, said.Add);
        s.Look();
        var view = Assert.IsType<SetupEvent>(Assert.Single(said)).View!;
        Assert.Null(view.Now);
        var row = view.Clis!.Rows[0]; // an app without an account, or none at all
        Assert.False(string.IsNullOrEmpty(row.Buttons[0].Do));
        s.Look();
        Assert.Single(said);
        accounts = [new("claude", "a@example.com")];
        s.Look();
        Assert.Equal(2, said.Count);
        Assert.Null(Assert.IsType<SetupEvent>(said[1]).View!.Clis);
        s.Press("signin:codex");
        Assert.Contains(said, x => x is SignInEvent { Cli: "codex" });
    }
}
