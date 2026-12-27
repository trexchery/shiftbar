using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shiftbar.Fly;
using Xunit;
using Xunit.Abstractions;
using WPoint = System.Windows.Point;
using WRect = System.Windows.Rect;
using WSize = System.Windows.Size;

namespace Shiftbar.Tests;

// All accounts in this file are synthetic.

/// What the tests pin about the machine they run on, so they prove the same thing on any display: a small CI screen would
/// otherwise cap the flyout at 80% of its height. PG_TEST_WORKAREA_HEIGHT overrides the pinned 1080 px (at 100%).
static class RenderPins
{
    internal static int WorkAreaHeight => int.TryParse(Environment.GetEnvironmentVariable("PG_TEST_WORKAREA_HEIGHT"), out var h) ? h : Ui.S(1080);
}

/// The WPF flyout's helpers: an STA thread with a dispatcher, an off-screen flyout, pictures, synthetic accounts.
static class Fly
{
    public static void Sta(Action body)
    {
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception e) { failure = e; }
            finally { Motion.PinNow = null; Motion.PinEnabled = null; Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// Runs what the dispatcher has queued (layout, render, input), as the app's loop would between frames.
    public static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    /// Pumps until `done`, to a generous deadline: a loaded runner is slow, never wrong.
    public static bool Until(Func<bool> done, int ms = 15000)
    {
        var end = Environment.TickCount64 + ms;
        for (Pump(); !done(); Pump())
        {
            if (Environment.TickCount64 > end) return false;
            Thread.Sleep(5);
        }
        return true;
    }

    /// An off-screen flyout on a pinned work area, held open (another window taking focus must not hide it).
    public static Flyout New(int? workAreaHeight = null) =>
        new() { WorkAreaHeight = workAreaHeight ?? RenderPins.WorkAreaHeight, HoldOpen = 1, TestCorner = new System.Drawing.Point(-20000, -20000) };

    /// The clock pinned at `ms`, then every running step and a layout: the frame the screen would show at that moment.
    public static void At(double ms, System.Windows.UIElement root)
    {
        Motion.PinNow = ms;
        Frames.TickNow();
        root.UpdateLayout();
    }

    public static Snapshot Three(double fiveHourWork = 92)
    {
        var now = DateTimeOffset.UtcNow;
        Window W(double p, double hours, string? name = null) => new(p, now.AddHours(hours), name);
        return new Snapshot(1, 2,
        [
            new Account(1, "personal@example.com", false, "ok", new Usage(W(34, 2.2), W(58, 50), null, null)),
            new Account(2, "work@example.com", true, "ok", new Usage(W(fiveHourWork, 1.1), W(71, 30), [W(88, 70, "Opus")], null), Alias: "work"),
            new Account(3, "side@example.com", false, "token_expired", null, LastGoodUsage: new Usage(W(5, 4), W(12, 90), null, null), Disabled: true),
        ]);
    }

    /// The element as it is drawn, at `scale` (2: a 200% display).
    public static BitmapSource Picture(System.Windows.FrameworkElement el, double scale = 1)
    {
        double w = el.ActualWidth, h = el.ActualHeight;
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(w * scale), (int)Math.Ceiling(h * scale), 96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
        var dv = new System.Windows.Media.DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(new System.Windows.Media.VisualBrush(el) { Stretch = System.Windows.Media.Stretch.None, AlignmentX = System.Windows.Media.AlignmentX.Left, AlignmentY = System.Windows.Media.AlignmentY.Top },
                null, new WRect(0, 0, w, h));
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    /// The card with `pad` around it, its shadow and its motion included: the window's whole picture, cut to the card.
    public static BitmapSource Framed(Flyout f, double scale = 1, double pad = 24)
    {
        var root = f.RootElement;
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale), 96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(root);
        // Fixed to the tray corner (the card's place when still), so its rise shows.
        double w = f.CardWidth + 12 + pad, h = f.CardHeight + 12 + pad + 20;
        var r = new WRect(root.ActualWidth - w, root.ActualHeight - h, w, h);
        r.Intersect(new WRect(0, 0, root.ActualWidth, root.ActualHeight));
        var crop = new CroppedBitmap(rtb, new System.Windows.Int32Rect((int)(r.X * scale), (int)(r.Y * scale), (int)(r.Width * scale), (int)(r.Height * scale)));
        crop.Freeze();
        return crop;
    }

    public static void Save(BitmapSource b, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(b));
        using var f = File.Create(path);
        enc.Save(f);
    }

    /// Where pictures go when FLY_SHOT_DIR is set (the design board); null otherwise.
    public static string? ShotDir => Environment.GetEnvironmentVariable("FLY_SHOT_DIR") is { Length: > 0 } d ? d : null;

    public static IEnumerable<string> Sections(Flyout f) => f.ListItems.Cast<System.Windows.UIElement>().Select(i => i is AccountsTop a ? a.Title : i is System.Windows.Controls.TextBlock { Tag: "section" } t ? t.Text : null).OfType<string>();

