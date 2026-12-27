// providers/_auto.py: auto switching, enable/disable and stops for the provider CLIs.
//
// `cswap <provider> auto [--threshold T] [--hysteresis H] [--dry-run] --json` prints one event: switch,
// no-switch, all-exhausted or error; exit 0 switched, 2 nothing to do, 3 blocked. `enable|disable N` keeps an
// account out of it. The active account is left only at or past the line, for the account with the most room,
// which must sit hysteresis below the line. An account switched to by hand stays until it runs out. State (no
// secrets) is <store_dir>/auto.json: {"disabled": [n], "manualPin": n}.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cswap;

internal static class ProviderAuto
{
    public const double Full = 100.0;
    private static readonly string[] Wrapped = ["list", "switch", "remove"]; // the provider's own main, output post-processed

    // ---- state -------------------------------------------------------------------------------

    private static string StatePath(ProviderModule module) => Paths.Join(module.StoreDir(), "auto.json");

    public static JsonObject LoadState(ProviderModule module)
    {
        try { return PyJson.Parse(FsUtil.ReadText(StatePath(module))) as JsonObject ?? new JsonObject(); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return new JsonObject(); }
    }

    public static void SaveState(ProviderModule module, JsonObject state)
    {
        var path = StatePath(module);
        FsUtil.MakeDirs(Paths.Parent(path));
        var temp = FsUtil.MakeTemp(Paths.Parent(path), ".auto.", ".tmp");
        try
        {
            File.WriteAllBytes(temp, ProviderFiles.TextBytes(PyJson.Dumps(state)));
            FsUtil.Replace(temp, path);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
    }

    private static HashSet<long> Disabled(JsonObject state)
    {
        var list = state.Has("disabled") ? state.Get("disabled") as JsonArray ?? throw new InvalidOperationException("disabled is not a list") : [];
        var numbers = new HashSet<long>();
        foreach (var item in list)
            if (item.Bool() is { } flag) numbers.Add(flag ? 1 : 0);
            else if (item.Int() is { } n) numbers.Add(n);
        return numbers;
    }

    /// <summary>Accounts a live `run N` holds: homes/&lt;n&gt;/.pid names a running process.</summary>
    public static HashSet<long> InUse(ProviderModule module)
    {
        var held = new HashSet<long>();
        foreach (var home in ProviderFiles.Entries(Paths.Join(module.StoreDir(), "homes")))
            if (ProviderFiles.PidFileAlive(Paths.Join(home, ".pid")) && PyCompat.TryInt(Paths.Name(home), out var n))
                held.Add(n);
        return held;
    }

    // ---- decision (pure) ---------------------------------------------------------------------

    private static List<JsonObject> Windows(JsonNode? usage)
    {
        if (usage is not JsonObject u) return [];
        var found = new List<JsonNode?> { u.Get("fiveHour"), u.Get("sevenDay") };
        if (u.Get("scoped") is JsonArray scoped) found.AddRange(scoped);
        return [.. found.OfType<JsonObject>().Where(w => ProviderFiles.Number(w.Get("pct")) is not null)];
    }

    /// <summary>The fullest window of a live reading; null without one.</summary>
    public static double? Peak(JsonObject row)
    {
        if (row.Get("usageStatus").Str() != "ok") return null;
        var windows = Windows(row.Get("usage"));
        return windows.Count > 0 ? windows.Max(w => ProviderFiles.Number(w.Get("pct"))!.Value) : null;
    }

    /// <summary>When the account has room again: its last reset among the windows at the line.</summary>
    private static IsoDateTime? Reset(JsonObject row, double line)
    {
        IsoDateTime? latest = null;
        foreach (var w in Windows(row.Get("usage")))
        {
            if (ProviderFiles.Number(w.Get("pct"))!.Value < line) continue;
            if (PyCompat.FromIsoFormat(ProviderFiles.PyStr(w.Get("resetsAt")).Replace("Z", "+00:00")) is not { } time) return null;
            if (latest is null || time.Timestamp > latest.Value.Timestamp) latest = time;
        }
        return latest;
    }

    /// <summary>datetime.isoformat().</summary>
    private static string IsoFormat(IsoDateTime time)
    {
        static string Fraction(long ticks) =>
            ticks % TimeSpan.TicksPerSecond / 10 is var micro && micro != 0 ? "." + micro.ToString("000000", CultureInfo.InvariantCulture) : "";
        var text = time.Local.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + Fraction(time.Local.Ticks);
        if (time.Offset is not { } offset) return text;
        var abs = offset.Duration();
        text += (offset < TimeSpan.Zero ? "-" : "+") + abs.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        if (abs.Ticks % TimeSpan.TicksPerMinute != 0) text += ":" + abs.Seconds.ToString("00", CultureInfo.InvariantCulture) + Fraction(abs.Ticks);
        return text;
    }

    private static JsonObject Ref(JsonObject row) => new()
    {
        ["number"] = ProviderFiles.Need(row, "number").Clone(), ["email"] = row.Has("email") ? row.Get("email").Clone() : "",
    };

    private static long RowNumber(JsonObject row) => (long)ProviderFiles.Number(ProviderFiles.Need(row, "number"))!.Value;

    /// <summary>The event one check would emit; a switch names its target, nothing is moved here.</summary>
    public static JsonObject Decide(IReadOnlyList<JsonObject> rows, double threshold, double hysteresis,
        IReadOnlySet<long>? disabled = null, long? pin = null)
    {
        if (rows.FirstOrDefault(r => r.Get("active").Truthy()) is not { } active)
            return new JsonObject { ["event"] = "no-switch", ["reason"] = "no-active-account" };
        if (Peak(active) is not { } used) return new JsonObject { ["event"] = "no-switch", ["reason"] = "usage-unknown" };
        if (used < threshold) return new JsonObject { ["event"] = "no-switch", ["reason"] = "below-threshold" };
        if (pin is { } held && held == ProviderFiles.Number(ProviderFiles.Need(active, "number")) && used < Full)
            return new JsonObject { ["event"] = "no-switch", ["reason"] = "manual-pin" };
        var room = threshold - hysteresis;
        var others = rows.Where(r => !r.Get("active").Truthy() && !(disabled?.Contains(RowNumber(r)) ?? false)).ToList();
        var target = others.Where(r => Peak(r) is { } p && p < room).OrderBy(r => Peak(r)).ThenBy(RowNumber).FirstOrDefault();
        if (target is not null)
            return new JsonObject
            {
                ["event"] = "switch", ["from"] = Ref(active), ["to"] = Ref(target), ["trigger"] = used >= Full ? "at-limit" : "threshold",
            };
        var resets = new List<IsoDateTime>();
        foreach (var row in others.Prepend(active))
            if (Peak(row) is not null && Reset(row, room) is { } time) resets.Add(time);
        var result = new JsonObject { ["event"] = "all-exhausted", ["from"] = Ref(active) };
        if (resets.Count > 0) result["earliestResetAt"] = IsoFormat(resets.MinBy(t => t.Timestamp));
        return result;
    }

    // ---- commands ----------------------------------------------------------------------------

    public static (int Code, JsonObject Event) CmdAuto(ProviderModule module, double threshold, double hysteresis, bool dryRun = false)
    {
        try
        {
            var state = LoadState(module);
            var pin = state.Get("manualPin").Bool() is { } flag ? (flag ? 1 : 0) : state.Get("manualPin").Int();
            var listed = module.CmdList(false);
            var rows = (listed.Get("accounts") as JsonArray ?? []).Select(r => r as JsonObject ?? throw new InvalidOperationException("Not a row")).ToList();
            var disabled = Disabled(state);
            disabled.UnionWith(InUse(module));
            var decision = Decide(rows, threshold, hysteresis, disabled, pin);
            if (decision.Get("event").Str() != "switch") return (2, decision);
            if (dryRun)
            {
                decision["dryRun"] = true;
                return (2, decision);
            }
            var result = module.CmdSwitch((long)ProviderFiles.Number(decision["to"].Get("number"))!.Value);
            if (!result.Get("switched").Truthy())
                return (2, new JsonObject
                {
                    ["event"] = "no-switch",
                    ["reason"] = result.Get("reason").Truthy() ? result.Get("reason").Clone() : "not-switched",
                });
            var had = state.Get("manualPin") is not null;
            if (state.Remove("manualPin") && had) SaveState(module, state); // an automatic move ends a hand-picked hold
            return (0, decision);
        }
        catch (Exception e) when (!Errors.IsFlow(e)) // each provider has its own error class; the text never holds a credential
        {
            return (3, new JsonObject { ["event"] = "error", ["message"] = $"{ProviderFiles.PyName(e)}: {e.Message}" });
        }
    }

    private static void SetDisabledList(JsonObject state, IEnumerable<long> numbers) =>
        state["disabled"] = PyJson.Numbers(numbers.Order());

    public static JsonObject CmdSetDisabled(ProviderModule module, long n, bool disabled)
    {
        var state = LoadState(module);
        var numbers = Disabled(state);
        if (disabled) numbers.Add(n);
        else numbers.Remove(n);
        SetDisabledList(state, numbers);
        SaveState(module, state);
        return new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["number"] = n, ["disabled"] = disabled };
    }

