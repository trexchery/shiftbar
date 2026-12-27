using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Shiftbar.Fly;
using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

public sealed class DeckTests
{
    /// Two accounts, a computer with 4 windows and one with `more`.
    static List<Deck.Item> List(int more = 12)
    {
        var l = new List<Deck.Item>();
        double y = 0;
        void Add(double h, double gap = 4, bool heads = false) { l.Add(new(y, h, heads)); y += h + gap; }
        Add(38); Add(38);
        Add(58, 0, true); for (var i = 0; i < 4; i++) Add(32);
        y += 8;
        Add(58, 0, true); for (var i = 0; i < more; i++) Add(32);
        return l;
    }

    const double View = 400;

    /// Wherever the list is, whatever is open is whole and lies on nothing else, and what is not is one of the edges.
    [Fact]
    public void Nothing_is_ever_cut_or_covered()
    {
        var list = List();
        var all = list[^1].End;
        for (double at = 0; at <= Deck.End(list, all - View); at += 0.5)
        {
            var spots = Deck.Lay(list, at, View, all);
            double foot = 0;
            for (var i = 0; i < list.Count; i++)
                if (spots[i].Open)
                {
                    var top = spots[i].Slot ?? list[i].Y - at;
                    if (spots[i].Slot is null or -6) Assert.True(top >= foot - (list[i].Heads ? 6.7 : 1.3), $"{i} at {at}: {top} under {foot}");
                    foot = top + list[i].H;
                    Assert.True(foot <= View + 1);
                }
                else if (spots[i].Shown)
                {
                    Assert.True(spots[i].Slot >= foot - 0.7, $"{i} at {at}: {spots[i].Slot} under {foot}");
                    foot = spots[i].Slot!.Value + Deck.Edge;
                    Assert.True(foot <= View);
                }
            Assert.InRange(spots.Count(s => s.Shown && !s.Open), 0, Deck.Most);
        }
    }

    [Fact]
    public void A_list_that_fits_has_no_edges() => Assert.All(Deck.Lay(List(2), 0, 600, List(2)[^1].End), s => Assert.True(s is { Open: true, Slot: null }));

    [Fact]
    public void Its_computer_stays_at_the_top_until_the_next_one_comes()
    {
        var list = List();
        var all = list[^1].End;
        Assert.Null(Deck.Lay(list, 84, View, all)[2].Slot); // it is only just there
        Assert.Equal(-6, Deck.Lay(list, 130, View, all)[2].Slot);
        var next = list[7].Y;
        Assert.Equal(-28, Deck.Lay(list, next - 30, View, all)[2].Slot); // pushed out by the next
        Assert.True(Deck.Lay(list, next + 60, View, all)[2] is { Open: false, Shown: false });
        Assert.Equal(-6, Deck.Lay(list, next + 60, View, all)[7].Slot);
    }

    [Fact]
    public void It_comes_to_rest_with_a_whole_window_first_and_reaches_the_last()
    {
        var list = List();
        var all = list[^1].End;
        var end = Deck.End(list, all - View);
        Assert.InRange(end - (all - View), 0, 36);
        Assert.True(Deck.Lay(list, end, View, all)[^1].Open);
        Assert.Equal(0, Deck.Settle(list, 10, end));
        for (double to = 0; to < end; to += 7)
        {
            var at = Deck.Settle(list, to, end);
            Assert.InRange(at - to, -50, 50);
            var spots = Deck.Lay(list, at, View, all);
            var first = Array.FindIndex(spots, s => s.Open && s.Slot == null);
            var under = spots.Take(first).ToList().FindIndex(s => s is { Open: true, Slot: > -7 });
            Assert.Equal(under < 0 ? list[first].Heads && at > 0 ? -6 : 0 : list[under].H - 6, list[first].Y - at, 1.0);
        }
        for (var i = 0; i < list.Count; i++)
            foreach (var from in new[] { 0, 100, end }) Assert.True(Deck.Lay(list, Math.Clamp(Deck.Show(list, i, from, View), 0, end), View, all)[i].Open, $"{i} from {from}");
    }
}

