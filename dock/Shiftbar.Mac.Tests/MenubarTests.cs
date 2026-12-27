using Shiftbar.Mac;
using Xunit;

namespace Shiftbar.Mac.Tests;

public class MenubarTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    static Window W(double pct, double seconds, string? name = null) => new(pct, Now.AddSeconds(seconds), name);
    static Usage Use(double five = 40, double seven = 20, List<Window>? scoped = null) => new(W(five, 7800), W(seven, 3 * 86400), scoped, null);
    static Snapshot Snap(Usage? usage, string? alias = null, string status = "ok", string email = "someone.verylongname@x.com") =>
        new(1, 1, [new(1, email, true, status, usage, Alias: alias)]);

    [Fact]
    public void SettingsOfABadFileAreTheDefaults()
    {
        using var t = new Temp();
        Assert.Equal(new MenuBarSettings(), MenuBarSettings.Load(t["none.json"]));
        foreach (var text in new[] { "{not json", "[1]" }) Assert.Equal(new MenuBarSettings(), MenuBarSettings.Load(t.Put("s.json", text)));
        var s = MenuBarSettings.Load(t.Put("s.json", """{"title_pct": 5, "title_scoped": "x", "bogus": 1, "show_account_name": false}"""));
        Assert.Equal(("both", false, false), (s.TitlePct, s.TitleScoped, s.ShowAccountName));
    }

    /// The file the Python app wrote is read as it is, and written back under the same names.
    [Fact]
    public void SettingsOfTheOlderAppCarryOver()
    {
        using var t = new Temp();
        var file = t.Put("menubar_settings.json", "{\n  \"show_account_name\": false,\n  \"title_pct\": \"7d\",\n  \"title_scoped\": true,\n  \"auto_switch_enabled\": true\n}");
        var s = MenuBarSettings.Load(file);
        Assert.Equal((false, "7d", true, true), (s.ShowAccountName, s.TitlePct, s.TitleScoped, s.AutoSwitchEnabled));
        s.Save(t["deep", "s.json"]);
        Assert.Equal(s, MenuBarSettings.Load(t["deep", "s.json"]));
        Assert.Contains("\"auto_switch_enabled\": true", File.ReadAllText(t["deep", "s.json"]));
    }

    [Fact]
    public void TitleVariants()
    {
        var s = new MenuBarSettings();
        Assert.Equal("⇄ someone.very* · 40% · 20%", Menubar.Title(Snap(Use()), s, Now));
        Assert.Equal("⇄ work · 40%", Menubar.Title(Snap(Use(), "work"), s with { TitlePct = "5h" }, Now));
        Assert.Equal("⇄ 20%", Menubar.Title(Snap(Use()), s with { ShowAccountName = false, TitlePct = "7d" }, Now));
        Assert.Equal("⇄", Menubar.Title(Snap(Use()), s with { ShowAccountName = false, TitlePct = "off" }, Now));
        Assert.Equal("⇄", Menubar.Title(null, s, Now));
        var scoped = Use(scoped: [W(55, 86400, "Opus")]);
        Assert.Equal("⇄ Opus 55%", Menubar.Title(Snap(scoped), s with { TitleScoped = true, ShowAccountName = false, TitlePct = "off" }, Now));
        Assert.Equal("⇄ a · 42%", Menubar.Title(Snap(Use(41.6), email: "a@x.com"), s with { TitlePct = "5h" }, Now));
    }

    [Fact]
    public void AnAccountWhoseLimitsCannotBeReadShowsNoFiguresElseItsLastReading()
    {
        var s = new MenuBarSettings();
        Assert.Equal("⇄ b", Menubar.Title(Snap(Use(), status: "relogin_required", email: "b@x.com"), s, Now));
        var last = new Snapshot(1, 1, [new(1, "c@x.com", true, "unavailable", null, Use(9))]);
        Assert.Equal("⇄ c · 9% · 20%", Menubar.Title(last, s, Now));
    }

    [Fact]
    public void APassedWeeklyResetShowsNoneUsedAndTheNextBoundary()
    {
        var rolled = Menubar.RollForward(W(90, -86400), Now);
        Assert.Equal((0, Now.AddSeconds(6 * 86400)), (rolled.Pct, rolled.ResetsAt!.Value));
        Assert.Equal("⇄ 40% · 0%", Menubar.Title(Snap(new(W(40, -60), W(90, -86400), null, null)), new() { ShowAccountName = false }, Now));
    }

    [Fact]
    public void SomeoneWithoutClaudeCodeSeesTheirOwnAccount()
    {
        var account = new PanelAccount { Name = "me", Active = true, Meters = [new("5h", null, ""), new("wk", 41.4, "")] };
        Assert.Equal("⇄ me · 41%", Menubar.OtherTitle(account, new()));
        var status = new BackendStatus(1, 0, new(), 0, null, [], [], [new("codex", [new() { Name = "spare" }, account])], "");
        Assert.Equal("⇄ me · 41%", Menubar.TitleOf(status, new(), Now));
        Assert.Equal("⇄", Menubar.TitleOf(null, new(), Now));
    }

    [Fact]
    public void HistoryIsNewestFirstCappedAndSkipsOtherLines()
    {
        var lines = Enumerable.Range(0, 12).Select(i => $"2026-11-0{i % 9 + 1} 10:{i:00}:00,123 - INFO - Switched from account {i} (a@x) to {i + 1} (b@y)").ToList();
        lines.Insert(3, "garbage");
        lines.Add("2026-11-09 11:00:00,000 - INFO - something else");
        var said = Menubar.History(lines);
        Assert.Equal(10, said.Count);
        Assert.Equal("11 (a@x) → 12 (b@y)   2026-11-03 10:11", said[0]);
        Assert.Empty(Menubar.History(["nothing"]));
        Assert.Equal(["a@x → 2   2026-11-03 10:11"], Menubar.History(["2026-11-03 10:11:00,000 - INFO - Switched from account 1 to 2"], new Dictionary<string, string> { ["1"] = "a@x" }));
    }

    [Fact]
    public void TheSignedInAddressIsReadFromClaudesOwnSettings()
    {
        using var t = new Temp();
        Assert.Equal("a@x.com", Menubar.SignedIn(t.Put(".claude.json", """{"oauthAccount":{"emailAddress":"a@x.com"}}""")));
        Assert.Null(Menubar.SignedIn(t.Put(".claude.json", """{"oauthAccount":null}""")));
        Assert.Null(Menubar.SignedIn(t.Put(".claude.json", "{broken")));
        Assert.Null(Menubar.SignedIn(t["none"]));
    }
}
