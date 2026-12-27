using System.Text.Json;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public sealed class BackendSetupTests
{
    [Fact]
    public void The_menu_is_told_what_to_ask_and_only_when_it_is_something_else()
    {
        var said = new List<JsonElement>();
        var settings = new DockSettings { TakeTurns = true, SetUp = true };
        IReadOnlyList<SetupAccount> accounts = [];
        using var s = new BackendSetup(null!, settings, () => accounts, () => null, () => [], (_, _) => { }, () => { }, () => { }, x => said.Add(JsonSerializer.SerializeToElement(BackendHost.Said(x))));
        s.Look();
        var view = Assert.Single(said).GetProperty("view");
        Assert.Equal(("setup", JsonValueKind.Null), (said[0].GetProperty("event").GetString(), view.GetProperty("now").ValueKind));
        var row = view.GetProperty("clis").GetProperty("rows")[0]; // an app without an account, or none at all
        Assert.False(string.IsNullOrEmpty(row.GetProperty("buttons")[0].GetProperty("do").GetString()));
        s.Look();
        Assert.Single(said);
        accounts = [new("claude", "a@example.com")];
        s.Look();
        Assert.Equal(2, said.Count);
        Assert.Equal(JsonValueKind.Null, said[1].GetProperty("view").GetProperty("clis").ValueKind);
        s.Press("signin:codex");
        Assert.Contains(said, x => x.GetProperty("event").GetString() == "signin" && x.GetProperty("cli").GetString() == "codex");
    }
}
