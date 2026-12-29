using Shiftbar.Fly;
using Xunit;

namespace Shiftbar.Tests;

// All accounts, folders and computers in this file are synthetic.

/// What can be done with an account, and the settings, both right in the panel.
public class SheetTests
{
    static void Click(Sheet s, string key, string what)
    {
        var row = s[key]!;
        row.Since = 0; // the question has been read
        if (row.Buttons.FirstOrDefault(b => b.Text == what) is { } button) { button.PerformClick(); return; }
        row.Press(row.Spots.ToList().FindIndex(x => x.Do == what || x.Name == what) is >= 0 and var i ? i : throw new Xunit.Sdk.XunitException($"{key} has no {what}: {string.Join(", ", row.Spots)}"));
    }

    static string[] Keys(Sheet s) => [.. s.Rows.Select(r => r.Is.Key)];
    static string[] Tiles(Sheet s) => [.. s["tiles"]!.Is.Choices.Select(c => c.Text)];
    static readonly ProjectMapping[] Folders = [new(@"D:\work\api", "work@example.com", ""), new(@"D:\work\site", "work@example.com", "")];
    static readonly BrowserChoice[] Profiles = [new("Automatic", "Work", "browser-profile:", true), new("Personal", "", "browser-profile:Profile 1", false)];

    static (AccountTools Tools, List<string> Done) Of(Account a, bool browsers = true)
    {
        var done = new List<string>();
        var t = new AccountTools { Browsers = _ => browsers ? Profiles : null };
        t.Act += (_, what) => done.Add(what);
        t.Show(a, Folders);
        return (t, done);
    }

    static Account Work => Fly.Three().Accounts[1];

    [Fact]
    public void Each_app_offers_what_it_can_do() => Fly.Sta(() =>
    {
        Assert.Equal(["Terminal", "Folders", "Browser", "Rename", "Sign in", "Remove"], Tiles(Of(Work).Tools.Sheet));
        Assert.Equal(["Terminal", "Folders", "Rename", "Sign in", "Remove"], Tiles(Of(Work, browsers: false).Tools.Sheet));
        foreach (var other in ProviderCli.All) Assert.Equal(["Terminal", "Sign in", "Remove"], Tiles(Of(Work with { Provider = other }).Tools.Sheet));
    });

