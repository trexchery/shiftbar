using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Mac.Tests;

/// What moves, and when: the same times and curves as the Windows panel's.
public class MotionTests
{
    const double Now = 1_000_000;
    static readonly PanelLayout Layout = new((text, size, bold) => text.Length * size * 0.55);

    static PanelWindow Window(params PanelRun[] runs) => new() { Cli = "claude", Pid = 7, Session = "s", Name = "Docs", Folder = "/x", Status = "idle", Since = Now - 300, Runs = runs };
    static readonly PanelRun Run = new() { Id = "r", Label = "tests", Machine = "here", Started = Now - 60, Estimate = 120, Workers = 2 };
    static PanelView View(bool? ok, params PanelRun[] runs) => new()
    {
        Machines = [new() { Id = "here", Name = "This Mac", Up = true, Cores = 8, Cpu = 40 }], Windows = [Window(runs)],
        Ended = ok is { } o ? new Dictionary<string, bool> { ["r"] = o } : null,
    };

    static Scene Body(PanelView view, Endings endings, Ease ease, CoreFades? cores = null) => Layout.Body(new() { View = view }, Look.Night, Now, new() { Endings = endings, Ease = ease, Cores = cores });
    static bool Says(Scene s, string text) => s.Ops.OfType<TextOp>().Any(t => t.Text == text);

    [Theory]
    [InlineData(true, "done"), InlineData(false, "failed"), InlineData(null, "ended")]
    public void A_run_that_ends_stays_ticked_off_and_then_folds_away(bool? ok, string word)
    {
        var (endings, ease) = (new Endings(), new Ease(10));
        endings.Update(View(null, Run), Now, 10, true, (_, _) => 0);
        var view = endings.Update(View(ok), Now, 11, true, (_, _) => 0);
        ease.Now = 11;
        Body(view, endings, ease);
        ease.Now = 11.5; // the tick has drawn itself
        var scene = Body(view, endings, ease);
        Assert.True(Says(scene, word));
        Assert.Equal(ok == null ? 0 : 2, scene.Ops.OfType<LineOp>().Count(l => l.Width == 1.9));
        Assert.False(endings.Leaving("r", 13.7));
        Assert.True(endings.Leaving("r", 13.8));

        ease.Now = 13.75;
        Body(view, endings, ease);
        ease.Now = 13.85;
        var folding = Body(view, endings, ease);
        Assert.InRange(folding.Pieces["hhere|" + Panel.KeyOf(Window())].Tall, 1, Panel.Bar - 1);

        view = endings.Update(View(ok), Now, 14, true, (_, _) => 0);
        Assert.Empty(endings.All);
        Assert.Empty(view.Windows[0].Runs);
    }

    [Fact]
    public void Nothing_is_kept_of_what_nobody_watched_and_of_what_never_began()
    {
        var endings = new Endings();
        endings.Update(View(null, Run), Now, 10, false, (_, _) => 0);
        endings.Update(View(true), Now, 11, false, (_, _) => 0);
        Assert.Empty(endings.All);
        endings.Update(View(null, Run with { Waiting = true }), Now, 12, true, (_, _) => 0);
        endings.Update(View(null), Now, 13, true, (_, _) => 0);
        Assert.Empty(endings.All);
    }

    [Fact]
    public void Its_line_stays_until_the_last_block_has_landed()
    {
        var endings = new Endings();
        var home = Sky.Flight + 5 * Sky.Apart;
        endings.Update(View(null, Run), Now, 10, true, (_, _) => home);
        endings.Update(View(true), Now, 10, true, (_, _) => home);
        Assert.False(endings.Leaving("r", 10 + home - 0.01));
        Assert.True(endings.Leaving("r", 10 + home + 0.01));
        Assert.Equal(10 + home + Endings.Fold, endings.All["r"].Until, 6);
    }

    [Fact]
    public void A_core_lights_as_its_own_worker_lands()
    {
        var (cores, waits, lit) = (new CoreFades(), new Tint(0x202020), new Tint(0xD97757));
        cores.Launched["line"] = 10;
        Assert.Equal(waits, cores.Landing("line", 0, waits, lit, 10.5));
        Assert.Equal(waits, cores.Landing("line", 1, waits, lit, 10.55));
        var flash = cores.Landing("line", 0, waits, lit, 10.521)!.Value;
        Assert.True(flash.Rgb > lit.Rgb);
        Assert.Null(cores.Landing("line", 0, waits, lit, 11)); // its colour
    }

    [Fact]
    public void The_lit_cores_follow_the_figure_and_do_not_waver()
    {
        var cores = new CoreFades();
        Assert.Equal(3, cores.Lit("here", 3.2));
        Assert.Equal(3, cores.Lit("here", 3.55));
        Assert.Equal(4, cores.Lit("here", 3.7));
    }

