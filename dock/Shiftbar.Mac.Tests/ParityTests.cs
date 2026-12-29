using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace Shiftbar.Mac.Tests;

/// The panel answers what the Python one before it answered, but for what `Since` names. The foot is another one since, so
/// LayoutTests has it.
public class ParityTests(ITestOutputHelper told)
{

    static readonly Recorded Said = new(Path.Combine(AppContext.BaseDirectory, "panel.json.gz"));
    static readonly PanelLayout Layout = new(Said.Width);

    /// What is drawn as on Windows since: a window stopped at a limit, a question's address under its name and its dash, and no
    /// word of agents where the setup asks.
    static bool Since(PanelState state) => state.View?.Windows.Any(w => w.Stopped != null) == true || state.Setup is { } s && (
        new[] { s.Clis, s.Now }.SelectMany(v => v?.Rows ?? []).Any(r => r.Icon == "app" || r.Lead == "!" && r.Note != null) || s.Clis != null && state.View?.Windows.Count == 0);

    // ---- The layout ----

    [Fact] public void Every_body_is_the_same() => Every("body", (l, c, state, look, now) =>
    {
        var how = Recorded.HowOf(c);
        var got = l.Body(state, look, now, how);
        if (Recorded.Differs(Said.Scene(c.GetProperty("gives").GetInt32()), got) is { } off) return off;
        if (!c.TryGetProperty("ways", out var ways)) return null;
        var want = Recorded.WaysOf(ways);
        return want.Count == how.Ease.Ways.Count && want.All(w => how.Ease.Ways.GetValueOrDefault(w.Key) == w.Value) ? null : "what is on its way is another";
    });

    [Fact] public void Every_head_is_the_same() => Every("header", (l, c, state, look, now) => Recorded.Differs(Said.Scene(c.GetProperty("gives").GetInt32()), l.Header(state, look, now)));

