using System.Windows;
using System.Windows.Input;
using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;
using Point = System.Windows.Point;

namespace Shiftbar.Tests;

/// The mouse and the screen are one for the whole computer, and other tests open windows: these run when no other does.
[CollectionDefinition("mouse", DisableParallelization = true)]
public class MouseCollection;

/// Rows, tiles and computers are dragged to another place, which is kept.
[Collection("mouse")]
public class DragTests
{
    [Fact]
    public void What_was_dragged_stays_and_what_is_new_follows_its_neighbour()
    {
        static List<string> Show(string items, string saved) => Arrangement.Show(items.Split(' '), x => x, saved.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(["a", "b", "c"], Show("a b c", ""));
        Assert.Equal(["c", "a", "b"], Show("a b c", "c a b"));
        Assert.Equal(["c", "a", "b"], Show("a b c", "c a")); // b always came after a
        Assert.Equal(["a", "c", "b"], Show("a b c", "c b"));
        Assert.Equal(["b", "a"], Show("a b", "c b a")); // c is off just now
        Assert.Equal(["b", "a", "c"], Arrangement.Keep(["b", "a"], ["a", "c", "b"])); // and keeps its place
        Assert.Equal(["here", "mini", "new"], Show("mini new here", "here mini"));
    }

    [Fact]
    public void It_passes_a_neighbour_over_half_of_it_and_a_tall_one_sooner()
    {
        Assert.Equal(0, Arrangement.Steps(20, [42], [42, 42]));
        Assert.Equal(1, Arrangement.Steps(22, [42], [42, 42]));
        Assert.Equal(2, Arrangement.Steps(500, [42], [42, 42]));
        Assert.Equal(-1, Arrangement.Steps(-64, [400, 400], []));
        Assert.Equal(-2, Arrangement.Steps(-190, [400, 400], []));
    }

    [Fact]
    public void The_order_is_saved_with_the_settings_and_an_older_file_has_none()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json");
        try
        {
            var s = new DockSettings();
            s.Arrangement.Machines = ["here", "mini"];
            s.Save(path);
            Assert.Equal(["here", "mini"], DockSettings.Load(path).Arrangement.Machines);
            File.WriteAllText(path, """{"Arrangement":{"Apps":null}}""");
            Assert.Empty(DockSettings.Load(path).Arrangement.Apps);
            File.WriteAllText(path, """{"Arrangement":null}""");
            Assert.Empty(DockSettings.Load(path).Arrangement.Machines);
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    static AgentsPane Pane(Flyout f) { f.UpdateLayout(); return f.Agents; }

    static void Drag(AgentsPane pane, FrameworkElement piece, Point at, Vector by, bool drop = true)
    {
        var from = piece.TranslatePoint(at, pane);
        Assert.True(pane.Lift(piece, from, from + by / 10));
        for (var i = 1; i <= 10; i++) pane.CarryTo(from + by * i / 10);
        if (drop) pane.Drop();
    }

    [Fact]
    public void A_row_goes_where_it_is_dragged_and_stays_there() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var saved = 0;
        f.Arranged += () => saved++;
        var pane = Pane(f);
        Assert.Equal(["claude", "codex", "grok", "agy"], pane.Strip.Providers);
        Drag(pane, pane.Strip.Apps.Last(), new(200, 10), new(0, -95));
        Assert.Equal(["claude", "agy", "codex", "grok"], pane.Strip.Providers);
        Assert.Equal((1, 1d, false), (saved, pane.Strip.Apps.ElementAt(1).Opacity, pane.InHand.Holds));
        f.Render(AgentsPaneTests.Accounts(), null);
        Assert.Equal(["claude", "agy", "codex", "grok"], pane.Strip.Providers);
        Drag(Pane(f), pane.Strip.Apps.First(), new(200, 10), new(0, 12)); // not far enough: back to its place
        Assert.Equal(1, saved);
        // What is unfolded goes with its row.
        pane.Strip.Apps.First().Fold(true);
        Drag(Pane(f), pane.Strip.Apps.First(), new(200, 10), new(0, 500));
        Assert.Equal(["agy", "codex", "grok", "claude"], f.Order.Apps);
        Assert.Same(pane.Strip.ToolsOf("claude").Sheet, pane.Strip.Children[^1]);
        f.Close();
    });