public sealed partial class AgentsPaneTests
{
    static RunsView Many(int more = 11) => Busy() with { Windows = [.. Busy().Windows.Skip(2), .. Enumerable.Range(20, more).Select(i => new WindowRuns(Win(i % 3 == 0 ? "agy" : i % 2 == 0 ? "codex" : "claude", i, "One more piece of work " + i, "api", i > 27 ? AgentWindow.Idle : AgentWindow.Busy),
        i > 25 ? [] : [new Run("s" + i, "", "", "Suite " + i, "npm test", null, i % 4 == 0 ? "mini" : LocalMachine.Id, DateTime.UtcNow.AddSeconds(-40 * i), 900, 2)])), ] };

    static void Turn(Flyout f, int delta) => f.AgentScroller.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.MouseWheelEvent });

    [Fact]
    public void The_list_scrolls_by_whole_windows_and_what_lies_below_shows_as_edges() => Fly.Sta(() =>
    {
        Motion.PinEnabled = true;
        Motion.PinNow = 1000;
        var f = Shown(Many());
        double t = 3000;
        void Run(double ms, string? shots = null)
        {
            for (var end = t + ms; t < end; t += 32)
            {
                Fly.At(t, f.Agents);
                if (f.AgentScroller.Edges!.Covered() is { } over) Assert.Fail($"at {t}: {over}");
                if (shots != null) Shoot(f, shots, f.AgentScroller);
            }
        }
        Run(600);
        var (s, deck) = (f.AgentScroller, f.AgentScroller.Edges!);
        s.UpdateLayout();
        Shoot(f, "rest", f.AgentScroller);
        Assert.InRange(deck.Spots.Count(x => x is { Open: false, Shown: true }), 1, Deck.Most);
        Assert.StartsWith($"{deck.Below.OfType<AgentCard>().Count()} more", DeckWords.Of(deck.Below).Text);
        Assert.Null(deck.Pieces[0].Clip);
        Assert.NotNull(deck.Below[0].Clip);

        Turn(f, -120);
        Run(500, "scroll");
        var one = s.Offset;
        Assert.InRange(one, 30, 120);
        for (var k = 0; k < 12; k++) { Turn(f, -120); Run(96, "scroll"); }
        Run(700, "scroll");
        Assert.Equal(s.Max, s.Offset, 0.7);
        Assert.Empty(deck.Below);
        Assert.True(deck.Spots.TakeWhile(x => !x.Open).Count() is var k0 && ((IEdged)deck.Pieces[k0]).Heads); // its computer is still told
        Shoot(f, "rest", f.AgentScroller);
        Run(400);
        Assert.True(Frames.AtRest, "nothing runs once it is still");

        // Small turns, as of a touchpad: it settles on a whole window afterwards.
        for (var k = 0; k < 9; k++) { Turn(f, 24); Run(32, "scroll"); }
        Run(700, "scroll");
        Assert.Equal(deck.Settle(s.Offset, s.Max), s.Offset, 0.7);
        Shoot(f, "rest", f.AgentScroller);

        // A window that ends while the list is scrolled leaves no trace of itself.
        f.ShowAgents(Many(8));
        Run(900, "scroll");
        Assert.All(deck.Pieces.Zip(deck.Spots), p => Assert.Equal(p.Second.Open, p.First.Clip == null));
        s.ResetScroll();
        Run(600);
        Assert.Equal(0, s.Offset);

        // To the end in one go: it never stands still on the way.
        for (var k = 0; k < 12; k++) Turn(f, -120);
        var was = 0.0;
        for (var n = 0; Math.Abs(s.Offset - s.Max) > 0.7; n++, was = s.Offset)
        {
            Run(32, "end");
            Assert.True(n < 40 && s.Offset > was + 0.01, $"frame {n}: {was} to {s.Offset} of {s.Max}");
        }
        f.Dismiss();
        f.Close();
    });
}
