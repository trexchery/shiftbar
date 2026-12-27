using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Shiftbar.Mac;

/// What the Python panel before this one answered (panel.json.gz, which stays as it is): its states and scenes in this program's own
/// types. One setting has another name since.
internal sealed class Recorded
{
    readonly JsonElement _all;
    readonly Dictionary<(string, double, int), double> _widths = [];
    readonly Dictionary<int, Scene> _scenes = [];
    readonly Dictionary<int, PanelState> _states = [];

    public Recorded(string path)
    {
        using var raw = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var text = new StreamReader(raw);
        _all = JsonDocument.Parse(text.ReadToEnd().Replace("Reconnect Remote Control in new terminals", Fly.SettingsList.Names.Remote).Replace("preserveRemoteControl", "reconnectRemoteControl")).RootElement.Clone();
        foreach (var w in _all.GetProperty("widths").EnumerateArray()) _widths[(w[0].GetString()!, w[1].GetDouble(), w[2].GetInt32())] = w[3].GetDouble();
    }

    public JsonElement this[string name] => _all.GetProperty(name);
    /// One recorded question with its answer; only those of these names.
    public IEnumerable<JsonElement> Cases(params string[] names) => this["cases"].EnumerateArray().Where(c => names.Contains(c.GetProperty("call").GetString()));

    /// The widths that the recorded panel was told. One that it never asked for says that the layouts have parted ways.
    public double Width(string text, double size, Heft bold = Heft.Plain) => _widths.TryGetValue((text, Math.Round(size, 6), (int)bold), out var w) ? w
        : throw new KeyNotFoundException($"the recorded panel never asked how wide \"{text}\" is at {size}, {bold}");

    /// The colours it had, a shade off the ones of the Windows panel, which are this one's now.
    static readonly Look Night = new(Tones.Dark, ("text", 0xF4F4F5), ("muted", 0xA2A2AA), ("faint", 0x6B6B73)),
        Day = new(Tones.Light, ("back", 0xF3F3F3), ("text", 0x1B1B1D), ("muted", 0x66666E), ("faint", 0x8E8E96), ("ok", 0x1B7F55), ("box", 0xF2F2F2), ("line", 0xC4C4CA));
    public static Look LookOf(JsonElement e) => e.GetString() == "dark" ? Night : Day;

    // ---- States ----

    public PanelState State(int n) => _states.TryGetValue(n, out var s) ? s : _states[n] = StateOf(this["states"][n]);