    /// Screen bottom of the card, in device-independent pixels of the window.
    public static double CardBottom(Flyout f) => f.CardElement.TranslatePoint(new WPoint(0, f.CardHeight), f.RootElement).Y;
    public static double CardRight(Flyout f) => f.CardElement.TranslatePoint(new WPoint(f.CardWidth, 0), f.RootElement).X;

    public static void Click(Shiftbar.Fly.Pill p)
    {
        var down = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = System.Windows.UIElement.MouseLeftButtonDownEvent };
        p.RaiseEvent(down);
        p.PerformClick();
    }
}

[Collection("flyout")] // Palette.ForceDark and the pinned clock are process-wide or per thread: one flyout test at a time
public class FlyoutTests(ITestOutputHelper output)
{
    // ---- Content ----

    /// The unseen start-up showing is not "open": a tray click during it opens the flyout instead of dismissing it.
    [Fact]
    public void PrewarmIsNotOpen() => Fly.Sta(() =>
    {
        var form = Fly.New();
        form.Render(Fly.Three(), null);
        form.Prewarm();
        Assert.True(form.IsVisible);
        Assert.False(form.Visible);
        Fly.Pump();
        Assert.False(form.IsVisible);
        form.Dispose();
    });

    /// A key goes to a WinForms menu open over the flyout, not to the account list under it.
    [Fact]
    public void KeysWaitWhileAMenuIsOpen() => Fly.Sta(() =>
    {
        var form = Fly.New();
        form.Render(Fly.Three(), null);
        form.ShowForTest();
        using var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("item");
        Flyout.TrackMenu(menu);
        menu.Opacity = 0;
        menu.Show(0, 0);
        Assert.True(Flyout.MenuOpen);
        Assert.False(form.HandleKeyIfNoMenu(System.Windows.Input.Key.Down));
        menu.Close();
        Assert.False(Flyout.MenuOpen);
        Assert.True(form.HandleKeyIfNoMenu(System.Windows.Input.Key.Down));
        form.Dispose();
    });

    /// The flyout lays out a realistic snapshot: the summary and refresh states, three slim rows, an expanded row, settings.
    [Fact]
    public void DashboardRendersAccounts() => Fly.Sta(() =>
    {
        var snap = Fly.Three();
        var form = Fly.New();
        form.Render(snap, null);
        const string summary = "2 of 3 accounts have room · next reset in 1h"; // #3 is excluded; the soonest 5-hour reset is #2's
        form.SetStatus("12:00");
        Assert.StartsWith(summary, form.StatusText);
        form.SetStatus(Flyout.Updating);
        Assert.StartsWith(summary, form.StatusText); // updating lives in the refresh button's tip
        Assert.Contains("updating", form.RefreshTip);
        form.SetStatus(Flyout.Offline);
        Assert.StartsWith("offline · " + summary, form.StatusText);
        Assert.True(form.BestEnabled, "personal (58%) has more room than work (92%): Use best is on");
        form.SetStatus("12:00");
        form.ShowForTest();
        Assert.InRange(form.CardHeight, 200, 360); // three bars
        Assert.Equal([62.0, 32, 32], form.Rows().Select(r => r.ActualHeight));
        Assert.Equal(["Claude"], Fly.Sections(form));
        Assert.Equal(Flyout.ListWidth, form.CardWidth);

        // A refresh while hidden leaves it hidden.
        form.Hide();
        form.Render(snap with { Accounts = [.. snap.Accounts.Skip(1)] }, null);
        Fly.Pump();
        Assert.False(form.IsVisible);
        form.ShowForTest();
        form.Render(snap, null);
        form.UpdateLayout();

        var row = form.Rows().First();
        row.SetExpanded(true, animate: false);
        form.UpdateLayout();
        Assert.True(row.ActualHeight > 100, $"an expanded row is taller than 100: {row.ActualHeight}");
        Assert.Equal(["Terminal", "More"], row.ButtonActions.Select(a => char.ToUpper(a[0]) + a[1..]));
        row.SetExpanded(false, animate: false);

        // Settings open inside the flyout, widened to fit, and close back to the accounts.
        var settings = new SettingsPanel();
        form.ShowSettings(settings);
        form.FinishMorphForTest();
        form.UpdateLayout();
        Assert.True(form.SettingsOpen);
        Assert.Equal(SettingsPanel.BaseWidth + 2, form.CardWidth);
        Assert.True(form.CardHeight > 200, $"settings fill the flyout: {form.CardHeight}");
        settings.Search.Text = "switching delay";
        Assert.Equal([SettingsPanel.Names.SwitchDelay], settings.VisibleRows);
        settings.Search.Text = "codex";
        Assert.Equal([SettingsPanel.Names.ProviderOrder, SettingsPanel.Names.CodexLive, SettingsPanel.Names.ShowAgents, SettingsPanel.Names.TabTags], settings.VisibleRows);
        settings.Search.Text = SettingsPanel.Names.Computers;
        form.UpdateLayout();
        Assert.InRange(settings.Computers.TranslatePoint(new(0, 0), settings).Y, 60, 200); // the rows left out leave no gap
        settings.Search.Text = "quota";
        Assert.Empty(settings.VisibleRows);
        settings.Search.Text = "limit alerts";
        Assert.Equal([SettingsPanel.Names.QuotaNotify], settings.VisibleRows);
        settings.Search.Text = "browser";
        Assert.Equal([SettingsPanel.Names.BrowserFollows, SettingsPanel.Names.Browser, SettingsPanel.Names.CloseOldWindows], settings.VisibleRows);
        settings.Search.Text = "sessions";
        Assert.Equal([SettingsPanel.Names.CodexLive, SettingsPanel.Names.AutoPrime, SettingsPanel.Names.ReconnectRc, SettingsPanel.Names.AutoProject,
            SettingsPanel.Names.TerminalFolder], settings.VisibleRows);
        settings.Search.Text = "";
        Assert.Equal([SettingsPanel.Names.AutoSwitch, SettingsPanel.Names.ProviderOrder, SettingsPanel.Names.SwitchDelay, SettingsPanel.Names.CodexLive,
            SettingsPanel.Names.ShowAgents, SettingsPanel.Names.TabTags, SettingsPanel.Names.TakeTurns, SettingsPanel.Names.Computers, SettingsPanel.Names.AutoPrime, SettingsPanel.Names.ReconnectRc, SettingsPanel.Names.AutoProject, SettingsPanel.Names.TerminalFolder,
            SettingsPanel.Names.QuotaNotify, SettingsPanel.Names.BrowserFollows, SettingsPanel.Names.Browser, SettingsPanel.Names.CloseOldWindows,
            SettingsPanel.Names.Startup], settings.VisibleRows);
        settings.SwitchBuffer.Value = 500;
        Assert.Equal(300, settings.SwitchBuffer.Value); // clamped to the engine's range
        form.CloseSettings();
        form.FinishMorphForTest();
        form.UpdateLayout();
        Assert.False(form.SettingsOpen);
        Assert.True(form.Visible);
        Assert.Equal(Flyout.ListWidth, form.CardWidth);

        using var toast = new Toast("All accounts near their limits", "work@example.com · 5-hour at 92%.", Palette.Current.Live, null);
        Assert.True(toast.Width > Ui.S(300));
        form.Close();
    });

