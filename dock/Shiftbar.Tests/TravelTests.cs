using System.Windows;
using System.Windows.Media.Imaging;
using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public sealed partial class AgentsPaneTests
{
    /// Three windows on this PC; the first one's suite goes to the Mac mini.
    static RunsView Trip(string? phase, bool there = true, bool ended = false) => new([Pc, Mini with { Cpu = phase == null && there ? 60 : 12 }],
    [
        new(Win("claude", 3, "Checkout page rework", "shop"), there && !ended ? [new Run("suite", "", "", "Whole test suite", "npm test", null, "mini", DateTime.UtcNow.AddSeconds(-3), 190, 6, phase)] : [], Live(3, "busy")),
        new(Win("codex", 1, "Audit the acceptance criteria", "api"), [new Run("lint", "", "", "Lint the workspace", "npm run lint", null, LocalMachine.Id, DateTime.UtcNow.AddSeconds(-40), 90, 3)]),
        new(Win("agy", 2, "Search page redesign", "web"), [new Run("types", "", "", "Type check", "npm run types", null, "mini", DateTime.UtcNow.AddSeconds(-20), 60, 2)]),
    ], null) { Ended = ended ? new Dictionary<string, bool> { ["suite"] = true } : new Dictionary<string, bool>() };

    [Fact]
    public void Work_goes_to_another_computer_and_comes_home() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        Motion.PinNow = 1000;
        var f = Shown(Trip(null, there: false));
        Fly.At(3000, f.Agents);
        AgentCard Card() => f.Agents.Cards.Single(c => c.Window!.Window.Pid == 3);
        CoreStrip Mac() => f.Agents.MachineHeads.Single(h => h.Machine!.Id == "mini").Cores;
        double Top(UIElement e) => e.TranslatePoint(default, f.Agents).Y;
        double t = 3000;
        void Run(double ms, string? shots = null) { for (var end = t + ms; t < end; t += 40) { Fly.At(t, f.Agents); if (shots != null) Shoot(f, shots); } }

        var was = Top(Card());
        f.ShowAgents(Trip("Sending"));
        f.Agents.UpdateLayout();
        Assert.Equal(was, Top(Card()), 1.0); // it starts from where it was
        Assert.Equal("sending to Mac mini", Card().Last); // shorter only where the name would not stand beside it
        Assert.True(Ink.Width(Card().Name_, 10.5, true) <= Card().NameRoom);
        Assert.True(Card().Stream!.Runs);
        var kept = Mac().Of(Mac().Owners.First(o => o!.Contains("s3"))!);
        Assert.Equal(6, kept.Count); // its cores are kept, and nothing flies yet
        Assert.Equal(0, f.Agents.Flights.Count);
        Run(640, "trip");
        Assert.True(Top(Card()) < was - 60);

        f.ShowAgents(Trip("Setting up"));
        Assert.Equal("setting up", Card().Last);
        Run(80, "trip");

        f.ShowAgents(Trip(null));
        Assert.Null(Card().Stream);
        Assert.Equal("6 workers", Card().Last);
        Assert.Equal(6, f.Agents.Flights.Count); // one for each worker
        Run(1240, "trip");
        Assert.Equal(0, f.Agents.Flights.Count);
        Assert.Equal(6, Mac().Of(Mac().Owners.First(o => o!.Contains("s3"))!).Count);

        f.ShowAgents(Trip("Bringing results back"));
        Assert.Equal((0, "bringing results back"), (f.Agents.Flights.Count, Card().Last));
        Assert.Equal(6, Mac().Owners.Count(o => o?.Contains("s3") == true)); // it is not over yet
        Run(400, "trip");
        f.ShowAgents(Trip(null, ended: true));
        Assert.Equal((6, "done"), (f.Agents.Flights.Count, Card().Last));
        Assert.DoesNotContain(Mac().Owners, o => o?.Contains("s3") == true);
        // The row stands until the last of them is home, and goes at that very moment.
        var home = Flights.Ms + 5 * Flights.Apart;
        var land = Motion.Now + home;
        void At(double ms) { Fly.At(ms, f.Agents); Shoot(f, "trip"); }
        for (var ms = land - home + 40; ms < land - 1; ms += 40) At(ms);
        At(land - 1);
        Assert.Equal((1, AgentCard.BarHeight), (f.Agents.Flights.Count, Card().Height));
        At(land + 30);
        Assert.Equal(0, f.Agents.Flights.Count);
        Assert.InRange(Card().Height, 1, AgentCard.BarHeight - 1);
        At(land + Motion.Normal);
        Assert.Equal(0, Card().Height, 1.0);
        Assert.InRange((f.Agents.Endings.Values.Single().GoesUtc!.Value - f.Agents.Endings.Values.Single().AtUtc).TotalMilliseconds, home, home + Motion.Normal + 400);
        f.Dismiss();
        f.Close();
    });

    /// Nothing flies for work on this computer, nor for what was there when the panel opened.
    [Fact]
    public void Only_a_journey_that_is_seen_to_begin_is_shown() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        var f = Shown(Busy());
        Assert.Equal(0, f.Agents.Flights.Count);
        f.ShowAgents(Busy());
        Assert.Equal(0, f.Agents.Flights.Count);
        f.Close();
    });

    /// A window that was not there before, already at work on the other computer: it has no card yet when its workers set out.
    [Fact]
    public void A_new_window_can_already_be_at_work_elsewhere() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        Motion.PinNow = 1000;
        var with = Trip(null);
        var f = Shown(with with { Windows = [.. with.Windows.Skip(1)] });
        f.ShowAgents(with);
        Assert.Equal(6, f.Agents.Flights.Count);
        for (var t = 1000; t < 3000; t += 40) Fly.At(t, f.Agents);
        Assert.Equal(0, f.Agents.Flights.Count);
        Assert.Contains(f.Agents.Cards, c => c.Window!.Window.Pid == 3);
        f.Close();
    });

    static int _film;
    static void Shoot(Flyout f, string name, FrameworkElement? of = null)
    {
        if (Environment.GetEnvironmentVariable("FLY_FILM") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var a = of ?? f.Agents;
        var b = new RenderTargetBitmap((int)a.ActualWidth + 24, (int)a.ActualHeight + 12, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var v = new System.Windows.Media.DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle(Look.Current.Back, null, new Rect(0, 0, b.Width, b.Height));
            dc.DrawRectangle(new System.Windows.Media.VisualBrush(a) { Stretch = System.Windows.Media.Stretch.None, AlignmentX = System.Windows.Media.AlignmentX.Left, AlignmentY = System.Windows.Media.AlignmentY.Top }, null, new Rect(12, 6, a.ActualWidth, a.ActualHeight));
        }
        b.Render(v);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(b));
        using var s = File.Create(Path.Combine(dir, $"{name}{_film++:000}.png"));
        png.Save(s);
    }
}
