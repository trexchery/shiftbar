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
    [InlineData("mail jane%2540example.com or jane\\u0040example.org", "example.com", "example.org")]
    [InlineData("to ｊａｎｅ＠ｅｘａｍｐｌｅ．ｃｏｍ sent", "jane", "example")]
    [InlineData("to jane\u200Bdoe@example.com sent", "jane", "doe")]
    [InlineData("\"jane roe\"@example.com is out; jane@[10.0.0.1] too", "roe", "example")]
    [InlineData("josé.ñandú@exämple.de is out", "jos", "mple")]
    [InlineData("eyJhbGciOiJ.eyJzdWIi cut short", "eyJhbG", "eyJzdWI")]
    [InlineData("Authorization: Basic dXNlcjpwdw==", "dXNlcjpw", "dw==")]
    [InlineData("sk-ant-oat01-Ab and ghp_12 and xai-9 and ya29.a0-x", "oat01", "a0-x")]
    [InlineData("Cookie: sessionKey=abc; org=initech", "abc", "initech")]
    [InlineData("hash deadbeefdeadbeef0 of it, call 4915112345678", "deadbeef", "49151")]
    [InlineData(@"C:\\Users\\j.smith\\startup x\\a.txt is missing", "smith", "startup")]
    [InlineData("C%3A%5CUsers%5Cjsmith%5Csecret", "jsmith", "secret")]
    [InlineData("at /data/clients/initech/x", "clients", "initech")]
    [InlineData("in clients/initech now", "clients", "initech")]
    [InlineData("reading Initech merger/notes failed", "Initech", "merger")]
    [InlineData("reading Initech merger.docx failed", "Initech", "merger")]
    [InlineData(@"CORP\jsmith may not", "CORP", "jsmith")]
    [InlineData("could not reach build01.corp.example.com", "build01", "corp")]
    [InlineData("could not reach BUILD01.CORP.EXAMPLE", "BUILD01", "CORP")]
    [InlineData("ssh: connect to host buildbox port 22, tower:8443", "buildbox", "tower")]
    [InlineData("mac 00:1a:2b:3c:4d:5e or 00-1A-2B-3C-4D-5E", "1a:2b", "1A-2B")]
    [InlineData("nothing for Иван Петров or 山田 here", "Иван", "山田")]
    [InlineData("userjdoe2 and Acme_Rocket and acmerocket2", "Acme", "rocket")]
    [InlineData("session title: x is now \"Fire \"Bob\" soon", "Fire", "Bob")]
    [InlineData("could not open 'Bob\u2019s list", "Bob", "list")]
    [InlineData("could not open \u201EBobs Liste\u201C", "Bobs", "Liste")]
    [InlineData("browser: closed 2 window(s) of Bob Work", "Bob", "Work")]
    [InlineData("browser: closing Bob Work failed (x)", "Bob", "Work")]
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

    [Theory]
    [InlineData("remote control: <id> waiting (busy)")]
    [InlineData("System.Net.Http.HttpRequestException: No such host is known. (api.anthropic.com:443)")]
    [InlineData("Shiftbar.EngineException: engine exited 2; cswap.exe is in use, settings.json was not read")]
    public void A_line_that_names_nobody_is_left_as_it_is(string line) => Assert.Equal(line, Out(line));

    [Fact]
    public void A_name_is_known_with_accents_or_without_and_a_common_word_costs_no_more_than_itself()
    {
        Assert.Equal("for <name> and <name>", Report.Redact("for Jose\u0301 and JOSE", ["José"]));
        Assert.Equal("at <name>: the engine said no", Report.Redact("at work: the engine said no", ["work", " ", null, "x"]));
        Assert.Equal("remote control: networked", Report.Redact("remote control: networked", ["work"]));
        Assert.Equal("Shiftbar and Claude", Report.Redact("Shiftbar and Claude", ["shiftbar", "claude"])); // a folder of that name says nothing
        Report.Redact("half a pair \ud83d here", ["\ud83d"]);
    }

    /// The log as it is written: what is not one of its own lines can be anything another program printed.
    [Fact]
    public void Lines_that_are_not_the_logs_own_and_very_long_ones_are_left_out()
    {
        string[] log =
        [
            @"doe\Secret plan", // the tail began in the middle of a line
            "2026-12-27T10:11:12+01:00 System.InvalidOperationException: it failed", "Bob is fired on Friday", "and more of it",
            " ---> System.IO.IOException: disk of jdoe", "   at Shiftbar.TrayApp.<>c__DisplayClass12_0.<<Show>b__0>d.MoveNext() in C:\\a b\\TrayApp.cs:line 4",
            "   at Bobs.Secret(Plan)", "   --- End of inner exception stack trace ---",
            "2026-12-27T10:11:13+01:00 " + new string('a', 3000) + "@example.com",
        ];
        var said = Report.Build("1", "W", [], [], log, Names);
        Assert.EndsWith("""
            Last lines of the log:
            (left out)
            2026-12-27T10:11:12+01:00 System.InvalidOperationException: it failed
            (left out)
             ---> System.IO.IOException: disk of <name>
               at Shiftbar.TrayApp.<>c__DisplayClass12_0.<<Show>b__0>d.MoveNext() in TrayApp.cs:line 4
            (left out)
               --- End of inner exception stack trace ---
            2026-12-27T10:11:13+01:00 (left out)

            """.ReplaceLineEndings("\n"), said);
        var key = new[] { "2026-12-27T10:11:12+01:00 -----BEGIN PRIVATE KEY-----" }.Concat(Enumerable.Repeat("abcdefgh/abcdefgh", 60)).Append("-----END PRIVATE KEY-----");
        Assert.DoesNotContain("abcdefgh", Report.Build("1", "W", [], [], key, Names));
    }

    [Fact]
    public void The_report_is_short_and_says_only_the_versions_number()
    {
        var settings = new DockSettings { AutoSwitch = true, TakeTurns = true };
        var log = Enumerable.Range(1, 100).SelectMany(i => new[] { $"2026-12-27T10:11:12+01:00 line {i} of jdoe", "" });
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
