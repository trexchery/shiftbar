// tests/test_provider_auto.py: a fake provider, no credentials, no network.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class AutoTests : IDisposable
{
    private readonly TestHome _home;
    private readonly IDisposable _use;
    private List<JsonObject> _rows = [];
    private readonly List<long> _switched = [];
    private Func<long, JsonObject>? _switch;

    public AutoTests()
    {
        _home = new TestHome();
        _use = Sys.Use(_home.World);
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private static JsonObject Row(int n, double? pct = null, bool active = false, string status = "ok",
        string reset = "2026-12-01T10:00:00+00:00", double? weekly = null, double? scoped = null)
    {
        JsonObject? usage = null;
        JsonObject Window(double p) => new() { ["pct"] = p, ["resetsAt"] = reset };
        if (pct is { } used)
        {
            usage = new JsonObject { ["fiveHour"] = Window(used) };
            if (weekly is { } w) usage["sevenDay"] = Window(w);
            if (scoped is { } s)
            {
                var named = Window(s);
                named["name"] = "Monthly limit";
                usage["scoped"] = new JsonArray((JsonNode)named);
            }
        }
        return new JsonObject
        {
            ["number"] = n, ["email"] = $"u{n}@example.com", ["active"] = active,
            ["usageStatus"] = usage is not null || status != "ok" ? status : "unavailable", ["usage"] = usage,
        };
    }

    private string Dir => _home.In("store");

    private ProviderModule Module => new("fake", () => Dir,
        _ => new JsonObject { ["schemaVersion"] = 1, ["accounts"] = PyJson.Arr(_rows.Select(r => r.DeepClone())) },
        n =>
        {
            if (_switch is not null) return _switch(n);
            _switched.Add(n);
            return new JsonObject { ["switched"] = true, ["to"] = new JsonObject { ["number"] = n, ["email"] = $"u{n}@example.com" } };
        },
        argv =>
        {
            if (argv[0] == "list") Sys.Print(PyJson.Dumps(Module.CmdList(false)));
            else if (argv[0] == "switch") Sys.Print(PyJson.Dumps(Module.CmdSwitch(long.Parse(argv[1]))));
            else if (argv[0] == "remove")
                Sys.Print(PyJson.Dumps(new JsonObject { ["removed"] = new JsonObject { ["number"] = long.Parse(argv[1]), ["email"] = "x" } }));
            else Sys.Print("ran " + string.Join(' ', argv));
            return 0;
        });

    private int Run(params string[] argv)
    {
        _home.ClearOutput();
        return ProviderAuto.Main(Module, argv);
    }

    private JsonObject Out => PyJson.ParseObject(_home.Stdout)!;

    private static JsonObject Decide(List<JsonObject> rows, IReadOnlySet<long>? disabled = null, long? pin = null) =>
        ProviderAuto.Decide(rows, 95, 10, disabled, pin);

    private static void Is(string expected, JsonNode actual) => Assert.True(PyJson.Same(Kit.Json(expected), actual), PyJson.Dumps(actual));

    [Fact]
    public void StaysWhileTheActiveAccountHasRoom() =>
        Is("""{"event": "no-switch", "reason": "below-threshold"}""", Decide([Row(1, 94, true), Row(2, 0)]));

    [Fact]
    public void LeavesAtTheLineForTheAccountWithMostRoom()
    {
        var e = Decide([Row(1, 96, true), Row(2, 40), Row(3, 12), Row(4, 12)]);
        Assert.Equal("switch", e.Str("event"));
        Assert.Equal(3, e.Int("to", "number"));
        Assert.Equal(1, e.Int("from", "number"));
        Assert.Equal("threshold", e.Str("trigger"));
        Assert.Equal("at-limit", Decide([Row(1, 100, true), Row(2, 40)]).Str("trigger"));
    }

    [Fact]
    public void EveryWindowCounts()
    {
        Assert.Equal("switch", Decide([Row(1, 10, true, weekly: 97), Row(2, 5)]).Str("event"));
        Assert.Equal("all-exhausted", Decide([Row(1, 10, true, scoped: 99), Row(2, 5, scoped: 90)]).Str("event"));
    }

    [Fact]
    public void TheTargetMustSitHysteresisBelowTheLine()
    {
        var e = Decide([Row(1, 96, true), Row(2, 86, reset: "2026-12-01T12:00:00+00:00")]);
        Assert.Equal("all-exhausted", e.Str("event"));
        Assert.Equal("2026-12-01T10:00:00+00:00", e.Str("earliestResetAt"));
    }

    [Fact]
    public void ExcludedAndUnreadAccountsAreNeverChosen()
    {
        List<JsonObject> rows =
            [Row(1, 99, true), Row(2, 0), Row(3, status: "token_expired"), Row(4, status: "api_key"), Row(5, status: "no_credentials")];
        Assert.Equal(2, Decide(rows).Int("to", "number"));
        Assert.Equal("all-exhausted", Decide(rows, new HashSet<long> { 2 }).Str("event"));
    }

    [Fact]
    public void AHandPickedAccountStaysUntilItRunsOut()
    {
        List<JsonObject> rows = [Row(1, 97, true), Row(2, 0)];
        Is("""{"event": "no-switch", "reason": "manual-pin"}""", Decide(rows, pin: 1));
        Assert.Equal("switch", Decide([Row(1, 100, true), Row(2, 0)], pin: 1).Str("event"));
        Assert.Equal("switch", Decide(rows, pin: 2).Str("event"));
    }

    [Fact]
    public void UnknownUsageOrNoActiveAccountNeverMoves()
    {
        Assert.Equal("usage-unknown", Decide([Row(1, active: true), Row(2, 0)]).Str("reason"));
        Assert.Equal("no-active-account", Decide([Row(1, 99), Row(2, 0)]).Str("reason"));
    }

    [Fact]
    public void AutoSwitchesAndEndsTheHold()
    {
        _rows = [Row(1, 100, true), Row(2, 3)];
        Assert.Equal(0, Run("switch", "1")); // by hand: held
        Assert.Equal(1, ProviderAuto.LoadState(Module)["manualPin"].Int());
        _switched.Clear();
        Assert.Equal(0, Run("auto", "--threshold", "95", "--hysteresis", "10", "--json"));
        Assert.Equal("switch", Out.Str("event"));
        Is("""{"number": 2, "email": "u2@example.com"}""", Out["to"]!);
        Assert.Equal([2L], _switched);
        Assert.False(ProviderAuto.LoadState(Module).ContainsKey("manualPin"));
    }

    [Fact]
    public void DryRunNoOpAndError()
    {
        _rows = [Row(1, 99, true), Row(2, 3)];
        Assert.Equal(2, Run("auto", "--threshold", "95", "--dry-run", "--json"));
        Assert.True(Out.Flag("dryRun"));
        Assert.Empty(_switched);
        _rows = [Row(1, 10, true), Row(2, 3)];
        Assert.Equal(2, Run("auto", "--threshold", "95", "--json"));
        Assert.Equal("below-threshold", Out.Str("reason"));
        _rows = [Row(1, 99, true), Row(2, 3)];
        _switch = _ => throw new IOException("login file is locked");
        Assert.Equal(3, Run("auto", "--threshold", "95", "--json"));
        Is("""{"event": "error", "message": "OSError: login file is locked"}""", Out);
    }

    [Fact]
    public void DisableMarksListRowsAndRemoveForgets()
    {
        _rows = [Row(1, 99, true), Row(2, 3)];
        Assert.Equal(0, Run("disable", "2", "--json"));
        Assert.Equal(0, Run("list", "--json"));
        Assert.True(Out.Flag("accounts", "1", "disabled"));
        Assert.Null(Kit.At(Out, "accounts", "0", "disabled"));
        Assert.Equal(2, Run("auto", "--threshold", "95", "--json"));
        Assert.Equal("all-exhausted", Out.Str("event"));
        Assert.Equal(0, Run("remove", "2", "--json"));
        Assert.Empty((JsonArray)ProviderAuto.LoadState(Module)["disabled"]!);
        Assert.Equal(1, Run("disable", "x"));
    }

    [Fact]
    public void AnAccountHeldByALiveRunIsNeverSwitchedTo()
    {
        _rows = [Row(1, 99, true), Row(2, 3), Row(3, 50)];
        _home.World.Pids = new Alive(4242);
        _home.Write(Path.Combine(Dir, "homes", "2", ".pid"), "4242");
        Assert.Equal(0, Run("auto", "--threshold", "95", "--json"));
        Assert.Equal(3, Out.Int("to", "number"));
    }

    private sealed class Alive(long pid) : NativePidProbe
    {
        public override bool IsAlive(long candidate) => candidate == pid;
    }

    [Fact]
    public void OtherCommandsPassThroughUntouched()
    {
        Assert.Equal(0, Run("run", "3"));
        Assert.Equal("ran run 3\n", _home.Stdout);
    }

    [Fact]
    public void RealEnginesExposeTheSurface()
    {
        Assert.Equal("codex", Codex.Module.Name);
        Assert.Equal("grok", Grok.Module.Name);
        Assert.Equal("antigravity", Antigravity.Module.Name);
    }
}
