using Shiftbar.Fly;
using Xunit;

namespace Shiftbar.Tests;

public sealed class ReportTests
{
    static readonly string[] Names = ["jdoe", "JDOE-PC", "Jane Doe", "acme-rocket", "Mac mini"];

    static string Out(string line) => Report.Redact(line, Names);

    [Theory]
    [InlineData("switched to jane.doe+work@example.co.uk now", "jane.doe", "example.co.uk")]
    [InlineData("ssh bob@buildbox refused", "bob", "buildbox")]
    [InlineData("open https://claude.ai/oauth?email=jane%40example.com&code=abc123", "jane", "abc123")]
    [InlineData(@"Could not find a part of the path 'C:\Users\jdoe\My Secret Project\a.txt'.", "Secret Project", "jdoe")]
    [InlineData(@"Access to the path 'C:\Users\O'Brien\taxes\2026.xlsx' is denied.", "Brien", "taxes")]
    [InlineData(@"reading D:\clients\Initech merger\notes.md: it is locked", "Initech", "merger")]
    [InlineData("reading /Users/sam/code/startup-x/main.py failed", "sam", "startup-x")]
    [InlineData(@"\\fileserver\share\payroll\june.csv", "fileserver", "payroll")]
    [InlineData(@"~\work\stealth-app", "work", "stealth-app")]
    [InlineData(@"%USERPROFILE%\stealth-app\x", "stealth-app", "x\\")]
    [InlineData(@"in folder clients\initech\api", "initech", "clients")]
    [InlineData("skills dir C--Users-jsmith-Documents-stealth-app gone", "stealth", "jsmith")]
    [InlineData("session title: 1b4e28ba-2fa1-11d2-883f-0016d3cca427 is now \"Fire Bob on Friday\"", "Bob", "1b4e28ba")]
    [InlineData("branch 'feature/layoffs' is checked out", "layoffs", "feature")]
    [InlineData("jdoe on JDOE-PC and Jane Doe's Mac mini for acme-rocket", "jdoe", "acme-rocket")]
    [InlineData("connect 192.168.4.27 or fe80::1c2d:3e4f, or studio.local", "192.168", "studio")]
    [InlineData("token sk-ant-oat01-AbCdEf123456_xyz refused", "sk-ant", "AbCdEf")]
    [InlineData("Authorization: Bearer abcdEFGH1234.ijklMNOP5678", "abcdEFGH", "ijklMNOP")]
    [InlineData("{\"refresh_token\": \"rt-short\"}", "rt-short", "rt-short")]
    [InlineData("key AKIAIOSFODNN7EXAMPLE and ghp_abcdefghijklmnopqrstuvwxyz0123456789", "AKIAIOSF", "ghp_")]
    [InlineData("state=Zm9vYmFyYmF6cXV4MTIzNDU2Nzg5MDAwMA== done", "Zm9vYmFy", "MTIzNDU2")]
    [InlineData("-----BEGIN RSA PRIVATE KEY-----\nMIIEpAIBAAKC\n-----END RSA PRIVATE KEY-----", "MIIEpAIB", "PRIVATE")]
    public void What_names_a_person_or_opens_an_account_is_taken_out(string line, string gone, string alsoGone)
    {
        var said = Out(line);
        Assert.DoesNotContain(gone, said, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(alsoGone, said, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void What_helps_with_a_bug_stays()
    {
        var frame = @"   at Shiftbar.TrayApp.SwitchAsync(Account a) in D:\a\shiftbar\shiftbar\dock\Shiftbar\TrayApp.cs:line 412";
        Assert.Equal("   at Shiftbar.TrayApp.SwitchAsync(Account a) in TrayApp.cs:line 412", Out(frame));
        const string plain = "2026-12-27T10:11:12.1234567+01:00 System.IO.IOException: the engine timed out after 120 s, exit 2; /remote-control typed";
        Assert.Equal(plain, Out(plain));
    }

    [Fact]
    public void The_report_is_short_and_says_only_the_versions_number()
    {
        var settings = new DockSettings { AutoSwitch = true, TakeTurns = true };
        var log = Enumerable.Range(1, 100).SelectMany(i => new[] { $"line {i} of jdoe", "" });
        var said = Report.Build("1.2.3", "Windows 10.0.26300", [("Claude Code", "2.1.40 (Claude Code) at C:\\Users\\jdoe"), ("Codex", null), ("Grok", "")],
            Report.SettingsOn(settings, startsWithComputer: true), log, Names);
        Assert.StartsWith("Shiftbar 1.2.3\nWindows 10.0.26300\nClaude Code: 2.1.40\nCodex: not installed\nGrok: installed, version unknown\nOn: Auto-switch near a limit, ", said);
        Assert.Contains("Start with Windows", said);
        Assert.DoesNotContain("jdoe", said);
        Assert.DoesNotContain("line 60 of", said);
        Assert.Contains("line 61 of <name>", said);
    }

    [Fact]
    public void The_settings_are_named_as_the_panel_names_them()
    {
        var all = new DockSettings
        {
            AutoSwitch = true, CodexLiveSwap = true, ReconnectRemoteControl = true, AutoPrime = true, BrowserFollowsAccount = true, AutoProjectAccount = true,
            ShowAgents = true, TabTags = true, TakeTurns = true, QuotaNotifications = true,
        };
        Assert.Equal([SettingsList.Names.Auto, SettingsList.Names.Codex, SettingsList.Names.Remote, SettingsList.Names.Prime, SettingsList.Names.Browser,
            SettingsList.Names.Folders, SettingsList.Names.Agents, SettingsList.Names.Tabs, SettingsList.Names.Turns, SettingsList.Names.Alerts, SettingsList.Names.Start],
            Report.SettingsOn(all, true));
    }

    [Fact]
    public void The_report_is_shown_over_the_card_and_opens_the_page_only_when_asked() => Fly.Sta(() =>
    {
        var text = Report.Build("0.10.1", "Windows 10.0.26300", [("Claude Code", "2.1.40"), ("Codex", "0.99.0"), ("Grok", null), ("Antigravity", null)],
            Report.SettingsOn(new DockSettings { AutoSwitch = true }, true),
            Enumerable.Range(1, 30).Select(i => $"2026-12-27T10:11:{i:00} remote control: {Guid.NewGuid()} waiting (busy) for ada@example.com"), []);
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            var f = Fly.New();
            f.Render(Fly.Three(), null);
            f.ShowForTest();
            var opened = 0;
            f.ShowReport(text, copied: true, () => opened++);
            f.UpdateLayout();
            Fly.Pump();
            Assert.True(f.ReportPage.Open);
            Assert.Equal((0, Report.Note), (opened, f.ReportPage.Note));
            Assert.DoesNotContain("ada@example.com", f.ReportPage.Said);
            if (Fly.ShotDir is { } dir) Fly.Save(Fly.Framed(f, 2), Path.Combine(dir, $"report-{(dark ? "dark" : "light")}.png"));
            Fly.Click(f.ReportPage.Go);
            Assert.Equal((1, false), (opened, f.ReportPage.Open));
            f.ShowReport(text, copied: false, () => opened++);
            Assert.True(f.HandleKey(System.Windows.Input.Key.Escape));
            Assert.Equal((1, false), (opened, f.ReportPage.Open));
            f.Dispose();
        }
        Palette.ForceDark = null;
    });
}