    /// The flyout never grows past 80% of the screen's work area: on a short display it stops there and its list scrolls.
    [Fact]
    public void FlyoutStopsAtEightyPercentOfTheWorkArea() => Fly.Sta(() =>
    {
        var snap = new Snapshot(1, 1, [.. Enumerable.Range(1, 6).Select(n => new Account(n, $"a{n}@example.com", n == 1, "ok", null))]);
        var tall = Fly.New(Ui.S(1080));
        tall.Render(snap, null);
        tall.ShowForTest();
        var short_ = Fly.New(Ui.S(300));
        short_.Render(snap, null);
        short_.ShowForTest();
        Assert.Equal(240, short_.CardHeight, 1);
        Assert.True(short_.ListScroller.Max > 0, "the capped list scrolls");
        Assert.True(tall.CardHeight > short_.CardHeight, $"tall {tall.CardHeight}, short {short_.CardHeight}");
        tall.Close(); short_.Close();
    });

    /// A row lists its account's project folders in the expanded view when they fit on a line, and always in its menu.
    [Fact]
    public void RowShowsProjectFoldersAndOffersThemInItsMenu() => Fly.Sta(() =>
    {
        var snap = new Snapshot(1, 1, [new Account(1, "a@example.com", true, "ok", null), new Account(2, "b@example.com", false, "ok", null)]);
        var long1 = @"c:\work\" + new string('x', 40);
        var maps = new List<ProjectMapping> { new(@"c:\work\client", "a@example.com", ""), new(@"c:\work\app", "a@example.com", "") };
        var wide = new List<ProjectMapping> { new(long1, "b@example.com", ""), new(long1 + "2", "b@example.com", "") };
        var form = Fly.New();
        var actions = new List<string>();
        form.AccountAction += (_, act) => actions.Add(act);
        form.Render(snap, null, [.. maps, .. wide]);
        form.ShowForTest();
        var rows = form.Rows().ToList();
        Assert.Equal(2, rows.Count);
        var plain = new AccountRow(snap.Accounts[1], DateTimeOffset.Now);
        Assert.Equal(new AccountRow(snap.Accounts[0], DateTimeOffset.Now).ExpandedHeight + 22, rows[0].ExpandedHeight); // "Projects · client, app" fits: one more line
        Assert.Equal(plain.ExpandedHeight, rows[1].ExpandedHeight); // two 40-character folders don't fit: menu only
        Assert.Equal("Projects · client, app", rows[0].ProjectsLine);

        var menu = rows[0].ShowMenu(new WPoint(0, 0));
        var projects = menu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Projects");
        Assert.Contains(menu.Items.Cast<ToolStripItem>(), i => i.Text == "Assign project folder…");
        Assert.Equal(["client", "app"], projects.DropDownItems.Cast<ToolStripItem>().Select(i => i.Text));
        var client = projects.DropDownItems.OfType<ToolStripMenuItem>().First(i => i.Text == "client");
        Assert.Equal(@"c:\work\client", client.ToolTipText);
        client.DropDownItems.Cast<ToolStripItem>().First(i => i.Text == "Remove").PerformClick();
        Assert.True(Fly.Until(() => actions.Count > 0));
        Assert.Equal([@"project-remove:c:\work\client"], actions);
        var wideMenu = rows[1].ShowMenu(new WPoint(0, 0));
        Assert.Equal(2, wideMenu.Items.OfType<ToolStripMenuItem>().Single(i => i.Text == "Projects").DropDownItems.Count);
        wideMenu.Close();
        if (!menu.IsDisposed) menu.Close();
        form.Close();
    });