    [Fact]
    public void An_open_account_stands_on_a_card_and_the_others_step_back() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var strip = f.Agents.Strip;
        var (claude, codex) = (strip.Apps.First(), strip.Apps.ElementAt(1));
        Assert.Equal((0, 1.0), (strip.CardOf("codex"), claude.Opacity));
        codex.Fold(true);
        f.UpdateLayout();
        Assert.Equal((1, 0, 1.0), (strip.CardOf("codex"), strip.CardOf("claude"), codex.Opacity));
        Assert.InRange(claude.Opacity, 0.6, 0.8);
        // Its app's only account has nowhere to switch to; one that was left out can come back.
        Assert.Equal(["tiles"], Keys(strip.ToolsOf("codex").Sheet));
        codex.Fold(false);
        claude.Fold(true);
        Assert.Contains("include", Keys(strip.ToolsOf("claude").Sheet));
        claude.Fold(false);
        Assert.Equal((0, 1.0), (strip.CardOf("claude"), codex.Opacity));
        f.Close();
    });

    [Fact]
    public void Nothing_is_removed_by_clicking_twice() => Fly.Sta(() =>
    {
        var (t, done) = Of(Work);
        var tile = t.Sheet["tiles"]!.Spots.Single(s => s.Name == "Remove").At;
        Click(t.Sheet, "tiles", "Remove");
        Assert.Empty(done);
        var row = t.Sheet["remove"]!;
        Assert.Equal("Remove work@example.com?", row.Is.Text);
        double Left(Shiftbar.Fly.Pill p) => System.Windows.Controls.Canvas.GetLeft(p);
        var (keep, remove) = (row.Buttons.Single(b => b.Text == "Keep"), row.Buttons.Single(b => b.Text == "Remove"));
        Assert.True(Left(remove) + remove.Width <= tile.X, "the red one does not lie where the tile was");
        Assert.InRange(Left(keep), tile.X - 6, tile.Right);
        Click(t.Sheet, "remove", "Keep");
        Assert.Empty(done);
        Click(t.Sheet, "tiles", "Remove");
        Click(t.Sheet, "remove", "Remove");
        Assert.Equal(["remove"], done);
        // Fewer tiles: a button of the question lies where the tile was.
        (t, done) = Of(Work, browsers: false);
        foreach (var (what, button) in new[] { ("Remove", "Remove"), ("Sign in", "Open") })
        {
            Click(t.Sheet, "tiles", what);
            var ask = t.Sheet.Rows[^1];
            ask.Buttons.Single(b => b.Text == button).PerformClick(); // the second click of a double click
            Assert.Empty(done);
            t.Show(Work with { UsageStatus = "unavailable" }, Folders); // a refresh leaves the buttons as they are
            Assert.Same(ask, t.Sheet.Rows[^1]);
            t.Leave();
        }
    });

    /// Whose tools are open stays open when another account comes into use.
    [Fact]
    public void A_switch_elsewhere_leaves_the_open_tools_to_their_account() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var (row, tools) = (f.Agents.Strip.Apps.First(), f.Agents.Strip.ToolsOf("claude"));
        row.Fold(true);
        Click(tools.Sheet, "tiles", "Rename");
        tools.Sheet["rename"]!.Box!.Text = "Offi";
        List<Account> now = [.. AgentsPaneTests.Accounts().Accounts.Select(a => a with { Active = a.Number == 1 })];
        f.Render(AgentsPaneTests.Accounts() with { Accounts = now }, null);
        Assert.Equal((2, "Offi"), (tools.Of!.Number, tools.Sheet["rename"]!.Box!.Text));
        row.Fold(false); row.Open(null);
        Assert.Equal(1, row.Opened.Number);
        f.Close();
    });

    /// Hidden with a question open, the accounts-only list is itself again: it shows what is new.
    [Fact]
    public void A_question_does_not_hold_the_list() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = Fly.New();
        f.Render(Fly.Three(), null);
        f.ShowForTest();
        f.ToggleRow(f.Rows().First());
        var sheet = f.ListItems.OfType<Sheet>().Single(s => s.Open);
        Click(sheet, "tiles", "Remove");
        var rows = f.Rows().ToList();
        f.Render(Fly.Three(55), null);
        Assert.NotEqual(rows, f.Rows());
        Assert.NotNull(sheet["remove"]);
        f.Hide();
        Assert.Null(sheet["remove"]);
        f.Close();
    });

    [Fact]
    public void An_account_is_named_and_unnamed_right_there() => Fly.Sta(() =>
    {
        var (t, done) = Of(Work);
        Click(t.Sheet, "tiles", "Rename");
        Assert.True(t.Busy);
        Assert.Equal("work", t.Sheet["rename"]!.Box!.Text);
        t.Sheet["rename"]!.Box!.Text = "Offi";
        t.Show(Work with { UsageStatus = "unavailable" }, Folders); // new usage comes while it is typed
        Assert.Equal("Offi", t.Sheet["rename"]!.Box!.Text);
        Click(t.Sheet, "rename", "Save");
        Click(t.Sheet, "tiles", "Rename");
        t.Sheet["rename"]!.Box!.Text = " ";
        Click(t.Sheet, "rename", "Save");
        Click(t.Sheet, "tiles", "Rename");
        Assert.True(t.Leave()); // Esc
        Assert.False(t.Leave());
        Assert.Equal(["alias:Offi", "alias:"], done);
    });

    [Fact]
    public void Folders_and_browsers_unfold_under_the_tiles() => Fly.Sta(() =>
    {
        var (t, done) = Of(Work);
        Click(t.Sheet, "tiles", "Folders");
        Assert.Equal(["api", "site", "Add a folder"], t.Sheet.Rows.Skip(2).Select(r => r.Is.Text));
        var api = t.Sheet.Rows[2];
        api.Press(0); api.Press(1);
        Click(t.Sheet, "add", "map");
        Click(t.Sheet, "tiles", "Browser");
        Assert.Equal(["Automatic", "Personal"], t.Sheet.Rows.Skip(2).Select(r => r.Is.Text));
        t.Sheet.Rows[3].Press(0);
        Click(t.Sheet, "tiles", "Browser");
        Assert.Equal(["include", "tiles"], Keys(t.Sheet));
        Click(t.Sheet, "tiles", "Terminal");
        Click(t.Sheet, "tiles", "Sign in");
        Click(t.Sheet, "signin", "Open");
        Assert.Equal([@"project-open:D:\work\api", @"project-remove:D:\work\api", "map", "browser-profile:Profile 1", "terminal-folder", "reenroll"], done);
    });

    [Fact]
    public void The_switch_shows_at_once_what_was_asked() => Fly.Sta(() =>
    {
        var (t, done) = Of(Work);
        t.Sheet["include"]!.Press(0);
        Assert.False(t.Sheet["include"]!.Is.On);
        t.Show(Work, Folders); // the engine has not done it yet
        Assert.False(t.Sheet["include"]!.Is.On);
        t.Show(Work with { Disabled = true }, Folders);
        t.Show(Work, Folders); // and is told otherwise
        Assert.True(t.Sheet["include"]!.Is.On);
        t.Sheet["include"]!.Press(0);
        t.Refused();
        Assert.True(t.Sheet["include"]!.Is.On);
        Assert.Equal(["disable", "disable"], done);
    });

    [Fact]
    public void What_the_row_has_no_room_for_is_told_once() => Fly.Sta(() =>
    {
        var now = DateTimeOffset.Now;
        var u = new Usage(new Window(10, now.AddHours(1)), new Window(20, now.AddDays(3)), [new Window(88, now.AddDays(3), "Opus"), new Window(12, null, "Sonnet weekly")], null);
        Assert.Equal("Sonnet 12%", AccountTools.Notes(Work with { Usage = u, Active = false }, now)); // Opus stands in the row
        Assert.Equal("Plus", AccountTools.Notes(new Account(1, "a@example.com", true, "ok", new Usage(null, null, null, null)) { Provider = "codex", Plan = "plus" }, now));
        Assert.Equal("", AccountTools.Notes(new Account(1, "a@example.com", true, "ok", null), now));
    });

    // ---- Settings ----

    static (SettingsList List, List<string> Said) Settings(SettingsNow? now = null)
    {
        var said = new List<string>();
        var l = new SettingsList();
        l.Changed += (k, v) => said.Add($"{k}={v}");
        l.Show(now ?? Now, animate: false);
        return (l, said);
    }

    internal static SettingsNow Now => new()
    {
        Auto = true, AutoAccepted = true, Order = ["claude", "codex", "grok"], Prime = true, Browsers = [("chrome", "Chrome"), ("chrome-canary", "Canary"), ("edge", "Edge"), ("brave", "Brave")], Which = "chrome", Close = true,
        Turns = true, Alerts = true, Start = true, Computers = [new("mini", "Mac mini", 12)], Hosts = ["workshop", "nas"],
    };

    [Fact]
    public void Every_setting_is_a_bar_and_acts_at_once() => Fly.Sta(() =>
    {
        var (l, said) = Settings();
        Assert.Equal(["auto", "prime", "browser", "turns", "alerts", "top", "start"], Keys(l.Sheet));
        Assert.Equal("Claude, then Codex, then Grok", l.Sheet["auto"]!.Is.Note);
        foreach (var k in new[] { "auto", "prime", "browser", "turns", "alerts", "top", "start" }) l.Sheet[k]!.Press(0);
        Assert.Equal(["auto=off", "prime=off", "browser=on", "turns=off", "alerts=off", "top=off", "start=off"], said);
        Assert.False(l.Sheet["prime"]!.Is.On);
        l.Show(Now); // it could not be done
        Assert.True(l.Sheet["prime"]!.Is.On);
    });

    [Fact]
    public void What_changes_files_or_needs_a_word_asks_right_there() => Fly.Sta(() =>
    {
        var (l, said) = Settings(Now with { Auto = false, AutoAccepted = false, Turns = false });
        l.Sheet["turns"]!.Press(0);
        Assert.False(l.Sheet["turns"]!.Is.On);
        Assert.True(l.Sheet["yesturns"]!.Height >= 44, "all of what it says is seen");
        l.Sheet["turns"]!.Press(0); // thought better of it
        Assert.Null(l.Sheet["yesturns"]);
        l.Sheet["auto"]!.Press(0);
        Assert.Empty(said);
        Click(l.Sheet, "yesauto", "Turn on");
        Assert.Equal(["auto=on"], said);
        Assert.Null(l.Sheet["yesauto"]);
        l.Sheet["auto"]!.Press(0); l.Sheet["auto"]!.Press(0); // asked once
        Assert.Equal(["auto=on", "auto=off", "auto=on"], said);
        l.Show(Now with { AutoAccepted = false }); // on since it was for Claude alone
        Click(l.Sheet, "yesauto", "Turn on");
        Assert.Null(l.Sheet["yesauto"]);
        l.Sheet["auto"]!.Press(1);
        l.Reset(); // opened anew: nothing is unfolded, at once
        Assert.Equal(7, l.Sheet.Rows.Count);
    });

    [Fact]
    public void The_order_keeps_one_and_a_delay_of_ones_own_stays() => Fly.Sta(() =>
    {
        var (l, said) = Settings(Now with { Delay = 45 });
        Click(l.Sheet, "auto", "fold:auto");
        Assert.Equal(["auto", "order", "delay", "codex", "prime"], Keys(l.Sheet).Take(5));
        Assert.Equal(["none", "15 s", "30 s", "45 s", "1 min", "5 min"], l.Sheet["delay"]!.Is.Choices.Select(c => c.Text));
        Click(l.Sheet, "order", "Antigravity");
        foreach (var c in new[] { "Antigravity", "Grok", "Codex", "Claude" }) Click(l.Sheet, "order", c);
        Click(l.Sheet, "delay", "1 min");
        Assert.Equal(["order=claude, codex, grok, agy", "order=claude, codex, grok", "order=claude, codex", "order=claude", "delay=60"], said);
        Click(l.Sheet, "auto", "fold:auto");
        Assert.Equal(7, l.Sheet.Rows.Count);
    });

    [Fact]
    public void Another_computer_is_added_and_let_go_and_a_refusal_is_told() => Fly.Sta(() =>
    {
        var (l, _) = Settings();
        var asked = new List<string>();
        l.Adding = h => { asked.Add(h); return Task.FromResult(h == "nas" ? "nas has no Git; install it there first." : null); };
        l.Removing = h => { asked.Add("-" + h); return Task.FromResult<string?>(null); };
        Assert.Equal("so they share this computer and Mac mini", l.Sheet["turns"]!.Is.Note);
        Click(l.Sheet, "turns", "fold:turns");
        Click(l.Sheet, "ssh", "ssh");
        Assert.Empty(asked); // nothing is contacted by being listed
        l.Sheet["host"]!.Box!.Text = "nas";
        Click(l.Sheet, "host", "Connect");
        Assert.Equal("nas has no Git; install it there first.", l.Sheet["says"]!.Is.Note);
        Assert.Equal("nas", l.Sheet["host"]!.Box!.Text); // to be corrected, not typed again
        l.Sheet["hworkshop"]!.Press(0);
        Assert.Null(l.Sheet["says"]);
        Assert.Null(l.Sheet["host"]);
        Click(l.Sheet, "pcmini", "leave:mini");
        Click(l.Sheet, "leavemini", "Keep");
        Assert.Equal(["nas", "workshop"], asked);
        Click(l.Sheet, "pcmini", "leave:mini");
        Click(l.Sheet, "leavemini", "Disconnect");
        Assert.Equal(["nas", "workshop", "-mini"], asked);
    });

    [Fact]
    public void What_becomes_of_the_old_windows_is_in_sight_while_the_browser_follows() => Fly.Sta(() =>
    {
        var (l, said) = Settings(Now with { Browser = true, Close = true });
        Assert.Equal(["browser", "close", "turns"], Keys(l.Sheet).Skip(2).Take(3)); // with nothing unfolded
        l.Sheet["close"]!.Press(0);
        Click(l.Sheet, "browser", "fold:browser");
        Assert.Equal(["browser", "which", "close", "turns"], Keys(l.Sheet).Skip(2).Take(4));
        l.Sheet["browser"]!.Press(0);
        Assert.Null(l.Sheet["close"]);
        Assert.Equal(["close=off", "browser=off"], said);
    });

    [Fact]
    public void Without_a_browser_that_can_do_it_the_switch_stays_off() => Fly.Sta(() =>
    {
        var (l, said) = Settings(Now with { Browsers = [], Browser = true });
        l.Sheet["browser"]!.Press(0);
        Assert.False(l.Sheet["browser"]!.Is.On);
        Assert.Empty(said);
        Assert.Equal("", l.Sheet["browser"]!.Is.Side);
    });

    [Fact]
    public void A_newer_version_stands_over_the_settings() => Fly.Sta(() =>
    {
        var (l, said) = Settings();
        var clicks = 0;
        l.Update += () => clicks++;
        Assert.Null(l.Sheet["newer"]);
        var newer = new Newer("0.11", "0.10.1");
        l.Show(Now with { Newer = newer }, animate: false);
        Assert.Equal(["newer", "auto"], Keys(l.Sheet).Take(2));
        Assert.Equal(("Shiftbar 0.11 is out", "you have 0.10.1"), (l.Sheet["newer"]!.Is.Text, l.Sheet["newer"]!.Is.Note));
        Click(l.Sheet, "newer", "Update");
        Assert.Equal(1, clicks);
        l.Show(Now with { Newer = newer with { Percent = 40 } }, animate: false);
        Assert.Equal(("Updating to Shiftbar 0.11", "downloading, 40%"), (l.Sheet["newer"]!.Is.Text, l.Sheet["newer"]!.Is.Note));
        Assert.Empty(l.Sheet["newer"]!.Buttons);
        l.Show(Now with { Newer = newer with { Percent = 100, Waits = true } }, animate: false);
        Assert.Equal("waits until your switch or sign-in is done", l.Sheet["newer"]!.Is.Note);
        l.Show(Now with { Newer = newer with { Says = "The download did not arrive whole. Try again later." } }, animate: false);
        Assert.Equal("The download did not arrive whole. Try again later.", l.Sheet["newersays"]!.Is.Note);
        Assert.Single(l.Sheet["newer"]!.Buttons);
        l.Show(Now with { Newer = newer with { Installs = false, Says = "This copy was not installed from a release." } }, animate: false);
        Assert.Equal("Download page", l.Sheet["newer"]!.Is.Choices[0].Text);
        Assert.Empty(said);
    });

    /// With FLY_SHOT_DIR set: the gear's mark and the line in its states, dark and light.
    [Fact]
    public void Pictures_of_a_newer_version() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = false;
        Directory.CreateDirectory(dir);
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            var name = dark ? "dark" : "light";
            var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
            f.Newer = true;
            f.Settings.Show(Now);
            f.UpdateLayout();
            Fly.Save(Fly.Framed(f, 1.5), Path.Combine(dir, $"mark-{name}.png"));
            f.ShowSettings();
            foreach (var (state, newer) in new[]
            {
                ("out", new Newer("0.11", "0.10.1")), ("busy", new Newer("0.11", "0.10.1") { Percent = 40 }),
                ("waits", new Newer("0.11", "0.10.1") { Percent = 100, Waits = true }),
                ("failed", new Newer("0.11", "0.10.1") { Says = "A file of Shiftbar is in use or locked, so nothing was changed." }),
                ("page", new Newer("0.11", "0.10.1") { Installs = false, Says = "Shiftbar's folder cannot be written to." }),
            })
            {
                f.Settings.Show(Now with { Newer = newer }, animate: false);
                f.UpdateLayout(); f.UpdateLayout();
                Fly.Save(Fly.Framed(f, 1.5), Path.Combine(dir, $"{state}-{name}.png"));
            }
            f.Close();
        }
        Palette.ForceDark = null;
    });

    /// With FLY_SHOT_DIR set: the browser's line in the settings, folded and unfolded.
    [Fact]
    public void Pictures_of_a_missing_profile() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = false;
        Directory.CreateDirectory(dir);
        var now = Now with
        {
            Browser = true, Browsers = [("chrome", "Chrome"), ("edge", "Edge"), ("brave", "Brave")], Which = "edge",
            BrowserSays = "No Edge profile is set for personal.address.of.somebody@example-company.co.uk. Name one after the address, or pick one under the account's Browser tile.",
        };
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
            f.ShowSettings();
            foreach (var open in new[] { false, true })
            {
                if (open) f.Settings.Reveal("browser");
                f.Settings.Show(now, animate: false);
                f.UpdateLayout(); f.UpdateLayout();
                Fly.Save(Fly.Framed(f, 1.5), Path.Combine(dir, $"settings-missing-{(open ? "open" : "folded")}-{(dark ? "dark" : "light")}.png"));
            }
            f.Close();
        }
        Palette.ForceDark = null;
    });

    // ---- In the panel ----

    /// The accounts, the foot and the panel's size stay; what is long scrolls under the accounts.
    [Fact]
    public void The_settings_stand_under_the_accounts() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var (wide, tall, first) = (f.CardWidth, f.CardHeight, f.Agents.Strip.Apps.First());
        var stood = first.TranslatePoint(default, f.Agents).Y;
        f.Settings.Show(Now);
        f.ShowSettings();
        f.UpdateLayout(); f.UpdateLayout();
        f.ShowAgents(AgentsPaneTests.Busy());
        Assert.True(f.SettingsOpen);
        Assert.DoesNotContain(f.Agents.MachineHeads, m => m.IsVisible);
        Click(f.Settings.Sheet, "turns", "fold:turns");
        f.Settings.Sheet["auto"]!.Press(1);
        f.UpdateLayout(); f.UpdateLayout();
        Assert.Equal((wide, tall, stood), (f.CardWidth, f.CardHeight, first.TranslatePoint(default, f.Agents).Y));
        Assert.True(f.Settings.View.Max > 0);
        var foot = f.Settings.View.TranslatePoint(new(0, f.Settings.View.ActualHeight), f.AgentScroller).Y;
        Assert.InRange(foot, f.AgentScroller.ActualHeight - 1, f.AgentScroller.ActualHeight + 1);
        f.HandleKey(System.Windows.Input.Key.Escape);
        Assert.False(f.SettingsOpen);
        Assert.True(f.Agents.MachineHeads.First().IsVisible);
        f.Close();
    });

    /// Esc takes back what was opened last, one thing at a time.
    [Fact]
    public void Esc_goes_back_one_step_at_a_time() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        f.Settings.Show(Now);
        f.ShowSettings();
        var row = f.Agents.Strip.Apps.First();
        row.Fold(true);
        var tools = f.Agents.Strip.ToolsOf("claude");
        Click(tools.Sheet, "tiles", "Rename");
        Fly.Pump();
        var box = tools.Sheet["rename"]!.Box!;
        Assert.Equal((true, "work"), (box.IsFocused, box.SelectedText)); // to type over at once
        tools.Leave();
        Click(tools.Sheet, "tiles", "Remove");
        void Esc() => f.HandleKey(System.Windows.Input.Key.Escape);
        Esc(); Assert.Equal(("", true), (tools.Mode, tools.Sheet.Open));
        Esc(); Assert.False(tools.Sheet.Open);
        Assert.True(f.SettingsOpen);
        Esc(); Assert.False(f.SettingsOpen);
        Assert.True(f.Visible);
        f.Close();
    });

    /// The accounts alone make room for the settings, and shrink back, the panel's corner still; and each unfolds its tools there too.
    [Fact]
    public void Also_where_only_the_accounts_show() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        Motion.PinNow = 10_000;
        var f = Fly.New();
        f.Render(Fly.Three(), null);
        f.ShowForTest();
        var (tall, right, bottom) = (f.CardHeight, Fly.CardRight(f), Fly.CardBottom(f));
        void Run(double from) { for (var t = from; t <= from + 400; t += 20) { Fly.At(t, f); Assert.Equal(right, Fly.CardRight(f), 1); Assert.Equal(bottom, Fly.CardBottom(f), 1); } }
        f.Settings.Show(Now);
        f.ShowSettings();
        Run(10_000);
        Assert.True(f.CardHeight > tall + 100, $"{f.CardHeight} after {tall}");
        Assert.True(f.Settings.Sheet.IsVisible);
        f.CloseSettings();
        Run(20_000);
        Assert.Equal(tall, f.CardHeight, 1);

        Motion.PinNow = 30_000;
        f.ToggleRow(f.Rows().First());
        Run(30_000);
        var sheet = f.ListItems.OfType<Sheet>().Single();
        Assert.Equal(["include", "tiles"], Keys(sheet));
        Click(sheet, "tiles", "Rename");
        Run(40_000);
        var rows = f.Rows().ToList();
        f.Render(Fly.Three(55), null); // not while a name is typed
        Assert.Equal(rows, f.Rows());
        f.Close();
    });
}