    /// <summary>
    /// The provider's own command, then: list rows gain "disabled", a hand switch sets the hold, remove forgets
    /// the account.
    /// </summary>
    private static int RunWrapped(ProviderModule module, IReadOnlyList<string> argv)
    {
        int code;
        string text;
        using (var captured = Sys.CaptureOut())
        {
            code = module.Main(argv);
            text = captured.Text;
        }
        if (code == 0 && PyJson.ParseObject(text) is { } doc)
        {
            var state = LoadState(module);
            if (argv[0] == "list")
            {
                var off = Disabled(state);
                foreach (var row in doc.Get("accounts") as JsonArray ?? [])
                    if (row is JsonObject r && r.Get("number").Int() is { } n && off.Contains(n)) r["disabled"] = true;
                text = PyJson.Dumps(doc) + "\n";
            }
            else if (argv[0] == "switch" && doc.Get("to") is JsonObject to)
            {
                state["manualPin"] = to.Get("number").Clone();
                SaveState(module, state);
            }
            else if (argv[0] == "remove" && doc.Get("removed") is JsonObject removed)
            {
                var number = removed.Get("number").Int();
                SetDisabledList(state, Disabled(state).Where(n => n != number));
                if (PyJson.Same(state.Get("manualPin"), removed.Get("number"))) state.Remove("manualPin");
                SaveState(module, state);
            }
        }
        Sys.Out.Write(text);
        return code;
    }