    /// A limit is its figure and the time until it starts anew, each in its own column; words only for what is out of the ordinary.
    [Fact]
    public void An_account_says_who_it_is_and_when_each_limit_starts_anew() => Fly.Sta(() =>
    {
        var now = DateTimeOffset.UtcNow;
        AccountRow Row(double five, double? hours, double week, double days, bool active = false, string? alias = null) =>
            new(new Account(3, "nick@example.com", active, "ok", new Usage(new Window(five, hours is { } h ? now.AddHours(h) : null),
                new Window(week, now.AddDays(days), WillLastToReset: false, AheadOfPace: true, ProjectedExhaustionAt: now.AddHours(5.5)), null, null), Alias: alias), now);
        var rests = Row(0, null, 63, 4);
        Assert.Equal(("nick@example.com", "resets in 4d"), (rests.NameText, rests.Under)); // the whole address: only it tells every account apart
        Assert.Equal([("5h", "ready"), ("wk", "4d")], rests.Countdowns);
        Assert.Null(rests.NoteText); // nobody uses it: its past pace foretells nothing
        Assert.Equal([("5h", "2h 30m"), ("wk", "14h")], Row(100, 2.505, 80, 0.6).Countdowns);
        Assert.Equal([("5h", ""), ("wk", "2d")], Row(0, null, 100, 2.1).Countdowns); // the week is gone: nothing is ready
        var used = Row(33, 0.3, 54, 2, active: true, alias: "work");
        Account Of(string email, bool active) => new(3, email, active, "ok", null);
        foreach (var active in new[] { true, false }) // one that has no room beside the rest gets a line of its own
            Assert.Equal((false, true), (new AccountRow(Of("nick@example.com", active), now).Wide, new AccountRow(Of("someone.with.a.very.long.name.indeed@a-rather-long-company-example.com", active), now).Wide));
        // What is wrong with one is always told, whatever its address takes: on a line of its own where it must.
        foreach (var email in new[] { "me@example.com", "firstname.lastname@example.com", "someone.with.a.long.name@company-example.com" })
            Assert.Equal("excluded", new AccountRow(new Account(3, email, false, "ok", new Usage(new Window(1, null), new Window(9, now.AddDays(2)), null, null), Disabled: true), now).Under);
        Assert.Equal("nick@example.com", Row(1, 1, 1, 1, alias: "Nick").NameText); // a nickname that says nothing new is not said twice
        Assert.Equal(("work  nick@example.com", "Week used up in 5h"), (used.NameText, used.NoteText![..^4]));
    });

