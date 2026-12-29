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
    public void Every_cli_has_a_tag_and_takes_it_on_its_tab()
    {
        Assert.Equal("c0", AgentWindow.TagOf("claude", 5, "c0b70049-a47f"));
        Assert.Equal("7f", AgentWindow.TagOf("codex", 5, "019a2b3c-0000-7f"));
        Assert.Equal("5e", AgentWindow.TagOf("grok", 5, "5e21"));
        Assert.Null(AgentWindow.TagOf("codex", 5, ""));
        Assert.Equal(2, AgentWindow.TagOf("agy", 48211, "")!.Length);
        var line = TabTags.Line([Win("claude", 5, "c0b7"), Win("codex", 6, "019a"), Win("grok", 7, "5e21"), Win("claude", 0, "aa11"), Win("claude", 5, "c0b7")]);
        Assert.Equal("5 c0 6 9a|! 7 5e", line);
        Assert.Equal(new Dictionary<int, string> { [5] = "c0", [6] = "9a|!", [7] = "5e" }, TabTags.Read(line));
        Assert.Empty(TabTags.Read(""));
    }

    [Fact]
    public void A_chats_name_goes_along_where_the_cli_may_not_say_it()
    {
        var line = TabTags.Line([Win("agy", 5, "x") with { Name = "Assess it | 50% · now" }, Win("claude", 6, "c0b7") with { Name = "Fix the login" }]);
        var read = TabTags.Read(line);
        Assert.Equal((AgentWindow.TagOf("agy", 5, "x"), "Assess it | 50% · now", false), TabTags.Parts(read[5]));
        Assert.Equal(("c0", "", false), TabTags.Parts(read[6])); // Claude Code writes its own
        Assert.Equal(("9a", "", true), TabTags.Parts("9a|!"));
        Assert.Equal("!", TabTags.Parts(TabTags.Read(TabTags.Line([Win("grok", 7, "5e21") with { Name = "!" }]))[7]).Name);
    }

    [Theory]
    [InlineData("Antigravity · me@example.com", null, "Assess it")] // as Shiftbar opened it
    [InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe", null, "Assess it")]
    [InlineData("PowerShell", null, "Assess it")]
    [InlineData("Earlier chat", "Earlier chat", "Assess it")] // another chat in the same window
    [InlineData("My own title", null, "My own title")]
    [InlineData("Working | Assess it", "Assess it", "Working | Assess it")] // the CLI's own
    public void Only_a_tab_without_a_name_gets_the_chats(string title, string? named, string expected) => Assert.Equal(expected, TabTags.Named(title, "Assess it", named));

    [Fact]
    public void A_title_that_turns_is_left_alone()
    {
        Assert.True(TabTags.Turns("\u2807 Finish it | api"));
        Assert.True(TabTags.Turns("[ ! ] Action Required | api"));
        Assert.False(TabTags.Turns("Finish it | api"));
        Assert.False(TabTags.Turns("✳ Fix the login")); // Claude Code's changes once a second
    }
}
