using System.Text.Json;
using System.Windows;
using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;
using Point = System.Windows.Point;

namespace Shiftbar.Tests;

/// With FLY_FILM_DIR set: the README's films, frame by frame, of the real panel with invented accounts and work; where the pointer
/// is in each goes to a file beside them. dock/tools/make-readme-art.py puts them together.
public sealed partial class AgentsPaneTests
{
    const double Frame = 1000.0 / 30;

    /// One film: the panel, and what happens in it.
    sealed class Reel(string dir, string name, Flyout f)
    {
        readonly List<double[]?> _pointer = [];
        double _t = 3000;
        Point? _at;
        /// Every second of film: the running times move on.
        public Action<double>? Second { get; set; }
        public Flyout Panel => f;

        public void Start() { Fly.At(_t, f.Agents); f.UpdateLayout(); }

        /// The pointer goes from where it is to `to` while `ms` pass; `each`: with every frame.
        public void Run(double ms, Point? to = null, Action<Point>? each = null, bool down = false)
        {
            var (from, n) = (_at ?? to, Math.Max(1, (int)Math.Round(ms / Frame)));
            for (var i = 1; i <= n; i++)
            {
                var before = Math.Floor((_t - 3000) / 1000);
                _t += Frame;
                if (Math.Floor((_t - 3000) / 1000) is var s && s != before) Second?.Invoke(s);
                if (to is { } end && from is { } start) { var p = (double)i / n; p = p * p * (3 - 2 * p); _at = start + (end - start) * p; each?.Invoke(_at.Value); }
                Fly.At(_t, f.Agents);
                f.UpdateLayout();
                Fly.Save(Fly.Picture(f.CardElement, 2), Path.Combine(dir, $"{name}-{_pointer.Count:000}.png"));
                _pointer.Add(_at is { } a ? [a.X, a.Y, down ? 1 : 0] : null);
            }
        }

        public Point On(FrameworkElement e, Point p) => e.TranslatePoint(p, f.CardElement);
        public void Place(Point p) => _at = p;
        public void End() { File.WriteAllText(Path.Combine(dir, name + ".json"), JsonSerializer.Serialize(_pointer)); f.Dismiss(); f.Close(); }
    }

    static Flyout ForFilm(RunsView v)
    {
        var f = Fly.New(1300);
        var a = Accounts();
        Snapshot One(string cli, double five, double week, double hours, double days, string mail) => Others(cli, five, week, hours, days) with { Accounts = [Others(cli, five, week, hours, days).Accounts[0] with { Email = mail }] };
        f.Others = [("codex", One("codex", 12, 40, 3.1, 5.1, "dev@example.com"), null), ("grok", One("grok", 7, 9, 4.1, 6.1, "me@example.com"), null), ("agy", One("agy", 55, 82, 2.1, 2.1, "me@example.com"), null)];
        f.Render(Claudes(2), null, sessions: [Live(3, "busy")]);
        f.SetStatus("12:00");
        f.ShowAgents(v);
        f.ShowForTest();
        f.Agents.Live = true;
        return f;
    }

    static Snapshot Claudes(int inUse)
    {
        var a = Accounts();
        var now = DateTimeOffset.UtcNow;
        Usage U(double five, double h, double week, double d) => new(new Window(five, now.AddHours(h)), new Window(week, now.AddDays(d)), null, null);
        (string Mail, Usage Use)[] all = [("side@example.com", U(100, 2.2, 58, 2.1)), ("work@example.com", U(94, 1.1, 71, 1.2)), ("team@example.com", U(5, 4.1, 12, 4.1))];
        return a with { Accounts = [.. a.Accounts.Select((x, i) => x with { Number = i + 1, Email = all[i].Mail, Alias = null, UsageStatus = "ok", Disabled = false, Usage = all[i].Use, LastGoodUsage = all[i].Use, Active = i + 1 == inUse })] };
    }

    /// `s`: how far the film is; `away`: the big suite is on the other computer; `done`: it is over.
    static RunsView Day(double s, string? phase = null, bool away = false, bool done = false)
    {
        Run Go(string id, string label, double sec, string where, int workers, double? est, string? ph = null) => new(id, "", "", label, "npm test", null, where, DateTime.UtcNow.AddSeconds(-sec - s - 0.5), est, workers, ph);
        var suite = away ? Go("suite", "Whole test suite", phase == null ? 2 : 0, "mini", 6, 190, phase) : null;
        return new([Pc with { Cpu = 31 }, Mini with { Cpu = away && phase == null ? 66 : 14 }],
        [
            new(Win("claude", 3, "Checkout page rework", "shop"), suite is null ? [] : [suite], Live(3, "busy")),
            new(Win("agy", 2, "Search page redesign", "web"), [Go("types", "Type check", 41, "mini", 2, 90)]),
            new(Win("grok", 6, "Release notes", "site"), [Go("links", "Check every link", 154, LocalMachine.Id, 2, 300)]),
            new(Win("codex", 1, "Faster image uploads", "api"), [Go("unit", "Unit tests", 72, LocalMachine.Id, 5, 190)]),
            new(Win("claude", 4, "Flaky login test", "api", AgentWindow.Idle), [], Live(4, "idle")),
        ], null) { Ended = done ? new Dictionary<string, bool> { ["suite"] = true } : new Dictionary<string, bool>() };
    }