    public static int Main(ProviderModule module, IReadOnlyList<string> argv)
    {
        var command = argv.Count > 0 ? argv[0] : "";
        if (Wrapped.Contains(command)) return RunWrapped(module, argv);
        if (command == "stops") // sessions stopped at a usage limit (read-only)
        {
            var provider = module.Name == "antigravity" ? "agy" : module.Name;
            var since = 0.0;
            var at = argv.ToList().IndexOf("--since");
            if (at >= 1 && at + 1 < argv.Count && PyCompat.TryFloat(argv[at + 1], out var given)) since = given;
            Sys.Print(PyJson.Dumps(ProviderStops.CmdStops(provider, since)));
            return 0;
        }
        if (command is not ("auto" or "enable" or "disable")) return module.Main(argv);
        var parser = new ArgParser($"cswap <provider> {command}");
        parser.AddFlag("--json");
        if (command == "auto")
        {
            parser.AddOption("--threshold", type: ArgType.Float);
            parser.AddOption("--hysteresis", type: ArgType.Float);
            parser.AddFlag("--dry-run");
        }
        else parser.AddPositional("n", type: ArgType.Int);
        Args args;
        try { args = parser.Parse([.. argv.Skip(1)]); }
        catch (SystemExit)
        {
            Sys.Print(PyJson.Dumps(JsonOutput.ErrorEnvelope("ValueError", "invalid arguments")));
            return 1;
        }
        if (command == "auto")
        {
            var settings = Settings.LoadSettings(Paths.GetBackupRoot());
            var (code, decision) = CmdAuto(module, args.Float("threshold") ?? settings.Threshold,
                args.Float("hysteresis") ?? settings.HysteresisPct, args.Bool("dry_run"));
            Sys.Print(PyJson.Dumps(decision));
            return code;
        }
        try { Sys.Print(PyJson.Dumps(CmdSetDisabled(module, args.Int("n")!.Value, command == "disable"))); }
        catch (Exception e) when (Errors.IsOs(e))
        {
            Sys.Print(PyJson.Dumps(JsonOutput.ErrorEnvelope(e)));
            return 1;
        }
        return 0;
    }
}