    [Fact]
    public void Rows_follow_one_another_as_the_panel_opens()
    {
        var state = new PanelState { Accounts = [new("claude", [Account(1), Account(2)])] };
        var scene = Layout.Body(state, Look.Night, Now, new());
        var half = Arrive.Opening(scene, 30, Look.Night);
        TextOp At(Scene s, int i) => (TextOp)s.Ops[s.Parts[i].First + 1 + Array.FindIndex([.. s.Ops.Skip(s.Parts[i].First + 1)], o => o is TextOp)];
        var (first, second) = (At(half, 0), At(half, 1));
        Assert.True(first.Base > At(scene, 0).Base); // on its way up
        Assert.Equal(At(scene, 1).Base + Shiftbar.Motion.Cascade.ItemRise, second.Base, 6); // not begun
        Assert.Equal(scene.Ops, Arrive.Opening(scene, Arrive.Takes, Look.Night).Ops);
        Assert.Equal(Shiftbar.Motion.Cascade.SweepFrom, Arrive.Sweep(0, 0), 6);
        Assert.Equal(1, Arrive.Sweep(Arrive.Takes, 3), 6);
    }

    static PanelAccount Account(int n) => new() { Number = n, Active = n == 1, Name = "a", From = "@example.com", Email = "a@example.com", Meters = [new("5h", 96, "1h", "14:05")] };

    [Fact]
    public void A_screen_reader_is_told_levels_switches_and_what_is_unfolded()
    {
        var state = new PanelState { Accounts = [new("claude", [Account(1), Account(2)])] };
        var shown = new Shown();
        var scene = Layout.Body(state, Look.Night, Now, new() { Shown = shown });
        var told = scene.Told[("unfold", new Whose("claude", 1))];
        Assert.Equal("Claude: a@example.com, in use, 5h 96%, nearly used up, resets in 1h", told.Name);
        Assert.False(told.Open);
        shown.Click("unfold", new Whose("claude", 1));
        scene = Layout.Body(state, Look.Night, Now, new() { Shown = shown });
        Assert.True(scene.Told[("unfold", new Whose("claude", 1))].Open);
        Assert.True(scene.Told[("include", new Include("claude", 1, false))].On);
        shown.Click("settings", null);
        scene = Layout.Body(state with { Config = new() { AutoPrime = false } }, Look.Night, Now, new() { Shown = shown });
        Assert.False(scene.Told[("set", new SetTo("autoPrime", true))].On);
    }

    [Fact]
    public void One_account_is_unfolded_at_a_time_and_folds_once_the_panel_is_left()
    {
        var shown = new Shown();
        shown.Click("unfold", new Whose("claude", 1));
        shown.Click("unfold", new Whose("codex", 1));
        Assert.Equal(new Whose("codex", 1), shown.Account);
        Assert.False(shown.Left(true, 10));
        Assert.False(shown.Left(false, 15)); // back in time: it begins anew
        Assert.False(shown.Left(true, 16));
        Assert.False(shown.Left(true, 21.9));
        Assert.True(shown.Left(true, 22.1));
        Assert.Null(shown.Account);
        shown.Click("unfold", new Whose("claude", 1));
        shown.Click("do", "rename");
        Assert.False(shown.Left(true, 30));
        Assert.False(shown.Left(true, 99)); // a name is being typed
        Assert.Equal("rename", shown.Tile);
    }

    [Fact]
    public void A_tile_goes_a_breath_past_its_place()
    {
        var (from, to) = (new Dictionary<Whose, Place> { [new("claude", 1)] = new(0, 30, 0) }, new Dictionary<Whose, Place> { [new("claude", 1)] = new(100, 30, 0) });
        Assert.True(Moves.Between(from, to, 0.6, Shiftbar.Motion.Spring).Values.Single().X > 100);
        Assert.Equal(100, Moves.Between(from, to, 1, Shiftbar.Motion.Spring).Values.Single().X, 6);
    }

    [Fact]
    public void A_stop_is_told_as_the_tray_tells_it()
    {
        var stop = new StoppedSession(1, "s", "/x/docs", "/x/.claude", null, "t.jsonl");
        var other = new Account(1, "b@example.com", true, "ok", null);
        var says = ContinueOn.Tell(stop, null, kept: false, on: other, inPlace: null, types: false, next: null);
        Assert.Equal("docs stopped at a usage limit", says.Title);
        Assert.StartsWith("Continue it on ", says.Body);
        Assert.StartsWith("Continue on ", says.Button);
        Assert.Null(ContinueOn.Tell(stop, null, false, null, null, false, null).Button);
        Assert.Equal("Continue in Codex", ContinueOn.Tell(stop, null, false, null, null, false, "Codex").Button);
    }
}