    static void Roll(string name, Func<Flyout> open, Action<Reel> play)
    {
        if (Environment.GetEnvironmentVariable("FLY_FILM_DIR") is not { Length: > 0 } dir) return;
        Fly.Sta(() =>
        {
            Motion.PinEnabled = true;
            Motion.PinNow = 1000;
            Palette.ForceDark = true;
            try
            {
                var reel = new Reel(dir, name, open());
                reel.Start();
                play(reel);
                reel.End();
            }
            finally { Palette.ForceDark = null; }
        });
    }

    [Fact]
    public void Film_work_goes_to_the_other_computer() => Roll("work", () => ForFilm(Day(0)), r =>
    {
        (string? Phase, bool Away, bool Done) now = (null, false, false);
        double s = 0;
        void Show(string? phase, bool away, bool done = false) { now = (phase, away, done); r.Panel.ShowAgents(Day(s, phase, away, done)); }
        r.Second = x => { s = x; Show(now.Phase, now.Away, now.Done); };
        r.Run(900);
        Show("Sending", true); r.Run(1100);
        Show("Setting up", true); r.Run(500);
        Show(null, true); r.Run(3000);
        Show("Bringing results back", true); r.Run(900);
        Show(null, false, true); r.Run(2000);
    });

    [Fact]
    public void Film_another_account_takes_over() => Roll("switch", () => ForFilm(Day(0)), r =>
    {
        var claude = r.Panel.Agents.Strip.Apps.First();
        r.Second = s => r.Panel.ShowAgents(Day(s));
        Point Tile(int n, double x) => r.On(claude, new(claude.PlaceOf(n).X + x, 20));
        r.Place(r.On(claude, new(300, 190)));
        r.Run(500);
        r.Run(700, Tile(3, 16));
        claude.Press(new(claude.PlaceOf(3).X + 16, 20)); r.Run(900);
        var sw = Tile(3, claude.PlaceOf(3).W - 26) + new Vector(0, 7);
        r.Run(500, sw);
        claude.Press(new(claude.PlaceOf(3).X + claude.PlaceOf(3).W - 32, 20)); r.Run(500);
        r.Panel.Render(Claudes(3), null); r.Run(1100);
        r.Run(700, r.On(claude, new(300, 190))); r.Run(900);
    });

    [Fact]
    public void Film_dragged_into_place() => Roll("drag", () => ForFilm(Day(0)), r =>
    {
        var pane = r.Panel.Agents;
        r.Second = s => r.Panel.ShowAgents(Day(s));
        void Drag(Func<FrameworkElement> piece, Point at, Vector by)
        {
            var e = piece();
            var from = r.On(e, at);
            r.Run(600, from);
            r.Run(130, from, down: true);
            Point In(Point p) => r.Panel.CardElement.TranslatePoint(p, pane);
            Assert.True(pane.Lift(e, In(from), In(from + by / 20)));
            r.Run(950, from + by, p => pane.CarryTo(In(p)), down: true);
            r.Run(200, from + by, down: true);
            pane.Drop();
            r.Run(500);
        }
        var start = r.On(pane.Strip, new(330, 230));
        r.Place(start);
        r.Run(300);
        Drag(() => pane.MachineHeads.Last(), new(170, 14), new(0, -130));
        Drag(() => pane.Strip.Apps.Last(), new(215, 18), new(0, -72));
        r.Run(600);
        Drag(() => pane.Strip.Apps.ElementAt(2), new(215, 18), new(0, 72));
        Drag(() => pane.MachineHeads.First(), new(170, 14), new(0, 130));
        r.Run(500, start);
    });

    static RunsView Here(params Machine[] others) => Day(0) is var d ? d with { Machines = [Pc, .. others], Windows = [.. d.Windows.Where(w => w.Window.Cli is "grok" or "codex")] } : d;

    [Fact]
    public void Film_another_computer_is_connected()
    {
        Desk d = null!;
        Setup setup = null!;
        Action<double> wait = null!;
        Roll("connect", () =>
        {
            (var f, d, setup, wait) = First();
            f.ShowAgents(Here());
            f.Agents.Live = true;
            setup.Press("computers");
            return f;
        }, r =>
        {
            var ask = r.Panel.Agents.Ask;
            Point Button(string says) => ask.Buttons.First(b => b.Text == says) is var b ? r.On(b, new(b.ActualWidth / 2, 21)) : default;
            r.Place(r.On(ask, new(330, 330)));
            r.Run(500);
            d.Near(Office); d.Say("""{"found":[{"id":"ab","name":"Mac mini","system":"macOS","at":"10.0.0.2"}]}"""); r.Run(900);
            r.Run(700, Button("Connect")); r.Run(130, down: true);
            setup.Press("connect:ab"); r.Run(400);
            d.Say("""{"number":"482 913","name":"Mac mini"}"""); r.Run(1500);
            r.Run(600, Button("Yes")); r.Run(130, down: true);
            setup.Press("same:482 913"); r.Run(500);
            d.Say("""{"done":{"id":"ab","name":"Mac mini","cores":10,"git":true}}"""); r.Panel.ShowAgents(Here(Mini)); r.Run(2200);
        });
    }
}