    /// The Sessions section: stopped windows first with Continue, past five collapsed into "+N more"; pace lines; the
    /// keyboard ring; Escape closes.
    [Fact]
    public void SessionsPaceAndKeyboard() => Fly.Sta(() =>
    {
        var now = DateTimeOffset.UtcNow;
        Window W(double p, double hours) => new(p, now.AddHours(hours));
        var snap = new Snapshot(1, 2,
        [
            new Account(1, "personal@example.com", false, "ok", new Usage(W(34, 2.2), new Window(40, now.AddDays(3), WillLastToReset: true, AheadOfPace: false), null, null)),
            new Account(2, "work@example.com", true, "ok", new Usage(W(99, 0.8),
                new Window(81, now.AddDays(2), AheadOfPace: true, WillLastToReset: false, ProjectedExhaustionAt: now.AddHours(20)), null, null), Alias: "work"),
        ]);
        LiveSession S(string id, string cwd, string status, double ageH, int account) =>
            new(100 + id.Length, id, cwd, @"C:\cfg", account, status, now.UtcDateTime.AddHours(-ageH));
        var stopped = new StoppedSession(1, "stop", @"C:\code\api", @"C:\cfg", 2, "t.jsonl", Status: "idle", Limit: new Limit("five_hour", now.AddMinutes(48), now.AddMinutes(-1)), OwnRefused: true);
        var sessions = new List<LiveSession>
        {
            S("a", @"C:\code\web", "busy", 0.5, 2), S("bb", @"C:\code\docs", "idle", 2, 1), S("ccc", @"C:\code\infra", "busy", 3, 2),
            S("dddd", @"C:\code\cli", "waiting", 4, 1), S("eeeee", @"C:\code\site", "busy", 5, 2), S("ffffff", @"C:\code\old", "idle", 30, 1),
            new(1, "stop", @"C:\code\api", @"C:\cfg", 2, "idle", now.UtcDateTime.AddHours(-1)) { Stop = stopped, ContinueOn = 1 },
        };
        var form = Fly.New();
        var switched = new List<int>();
        LiveSession? continued = null;
        form.SwitchRequested += a => switched.Add(a.Number);
        form.ContinueRequested += s => continued = s;
        form.Render(snap, null, null, sessions, 95);
        form.ShowForTest();
        Assert.Equal(["Claude", "Sessions"], Fly.Sections(form));
        var rows = form.SessionRows().ToList();
        Assert.Equal(Sessions.Shown, rows.Count);
        Assert.Equal("stop", rows[0].Session.SessionId);
        Assert.Equal("Continue on personal", rows[0].ContinueButton?.Text);
        Assert.True(rows.Skip(1).All(r => r.ContinueButton == null));
        var more = form.ListItems.OfType<System.Windows.Controls.TextBlock>().Single(t => t.Tag as string == "more");
        Assert.Equal("+2 more", more.Text);
        rows[0].ContinueButton!.PerformClick();
        Assert.Equal("stop", continued?.SessionId);
        Assert.Equal([62.0, 32], form.Rows().Select(r => r.ActualHeight));
        form.ShowAllSessions();
        Assert.Equal(sessions.Count, form.SessionRows().Count());
        form.Render(snap, null, null, [], 95);
        Assert.Equal(["Claude"], Fly.Sections(form));

        Assert.True(form.HandleKey(Key.Down));
        Assert.Equal("work@example.com", form.RingEmail);
        Assert.True(form.HandleKey(Key.Enter));
        Assert.Empty(switched); // Enter on the active account switches nothing
        form.HandleKey(Key.Down);
        Assert.Equal("personal@example.com", form.RingEmail);
        form.HandleKey(Key.Down);
        Assert.Equal("personal@example.com", form.RingEmail); // the ring stays on the last row
        form.HandleKey(Key.Enter);
        Assert.Equal([1], switched);
        form.Render(snap with { Accounts = [.. snap.Accounts] }, "x", null, null, 95); // a rebuild keeps the ring
        Assert.Equal("personal@example.com", form.RingEmail);
        form.HandleKey(Key.Up); form.HandleKey(Key.Up);
        Assert.Equal("work@example.com", form.RingEmail);
        Motion.PinEnabled = false;
        Assert.True(form.HandleKey(Key.Escape));
        Assert.False(form.Visible);
        form.Close();
    });

    /// A section per CLI, each with its own meters.
    [Fact]
    public void FlyoutListsEveryCliInItsOwnSection() => Fly.Sta(() =>
    {
        var now = DateTimeOffset.UtcNow;
        Window W(double p, double hours) => new(p, now.AddHours(hours));
        Usage U(double five, double week, double days, bool ahead = false) =>
            new(W(five, 2.5), new Window(week, now.AddDays(days), AheadOfPace: ahead, WillLastToReset: !ahead), null, null);
        Account A(string provider, int n, string email, bool active, Usage u, string? alias = null, string? plan = null) =>
            new(n, email, active, "ok", u, Alias: alias, Plan: plan) { Provider = provider };
        var claude = new Snapshot(1, 2, [A("claude", 1, "personal@example.com", false, U(100, 62, 3, ahead: true)), A("claude", 2, "work@example.com", true, U(100, 97, 1.2, ahead: true), alias: "work")]);
        var form = Fly.New();
        form.Others =
        [
            ("codex", new Snapshot(1, 1, [A("codex", 1, "dev@example.com", true, U(18, 31, 4), plan: "plus")]), null),
            ("grok", new Snapshot(1, 1, [A("grok", 1, "me@example.com", true, U(7, 12, 5))]), null),
            ("agy", new Snapshot(1, 1, [A("agy", 1, "me@example.com", true, U(40, 22, 6))]), null),
        ];
        form.Render(claude, null, null, null, 95);
        form.ShowForTest();
        Assert.Equal(["Claude", "Codex", "Grok", "Antigravity"], Fly.Sections(form));
        Assert.Equal(5, form.Rows().Count());
        form.Close();
    });