    public static PanelState StateOf(JsonElement e)
    {
        JsonElement? Get(string name) => e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
        T? As<T>(string name) where T : class => Get(name) is { } v ? PanelTold.Read<T>(v.GetRawText()) : null;
        var config = Get("config");
        bool? On(string name) => config is { } c && c.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? config.Value.GetProperty(name).GetBoolean() : null;
        return new()
        {
            Accounts = As<List<PanelGroup>>("accounts") ?? [], Headline = Get("headline")?.GetString(), View = Get("view") is { } view ? ViewOf(view) : null, Setup = As<PanelSetup>("setup"),
            Order = Get("order") is { } order ? OrderOf(order) : null, SwitchDelay = Get("switchDelay")?.GetInt32(), Browser = As<PanelBrowser>("browser"), Adding = Get("adding")?.GetString(),
            Strip = Get("strip")?.GetBoolean(), Leaving = Get("leaving") is { } gone ? gone.EnumerateArray().Select(WhoseOf).ToHashSet() : new HashSet<Whose>(),
            Computers = Get("computers") is not { } pcs ? null : new()
            {
                Machines = pcs.TryGetProperty("machines", out var m) ? [.. m.EnumerateArray().Select(x => new Computer(x.GetProperty("host").GetString()!, x.GetProperty("name").GetString()!, x.TryGetProperty("cores", out var n) ? n.GetInt32() : null))] : null,
                Found = pcs.TryGetProperty("found", out var f) ? [.. f.EnumerateArray().Select(x => x.GetString()!)] : null,
            },
            Config = new()
            {
                AutoSwitch = On("autoSwitch"), AutoSwitchPolicyAccepted = On("autoSwitchPolicyAccepted"), AutoSwitchAnyCliAccepted = On("autoSwitchAnyCliAccepted"), AutoPrime = On("autoPrime"),
                AutoProjectAccount = On("autoProjectAccount"), BrowserFollowsAccount = On("browserFollowsAccount"), CloseOldBrowserWindows = On("closeOldBrowserWindows"), ShowAgents = On("showAgents"),
                TakeTurns = On("takeTurns"), CodexLiveSwap = On("codexLiveSwap"), ReconnectRemoteControl = On("reconnectRemoteControl"), QuotaNotifications = On("quotaNotifications"),
                LaunchAtLogin = On("launchAtLogin"), ProviderOrder = config is { } c1 && c1.TryGetProperty("providerOrder", out var po) ? po.GetString() : null,
                BrowserProfiles = config is { } c2 && c2.TryGetProperty("browserProfiles", out var bp) && bp.ValueKind == JsonValueKind.Object ? bp.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "") : null,
            },
        };
    }

    /// The tests write a view more loosely than the backend does.
    public static PanelView ViewOf(JsonElement e)
    {
        var node = JsonNode.Parse(e.GetRawText())!.AsObject();
        if (node["ended"] is not JsonObject) node.Remove("ended");
        return PanelTold.Read<PanelView>(node.ToJsonString())!;
    }

    public static Arrangement OrderOf(JsonElement e)
    {
        List<string> All(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? [.. v.EnumerateArray().Select(x => x.GetString()!)] : [];
        return new() { Apps = All("apps"), Accounts = All("accounts"), Machines = All("machines") };
    }

    static Whose WhoseOf(JsonElement e) => new(e[0].GetString()!, e[1].GetInt32());
    static double[] All(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetDouble())];
    static HashSet<string> Texts(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];
    static bool Null(JsonElement e) => e.ValueKind == JsonValueKind.Null;

    /// No places at all are written as an empty object.
    public static Dictionary<Whose, Place> PlacesOf(JsonElement e) => e.ValueKind == JsonValueKind.Object ? [] : e.EnumerateArray().ToDictionary(p => WhoseOf(p[0]), p => new Place(p[1][0].GetDouble(), p[1][1].GetDouble(), p[1][2].GetDouble()));

    public static Shown ShownOf(JsonElement e) => new()
    {
        Account = Null(e.GetProperty("account")) ? null : WhoseOf(e.GetProperty("account")), Tile = e.GetProperty("tile").GetString(), Settings = e.GetProperty("settings").GetBoolean(),
        Asking = e.GetProperty("asking") is var a && a.ValueKind == JsonValueKind.Array ? Shown.Part(a[1].GetString()!) : a.GetString(), Typing = e.GetProperty("typing").GetBoolean(),
        Strip = Null(e.GetProperty("strip")) ? null : e.GetProperty("strip").GetBoolean(), More = Texts(e.GetProperty("more")), Trouble = TroubleOf(e.GetProperty("trouble")),
    };

    static Dictionary<string, (string, double)> TroubleOf(JsonElement e) => e.ValueKind == JsonValueKind.Object ? e.EnumerateObject().ToDictionary(p => p.Name, p => (p.Value[0].GetString()!, p.Value[1].GetDouble()))
        : e.EnumerateArray().ToDictionary(p => p[0].ValueKind == JsonValueKind.Array ? Shown.Of(new(p[0][1].GetString()!, p[0][2].GetInt32())) : p[0].GetString()!, p => (p[1][0].GetString()!, p[1][1].GetDouble()));

    public static Dictionary<string, Ease.Way> WaysOf(JsonElement e) => e.EnumerateObject().ToDictionary(w => w.Name, w => new Ease.Way(w.Value[0].GetDouble(), w.Value[1].GetDouble(), w.Value[2].GetDouble(), w.Value[3].GetDouble()));

    public static Ease EaseOf(JsonElement e)
    {
        var ease = new Ease(e.GetProperty("now").GetDouble(), e.GetProperty("still").GetBoolean()) { Curve = x => Moves.Slowing(x) };
        foreach (var (k, w) in WaysOf(e.GetProperty("ways"))) ease.Ways[k] = w;
        return ease;
    }

    public static Hold? HoldOf(JsonElement e)
    {
        if (Null(e)) return null;
        var start = e.GetProperty("start");
        var h = new Hold(e.GetProperty("kind").GetString()!, KeyOf(e.GetProperty("key")), (start[0].GetDouble(), start[1].GetDouble()), e.GetProperty("top").GetDouble(),
            e.GetProperty("keys").EnumerateArray().Select(KeyOf), All(e.GetProperty("sizes")), e.GetProperty("cli").GetString());
        h.To(e.GetProperty("by").GetDouble());
        return h;
    }
    /// A tile's keys are numbers in Python.
    static string KeyOf(JsonElement e) => e.ValueKind == JsonValueKind.Number ? $"{e.GetInt32()}" : e.GetString()!;

    /// How a body was asked for.
    public static BodyHow HowOf(JsonElement c)
    {
        JsonElement? Get(string name) => c.TryGetProperty(name, out var v) && !Null(v) ? v : null;
        return new()
        {
            Opened = Get("opened") is { } o ? Texts(o) : new HashSet<string>(), Fresh = Get("fresh") is { } f ? Texts(f) : new HashSet<string>(), Due = Get("due") is { } d ? Texts(d) : new HashSet<string>(),
            At = Get("at") is { } at ? PlacesOf(at) : null, Held = Get("held") is { } held ? WhoseOf(held) : null, Shown = Get("shown") is { } s ? ShownOf(s) : new(), Ease = Get("ease") is { } e ? EaseOf(e) : new(still: true),
            Hold = Get("hold") is { } h ? HoldOf(h) : null,
        };
    }

    // ---- Scenes ----

    public Scene Scene(int n) => _scenes.TryGetValue(n, out var s) ? s : _scenes[n] = SceneOf(this["scenes"][n]);
    /// Where an answer or an argument is a scene.
    public Scene Scene(JsonElement e) => Scene(e.GetProperty("scene").GetInt32());

    public static Scene SceneOf(JsonElement e) => new()
    {
        Ops = OpsOf(e.GetProperty("ops")), Hits = [.. e.GetProperty("hits").EnumerateArray().Select(HitOf)], Height = e.GetProperty("height").GetDouble(),
        Parts = [.. e.GetProperty("parts").EnumerateArray().Select(p => new Piece(p[0].GetString()!, p[1].GetString(), p[2].GetDouble(), p[3].GetInt32(), p[4].GetInt32()))],
        Trips = e.GetProperty("trips").EnumerateObject().ToDictionary(t => t.Name, t => TripOf(t.Value)),
        Pieces = e.GetProperty("pieces").EnumerateObject().ToDictionary(p => p.Name, p => new PieceIs(p.Value[0].GetDouble(), p.Value[1].GetBoolean(), p.Value[2].GetDouble(), p.Value[3].GetString())),
        Ends = e.GetProperty("ends").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!),
        Field = e.GetProperty("field") is var f && !Null(f) ? new(f[0].GetString()!, f[1].GetDouble(), f[2].GetDouble(), f[3].GetDouble(), f[4].GetDouble(), f[5].GetDouble(), f[6].GetString() ?? "", f[7].GetString()!) : null,
        Below = e.GetProperty("below") is var b && !Null(b) ? new(b[0].GetDouble(), b[1].GetInt32(), b[2].GetInt32(), b[3].GetInt32()) : null,
    };

    static Box BoxOf(JsonElement e) => new(e[0].GetDouble(), e[1].GetDouble(), e[2].GetDouble(), e[3].GetDouble());
    public static Leg? LegOf(JsonElement e) => e.GetString() is { } leg ? Enum.Parse<Leg>(leg, true) : null;
    static Trip TripOf(JsonElement e) => new()
    {
        Leg = e.TryGetProperty("trip", out var leg) ? LegOf(leg) : null, Cli = e.TryGetProperty("cli", out var cli) ? cli.GetString() : null,
        Bar = e.TryGetProperty("bar", out var bar) && !Null(bar) ? BoxOf(bar) : null, Cores = e.TryGetProperty("cores", out var cores) && !Null(cores) ? [.. cores.EnumerateArray().Select(BoxOf)] : [],
    };

    static Tint? TintOf(JsonElement e) => e.GetString() is { } t ? Tint.Of(t) : null;
    static Heft HeftOf(JsonElement e) => e.ValueKind == JsonValueKind.Number ? (Heft)e.GetInt32() : e.GetBoolean() ? Heft.Bold : Heft.Plain;

    public static List<Op> OpsOf(JsonElement all) => [.. all.EnumerateArray().Select(OpOf)];
    static Op OpOf(JsonElement o)
    {
        double N(int i) => o[i].GetDouble();
        return o[0].GetString() switch
        {
            "rect" => new RectOp(N(1), N(2), N(3), N(4), N(5), TintOf(o[6]), TintOf(o[7])),
            "bar" => new BarOp(N(1), N(2), N(3), N(4), N(5), TintOf(o[6]), TintOf(o[7]), [.. o[8].EnumerateArray().Select(p => new Part(p[0].GetDouble(), p[1].GetDouble(), p[2].GetDouble(), p[3].GetDouble(), TintOf(p[4])!.Value, p.GetArrayLength() > 5 ? p[5].GetDouble() : null))]),
            "dash" => new DashOp(N(1), N(2), N(3), N(4), N(5), TintOf(o[6])!.Value), "line" => new LineOp(N(1), N(2), N(3), N(4), N(5), TintOf(o[6])!.Value),
            "text" => new TextOp(N(1), N(2), o[3].GetString()!, N(4), HeftOf(o[5]), TintOf(o[6])!.Value), "fade" => new FadeOp(N(1), N(2), N(3), N(4), TintOf(o[5])!.Value, N(6)),
            "clip" => new ClipOp(N(1), N(2), N(3), N(4), N(5), OpsOf(o[6])), "icon" => new IconOp(N(1), N(2), N(3), o[4].GetString()!, TintOf(o[5])!.Value),
            var other => throw new FormatException("no such op: " + other),
        };
    }

    static Hit HitOf(JsonElement h) => new(h[0].GetDouble(), h[1].GetDouble(), h[2].GetDouble(), h[3].GetDouble(), h[4].GetString()!, AboutOf(h[4].GetString()!, h[5]));

    /// What a click is about, in the type that belongs to its `what`; a window is only its key here.
    public static object? AboutOf(string what, JsonElement a) => a.ValueKind switch
    {
        JsonValueKind.Null => null, JsonValueKind.String => a.GetString(), JsonValueKind.Number => a.GetInt32(), JsonValueKind.True or JsonValueKind.False => a.GetBoolean(),
        _ => what switch
        {
            "include" => new Include(a[0].GetString()!, a[1].GetInt32(), a[2].GetBoolean()), "folder" or "unmap" => new FolderOf(a[0].GetInt32(), a[1].GetString()!), "profile" => new Picked(a[0].GetInt32(), a[1].GetString(), a[2].GetString()),
            "set" => new SetTo(a[0].GetString()!, AboutOf("", a[1])), "order" => new Chip(a[0].GetString()!, a[1].GetBoolean(), a[2].GetString()!), "rename" => new Renamed(WhoseOf(a), a[2].GetString()!), _ => WhoseOf(a),
        },
    };

    // ---- The same or not ----

    /// The first thing in which `got` is another than `want`; null: none. Places may be off by the last bits of a figure.
    public static string? Differs(Scene want, Scene got)
    {
        if (Off(want.Height, got.Height)) return $"height: {want.Height} became {got.Height}";
        return Lists("op", want.Ops, got.Ops, Same) ?? Lists("hit", want.Hits, got.Hits, Same) ?? Lists("part", want.Parts, got.Parts, (a, b) => a with { Y = 0 } == b with { Y = 0 } && !Off(a.Y, b.Y))
            ?? Maps("trip", want.Trips, got.Trips, (a, b) => (a.Leg, a.Cli) == (b.Leg, b.Cli) && a.Bar == null == (b.Bar == null) && (a.Bar == null || Same(a.Bar.Value, b.Bar!.Value)) && a.Cores.Count == b.Cores.Count && a.Cores.Zip(b.Cores).All(p => Same(p.First, p.Second)))
            ?? Maps("piece", want.Pieces, got.Pieces, (a, b) => (a.Heads, a.Is) == (b.Heads, b.Is) && !Off(a.Tall, b.Tall) && !Off(a.Edge, b.Edge)) ?? Maps("end", want.Ends, got.Ends, (a, b) => a == b)
            ?? (want.Field == null != (got.Field == null) || want.Field is { } f && got.Field is { } g && ((f.Key, f.Size, f.Text, f.Hint) != (g.Key, g.Size, g.Text, g.Hint) || !Same(new Box(f.X, f.Y, f.W, f.H), new(g.X, g.Y, g.W, g.H))) ? $"field: {want.Field} became {got.Field}" : null)
            ?? (want.Below == null != (got.Below == null) || want.Below is { } d && got.Below is { } e && (Off(d.Y, e.Y) || d with { Y = 0 } != e with { Y = 0 }) ? $"below: {want.Below} became {got.Below}" : null);
    }

    public static string? Differs(IReadOnlyList<Op> want, IReadOnlyList<Op> got) => Lists("op", want, got, Same);

    static bool Off(double a, double b) => Math.Abs(a - b) > 1e-6;
    static bool Same(Box a, Box b) => !Off(a.X, b.X) && !Off(a.Y, b.Y) && !Off(a.W, b.W) && !Off(a.H, b.H);
    static bool Same(Hit a, Hit b) => a.What == b.What && Same(new Box(a.X, a.Y, a.W, a.H), new(b.X, b.Y, b.W, b.H)) && Equals(About(a), About(b));
    static object? About(Hit h) => h.About is PanelWindow w ? Panel.KeyOf(w) : h.About;
    static bool Same(Op a, Op b) => (a, b) switch
    {
        (RectOp x, RectOp y) => (x.Fill, x.Line) == (y.Fill, y.Line) && !Off(x.R, y.R) && Same(new Box(x.X, x.Y, x.W, x.H), new(y.X, y.Y, y.W, y.H)),
        (BarOp x, BarOp y) => (x.Fill, x.Line, x.Parts.Count) == (y.Fill, y.Line, y.Parts.Count) && !Off(x.R, y.R) && Same(new Box(x.X, x.Y, x.W, x.H), new(y.X, y.Y, y.W, y.H))
            && x.Parts.Zip(y.Parts).All(p => p.First.Fill == p.Second.Fill && p.First.Round == p.Second.Round && Same(new Box(p.First.X, p.First.Y, p.First.W, p.First.H), new(p.Second.X, p.Second.Y, p.Second.W, p.Second.H))),
        (DashOp x, DashOp y) => x.Colour == y.Colour && !Off(x.R, y.R) && Same(new Box(x.X, x.Y, x.W, x.H), new(y.X, y.Y, y.W, y.H)),
        (LineOp x, LineOp y) => (x.Colour, x.Width) == (y.Colour, y.Width) && Same(new Box(x.X, x.Y, x.X2, x.Y2), new(y.X, y.Y, y.X2, y.Y2)),
        (TextOp x, TextOp y) => (x.Text, x.Bold, x.Colour) == (y.Text, y.Bold, y.Colour) && Same(new Box(x.X, x.Base, x.Size, 0), new(y.X, y.Base, y.Size, 0)),
        (FadeOp x, FadeOp y) => x.Colour == y.Colour && !Off(x.Strong, y.Strong) && Same(new Box(x.X, x.Y, x.W, x.H), new(y.X, y.Y, y.W, y.H)),
        (IconOp x, IconOp y) => (x.Name, x.Colour) == (y.Name, y.Colour) && Same(new Box(x.X, x.Y, x.Size, 0), new(y.X, y.Y, y.Size, 0)),
        (ClipOp x, ClipOp y) => !Off(x.R, y.R) && Same(new Box(x.X, x.Y, x.W, x.H), new(y.X, y.Y, y.W, y.H)) && x.Inside.Count == y.Inside.Count && x.Inside.Zip(y.Inside).All(p => Same(p.First, p.Second)),
        _ => false,
    };

    static string? Lists<T>(string name, IReadOnlyList<T> want, IReadOnlyList<T> got, Func<T, T, bool> same)
    {
        for (var i = 0; i < Math.Min(want.Count, got.Count); i++) if (!same(want[i], got[i])) return $"{name} {i}: {want[i]} became {got[i]}";
        return want.Count == got.Count ? null : $"{name}s: {want.Count} became {got.Count}, the first {(want.Count > got.Count ? $"missing is {want[got.Count]}" : $"too many is {got[want.Count]}")}";
    }

    static string? Maps<T>(string name, IReadOnlyDictionary<string, T> want, IReadOnlyDictionary<string, T> got, Func<T, T, bool> same)
    {
        foreach (var (k, w) in want) if (!got.TryGetValue(k, out var g)) return $"{name} {k} is missing"; else if (!same(w, g)) return $"{name} {k}: {w} became {g}";
        return got.Keys.FirstOrDefault(k => !want.ContainsKey(k)) is { } more ? $"{name} {more} is new" : null;
    }
}
