using System.Drawing.Imaging;
using Shiftbar;
using Xunit;
using Xunit.Abstractions;

namespace Shiftbar.Tests;

// All accounts in this file are synthetic.

/// The flyout's motion, frame by frame with the clock pinned: what each moment of the opening shows, the settings handoff
/// landing where the flyout belongs, and Windows' "animation effects" off meaning no motion at all.
/// Set MOTION_FILM_DIR=<folder> to also save the opening of each candidate style as a filmstrip (the design board).
[Collection("flyout")] // pins the theme for the whole process: never alongside RenderTests
public class MotionTests(ITestOutputHelper output)
{
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Point p);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int size);

    static Snapshot Snap(double fiveHourWork = 92)
    {
        var now = DateTimeOffset.UtcNow;
        Window W(double p, double hours, string? name = null) => new(p, now.AddHours(hours), name);
        return new Snapshot(1, 2,
        [
            new Account(1, "personal@example.com", false, "ok", new Usage(W(34, 2.2), W(58, 50), null, null)),
            new Account(2, "work@example.com", true, "ok", new Usage(W(fiveHourWork, 1.1), W(71, 30), [W(88, 70, "Opus")], null), Alias: "work"),
            new Account(3, "side@example.com", false, "token_expired", null,
                LastGoodUsage: new Usage(W(5, 4), W(12, 90), null, null), Disabled: true),
        ]);
    }

    static void Sta(Action body)
    {
        Exception? failure = null;
        var t = new Thread(() => { try { body(); } catch (Exception e) { failure = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    static DashboardForm NewForm() =>
        new() { WorkAreaHeight = RenderPins.WorkAreaHeight, Location = new Point(-10000, -10000), HoldOpen = 1 };

    /// How opaque the panel's middle is in a frame (0..255), and how much of it differs from the background.
    static int CenterAlpha(Bitmap b) => b.GetPixel(b.Width / 2, b.Height / 2).A;

    static double RowInk(Bitmap surface, Rectangle r)
    {
        // Share of pixels in the rectangle that differ from the panel background: 0 = the row is not drawn yet.
        var back = Palette.Current.Back;
        int diff = 0, n = 0;
        for (var y = r.Top; y < r.Bottom; y += 2)
            for (var x = r.Left; x < r.Right; x += 2)
            {
                var c = surface.GetPixel(x, y);
                n++;
                if (Math.Abs(c.R - back.R) + Math.Abs(c.G - back.G) + Math.Abs(c.B - back.B) > 24) diff++;
            }
        return n == 0 ? 0 : diff / (double)n;
    }

    [Fact]
    public void OpeningRisesInAndItsRowsFollowOneAnother()
    {
        Sta(() =>
        {
            Motion.PinEnabled = true;
            DashboardForm.Style = DashboardForm.Cascade;
            using var form = NewForm();
            form.Render(Snap(), null);
            form.SetStatus("12:00");
            var (first, a0, below0) = form.OpenFrameAt(0, start: true);
            var length = form.OpenLengthMs;
            Assert.InRange(length, 250, 500); // long enough to read as motion, short enough never to wait on
            Assert.Equal(0, a0);
            Assert.True(below0 > 0, $"the window starts below its spot, got {below0}");

            var rows = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().ToList();
            Assert.Equal(3, rows.Count);
            var shade = Ui.S(14);
            Rectangle OnSurface(Control c)
            {
                var r = form.RectangleToClient(c.RectangleToScreen(c.ClientRectangle));
                r.Offset(shade, shade);
                return r;
            }
            Assert.True(RowInk(first, OnSurface(rows[0])) < 0.01, "at 0ms no row is drawn yet");

            // Mid-way: the first row is further along than the last.
            var (mid, _, _) = form.OpenFrameAt(110, start: false);
            var inkFirst = RowInk(mid, OnSurface(rows[0]));
            var inkLast = RowInk(mid, OnSurface(rows[^1]));
            output.WriteLine($"at 110ms: first row ink {inkFirst:0.000}, last {inkLast:0.000}");
            Assert.True(inkFirst > inkLast, $"rows cascade top to bottom: first {inkFirst:0.000}, last {inkLast:0.000}");

            // A frame must cost far less than one 8ms tick, rows re-rendered included.
            // The median, three passes: a busy machine's pauses are not the frame's cost.
            var times = new List<double>();
            for (var pass = 0; pass < 3; pass++)
                for (var ms = 0.0; ms < length; ms += 16)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    form.OpenFrameAt(ms, start: false).Surface.Dispose();
                    times.Add(sw.Elapsed.TotalMilliseconds);
                }
            times.Sort();
            var perFrame = times[times.Count / 2];
            output.WriteLine($"opening frame: median {perFrame:0.00} ms, fastest {times[0]:0.00}, slowest {times[^1]:0.00} (with a copy for the test)");
            // Wall-clock limits fail on a loaded runner, not on slow code: asserted only when asked (MOTION_PERF=1, run alone).
            if (Environment.GetEnvironmentVariable("MOTION_PERF") == "1")
                Assert.True(perFrame < 8, $"an opening frame took {perFrame:0.00} ms (median)");

            var (end, aEnd, belowEnd) = form.OpenFrameAt(length, start: false);
            Assert.Equal(255, aEnd);
            Assert.Equal(0, belowEnd);
            Assert.Equal(255, CenterAlpha(end));
            Assert.True(RowInk(end, OnSurface(rows[0])) > 0.02, "at the end every row is drawn");
            form.EndOpenForTest();
            first.Dispose(); mid.Dispose(); end.Dispose();
        });
    }

    [Fact]
    public void MetersFillFromEmptyAndEaseToANewReading()
    {
        Sta(() =>
        {
            Motion.PinEnabled = true;
            using var form = NewForm();
            form.Render(Snap(), null);
            var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First(r => r.Account.Active);
            var t0 = Motion.Now;
            row.BeginIntro(0, t0);
            Motion.PinNow = t0;
            Assert.Equal(92 * 0.15, row.MeterValues[0]!.Value, 1);
            Motion.PinNow = t0 + 5000;
            Assert.Equal(92, row.MeterValues[0]!.Value, 1);
            Motion.PinNow = null;

            // A refresh with a new reading: the new row starts where the old one was and eases to the new figure.
            using var form2 = NewForm();
            form2.Render(Snap(), null);
            row = form2.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First(r => r.Account.Active);
            form2.Render(Snap(fiveHourWork: 40), null);
            var next = form2.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First(r => r.Account.Active);
            Assert.NotSame(row, next);
            var start = next.MeterValues[0]!.Value;
            Assert.True(start > 80, $"the new row eases from the old reading, started at {start:0.0}");
            Motion.PinNow = Motion.Now + 5000;
            Assert.Equal(40, next.MeterValues[0]!.Value, 1);
            Motion.PinNow = null;
        });
    }

    [Fact]
    public void WithAnimationsOffNothingMoves()
    {
        Sta(() =>
        {
            Motion.PinEnabled = false;
            var t = new Tween(0);
            Assert.False(t.Set(1, 250));
            Assert.Equal(1, t.Value(Motion.Now));
            using var form = NewForm();
            form.Render(Snap(), null);
            var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First();
            row.BeginIntro(0, Motion.Now);
            Assert.Equal(row.Account.ShownUsage!.FiveHour!.Pct, row.MeterValues[0]!.Value, 1);
            var toggle = new Toggle("x");
            toggle.Checked = true;
            Assert.False(Motion.IsRunning(toggle));
        });
    }

    [Fact]
    public void SettingsHandoffLandsWhereTheFlyoutBelongs() => HandoffLands(null);

    /// Settings taller than the screen: Windows clamps the height, and the bottom edge must still hold.
    [Fact]
    public void SettingsHandoffTallerThanTheScreenStillLandsOnItsBottomEdge() => HandoffLands(20000);

    void HandoffLands(int? workArea)
    {
        Sta(() =>
        {
            Motion.PinEnabled = true;
            using var form = NewForm();
            if (workArea != null) form.WorkAreaHeight = workArea;
            form.Render(Snap(), null);
            form.Show();
            Application.DoEvents();
            var right = form.Right;
            var bottom = form.Bottom;
            form.ShowSettings(new SettingsPanel());
            Assert.True(form.IsMorphing, "opening settings is one motion");
            var deadline = Environment.TickCount64 + 5000;
            while (form.IsMorphing && Environment.TickCount64 < deadline) { Application.DoEvents(); Thread.Sleep(5); }
            Assert.False(form.IsMorphing, "the handoff ends");
            Assert.True(form.SettingsOpen);
            Assert.Equal(right, form.Right);
            Assert.Equal(bottom, form.Bottom);
            form.CloseSettings();
            deadline = Environment.TickCount64 + 5000;
            while (form.IsMorphing && Environment.TickCount64 < deadline) { Application.DoEvents(); Thread.Sleep(5); }
            Assert.False(form.SettingsOpen);
            Assert.Equal(right, form.Right);
            Assert.Equal(bottom, form.Bottom);
        });
    }

    /// A row opening resizes the real window once (off-screen) and glides on the overlay between the two heights.
    [Fact]
    public void ARowOpensInOneResizeAndGlides()
    {
        Sta(() =>
        {
            Motion.PinEnabled = true;
            using var form = NewForm();
            form.Render(Snap(), null);
            form.Show();
            Application.DoEvents();
            var (bottom, h0) = (form.Bottom, form.Height);
            var sizes = 0;
            form.SizeChanged += (_, _) => sizes++;
            var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First();
            form.ToggleRow(row);
            Assert.True(form.IsMorphing, "a row opening is drawn on the overlay");
            Assert.Equal(1, sizes);
            var h1 = form.Height;
            Assert.True(h1 > h0, "the window took its new height at once");
            using (var mid = form.MorphFrameAt(60)!)
            {
                var panelH = mid.Height - 2 * Ui.S(14); // the overlay's picture carries the shadow margin on each side
                Assert.True(panelH > h0 && panelH < h1, $"mid-glide the panel is {panelH}px, between {h0} and {h1}");
            }
            var deadline = Environment.TickCount64 + 3000;
            while (form.IsMorphing && Environment.TickCount64 < deadline) { Application.DoEvents(); Thread.Sleep(5); }
            Assert.False(form.IsMorphing);
            Assert.Equal(bottom, form.Bottom);
            Assert.Equal(1, sizes);
        });
    }

    /// A press on the gliding picture finishes the glide and reaches the row under it, at the spot it was drawn: the
    /// row's name line, though the row has moved since that frame.
    [Fact]
    public void APressDuringAGlideReachesTheRow()
    {
        Sta(() =>
        {
            Motion.PinEnabled = true;
            using var form = NewForm();
            form.Location = new Point(40, 420);
            form.Render(Snap(), null);
            form.Show();
            Application.DoEvents();
            var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First();
            form.ToggleRow(row);
            Assert.True(form.IsMorphing);
            using (form.MorphFrameAt(60)) { } // a frame on screen, a quarter of the way
            var shown = form.GlideShownForTest;
            var at = new Point(shown.X + row.Left + row.Width / 3, shown.Y + form.ListTopForTest + row.Top + Ui.S(12));
            var downs = 0;
            row.MouseDown += (_, _) => downs++;
            form.PressThrough(0x0201, at); // WM_LBUTTONDOWN on the overlay
            Assert.False(form.IsMorphing, "the press finished the glide");
            Assert.Equal(1, downs);
            Assert.InRange(row.PressedAt.Y, 0, row.CollapsedHeight - 1);
            Assert.InRange(row.PressedAt.Y, Ui.S(12) - 2, Ui.S(12) + 2);
        });
    }

    /// The press decides what a click is: pressed on the name line and released lower in the row (it moved under the
    /// pointer), the row still closes.
    [Fact]
    public void ARowClickIsDecidedByWhereItWasPressed()
    {
        Sta(() =>
        {
            Motion.PinEnabled = false;
            using var form = NewForm();
            form.Render(Snap(), null);
            form.Show();
            Application.DoEvents();
            var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First();
            form.ToggleRow(row);
            Application.DoEvents();
            Assert.True(row.Expanded);
            var down = new MouseEventArgs(MouseButtons.Left, 1, row.Width / 3, Ui.S(12), 0);
            var up = new MouseEventArgs(MouseButtons.Left, 1, row.Width / 3, row.CollapsedHeight + Ui.S(30), 0);
            typeof(Control).GetMethod("OnMouseDown", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(row, [down]);
            typeof(AccountRow).GetMethod("OnMouseClick", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(row, [up]);
            Application.DoEvents();
            Assert.False(row.Expanded, "pressed on the name line: the row closed");
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

    /// A list taller than the flyout: rows that glide in or out of view are cut at the list's edges, never drawn from the
    /// footer or the header of a picture, and every frame is drawn.
    [Fact]
    public void ARowGlidesInAListThatScrolls()
    {
        Sta(() =>
        {
            Motion.PinEnabled = true;
            var accounts = Enumerable.Range(1, 12).Select(i => new Account(i, $"user{i}@example.com", i == 1, "ok", null)).ToList();
            using var form = NewForm();
            form.WorkAreaHeight = 520;
            form.Render(new Snapshot(1, 1, accounts), null);
            form.Show();
            Application.DoEvents();
            var rows = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().ToList();
            foreach (var target in new[] { rows[2], rows[5], rows[5] })
            {
                form.ToggleRow(target);
                foreach (var ms in new[] { 0.0, 40, 90, 160, 239 })
                    using (var f = form.MorphFrameAt(ms)) Assert.NotNull(f);
                var deadline = Environment.TickCount64 + 3000;
                while (form.IsMorphing && Environment.TickCount64 < deadline) { Application.DoEvents(); Thread.Sleep(5); }
                Assert.False(form.IsMorphing);
                Assert.True(form.Height <= 520 * 0.8 + 1, "the flyout keeps its cap");
            }
        });
    }

    [Fact]
    public void CurvesStartAndEndWhereTheyShould()
    {
        foreach (var f in new[] { Motion.Enter, Motion.Exit, Motion.Settle, Motion.Fade })
        {
            Assert.Equal(0, f(0), 3);
            Assert.Equal(1, f(1), 3);
            var prev = 0.0;
            for (var p = 0.05; p <= 1; p += 0.05) { var v = f(p); Assert.True(v >= prev - 1e-6, "curves only go forward"); prev = v; }
        }
        Assert.True(Motion.Enter(0.25) > 0.6, "entering is fast out: most of the way in a quarter of the time");
        Assert.True(Motion.Exit(0.25) < 0.15, "leaving starts slowly and accelerates away");
    }

    /// The design board: each candidate style's opening as a strip of frames over a desktop-grey backdrop.
    [Fact]
    public void FilmstripsForTheDesignBoard()
    {
        if (Environment.GetEnvironmentVariable("MOTION_FILM_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var styles = new (string Name, DashboardForm.OpenStyle Style)[]
        {
            ("1-plain-fade", new(WinMs: 180, WinFadeMs: 180, WinRise: 14, WinScale: 1, FirstDelay: 0, Stagger: 0, StaggerRows: 1, ItemMs: 1, ItemRise: 0, Sweep: false)),
            ("2-fluent-slide", new(WinMs: 300, WinFadeMs: 60, WinRise: 48, WinScale: 1, FirstDelay: 0, Stagger: 0, StaggerRows: 1, ItemMs: 1, ItemRise: 0, Sweep: false)),
            ("3-cascade", DashboardForm.Cascade),
            ("4-stage", new(WinMs: 300, WinFadeMs: 120, WinRise: 10, WinScale: 1, FirstDelay: 60, Stagger: 55, StaggerRows: 4, ItemMs: 360, ItemRise: 26, Sweep: true)),
            ("5-bold-grow", new(WinMs: 360, WinFadeMs: 140, WinRise: 26, WinScale: 0.9, FirstDelay: 40, Stagger: 40, StaggerRows: 4, ItemMs: 340, ItemRise: 18, Sweep: true)),
        };
        double[] times = [0, 40, 80, 120, 170, 230, 320, 600];
        foreach (var dark in new[] { true, false })
            Sta(() =>
            {
                Motion.PinEnabled = true;
                Palette.ForceDark = dark;
                try
                {
                    foreach (var (name, style) in styles)
                    {
                        DashboardForm.Style = style;
                        using var form = NewForm();
                        form.Render(Snap(), null);
                        form.SetStatus("12:00");
                        var frames = new List<(Bitmap B, byte A, int Below)>();
                        foreach (var t in times) frames.Add(form.OpenFrameAt(t, start: t == 0));
                        form.EndOpenForTest();
                        int fw = frames[0].B.Width, fh = frames[0].B.Height + Ui.S(52), label = Ui.S(22);
                        using var strip = new Bitmap(fw * frames.Count, fh + label);
                        using (var g = Graphics.FromImage(strip))
                        {
                            g.Clear(dark ? Color.FromArgb(32, 36, 44) : Color.FromArgb(214, 222, 232));
                            using var font = new Font("Segoe UI", 9f);
                            for (var i = 0; i < frames.Count; i++)
                            {
                                var (b, a, below) = frames[i];
                                using var ia = new ImageAttributes();
                                ia.SetColorMatrix(new ColorMatrix { Matrix33 = a / 255f });
                                g.DrawImage(b, new Rectangle(i * fw, label + below, b.Width, b.Height), 0, 0, b.Width, b.Height, GraphicsUnit.Pixel, ia);
                                TextRenderer.DrawText(g, $"{name}  {times[i]:0} ms", font, new Point(i * fw + Ui.S(8), Ui.S(3)), dark ? Color.White : Color.Black);
                                b.Dispose();
                            }
                        }
                        strip.Save(Path.Combine(dir, $"{name}-{(dark ? "dark" : "light")}.png"));
                    }
                }
                finally { Palette.ForceDark = null; DashboardForm.Style = DashboardForm.Cascade; }
            });
    }

    /// The design board's other states: a row opening, the settings handoff, a toggle, the refresh turning, a new active
    /// account's ring. Each as a strip of frames.
    [Fact]
    public void StatesForTheDesignBoard()
    {
        if (Environment.GetEnvironmentVariable("MOTION_FILM_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        foreach (var dark in new[] { true, false })
            Sta(() =>
            {
                Motion.PinEnabled = true;
                Palette.ForceDark = dark;
                var tag = dark ? "dark" : "light";
                var backdrop = dark ? Color.FromArgb(32, 36, 44) : Color.FromArgb(214, 222, 232);
                void Strip(string name, List<(string Label, Bitmap B)> frames)
                {
                    int w = frames.Max(f => f.B.Width), h = frames.Max(f => f.B.Height), label = Ui.S(22), gap = Ui.S(10);
                    using var strip = new Bitmap((w + gap) * frames.Count, h + label);
                    using (var g = Graphics.FromImage(strip))
                    {
                        g.Clear(backdrop);
                        using var font = new Font("Segoe UI", 9f);
                        for (var i = 0; i < frames.Count; i++)
                        {
                            g.DrawImage(frames[i].B, i * (w + gap), label);
                            TextRenderer.DrawText(g, frames[i].Label, font, new Point(i * (w + gap) + Ui.S(6), Ui.S(3)), dark ? Color.White : Color.Black);
                            frames[i].B.Dispose();
                        }
                    }
                    strip.Save(Path.Combine(dir, $"{name}-{tag}.png"));
                }
                try
                {
                    using var form = NewForm();
                    form.Render(Snap(), null);
                    form.SetStatus("12:00");
                    form.Show();
                    Application.DoEvents();
                    Bitmap Shot() { var b = new Bitmap(form.Width, form.Height); form.DrawToBitmap(b, new Rectangle(0, 0, form.Width, form.Height)); return b; }

                    // A row opening: one resize off-screen, then the rows below glide down as the details are uncovered.
                    var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First();
                    var frames = new List<(string, Bitmap)> { ("closed", Shot()) };
                    form.ToggleRow(row);
                    foreach (var ms in new[] { 30.0, 60, 90, 130, 180 })
                        if (form.MorphFrameAt(ms) is { } f) frames.Add(($"{ms:0} ms", f));
                    var land = Environment.TickCount64 + 3000;
                    while (form.IsMorphing && Environment.TickCount64 < land) { Application.DoEvents(); Thread.Sleep(5); }
                    frames.Add(("open", Shot()));
                    Strip("expand", frames);
                    form.ToggleRow(row);
                    land = Environment.TickCount64 + 3000;
                    while (form.IsMorphing && Environment.TickCount64 < land) { Application.DoEvents(); Thread.Sleep(5); }

                    // Accounts to settings.
                    frames = [("accounts", Shot())];
                    form.ShowSettings(new SettingsPanel());
                    foreach (var ms in new[] { 40.0, 90, 150, 220 })
                        if (form.MorphFrameAt(ms) is { } f) frames.Add(($"{ms:0} ms", f));
                    while (form.IsMorphing) { Application.DoEvents(); Thread.Sleep(5); }
                    frames.Add(("settings", Shot()));
                    Strip("settings", frames);

                    // A toggle switching on.
                    var toggle = new Toggle("Switch automatically") { BackColor = Palette.Current.Back };
                    var host = new Form { FormBorderStyle = FormBorderStyle.None, Location = new Point(-10000, -10000), Size = new Size(Ui.S(220), Ui.S(40)), BackColor = Palette.Current.Back, ShowInTaskbar = false };
                    toggle.Location = new Point(Ui.S(10), Ui.S(9));
                    host.Controls.Add(toggle);
                    host.Show();
                    Application.DoEvents();
                    var t0 = Motion.Now;
                    toggle.Checked = true;
                    frames = [];
                    foreach (var ms in new[] { 0.0, 30, 60, 100, 150, 250 })
                    {
                        Motion.PinNow = t0 + ms;
                        var b = new Bitmap(host.Width, host.Height);
                        host.DrawToBitmap(b, new Rectangle(0, 0, host.Width, host.Height));
                        frames.Add(($"{ms:0} ms", b));
                    }
                    Motion.PinNow = null;
                    Strip("toggle", frames);
                    host.Dispose();

                    // The refresh button turning while a refresh runs, then easing upright.
                    var refresh = new Pill("", PillStyle.Icon, Ui.Refresh) { BackColor = Palette.Current.Back };
                    var host2 = new Form { FormBorderStyle = FormBorderStyle.None, Location = new Point(-10000, -10000), Size = new Size(Ui.S(40), Ui.S(40)), BackColor = Palette.Current.Back, ShowInTaskbar = false };
                    refresh.Location = new Point(Ui.S(6), Ui.S(6));
                    host2.Controls.Add(refresh);
                    host2.Show();
                    t0 = Motion.Now;
                    Motion.PinNow = t0;
                    refresh.Spinning = true;
                    frames = [];
                    foreach (var ms in new[] { 0.0, 90, 180, 270, 360 })
                    {
                        Motion.PinNow = t0 + ms;
                        var b = new Bitmap(host2.Width, host2.Height);
                        host2.DrawToBitmap(b, new Rectangle(0, 0, host2.Width, host2.Height));
                        frames.Add(($"{ms:0}", b));
                    }
                    Motion.PinNow = null;
                    Strip("refresh", frames);
                    host2.Dispose();

                    // A switch: the newly active account's dot sends out one ring.
                    var active = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First(r => r.Account.Active);
                    t0 = Motion.Now;
                    Motion.PinNow = t0;
                    active.Ripple();
                    frames = [];
                    foreach (var ms in new[] { 0.0, 80, 180, 320, 500, 720 })
                    {
                        Motion.PinNow = t0 + ms;
                        var b = new Bitmap(active.Width, active.Height);
                        active.DrawToBitmap(b, new Rectangle(0, 0, active.Width, active.Height));
                        frames.Add(($"{ms:0} ms", b));
                    }
                    Motion.PinNow = null;
                    Strip("ripple", frames);
                }
                finally { Palette.ForceDark = null; }
            });
    }

    static string TopAt(Form f)
    {
        var h = GetAncestor(WindowFromPoint(new Point(f.Left + f.Width / 2, f.Top + f.Height / 2)), 2);
        return h == f.Handle ? "ours" : $"other(topmost={(GetWindowLong(h, -20) & 8) != 0},layered={(GetWindowLong(h, -20) & 0x80000) != 0})";
    }

    static int Cloaked(IntPtr h) => DwmGetWindowAttribute(h, 14, out var v, 4) == 0 ? v : -1;

    /// On the real desktop: opens, expands a row, opens and closes settings, closes; screen captures every frame.
    /// Only with MOTION_SCREEN_DIR set (it shows a window at the bottom right of the screen for about three seconds).
    [Fact]
    public void RecordOnScreen()
    {
        if (Environment.GetEnvironmentVariable("MOTION_SCREEN_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        Sta(() =>
        {
            using var form = new DashboardForm { HoldOpen = 1 };
            form.Render(Snap(), null);
            form.SetStatus("12:00");
            var wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            var area = new Rectangle(wa.Right - Ui.S(420), wa.Bottom - Ui.S(900), Ui.S(420), Ui.S(900));
            area.Intersect(wa);
            var n = 0;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            void Film(double ms)
            {
                var end = sw.Elapsed.TotalMilliseconds + ms;
                while (sw.Elapsed.TotalMilliseconds < end)
                {
                    Application.DoEvents();
                    using var b = new Bitmap(area.Width, area.Height);
                    using (var g = Graphics.FromImage(b)) g.CopyFromScreen(area.Location, Point.Empty, area.Size);
                    b.Save(Path.Combine(dir, $"f{n:0000}.png"));
                    output.WriteLine($"f{n++:0000} t={sw.Elapsed.TotalMilliseconds:0} vis={form.Visible} win={IsWindowVisible(form.Handle)} at={form.Bounds} top={TopAt(form)} topmost={(GetWindowLong(form.Handle, -20) & 8) != 0} cloaked={Cloaked(form.Handle)} morph={form.IsMorphing} closing={form.IsClosing}");
                    Thread.Sleep(4);
                }
            }
            Film(150);
            form.ShowNearTray();
            Film(700);
            var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First();
            form.ToggleRow(row);
            Film(500);
            form.ToggleRow(row);
            Film(400);
            form.ShowSettings(new SettingsPanel());
            Film(600);
            form.CloseSettings();
            Film(600);
            form.Render(Snap(fiveHourWork: 60), null);
            Film(600);
            form.HoldOpen = 0;
            form.Dismiss();
            Film(400);
            output.WriteLine($"{n} frames in {sw.Elapsed.TotalMilliseconds:0} ms");
        });
    }

    /// A row painted straight into a picture (the opening redraws filling rows that way every frame) must match the row
    /// as Windows prints it: GDI text through a bitmap's own Graphics came out dark-fringed in the light theme.
    [Fact]
    public void ARowPaintedIntoAPictureMatchesItsPrint()
    {
        Sta(() =>
        {
            Palette.ForceDark = false;
            try
            {
                using var form = NewForm();
                form.Render(Snap(), null);
                form.Show();
                Application.DoEvents();
                var row = form.Controls.OfType<SmoothFlowPanel>().Single().Controls.OfType<AccountRow>().First();
                using var painted = new Bitmap(row.Width, row.Height, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(painted)) row.PaintInto(g);
                using var printed = new Bitmap(row.Width, row.Height, PixelFormat.Format24bppRgb);
                row.DrawToBitmap(printed, new Rectangle(0, 0, row.Width, row.Height));
                var differ = 0;
                for (var y = 0; y < row.Height; y++)
                    for (var x = 0; x < row.Width; x++)
                        if (painted.GetPixel(x, y) != printed.GetPixel(x, y)) differ++;
                Assert.True(differ < row.Width * row.Height / 200, $"{differ} pixels differ between the painted and the printed row");
            }
            finally { Palette.ForceDark = null; }
        });
    }

    /// A demo: the opening and the settings handoff at 120 frames a second over a backdrop. MOTION_VIDEO_DIR only.
    [Fact]
    public void VideoFrames()
    {
        if (Environment.GetEnvironmentVariable("MOTION_VIDEO_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        Sta(() =>
        {
            Motion.PinEnabled = true;
            Palette.ForceDark = true;
            try
            {
                DashboardForm.Style = DashboardForm.Cascade;
                using var form = NewForm();
                form.Render(Snap(), null);
                form.SetStatus("12:00");
                var n = 0;
                const int W = 520, H = 1240;
                void Put(Bitmap surface, byte alpha, int below, int left = -1)
                {
                    using var frame = new Bitmap(W, H);
                    using (var g = Graphics.FromImage(frame))
                    {
                        g.Clear(Color.FromArgb(32, 36, 44));
                        using var ia = new ImageAttributes();
                        ia.SetColorMatrix(new ColorMatrix { Matrix33 = alpha / 255f });
                        var x = left >= 0 ? left : W - surface.Width - 20;
                        g.DrawImage(surface, new Rectangle(x, H - surface.Height - 20 + below, surface.Width, surface.Height), 0, 0, surface.Width, surface.Height, GraphicsUnit.Pixel, ia);
                    }
                    frame.Save(Path.Combine(dir, $"v{n++:0000}.png"));
                }
                Bitmap? last = null;
                for (var i = 0; i < 24; i++) { using var e = new Bitmap(10, 10); Put(e, 0, 0); }
                for (var ms = 0.0; ms <= 520; ms += 1000 / 120.0)
                {
                    var (b, a, below) = form.OpenFrameAt(ms, start: ms == 0);
                    Put(b, a, below);
                    last?.Dispose();
                    last = b;
                }
                form.EndOpenForTest();
                for (var i = 0; i < 60; i++) Put(last!, 255, 0);
                form.Location = new Point(-10000, -10000);
                form.Show();
                Application.DoEvents();
                form.ShowSettings(new SettingsPanel());
                Bitmap? m = null;
                for (var ms = 0.0; ms < 300; ms += 1000 / 120.0)
                    if (form.MorphFrameAt(ms) is { } f)
                    {
                        // The handoff's frames are anchored at the bottom right like the flyout.
                        Put(f, 255, 0);
                        m?.Dispose();
                        m = f;
                    }
                for (var i = 0; i < 90; i++) Put(m!, 255, 0);
                last?.Dispose(); m?.Dispose();
            }
            finally { Palette.ForceDark = null; }
        });
    }
}