    /// A refresh that changes nothing keeps the rows; a changed account rebuilds them, and a menu opened on an old row
    /// still reaches the flyout's handler.
    [Fact]
    public void MenuOfARebuiltRowStillClicks() => Fly.Sta(() =>
    {
        var snap = new Snapshot(1, 1, [new Account(1, "a@example.com", true, "ok", null), new Account(2, "b@example.com", false, "ok", null)]);
        var form = Fly.New();
        Account? opened = null;
        form.TerminalRequested += a => opened = a;
        form.Render(snap, null);
        form.ShowForTest();
        var rows = form.Rows().ToList();
        var menu = rows[0].ShowMenu(new WPoint(0, 0));
        form.Render(snap, null);
        Assert.Equal(rows, form.Rows());
        form.Render(new Snapshot(1, 1, [snap.Accounts[0], snap.Accounts[1] with { Disabled = true }]), null);
        Assert.DoesNotContain(rows[0], form.Rows());
        menu.Items.Cast<ToolStripItem>().First(i => i.Text == "Open terminal").PerformClick();
        Assert.True(Fly.Until(() => opened != null));
        Assert.Equal(1, opened?.Number);
        Assert.True(Fly.Until(() => menu.IsDisposed));
        form.Close();
    });

    // ---- Motion ----

    /// Opening, frame by frame: the card is there almost at once and rises 16 px on the entering curve; the rows follow one
    /// after another, each fading in and rising 6 px; the meters fill from 15%; the footer comes last; all settled by ~360 ms.
    [Fact]
    public void OpeningRisesInAndItsRowsFollowOneAnother() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var form = Fly.New();
        form.Render(Fly.Three(), null);
        Motion.PinNow = 100_000;
        form.ShowNearTray();
        Assert.True(form.IsOpening);
        Fly.At(100_000, form);
        Assert.Equal(0, form.CardOpacity, 2);
        Assert.Equal(16, form.CardRise, 1);
        var items = form.ListItems.Cast<System.Windows.UIElement>().ToList();
        Assert.All(items, i => Assert.Equal(0, i.Opacity, 2));
        Fly.At(100_083, form);
        Assert.Equal(1, form.CardOpacity, 2); // the card is whole after 83 ms
        Assert.True(form.CardRise is > 0 and < 8, $"rising on the entering curve: {form.CardRise}");
        var first = form.Rows().First();
        var last = form.Rows().Last();
        Assert.True(first.Opacity > last.Opacity, $"rows follow one another: first {first.Opacity}, last {last.Opacity}");
        var meter = first.MeterValues[0]!.Value;
        Assert.True(meter < 92 * 0.6, $"the active row's 5-hour meter is still filling at 83 ms: {meter}");
        Fly.At(100_400, form);
        Assert.False(form.IsOpening);
        Assert.Equal(1, form.CardOpacity, 3);
        Assert.Equal(0, form.CardRise, 3);
        Assert.All(form.ListItems.Cast<System.Windows.UIElement>(), i => Assert.Equal(1, i.Opacity, 3));
        Assert.Equal(92, first.MeterValues[0]!.Value, 1);