    [Fact]
    public void A_tile_goes_among_the_resting_ones_and_the_account_in_use_stays_first() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var pane = Pane(f);
        var claude = pane.Strip.Apps.First();
        Assert.Equal([2, 1, 3], claude.Accounts.Select(a => a.Number));
        Point On(int n) => claude.PlaceOf(n) is var (x, w) ? new(x + w / 2, AppRow.Tall / 2) : default;
        Drag(pane, claude, On(3), new(-300, 3));
        Assert.Equal([2, 3, 1], claude.Accounts.Select(a => a.Number));
        Assert.True(claude.PlaceOf(3).X < claude.PlaceOf(1).X);
        Assert.Equal(["claude:3", "claude:1"], f.Order.Accounts.Where(a => a != "claude:2"));
        f.Render(AgentsPaneTests.Accounts(), null);
        Assert.Equal([2, 3, 1], claude.Accounts.Select(a => a.Number));
        Assert.Equal(2, claude.Opened.Number); // no click came of it
        // Up or down it takes the whole row along.
        Drag(pane, claude, On(1), new(2, 60));
        Assert.Equal(["codex", "claude", "grok", "agy"], pane.Strip.Providers);
        f.Close();
    });

    [Fact]
    public void A_computer_goes_where_its_heading_is_dragged_with_all_that_runs_on_it() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var pane = Pane(f);
        string[] Names() => [.. pane.MachineHeads.Select(h => h.Machine!.Name)];
        Assert.Equal(["Mac mini", "This PC"], Names());
        var mini = pane.MachineHeads.First();
        Drag(pane, mini, new(20, 12), new(0, 70), drop: false);
        Assert.Equal(["This PC", "Mac mini"], Names());
        Assert.Equal((0d, true), (mini.Opacity, pane.InHand.Holds));
        f.ShowAgents(AgentsPaneTests.Busy()); // news meanwhile changes nothing of it
        Assert.Equal(["This PC", "Mac mini"], Names());
        Assert.Empty(f.Order.Machines);
        pane.Drop();
        Assert.Equal((1d, false), (mini.Opacity, pane.InHand.Holds));
        Assert.Equal([LocalMachine.Id, "mini"], f.Order.Machines);
        Drag(Pane(f), pane.MachineHeads.Last(), new(20, 12), new(0, -70));
        Assert.Equal(["Mac mini", "This PC"], Names());
        f.Close();
    });

    [Fact]
    public void In_the_hand_it_follows_the_pointer_the_others_glide_and_it_settles_in_the_gap() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        Motion.PinNow = 1000;
        try
        {
            var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
            f.Agents.Live = true;
            Motion.PinNow = 5000; Frames.TickNow();
            var pane = Pane(f);
            var row = pane.Strip.Apps.First();
            double top = row.TranslatePoint(default, pane).Y, next = pane.Strip.Apps.ElementAt(1).TranslatePoint(default, pane).Y;
            var second = pane.Strip.Apps.ElementAt(1);
            Drag(pane, row, new(200, 10), new(40, 30), drop: false);
            Assert.Equal(top + 30, pane.InHand.Y, 3); // up and down only
            Assert.Equal(next, second.TranslatePoint(default, pane).Y, 0); // no jump
            Motion.PinNow = 5100; Frames.TickNow();
            Assert.InRange(second.TranslatePoint(default, pane).Y, top + 0.5, next - 0.5);
            Motion.PinNow = 7000; Frames.TickNow();
            Assert.Equal(top, second.TranslatePoint(default, pane).Y, 1);
            pane.Drop();
            Assert.Equal(top + 30, pane.InHand.Y, 1);
            Motion.PinNow = 9000; Frames.TickNow(); Frames.TickNow();
            Assert.Equal((next, false, 1d), (pane.InHand.Y, pane.InHand.Holds, row.Opacity));
            f.Close();
        }
        finally { Motion.PinNow = null; Motion.PinEnabled = null; }
    });

    [Fact]
    public void One_computer_alone_has_nowhere_to_go() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy(false));
        var pane = Pane(f);
        Assert.False(pane.Lift(pane.MachineHeads.Single(), default, new(0, 9)));
        f.Close();
    });

    [Fact]
    public void At_the_end_of_the_list_it_takes_the_list_along_and_never_leaves_the_view() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        Motion.PinNow = 1000;
        try
        {
            var many = AgentsPaneTests.Busy() with { Windows = [.. AgentsPaneTests.Busy().Windows.Skip(2), .. Enumerable.Range(20, 14).Select(i => new WindowRuns(new AgentWindow("codex", i, "s" + i, "Piece " + i, @"C:\work\x" + i, AgentWindow.Busy, DateTime.UtcNow.AddHours(-1)), [], null))] };
            var f = AgentsPaneTests.Shown(many);
            f.Agents.Live = true;
            var (pane, scroll) = (Pane(f), f.AgentScroller);
            Assert.True(scroll.Max > 150);
            scroll.Creep(9999);
            f.UpdateLayout();
            var top = scroll.Offset;
            var head = pane.MachineHeads.Last(); // held at the top, its windows passing under it
            Assert.Equal("This PC", head.Machine!.Name);
            var at = new Point(60, top + 12);
            Assert.True(pane.Lift(head, at, at + new Vector(0, -6)));
            pane.CarryTo(at + new Vector(0, -40));
            for (var i = 1; i <= 120; i++) { Motion.PinNow = 1000 + i * 16; Frames.TickNow(); f.UpdateLayout(); Assert.InRange(pane.InHand.Y - scroll.Offset, -0.01, scroll.ActualHeight); }
            Assert.Equal(0, scroll.Offset, 1);
            Assert.Equal(["This PC", "Mac mini"], pane.MachineHeads.Select(h => h.Machine!.Name));
            pane.Drop();
            for (var i = 1; i <= 60; i++) { Motion.PinNow = 5000 + i * 16; Frames.TickNow(); f.UpdateLayout(); }
            Assert.False(pane.InHand.Holds);
            Assert.True(Frames.AtRest);
            f.Close();
        }
        finally { Motion.PinNow = null; Motion.PinEnabled = null; }
    });

    [Fact]
    public void A_button_that_a_move_says_is_up_gives_the_mouse_back() => Fly.Sta(() =>
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed) return; // a person is using it just now
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var pane = Pane(f);
        Assert.True(pane.Lift(pane.MachineHeads.First(), default, new(0, 9)));
        Assert.True(pane.CaptureMouse());
        pane.RaiseEvent(new System.Windows.Input.MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = UIElement.PreviewMouseMoveEvent });
        Assert.False(pane.InHand.Holds);
        Assert.False(pane.IsMouseCaptured);
        f.Close();
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern void mouse_event(uint what, int x, int y, uint data, nint extra);

    /// With the mouse itself, where no person is using it: on the build servers.
    [Fact]
    public void The_mouse_drags_and_a_click_is_still_a_click() => Fly.Sta(() =>
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        Motion.PinEnabled = false;
        var f = Fly.New(700);
        f.TestCorner = null;
        f.Topmost = true;
        f.Others = [("codex", AgentsPaneTests.Others("codex", 12, 40), null), ("agy", AgentsPaneTests.Others("agy", 55, 22), null)];
        f.Render(AgentsPaneTests.Accounts(), null);
        f.ShowAgents(AgentsPaneTests.Busy() with { Windows = [] });
        f.ShowForTest(500, 620); // its bottom right corner
        Fly.Pump();
        var pane = Pane(f);
        void To(Point p) { SetCursorPos((int)p.X, (int)p.Y); Thread.Sleep(15); Fly.Pump(); }
        // Windows hands the mouse over when it gets to it: on a busy server that takes longer than a moment.
        void Button(uint what, MouseButtonState then) { mouse_event(what, 0, 0, 0, 0); Assert.True(Fly.Until(() => Mouse.LeftButton == then)); Fly.Pump(); }
        void Pull(FrameworkElement piece, Point at, Vector by)
        {
            Assert.True(Fly.Until(() => Frames.AtRest)); // what was let go before is still gliding to its place
            var from = piece.PointToScreen(at);
            To(from);
            Button(2, MouseButtonState.Pressed);
            for (var i = 1; i <= 8; i++) To(from + by * i / 8);
            Button(4, MouseButtonState.Released);
        }
        var card = f.CardElement.PointToScreen(default);
        var claude = pane.Strip.Apps.First();
        Pull(claude, new(200, 10), new(0, 50));
        Assert.True(pane.Strip.Providers.SequenceEqual(["codex", "claude", "agy"]), $"{string.Join(' ', pane.Strip.Providers)}; card at {card}, {f.CardElement.ActualWidth} x {f.CardElement.ActualHeight}");
        Assert.Null(claude.Unfolded); // that was no click
        // As quick as a hand, whatever the server is at: the click after a drag still counts, every time.
        void Quick(uint what) { mouse_event(what, 0, 0, 0, 0); Thread.Sleep(15); Fly.Pump(); }
        for (var i = 0; i < 6; i++)
        {
            Assert.True(Fly.Until(() => Frames.AtRest));
            var from = claude.PointToScreen(new(200, 10));
            To(from); Quick(2);
            for (var k = 1; k <= 8; k++) To(from + new Vector(0, i % 2 == 0 ? -50 : 50) * k / 8);
            Quick(4);
            Assert.True(Fly.Until(() => Frames.AtRest && !pane.IsMouseCaptured), $"drag {i}: the mouse is still held");
            To(claude.PointToScreen(new(200, 10))); Quick(2); Quick(4);
            Assert.True(Fly.Until(() => claude.Unfolded != null), $"the click after drag {i} was lost");
            Quick(2); Quick(4);
            Assert.True(Fly.Until(() => claude.Unfolded == null), $"the second click after drag {i} was lost");
        }
        Pull(claude, new(200, 10), default);
        Assert.NotNull(claude.Unfolded);
        Pull(claude, new(200, 10), default);
        Pull(pane.MachineHeads.First(), new(60, 40), new(0, 60));
        Assert.Equal(["This PC", "Mac mini"], pane.MachineHeads.Select(h => h.Machine!.Name));
        Assert.Equal(card, f.CardElement.PointToScreen(default)); // the panel itself stayed
        Assert.False(pane.InHand.Holds);
        f.Close();
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetWindowRect(nint h, out Box r);
    struct Box { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetDC(nint h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] static extern uint GetPixel(nint dc, int x, int y);
    struct Spot { public int X, Y; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint WindowFromPoint(Spot p);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] static extern int GetClassName(nint h, System.Text.StringBuilder name, int size);
    static string WhatIsAt(Spot p) { var name = new System.Text.StringBuilder(200); _ = GetClassName(WindowFromPoint(p), name, 200); return name.ToString(); }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int t, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetWindowLongPtr(nint h, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern nint GetWindow(nint h, uint which);
    static bool Above(nint a, nint b) { for (var h = GetWindow(b, 3 /* the one before it */); h != 0; h = GetWindow(h, 3)) if (h == a) return true; return false; }

    [Fact]
    public void Pinned_on_top_it_lies_over_a_window_that_comes_to_the_front() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
        var h = new System.Windows.Interop.WindowInteropHelper(f).Handle;
        var other = new System.Windows.Window { Left = -20000, Top = -20000, Width = 50, Height = 50, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None };
        other.Show();
        var o = new System.Windows.Interop.WindowInteropHelper(other).Handle;
        void ToFront() { SetWindowPos(o, 0, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* no size, no move, not active */); Fly.Pump(); }
        f.SetPinned(true); ToFront();
        Assert.True(Above(o, h), "pinned, it is a window like any other");
        f.SetPinned(true, onTop: true); ToFront();
        Assert.True(Above(h, o), $"on top, it stays over it; style {GetWindowLongPtr(h, -20):x}");
        SetWindowPos(h, -2 /* no longer topmost, and nobody tells the panel */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); ToFront();
        Assert.True(Above(o, h));
        f.ShowAgents(AgentsPaneTests.Busy()); ToFront();
        Assert.True(Above(h, o), "the next reading puts it back");
        f.SetPinned(true); ToFront();
        Assert.True(Above(o, h));
        other.Close();
        f.Close();
    });

    /// Put away and asked for again, it opens loose where it was put, not by the clock.
    [Fact]
    public void Opened_again_it_is_where_it_was_put() => Fly.Sta(() =>
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        Motion.PinEnabled = false;
        var f = Fly.New(0);
        f.TestCorner = null;
        f.WorkAreaHeight = null;
        f.Render(AgentsPaneTests.Accounts(), null);
        var area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
        foreach (var (to, x, y) in new[] { ("left top", area.Left, area.Top), ("", area.Left + 100, area.Top + 60), ("right bottom", area.Right - 400, area.Bottom - 300) })
        {
            f.SetPinned(true, onTop: true);
            f.ShowPinnedAt(x, y, to);
            Fly.Pump();
            var was = (f.PinnedLeft, f.PinnedTop);
            f.Dismiss();
            f.Loosen();
            f.ShowNearTray();
            Fly.Pump();
            Assert.Equal((false, to, was), (f.Pinned, f.StuckTo, (f.PinnedLeft, f.PinnedTop)));
            f.Dismiss();
        }
        f.Close();
    });

    /// The pinned panel, dragged by its foot into each corner: it lies on both edges, and letting go of it moves nothing.
    [Fact]
    public void The_mouse_drags_the_panel_into_every_corner_and_it_stays_as_it_is_let_go() => Fly.Sta(() =>
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return;
        Motion.PinEnabled = false;
        Palette.ForceDark = false;
        try
        {
            var f = Fly.New(0);
            f.TestCorner = null;
            f.WorkAreaHeight = null;
            f.Render(AgentsPaneTests.Accounts(), null);
            f.ShowAgents(AgentsPaneTests.Busy());
            f.SetPinned(true, onTop: true); // other tests leave windows behind
            var area = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
            f.ShowPinnedAt(area.Left + 100, area.Top + 60, "");
            Fly.Pump();
            var h = new System.Windows.Interop.WindowInteropHelper(f).Handle;
            var screen = GetDC(0);
            Rect Card() => new(f.CardElement.PointToScreen(default), f.CardElement.PointToScreen(new(f.CardElement.ActualWidth, f.CardElement.ActualHeight)));
            void To(double x, double y) { SetCursorPos((int)x, (int)y); Thread.Sleep(15); Fly.Pump(); }
            foreach (var corner in new[] { "top right", "right bottom", "left top", "left bottom", "top right", "left bottom", "left top", "right bottom" })
            {
                var c = Card();
                Point from = new(c.Right - 12, c.Bottom - 8); // of its foot, where nothing is written
                Vector by = new(corner.Contains("left") ? area.Left + 9 - c.Left : area.Right - 9 - c.Right, corner.Contains("top") ? area.Top + 9 - c.Top : area.Bottom - 9 - c.Bottom);
                To(from.X, from.Y);
                // Windows gives a press to what it has drawn there: on a busy server that comes after the window does.
                Spot spot = new() { X = (int)from.X, Y = (int)from.Y };
                f.ShowAgents(AgentsPaneTests.Busy()); // as every reading does: it looks whether it is still on top
                Assert.True(Fly.Until(() => WindowFromPoint(spot) == h), $"{corner}: the panel at {c} is not under the pointer at {from}, but {WhatIsAt(spot)}; styles {GetWindowLongPtr(h, -20):x} and {GetWindowLongPtr(WindowFromPoint(spot), -20):x}, over it: {Above(h, WindowFromPoint(spot))}");
                mouse_event(2, 0, 0, 0, 0);
                Assert.True(Fly.Until(() => Mouse.LeftButton == MouseButtonState.Pressed && Mouse.Captured != null), $"{corner}: not taken at {from} of {c}; button {Mouse.LeftButton}, over {Mouse.DirectlyOver}");
                for (var i = 1; i <= 12; i++)
                {
                    To(from.X + by.X * i / 12, from.Y + by.Y * i / 12);
                    if (i == 6) Mouse.Capture(null); // as when a window opens meanwhile
                }
                Assert.True(Fly.Until(() => f.StuckTo == corner), $"{corner}: held at {Card()}, on '{f.StuckTo}'");
                Rect held = Card();
                GetWindowRect(h, out var before);
                // Beside the card, where it would flash were it drawn in the wrong place for a moment.
                int x = (int)held.X + 200, y = corner.Contains("top") ? (int)held.Bottom + 40 : (int)held.Top - 40;
                var ground = GetPixel(screen, x, y);
                var (seen, stop) = (0, false);
                var watch = new Thread(() => { while (!Volatile.Read(ref stop)) if (GetPixel(screen, x, y) != ground) seen++; });
                watch.Start();
                mouse_event(4, 0, 0, 0, 0);
                var free = Fly.Until(() => Mouse.LeftButton == MouseButtonState.Released && Mouse.Captured == null);
                for (var i = 0; i < 20; i++) { Thread.Sleep(10); Fly.Pump(); }
                Volatile.Write(ref stop, true);
                watch.Join();
                Assert.True(free, $"{corner}: still in the hand");
                GetWindowRect(h, out var after);
                var at = Card();
                Assert.Equal((corner, held), (f.StuckTo, at));
                Assert.Equal(corner.Contains("top") ? area.Top : area.Bottom, corner.Contains("top") ? at.Top : at.Bottom, 0.5);
                Assert.Equal(corner.Contains("left") ? area.Left : area.Right, corner.Contains("left") ? at.Left : at.Right, 0.5);
                Assert.Equal((corner, before.Left, before.Top, 0), (corner, after.Left, after.Top, seen));
            }
            f.Close();
        }
        finally { mouse_event(4, 0, 0, 0, 0); Fly.Pump(); Palette.ForceDark = null; } // no test after it finds the button down
    });

    /// With FLY_SHOT_DIR set: how it looks in the hand.
    [Fact]
    public void Pictures() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = false;
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            try
            {
                void Shot(string name, Func<AgentsPane, FrameworkElement> piece, Point at, Vector by)
                {
                    var f = AgentsPaneTests.Shown(AgentsPaneTests.Busy());
                    var pane = Pane(f);
                    Drag(pane, piece(pane), at, by, drop: false);
                    f.UpdateLayout();
                    Fly.Save(Fly.Picture(f.CardElement, 1.5), Path.Combine(dir, $"{(dark ? "dark" : "light")}-drag-{name}.png"));
                    pane.Drop();
                    f.Dispose();
                }
                Shot("row", p => p.Strip.Apps.Last(), new(200, 10), new(0, -60));
                Shot("tile", p => p.Strip.Apps.First(), new(AgentsPane.BaseWidth - 15, 20), new(-24, 0));
                Shot("computer", p => p.MachineHeads.First(), new(20, 12), new(0, 90));
            }
            finally { Palette.ForceDark = null; }
        }
    });
}
