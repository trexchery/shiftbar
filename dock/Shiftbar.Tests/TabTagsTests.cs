using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public class TabTagsTests
{
    [Theory]
    [InlineData("✳ Fix the login", "c0", "", "c0 ✳ Fix the login")]
    [InlineData("c0 ✳ Fix the login", "c0", "c0", "c0 ✳ Fix the login")] // once
    [InlineData("74 ✳ Fix the login", "c0", "74", "c0 ✳ Fix the login")] // another chat in the same window
    [InlineData("74 c0 ✳ Fix the login", "c0", "74", "c0 ✳ Fix the login")]
    [InlineData("c0 ✳ Fix the login", "", "c0", "✳ Fix the login")] // taken off again
    [InlineData("c0", "c0", "c0", "c0 c0")] // a title that is that word is a title
    public void The_tag_is_first_once_and_the_last_one_goes(string title, string tag, string before, string expected) =>
        Assert.Equal(expected, TabTags.Title(title, tag, before.Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    static AgentWindow Win(string cli, int pid, string session) => new(cli, pid, session, null, null, AgentWindow.Idle, default) { Tag = AgentWindow.TagOf(cli, pid, session) };

    [Fact]
    public void Every_cli_has_a_tag_and_all_but_codex_take_it_on_their_tab()
    {
        Assert.Equal("c0", AgentWindow.TagOf("claude", 5, "c0b70049-a47f"));
        Assert.Equal("7f", AgentWindow.TagOf("codex", 5, "019a2b3c-0000-7f"));
        Assert.Equal("5e", AgentWindow.TagOf("grok", 5, "5e21"));
        Assert.Null(AgentWindow.TagOf("codex", 5, ""));
        Assert.Equal(2, AgentWindow.TagOf("agy", 48211, "")!.Length);
        var line = TabTags.Line([Win("claude", 5, "c0b7"), Win("codex", 6, "019a"), Win("grok", 7, "5e21"), Win("claude", 0, "aa11"), Win("claude", 5, "c0b7")]);
        Assert.Equal("5 c0 7 5e", line);
        Assert.Equal(new Dictionary<int, string> { [5] = "c0", [7] = "5e" }, TabTags.Read(line));
        Assert.Empty(TabTags.Read(""));
    }
}