        // Closing sinks and fades in 120 ms, and is no longer "shown" from its first frame.
        form.Dismiss();
        Assert.False(form.Visible);
        Assert.True(form.IsClosing);
        Fly.At(100_460, form);
        Assert.True(form.CardOpacity is > 0 and < 1);
        Fly.At(100_530, form);
        Assert.False(form.IsVisible);
        form.Close();
    });

    /// Windows' "Animation effects" off: the flyout appears whole and goes at once; rows open in one step.
    [Fact]
    public void WithAnimationsOffNothingMoves() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var form = Fly.New();
        form.Render(Fly.Three(), null);
        form.ShowNearTray();
        Assert.False(form.IsOpening);
        Assert.Equal(1, form.CardOpacity);
        var row = form.Rows().First();
        form.ToggleRow(row);
        form.UpdateLayout();
        Assert.Equal(row.ExpandedHeight, row.ActualHeight);
        form.Dismiss();
        Assert.False(form.IsVisible);
        form.Close();
    });

    /// Opening one row while another is open moves both at once: the card grows or shrinks one way, its bottom edge still.
    [Fact]
    public void SwitchingTheOpenRowDoesNotBounceTheCard() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var snap = new Snapshot(1, 1, [new Account(1, "a@example.com", true, "ok", null), new Account(2, "b@example.com", false, "ok", null)]);
        var form = Fly.New();
        form.Render(snap, null);
        form.ShowForTest();
        var rows = form.Rows().ToList();
        Motion.PinNow = 10_000;
        form.ToggleRow(rows[0]);
        Fly.At(10_300, form);
        Assert.Equal(rows[0].ExpandedHeight, rows[0].ActualHeight);
        var bottom = Fly.CardBottom(form);
        var heights = new List<double> { form.CardHeight };
        form.ToggleRow(rows[1]);
        for (var t = 10_316; t <= 10_600; t += 16)
        {
            Fly.At(t, form);
            heights.Add(form.CardHeight);
            Assert.Equal(bottom, Fly.CardBottom(form), 1);
        }
        var steps = heights.Zip(heights.Skip(1), (a, b) => Math.Sign(Math.Round(b - a, 2))).Where(d => d != 0).Distinct().Count();
        Assert.True(steps <= 1, $"the card bounced: {string.Join(", ", heights)}");
        Assert.False(rows[0].Expanded);
        Assert.Equal(rows[1].ExpandedHeight, rows[1].ActualHeight);
        form.Close();
    });

    /// Settings, both ways: the card reshapes to the settings' width and height and back, its right and bottom edges still.
    [Fact]
    public void SettingsHandoffKeepsTheTrayCorner() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var form = Fly.New();
        form.Render(Fly.Three(), null);
        form.ShowForTest();
        var right = Fly.CardRight(form);
        var bottom = Fly.CardBottom(form);
        var panel = new SettingsPanel();
        form.WarmSettings(panel);
        Motion.PinNow = 20_000;
        form.ShowSettings(panel);
        Assert.True(form.IsMorphing);
        var widths = new List<double>();
        for (var t = 20_016; t <= 20_400; t += 16)
        {
            Fly.At(t, form);
            widths.Add(form.CardWidth);
            Assert.Equal(right, Fly.CardRight(form), 1);
            Assert.Equal(bottom, Fly.CardBottom(form), 1);
        }
        Assert.False(form.IsMorphing);
        Assert.Equal(SettingsPanel.BaseWidth + 2, form.CardWidth);
        Assert.True(widths.Zip(widths.Skip(1)).All(p => p.Second >= p.First - 0.01), "the card widens one way");
        form.CloseSettings();
        for (var t = 30_000; t <= 30_400; t += 16) { if (t == 30_000) Motion.PinNow = t; Fly.At(t, form); }
        Assert.False(form.SettingsOpen);
        Assert.Equal(Flyout.ListWidth, form.CardWidth);
        Assert.Equal(right, Fly.CardRight(form), 1);
        form.Close();
    });

    /// A quick second click is a click (WPF sends it as a press with a click count of two, which the pill still takes).
    [Fact]
    public void AQuickSecondClickOnAPillIsAClick() => Fly.Sta(() =>
    {
        var form = Fly.New();
        form.Render(Fly.Three(), null);
        form.ShowForTest();
        var count = 0;
        form.RefreshRequested += () => count++;
        var pill = form.RefreshButton;
        for (var i = 1; i <= 2; i++)
        {
            pill.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = System.Windows.UIElement.MouseLeftButtonDownEvent });
            pill.PerformClick();
        }
        Assert.Equal(2, count);
        var toggle = new Shiftbar.Fly.Toggle();
        toggle.Checked = true;
        toggle.Checked = false;
        Assert.False(toggle.Checked);
        form.Close();
    });

    /// A row's click is decided by where it was pressed: a press on the name line toggles it, a press on its buttons acts.
    [Fact]
    public void ARowClickIsDecidedByWhereItWasPressed() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var form = Fly.New();
        Account? switched = null;
        form.SwitchRequested += a => switched = a;
        form.Render(Fly.Three(), null);
        form.ShowForTest();
        var row = form.Rows().Last(); // side: not the active account, so it has Switch
        row.Press(new WPoint(40, 12));
        form.UpdateLayout();
        Assert.True(row.Expanded);
        var sw = row.ButtonRect("switch");
        row.Press(new WPoint(sw.X + 4, sw.Y + 4));
        Assert.Equal(3, switched?.Number);
        row.Press(new WPoint(40, 12));
        Assert.False(row.Expanded);
        form.Close();
    });

    // ---- Cost ----

    /// One frame of a row opening costs a layout and a re-recorded row: a few milliseconds even on a busy machine.
    /// Set MOTION_PERF=1 to fail on slow frames (off by default: shared runners are slower than any real screen).
    [Fact]
    public void AFrameOfARowOpeningIsCheap() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var accounts = Enumerable.Range(1, 12).Select(n => new Account(n, $"a{n}@example.com", n == 1, "ok",
            new Usage(new Window(10 * (n % 9), DateTimeOffset.UtcNow.AddHours(2)), new Window(5 * n, DateTimeOffset.UtcNow.AddDays(2)), null, null))).ToList();
        var form = Fly.New();
        form.Render(new Snapshot(1, 1, accounts), null);
        form.ShowForTest();
        var row = form.Rows().ElementAt(1);
        Motion.PinNow = 50_000;
        form.ToggleRow(row);
        var times = new List<double>();
        var sw = new System.Diagnostics.Stopwatch();
        for (var t = 50_008; t <= 50_300; t += 8)
        {
            sw.Restart();
            Fly.At(t, form);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var p90 = times[(int)(times.Count * 0.9)];
        output.WriteLine($"row frame: median {times[times.Count / 2]:0.00} ms, p90 {p90:0.00} ms, max {times[^1]:0.00} ms");
        if (Environment.GetEnvironmentVariable("MOTION_PERF") == "1") Assert.True(p90 < 4, $"p90 {p90:0.00} ms");
        form.Close();
    });

    // ---- Pictures for the design board ----

    /// With FLY_SHOT_DIR set: the flyout in both themes (collapsed, expanded, settings, sessions) and filmstrips of the
    /// opening, a row opening and the settings handoff, at 100% and 150%.
    /// Design pass only (FLY_CAND_DIR): the port's open choices side by side, text rendering and shadow.
    [Fact]
    public void Candidates() => Fly.Sta(() =>
    {
        if (Environment.GetEnvironmentVariable("FLY_CAND_DIR") is not { Length: > 0 } dir) return;
        Motion.PinEnabled = true;
        var variants = new (string Name, System.Windows.Media.TextFormattingMode Text, double Shadow, double Blur)[]
        {
            ("a-ideal-shadow", System.Windows.Media.TextFormattingMode.Ideal, -1, 24),
            ("b-display-shadow", System.Windows.Media.TextFormattingMode.Display, -1, 24),
            ("c-display-noshadow", System.Windows.Media.TextFormattingMode.Display, 0, 24),
            ("d-display-soft", System.Windows.Media.TextFormattingMode.Display, 0.22, 32),
            ("e-display-strong", System.Windows.Media.TextFormattingMode.Display, 0.6, 18),
        };
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            try
            {
                foreach (var v in variants)
                {
                    var form = Fly.New();
                    form.Render(Fly.Three(), null);
                    form.ShowForTest();
                    form.SetStatus("12:00");
                    System.Windows.Media.TextOptions.SetTextFormattingMode(form.RootElement, v.Text);
                    if (v.Shadow >= 0 && form.CardElement.Parent is System.Windows.Controls.Panel host)
                        foreach (var b in host.Children.OfType<System.Windows.Controls.Border>())
                            if (b.Effect is System.Windows.Media.Effects.DropShadowEffect fx) { b.Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = fx.Color, Direction = fx.Direction, ShadowDepth = fx.ShadowDepth, BlurRadius = v.Blur, Opacity = v.Shadow }; }
                    form.Rows().First().SetExpanded(true, animate: false);
                    form.UpdateLayout();
                    Fly.Save(Fly.Framed(form, 1.5), Path.Combine(dir, $"{(dark ? "dark" : "light")}-{v.Name}.png"));
                    form.Dispose();
                }
            }
            finally { Palette.ForceDark = null; }
        }
    });

    [Fact]
    public void Shots() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = true;
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            var tag = dark ? "dark" : "light";
            try
            {
                var form = Fly.New();
                form.Render(Fly.Three(), null);
                form.ShowForTest();
                form.SetStatus("12:00");
                form.UpdateLayout();
                foreach (var s in new[] { 1.0, 1.5 }) Fly.Save(Fly.Picture(form.CardElement, s), Path.Combine(dir, $"{tag}-flyout@{s}.png"));
                Fly.Save(Fly.Framed(form, 1.5), Path.Combine(dir, $"{tag}-flyout-shadow@1.5.png"));
                var work = form.Rows().First();
                work.SetExpanded(true, animate: false);
                form.UpdateLayout();
                Fly.Save(Fly.Picture(form.CardElement, 1), Path.Combine(dir, $"{tag}-expanded@1.png"));
                Fly.Save(Fly.Picture(form.CardElement, 1.5), Path.Combine(dir, $"{tag}-expanded@1.5.png"));
                work.SetExpanded(false, animate: false);
                form.UpdateLayout();

                // Filmstrip: the opening.
                form.Hide();
                Motion.PinNow = 1_000_000;
                form.ShowNearTray();
                for (var t = 0; t <= 400; t += 40)
                {
                    Fly.At(1_000_000 + t, form);
                    Fly.Save(Fly.Framed(form, 1), Path.Combine(dir, "film", $"{tag}-open-{t:000}.png"));
                }
                // Filmstrip: a row opening, then another taking over.
                Motion.PinNow = 2_000_000;
                form.ToggleRow(work);
                for (var t = 0; t <= 280; t += 40)
                {
                    Fly.At(2_000_000 + t, form);
                    Fly.Save(Fly.Picture(form.CardElement, 1), Path.Combine(dir, "film", $"{tag}-expand-{t:000}.png"));
                }
                // Filmstrip: settings.
                var panel = new SettingsPanel();
                form.WarmSettings(panel);
                Motion.PinNow = 3_000_000;
                form.ShowSettings(panel);
                for (var t = 0; t <= 280; t += 40)
                {
                    Fly.At(3_000_000 + t, form);
                    Fly.Save(Fly.Picture(form.CardElement, 1), Path.Combine(dir, "film", $"{tag}-settings-{t:000}.png"));
                }
                Fly.At(3_000_400, form);
                Fly.Save(Fly.Picture(form.CardElement, 1), Path.Combine(dir, $"{tag}-settings@1.png"));
                Fly.Save(Fly.Picture(form.CardElement, 1.5), Path.Combine(dir, $"{tag}-settings@1.5.png"));
                form.Close();
            }
            finally { Palette.ForceDark = null; }
        }
    });
}
