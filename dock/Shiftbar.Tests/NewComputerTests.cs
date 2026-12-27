using System.Text.Json;
using Shiftbar.Fly;
using Xunit;

namespace Shiftbar.Tests;

public sealed partial class AgentsPaneTests
{
    /// The list with a computer being connected in it, and what the engine is told; each `say` is a line of the engine's.
    static (Flyout F, NewComputer New, Action<string> Say, List<string> Told, Func<int> GaveUp) Connect(bool begin = true)
    {
        var f = Shown(Busy());
        var (told, gaveUp) = (new List<string>(), 0);
        Action<JsonElement> heard = _ => { };
        f.Agents.New.Connecting = h => { heard = h; return (x => told.Add(JsonSerializer.Serialize(x)), () => gaveUp++); };
        if (begin) f.ConnectComputer();
        return (f, f.Agents.New, x => heard(JsonDocument.Parse(x).RootElement), told, () => gaveUp);
    }

    [Fact]
    public void A_computer_is_connected_in_the_list_one_question_at_a_time() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (f, n, say, told, gaveUp) = Connect(begin: false);
        var (connected, held) = (0, f.HoldOpen);
        f.ConnectComputer();
        n.Connected += () => connected++;
        void Click(string label) => n.Buttons.Single(b => b.Text == label).PerformClick();
        say("""{"looking":{"name":"Desk PC","at":["192.168.1.4"]}}""");
        Assert.Equal(("New computer", "There: press +, Another computer"), (n.Name_, n.Lines.Single().Text));
        n.Long = TimeSpan.Zero;
        n.Tick();
        Assert.Equal("Is Shiftbar installed there?", n.Lines.Single().Text); // nobody came for a while
        Assert.Equal(held + 1, f.HoldOpen); // the panel stays while the person is at the other computer
        say("""{"found":[{"id":"ab","name":"Mac mini","system":"macOS"},{"id":"cd","name":"Workshop","system":"Windows"}]}""");
        Assert.Equal(["Mac Mac mini", "PC Workshop"], n.Lines.Select(l => l.Slab + " " + l.Text));
        Assert.Empty(n.Buttons); // the whole line is the button
        n.Lines[0].Click!();
        say("""{"number":"123 456","name":"Mac mini"}""");
        Assert.Equal(("Mac mini", "123 456", "Same on Mac mini?"), (n.Name_, n.Lines.Single().Slab, n.Lines.Single().Text));
        Click("Yes");
        Assert.Equal(["{\"pick\":\"ab\"}", "{\"yes\":true,\"number\":\"123 456\"}"], told); // to this number, not to a later one
        say("""{"waiting":"Mac mini"}""");
        Assert.Equal(("123 456", "Now press Yes on Mac mini"), (n.Lines.Single().Slab, n.Lines.Single().Text));
        say("""{"done":{"id":"ab","name":"Mac mini","cores":10,"git":true}}""");
        Assert.Equal(("Connected", 1, 0), (n.Lines.Single().Text, connected, f.HoldOpen - held));
        Assert.Equal(1, gaveUp()); // the engine's own end is let go of once
        f.Close();
    });

    [Fact]
    public void Connecting_can_be_given_up_and_tried_again() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (f, n, say, _, gaveUp) = Connect(begin: false);
        var held = f.HoldOpen;
        f.ConnectComputer();
        Assert.True(n.Open);
        f.HandleKey(System.Windows.Input.Key.Escape);
        Assert.Equal((false, 1, 0), (n.Open, gaveUp(), f.HoldOpen - held));
        Assert.True(f.Visible); // Escape closed that, not the panel
        say("""{"number":"999 999","name":"Late"}"""); // what still comes is nothing any more
        Assert.False(n.Open);
        f.ConnectComputer();
        say("""{"failed":"The numbers did not match."}""");
        Assert.Equal((0, "Try again"), (f.HoldOpen - held, n.Buttons.Single().Text));
        n.Buttons.Single().PerformClick();
        Assert.True(n.Busy);
        f.Close();
        Assert.False(n.Busy); // the panel is gone: nobody is left to compare numbers
    });

    [Fact]
    public void An_engine_that_does_not_start_leaves_the_panel_as_free_as_before() => Fly.Sta(() =>
    {
        Motion.PinEnabled = false;
        var (f, n, _, _, _) = Connect(begin: false);
        var held = f.HoldOpen;
        n.Connecting = _ => throw new EngineException("blocked");
        f.ConnectComputer();
        n.Buttons.Single().PerformClick();
        Assert.Equal(("blocked", held), (n.Lines.Single().Text, f.HoldOpen));
        f.Close();
    });

    /// With FLY_SHOT_DIR set: each step as it stands in the list.
    [Fact]
    public void Pictures_of_connecting() => Fly.Sta(() =>
    {
        if (Fly.ShotDir is not { } dir) return;
        Motion.PinEnabled = true;
        string[] steps = ["""{"looking":{}}""", """{"found":[{"id":"a","name":"Workshop","system":"macOS"},{"id":"b","name":"Laptop","system":"Windows"}]}""",
            """{"number":"482 913","name":"Workshop"}""", """{"waiting":"Workshop"}""", """{"done":{"id":"a","name":"Workshop","cores":10,"git":true}}""", """{"failed":"The numbers did not match."}"""];
        foreach (var dark in new[] { true, false })
        {
            Palette.ForceDark = dark;
            try
            {
                for (var i = 0; i < steps.Length; i++)
                {
                    Motion.PinNow = 1000;
                    var (f, n, say, _, _) = Connect();
                    if (i is 3 or 5) say(steps[2]);
                    say(steps[i]);
                    f.UpdateLayout();
                    for (var t = 1000; t <= 1720; t += 40) Fly.At(t, f.Agents);
                    f.UpdateLayout();
                    Fly.Save(Fly.Picture(f.CardElement, 1), Path.Combine(dir, $"connect-{i}-{(dark ? "dark" : "light")}.png"));
                    f.Close();
                }
                Motion.PinNow = 1000;
                var (g, m, tell, _, _) = Connect();
                tell("""{"number":"482 913","name":"Somebody's rather long MacBook Pro"}""");
                for (var t = 1000; t <= 1720; t += 40) Fly.At(t, g.Agents);
                Fly.Save(Fly.Picture(g.CardElement, 1), Path.Combine(dir, $"connect-6-{(dark ? "dark" : "light")}.png"));
                g.Close();
            }
            finally { Palette.ForceDark = null; }
        }
    });
}
