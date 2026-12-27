using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public partial class AgentsPaneTests
{
    /// With FLY_BENCH set to a file: what each motion costs, frame by frame. `work`: from a frame's start until it is laid out and
    /// drawn, on the thread that also takes the clicks. A frame has 16.7 ms at 60 Hz and 6.9 at 144.
    [Fact]
    public void What_each_motion_costs()
    {
        if (Environment.GetEnvironmentVariable("FLY_BENCH") is not { Length: > 0 } file) return;
        var lines = new List<string>();
        Fly.Sta(() =>
        {
            Motion.PinEnabled = true;
            void Measure(string what, Action start)
            {
                var (work, begun, first, clock) = (new List<double>(), 0L, 0d, Stopwatch.StartNew());
                void Frame(object? s, EventArgs e)
                {
                    var t = Stopwatch.GetTimestamp();
                    if (begun == 0) { begun = t; first = clock.Elapsed.TotalMilliseconds; }
                    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Loaded, () => work.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds));
                }
                CompositionTarget.Rendering += Frame;
                GC.Collect();
                var (bytes, gcs) = (GC.GetAllocatedBytesForCurrentThread(), GC.CollectionCount(0));
                clock.Restart();
                start();
                var block = clock.Elapsed.TotalMilliseconds;
                for (var end = clock.Elapsed.TotalMilliseconds + 700; clock.Elapsed.TotalMilliseconds < end && !(clock.Elapsed.TotalMilliseconds > 60 && Frames.AtRest);) { Fly.Pump(); Thread.Sleep(1); }
                bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
                var took = clock.Elapsed.TotalMilliseconds;
                CompositionTarget.Rendering -= Frame;
                var still = string.Join(", ", Frames.Moving.Select(o => o.GetType().Name).Distinct());
                Fly.Pump();
                work.Sort();
                double At(double q) => work.Count == 0 ? 0 : work[Math.Min(work.Count - 1, (int)(work.Count * q))];
                lines.Add($"{what,-26} starts {block,6:0.0} ms, first frame {first,6:0.0}; {work.Count,3} frames in {took,4:0} ms; work p50 {At(0.5),5:0.0} p90 {At(0.9),5:0.0} max {At(1),5:0.0}; {bytes / 1024.0 / Math.Max(1, work.Count),6:0} KB a frame, {GC.CollectionCount(0) - gcs} gc{(still.Length > 0 ? "; moves still: " + still : "")}");
            }
            for (var round = 0; round < 2; round++)
            {
                lines.Add(round == 0 ? "-- first time" : "-- again");
                var f = Fly.New(1300);
                f.Others = [("codex", Others("codex", 12, 40), null), ("grok", Others("grok", 0, 9), null), ("agy", Others("agy", 55, 22), null)];
                Measure("filled, unseen", () => { f.Render(Accounts(), null, sessions: [Live(3, "busy")]); f.ShowAgents(Busy()); });
                Measure("opens", () => f.ShowNearTray());
                var claude = f.Agents.Strip.Apps.First();
                Measure("a tile stretches", () => claude.Open(1));
                Measure("details unfold", () => claude.Fold(true));
                Measure("details fold", () => claude.Fold(false));
                Measure("tile goes back", () => claude.Open(null));
                Measure("the same view again", () => f.ShowAgents(Busy()));
                Measure("a run ends", () => f.ShowAgents(Without(Busy(), "Export the report", true)));
                Measure("a run comes", () => f.ShowAgents(Busy()));
                Measure("the clock ticks", () => f.Agents.Tick());
                Measure("leaves for the Mac", () => f.ShowAgents(Trip(null, there: false)));
                Measure("is sent", () => f.ShowAgents(Trip("Sending")));
                Measure("its workers fly", () => f.ShowAgents(Trip(null)));
                Measure("comes home", () => f.ShowAgents(Trip("Bringing results back")));
                f.ShowAgents(Busy());
                Measure("new usage", () => f.Render(Accounts() with { Accounts = [.. Accounts().Accounts.Select(a => a with { Usage = a.Usage == null ? null : a.Usage with { FiveHour = new Window(61, DateTimeOffset.UtcNow.AddHours(2)) } })] }, null, sessions: [Live(3, "busy")]));
                Measure("a switch", () => f.Render(Accounts() with { Accounts = [.. Accounts().Accounts.Select(a => a with { Active = a.Number == 1 })] }, null, sessions: [Live(3, "busy")]));
                Measure("settings open", () => { f.Settings.Show(SheetTests.Now, animate: false); f.ShowSettings(); });
                Measure("a setting unfolds", () => f.Settings.Sheet["auto"]!.Press(1));
                Measure("a switch flips", () => f.Settings.Sheet["prime"]!.Press(0));
                Measure("settings close", () => f.CloseSettings());
                Measure("closes", () => f.Dismiss());
                Measure("opens again", () => f.ShowNearTray());
                if (round == 1)
                {
                    // What the light along the foot costs while a project is on its way: the whole process, over two seconds.
                    double Cpu(int ms) { var p = Process.GetCurrentProcess(); var c = p.TotalProcessorTime; for (var end = Environment.TickCount64 + ms; Environment.TickCount64 < end;) { Fly.Pump(); Thread.Sleep(5); } p.Refresh(); return (p.TotalProcessorTime - c).TotalMilliseconds / ms * 100; }
                    f.ShowAgents(Trip(null, there: false)); Cpu(700);
                    var still = Cpu(2000);
                    f.ShowAgents(Trip("Sending")); Cpu(700);
                    lines.Add($"at rest {still:0.0}% of one core, while sending {Cpu(2000):0.0}%");
                }
                f.Close();
            }
        });
        File.WriteAllLines(file, lines);
    }
}