    [Fact]
    public void Every_tile_has_the_same_place()
    {
        foreach (var c in Said.Cases("places"))
        {
            var args = c.GetProperty("args");
            var told = args.GetArrayLength() > 1 && args[1].ValueKind == JsonValueKind.Object ? args[1].EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32()) : [];
            Near(Recorded.PlacesOf(c.GetProperty("gives")), Layout.Places(PanelTold.Read<List<PanelGroup>>(args[0].GetRawText())!, told));
        }
    }

    [Fact]
    public void Work_on_other_computers_stands_the_same()
    {
        foreach (var c in Said.Cases("trips", "out"))
        {
            var (view, now, gives) = (Recorded.ViewOf(c.GetProperty("args")[0]), c.GetProperty("args")[1].GetDouble(), c.GetProperty("gives"));
            if (c.GetProperty("call").GetString() == "trips") Assert.Equal(gives.EnumerateObject().ToDictionary(p => p.Name, p => Recorded.LegOf(p.Value)!.Value), Layout.Trips(view, now));
            else Assert.Equal(gives.EnumerateObject().Select(p => p.Name).Order(), Layout.Out(view, now).Keys.Order());
        }
    }

    /// Of each kind of difference only the first few are told: the rest mostly follow from them.
    void Every(string call, Func<ILayout, JsonElement, PanelState, Look, double, string?> differs)
    {
        int all = 0, off = 0, since = 0, opened = 0, settings = 0;
        foreach (var c in Said.Cases(call))
        {
            all++;
            var n = c.GetProperty("state").GetInt32();
            string? why;
            // An open account, or one that folds, stands on a card of its own now.
            var ease = Recorded.HowOf(c).Ease;
            var open = c.TryGetProperty("shown", out var shown) && shown.TryGetProperty("account", out var account) && account.ValueKind != JsonValueKind.Null
                || ease.Ways.Any(w => w.Key.StartsWith("account ", StringComparison.Ordinal) && ease.At(w.Value) > 0);
            if (shown.ValueKind == JsonValueKind.Object && shown.TryGetProperty("settings", out var set) && set.ValueKind == JsonValueKind.True) { settings++; continue; } // another list since: LayoutTests, too
            // An unfolded window only heads its commands now, which are all listed under it.
            open |= c.TryGetProperty("opened", out var lines) && lines.ValueKind == JsonValueKind.Array && lines.GetArrayLength() > 0;
            if (open) { opened++; continue; } // LayoutTests looks at those
            if (Since(Said.State(n))) { since++; continue; }
            try { why = differs(Layout, c, Said.State(n), Recorded.LookOf(c.GetProperty("look")), c.GetProperty("now").GetDouble()); }
            catch (Exception e) { why = e.ToString(); }
            if (why != null && ++off <= 12) told.WriteLine($"{call} {all - 1} (state {n}, {c.GetProperty("look")}, shown {(c.TryGetProperty("shown", out var s) ? s.GetRawText() : "")}): {why}");
        }
        Assert.True(off == 0, $"{off} of {all} are another");
        Assert.True(since * 12 < all && opened * 2 < all && settings * 5 < all * 2, $"{since}, {opened} and {settings} of {all} are not looked at");
    }

    // ---- What is ported ----

    /// Brighter since the open account has a card of its own.
    static readonly string[] Later = ["lift", "open"];

    [Fact]
    public void The_colours_are_the_same()
    {
        foreach (var look in Said["looks"].EnumerateObject())
        {
            var mine = Recorded.LookOf(JsonDocument.Parse($"\"{look.Name}\"").RootElement);
            Assert.Equal(look.Value.EnumerateObject().Where(c => !Later.Contains(c.Name)).Select(c => $"{c.Name} {c.Value}".ToUpperInvariant()).Order(), mine.Names.Where(n => !Later.Contains(n)).Select(n => $"{n} {mine[n]}".ToUpperInvariant()).Order());
        }
    }

    [Fact]
    public void Scenes_on_their_way_are_the_same()
    {
        var all = 0;
        foreach (var c in Said.Cases("moved", "lifted", "ghost", "parted", "between", "way", "accounts_in", "take", "in_hand", "steps"))
        {
            all++;
            var (a, gives, call) = (c.GetProperty("args"), c.GetProperty("gives"), c.GetProperty("call").GetString());
            switch (call)
            {
                case "moved": Alike(Said.Scene(gives), Moves.Moved(Said.Scene(a[0]), a[1].EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetDouble()), a[2].GetDouble())); break;
                case "lifted": Alike(Said.Scene(gives), Moves.Lifted(Said.Scene(a[0]), Recorded.HoldOf(a[1]), Recorded.LookOf(a[2]))); break;
                case "ghost": Assert.Null(Recorded.Differs(Recorded.OpsOf(gives), Moves.Ghost(Said.Scene(a[0]), Recorded.HoldOf(a[1]), a[2].GetDouble(), Recorded.LookOf(a[3])))); break;
                case "parted":
                    var (above, settings) = Moves.Parted(Said.Scene(a[0]));
                    Alike(Said.Scene(gives[0]), above);
                    Alike(Said.Scene(gives[1]), settings);
                    break;
                case "between": Near(Recorded.PlacesOf(gives), Moves.Between(Recorded.PlacesOf(a[0]), Recorded.PlacesOf(a[1]), a[2].GetDouble())); break;
                case "way":
                    var way = Moves.Way((a[0][0].GetDouble(), a[0][1].GetDouble()), (a[1][0].GetDouble(), a[1][1].GetDouble()));
                    Assert.Equal(gives.GetArrayLength(), way.Count);
                    foreach (var (want, got) in gives.EnumerateArray().Zip(way)) { Assert.Equal(want[0].GetDouble(), got.X, 9); Assert.Equal(want[1].GetDouble(), got.Y, 9); }
                    break;
                case "accounts_in":
                    Assert.Equal(Names(PanelTold.Read<List<PanelGroup>>(gives.GetRawText())!), Names(Panel.AccountsIn(PanelTold.Read<List<PanelGroup>>(a[0].GetRawText())!, a[1].ValueKind == JsonValueKind.Object ? Recorded.OrderOf(a[1]) : null)));
                    break;
                case "take":
                    var held = Hold.Take(Recorded.StateOf(a[0]), Said.Scene(a[1]), a[2].GetString()!, Recorded.AboutOf(a[2].GetString()!, a[3]), (a[4][0].GetDouble(), a[4][1].GetDouble()), (a[5][0].GetDouble(), a[5][1].GetDouble()), a[6].ValueKind == JsonValueKind.Array ? Recorded.PlacesOf(a[6]) : new Dictionary<Whose, Place>());
                    var wants = Recorded.HoldOf(gives);
                    Assert.Equal((wants?.Kind, wants?.Key, wants?.Start, wants?.Top, wants?.Cli), (held?.Kind, held?.Key, held?.Start, held?.Top, held?.Cli));
                    Assert.Equal(wants?.Keys, held?.Keys);
                    Assert.Equal(wants?.Sizes, held?.Sizes);
                    break;
                case "in_hand":
                    var (order, now) = (Recorded.OrderOf(gives), Hold.InHand(Recorded.OrderOf(a[0]), Recorded.HoldOf(a[1])));
                    Assert.Equal((order.Apps, order.Accounts, order.Machines), (now.Apps, now.Accounts, now.Machines), (x, y) => x.Apps.SequenceEqual(y.Apps) && x.Accounts.SequenceEqual(y.Accounts) && x.Machines.SequenceEqual(y.Machines));
                    break;
                case "steps": Assert.Equal(gives.GetInt32(), Arrangement.Steps(a[0].GetDouble(), Sizes(a[1]), Sizes(a[2]))); break;
            }
        }
        Assert.True(all > 40, $"only {all}");
    }

    static double[] Sizes(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetDouble())];
    static string Names(IEnumerable<PanelGroup> groups) => string.Join("; ", groups.Select(g => $"{g.Cli} {string.Join(",", g.Accounts.Select(a => a.Number))}"));
    static void Alike(Scene want, Scene got) => Assert.True(Recorded.Differs(want, got) is not { } off, Recorded.Differs(want, got));
    static void Near(IReadOnlyDictionary<Whose, Place> want, IReadOnlyDictionary<Whose, Place> got)
    {
        Assert.Equal(want.Keys.Select(k => $"{k}").Order(), got.Keys.Select(k => $"{k}").Order());
        foreach (var (k, w) in want) { Assert.Equal(w.X, got[k].X, 9); Assert.Equal(w.W, got[k].W, 9); Assert.Equal(w.Full, got[k].Full, 9); }
    }

    [Fact]
    public void The_lists_end_is_the_same()
    {
        var all = 0;
        foreach (var d in Said["decks"].EnumerateArray())
        {
            var deck = new Deck();
            foreach (var step in d.GetProperty("asked").EnumerateArray())
            {
                all++;
                var (a, more, gives) = (step[1], step[2], step[3]);
                double N(int i) => a[i].GetDouble();
                var still = a.GetArrayLength() > 4 && a[4].ValueKind == JsonValueKind.True || more.TryGetProperty("still", out var s) && s.GetBoolean();
                switch (step[0].GetString())
                {
                    case "place": deck.Place(Said.Scene(a[0]), N(1), N(2), N(3), still); break;
                    case "split":
                        var (body, over) = deck.Split(Said.Scene(a[0]), N(1), N(2));
                        Alike(Said.Scene(gives[0]), body);
                        Alike(Said.Scene(gives[1]), over);
                        break;
                    case "seen": Alike(Said.Scene(gives), deck.Seen(Said.Scene(a[0]))); break;
                    case "says": var (says, late) = deck.Says(Said.Scene(a[0])); Assert.Equal((gives[0].GetString(), gives[1].GetString()), (says, late)); break;
                    case "head": Assert.Equal(gives.GetString(), deck.Head(N(0))); break;
                    case "reach": Real(gives, deck.Reach(a[0].GetString()!)); break;
                    case "shows": Real(gives, deck.Shows(a[0].GetString()!, N(1))); break;
                    case "press": Real(gives, deck.Press(N(0))); break;
                    case "end": Real(gives, deck.End(N(0), N(1))); break;
                    case "settle": Real(gives, deck.Settle(N(0), N(1))); break;
                    case "over": Assert.Equal(gives.GetBoolean(), deck.Over(N(0))); break;
                    case "moving": Assert.Equal(gives.GetBoolean(), deck.Moving(N(0))); break;
                }
                Assert.Equal(step[4].GetProperty("last").GetInt32(), deck.Last);
                foreach (var (want, got) in step[4].GetProperty("spots").EnumerateArray().Zip(deck.Spots))
                {
                    Assert.Equal(want[0].GetString(), got.How.ToString().ToLowerInvariant());
                    Real(want[1], got.Slot);
                }
            }
        }
        Assert.True(all > 100, $"only {all}");
    }

    static void Real(JsonElement want, double? got)
    {
        if (want.ValueKind == JsonValueKind.Null) Assert.Null(got);
        else Assert.Equal(want.GetDouble(), got ?? double.NaN, 9);
    }

    [Fact]
    public void Clicks_unfold_and_ask_the_same()
    {
        foreach (var set in Said["clicks"].EnumerateArray())
        {
            var made = set.GetProperty("made");
            var shown = made.GetArrayLength() > 0 ? new Shown(made[0].GetDouble()) : new Shown();
            foreach (var step in set.GetProperty("asked").EnumerateArray())
            {
                var (a, more, gives, after) = (step[1], step[2], step[3], Recorded.ShownOf(step[4]));
                switch (step[0].GetString())
                {
                    case "leave": Assert.Equal(gives.GetBoolean(), shown.Leave()); break;
                    case "shows": Assert.Equal(gives.GetBoolean(), shown.Shows(a[0].ValueKind == JsonValueKind.Array ? Shown.Of(new(a[0][1].GetString()!, a[0][2].GetInt32())) : a[0].GetString()!)); break;
                    case "click":
                        var what = a[0].GetString()!;
                        if (what == "window") break;
                        var typed = a.GetArrayLength() > 2 ? a[2].GetString()! : more.TryGetProperty("typed", out var t) ? t.GetString()! : "";
                        double? now = a.GetArrayLength() > 3 && a[3].ValueKind == JsonValueKind.Number ? a[3].GetDouble() : more.TryGetProperty("now", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetDouble() : null;
                        var asked = shown.Click(what, Recorded.AboutOf(what, a[1]), typed, now);
                        if (gives.ValueKind == JsonValueKind.Null) Assert.Null(asked);
                        else Assert.Equal((gives[0].GetString()!, Recorded.AboutOf(gives[0].GetString()!, gives[1])), asked);
                        break;
                }
                Assert.Equal((after.Account, after.Tile, after.Asking, after.Settings, after.Typing), (shown.Account, shown.Tile, shown.Asking, shown.Settings, shown.Typing));
                Assert.Equal(after.More.Order(), shown.More.Order());
            }
        }
    }
}
