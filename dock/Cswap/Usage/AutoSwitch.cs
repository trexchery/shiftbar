// autoswitch.py: the `cswap auto` engine (decide, once per tick, whether the live login should move to
// another account) and the record of hand-made switches. Decisions run on stored usage readings; the
// switcher does the fetching, the switching and the credential work.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Cswap;

internal enum TickOutcome { Switched = 0, Error = 1, NoAction = 2, Blocked = 3 }

/// <summary>What the engine asks of the switcher. ClaudeAccountSwitcher is the real one.</summary>
internal interface IAutoSwitcher
{
    string BackupDir { get; }
    void SetPollPolicyInputs(double threshold, IReadOnlyList<string>? models);
    bool FollowsLogins();
    JsonObject FollowLogins();
    string? CurrentAccountNumber();
    bool HasLiveLogin();
    List<string> SwitchableAccountNumbers();
    string AccountKind(string num);
    Dictionary<string, UsageEntry> UsageEntriesByAccount(IReadOnlySet<string>? fetch = null, bool scheduled = false);
    string AccountEmail(string num);
    List<long> LiveSessionPidsFor(string num, string email);
    string ReadAccountCredentials(string num, string email);
    RefreshOutcome ConsumeBackupGrant(string num, string email, string snapshot);
    JsonObject AccountIdentity(string num);
    bool BackfillAccountUuid(string num, string uuid, string? expectedEmail = null, string? expectedOrg = null);
    JsonObject? SwitchTo(string identifier, bool jsonOutput = false, bool force = false, bool exclusive = false);
}

internal sealed partial class ClaudeAccountSwitcher : IAutoSwitcher
{
    string IAutoSwitcher.ReadAccountCredentials(string num, string email) => ReadAccountCredentials(num, email);
}

// ---- events ---------------------------------------------------------------------------------

/// <summary>An event of the engine; ToJson is the --json line, Human the printed one.</summary>
internal abstract class AutoSwitchEvent
{
    public abstract string Kind { get; }
    public string Ts { get; } = JsonOutput.IsoZ(Sys.Time());

    public JsonObject ToJson()
    {
        var result = new JsonObject { ["schemaVersion"] = JsonOutput.SchemaVersion, ["event"] = Kind, ["ts"] = Ts };
        Body(result);
        return result;
    }

    protected virtual void Body(JsonObject into) { }
    public virtual string Human() => Kind;

    internal static string PctLabel(double pct) => PyCompat.G(pct, 10);
    protected static JsonObject? Copy(JsonObject? node) => node.Clone();
}

internal sealed class PollEvent : AutoSwitchEvent
{
    public override string Kind => "poll";
    public JsonObject? Active { get; init; }
    public JsonObject HeadroomPct { get; init; } = new();
    public double Threshold { get; init; } = 90.0;
    public JsonObject FetchErrors { get; init; } = new();
    public JsonObject WindowsPct { get; init; } = new();

    protected override void Body(JsonObject into)
    {
        into["active"] = Copy(Active);
        into["headroomPct"] = Copy(HeadroomPct);
        into["threshold"] = Threshold;
        if (FetchErrors.Count > 0) into["fetchErrors"] = Copy(FetchErrors);
        if (WindowsPct.Count > 0) into["windowsPct"] = Copy(WindowsPct);
    }

    public override string Human()
    {
        if (Active is null || Active.Count == 0) return "no active managed account";
        var number = PyJson.Dumps(Active.Get("number"));
        var used = HeadroomPct.Get(number).Num() is { } head ? $"{PctLabel(PyCompat.Round(100 - head, 1))}% used" : "? (error)";
        var line = $"Account-{number} ({Active.Get("email").Str()}): {used} (switch at {PctLabel(Threshold)}%)";
        var others = WindowsPct.Where(p => p.Key != number).Select(p => $"#{p.Key}: " + string.Join(" · ",
            (p.Value as JsonObject ?? []).Select(w => $"{w.Key} {PctLabel(w.Value.Num() ?? 0)}%"))).ToList();
        return line + (others.Count > 0 ? " | others: " + string.Join(", ", others) : "");
    }
}

internal sealed class SwitchEvent : AutoSwitchEvent
{
    public override string Kind => "switch";
    public string Trigger { get; init; } = "";
    public JsonNode? FromRef { get; init; }
    public JsonNode? ToRef { get; init; }
    public IReadOnlyList<JsonNode?> Warnings { get; init; } = [];
    public bool DryRun { get; init; }

    protected override void Body(JsonObject into)
    {
        into["trigger"] = Trigger;
        into["from"] = FromRef?.DeepClone();
        into["to"] = ToRef?.DeepClone();
        into["warnings"] = PyJson.Arr(Warnings.Select(w => w?.DeepClone()));
        into["dryRun"] = DryRun;
    }

    private static string Name(JsonNode? reference) =>
        reference.Get("number") is { } number ? $"Account-{PyJson.Dumps(number)}" : "(unmanaged)";

    public override string Human()
    {
        var text = $"Switched {Name(FromRef)} -> {Name(ToRef)} ({ToRef.Get("email").Str() ?? ""}) ({Trigger})";
        return DryRun ? "[dry-run] would switch" + text["Switched".Length..] : text;
    }
}

internal sealed class NoSwitchEvent : AutoSwitchEvent
{
    public override string Kind => "no-switch";
    public string Reason { get; init; } = "";
    public string Detail { get; init; } = "";

    protected override void Body(JsonObject into)
    {
        into["reason"] = Reason;
        into["detail"] = Detail;
    }

    public override string Human() => $"no switch: {Reason}" + (Detail.Length > 0 ? $" ({Detail})" : "");
}

internal class QuarantineEvent : AutoSwitchEvent
{
    public override string Kind => "account-quarantined";
    public string Number { get; init; } = "";
    public string Email { get; init; } = "";
    public string Reason { get; init; } = "";

    protected override void Body(JsonObject into)
    {
        into["number"] = Number;
        into["email"] = Email;
        into["reason"] = Reason;
    }

    public override string Human() => $"Account-{Number} ({Email}) quarantined: {Reason}. " +
                                      $"Log in with it and run 'cswap --add-account --slot {Number}' to recover.";
}

internal sealed class UnquarantineEvent : QuarantineEvent
{
    public override string Kind => "account-unquarantined";
    public override string Human() => $"Account-{Number} ({Email}) back in rotation ({Reason})";
}

internal sealed class AllExhaustedEvent : AutoSwitchEvent
{
    public override string Kind => "all-exhausted";
    public string? EarliestResetAt { get; init; }
    protected override void Body(JsonObject into) => into["earliestResetAt"] = EarliestResetAt;
    public override string Human() => "all accounts exhausted; " +
        (string.IsNullOrEmpty(EarliestResetAt) ? "no reset time known" : $"earliest reset {EarliestResetAt}");
}

internal sealed class SleepEvent : AutoSwitchEvent
{
    public override string Kind => "sleep";
    public double Seconds { get; init; }
    public string Until { get; init; } = "";

    protected override void Body(JsonObject into)
    {
        into["seconds"] = Seconds;
        into["until"] = Until;
    }

    public override string Human() => $"sleeping {PyCompat.G(Seconds)}s (until {Until})";
}

internal sealed class ErrorEvent : AutoSwitchEvent
{
    public override string Kind => "error";
    public string Message { get; init; } = "";
    public bool Transient { get; init; } = true;

    protected override void Body(JsonObject into)
    {
        into["message"] = Message;
        into["transient"] = Transient;
    }

    public override string Human() => $"error: {Message} (will retry)";
}

internal sealed class ConfigWarningEvent : AutoSwitchEvent
{
    public override string Kind => "config-warning";
    public string Message { get; init; } = "";
    protected override void Body(JsonObject into) => into["message"] = Message;
    public override string Human() => $"warning: {Message}";
}

// ---- the engine -----------------------------------------------------------------------------

internal sealed class AutoSwitchEngine
{
    private static readonly string[] Ungated = ["at-limit", "failover"];
    private const double IdleHoldMaxS = 1800; // how long an active account with an expired token is left alone
    private const double SlowIntervalS = 300;
    private const double MaxSleepS = PollPolicy.ExhaustedIntervalS;
    private const double FreshS = 180; // consume-first only acts on readings this young
    private const double ExpirySoonMs = 10 * 60 * 1000; // refresh a target whose token dies within this
    private const double RecoveryHorizonS = 4 * 3600;
    private const double RecoveryGainS = 300;
    private const double SpentPct = 3.0;
    private static readonly string[] Systemic = ["store-unmirrored", "invalid_client", "stash-unreadable", "consume-busy"];

    private static readonly Dictionary<string, string> SystemicText = new()
    {
        ["store-unmirrored"] = "CLAUDE_SECURESTORAGE_CONFIG_DIR redirects secure storage; unset it or run from a normal shell",
        ["invalid_client"] = "the OAuth client registration was rejected (systemic, not the account)",
        ["stash-unreadable"] = "a stashed successor credential is unreadable; unlock the keychain or fix the file " +
                               "('cswap unclaimed' inspects it)",
        ["consume-busy"] = "another cswap surface holds the slot; retrying next pass",
    };

    private readonly IAutoSwitcher _switcher;
    private readonly Action<AutoSwitchEvent> _onEvent;
    private readonly bool _dryRun;
    private readonly Func<double> _clock;
    private readonly ManualResetEventSlim _stop = new(), _wake = new();
    private long _unhealthy;
    private double? _idleSince;
    private bool _modelsChecked;
    private bool _slow; // next delay is at least SlowIntervalS
    private double? _until; // blocked until this epoch (known reset)
    private double? _activePlan; // the active slot's stored nextPollAt

    internal AutoSwitchSettings Settings { get; private set; }
    internal IReadOnlyList<string> Models { get; }
    internal string StatePath { get; }
    /// <summary>The pause of the switch buffer, and the pause between ticks; a test records them instead.</summary>
    internal Action<double> BufferWait;
    internal Action<double> TickWait;

    public AutoSwitchEngine(ClaudeAccountSwitcher switcher, AutoSwitchSettings settings, Action<AutoSwitchEvent> onEvent,
        bool dryRun = false, string? statePath = null, Func<double>? clock = null)
        : this((IAutoSwitcher)switcher, settings, onEvent, dryRun, statePath, clock) { }

    public AutoSwitchEngine(IAutoSwitcher switcher, AutoSwitchSettings settings, Action<AutoSwitchEvent> onEvent,
        bool dryRun = false, string? statePath = null, Func<double>? clock = null)
    {
        _switcher = switcher;
        _onEvent = onEvent;
        _dryRun = dryRun;
        _clock = clock ?? Sys.Time;
        Settings = settings;
        StatePath = statePath is { Length: > 0 } ? statePath : AutoSwitch.DefaultStatePath(switcher.BackupDir);
        Models = Cswap.Settings.ParseModelNames(settings.Model);
        BufferWait = seconds => Wait(_stop, seconds);
        TickWait = seconds =>
        {
            Wait(_wake, seconds);
            _wake.Reset();
        };
        switcher.SetPollPolicyInputs(settings.Threshold, Models);
    }

    private static void Wait(ManualResetEventSlim signal, double seconds)
    {
        try { signal.Wait(TimeSpan.FromSeconds(Math.Max(0, seconds)), Sys.World.Interrupt.Token); }
        catch (OperationCanceledException) { throw new KeyboardInterrupt(); }
    }

    // ---- control ----

    public void Stop()
    {
        _stop.Set();
        _wake.Set();
    }

    public void Wake() => _wake.Set();

    public void ApplyThreshold(double pct)
    {
        Settings = Settings with { Threshold = pct };
        _switcher.SetPollPolicyInputs(pct, Models);
    }

    private void Emit(AutoSwitchEvent e)
    {
        try { _onEvent(e); }
        catch (Exception error) when (!Errors.IsFlow(error)) // a broken consumer never stops the engine
        {
            Log.Error($"auto-switch event handler failed: {Errors.PyName(error)}: {error.Message}");
        }
    }

    private TickOutcome NoSwitch(string reason, string detail = "", TickOutcome outcome = TickOutcome.NoAction)
    {
        Emit(new NoSwitchEvent { Reason = reason, Detail = detail });
        return outcome;
    }

    private void ResetCadence()
    {
        _slow = false;
        _until = null;
        _activePlan = null;
    }

    // ---- the tick ----

    private sealed record View(Dictionary<string, UsageEntry> Entries, Dictionary<string, object?> Values,
        Dictionary<string, double?> Heads)
    {
        public UsageEntry Entry(string slot) => Entries.GetValueOrDefault(slot) ?? new UsageEntry();
    }

    public TickOutcome Tick()
    {
        try { return TickOnce(); }
        catch (Exception e) when (!Errors.IsFlow(e)) // a tick never throws
        {
            Log.Debug($"auto-switch tick failed: {Errors.PyName(e)}: {e.Message}");
            Emit(new ErrorEvent { Message = e.Message.Length > 0 ? e.Message : Errors.PyName(e) });
            return TickOutcome.Error;
        }
    }

    private TickOutcome TickOnce()
    {
        var (sw, s) = (_switcher, Settings);
        ResetCadence();
        if (!_dryRun)
        {
            try
            {
                if (sw.FollowsLogins()) sw.FollowLogins();
            }
            catch (Exception e) when (!Errors.IsFlow(e)) { Log.Warning($"follow_logins failed: {e.Message}"); }
            ReleaseQuarantines();
        }
        var state = AutoSwitch.ReadState(StatePath);
        if (sw.CurrentAccountNumber() is not { } current)
        {
            Emit(new PollEvent { Threshold = s.Threshold });
            return NoSwitch(sw.HasLiveLogin() ? "unmanaged-active-account" : "no-active-account");
        }

        var quarantined = (state.Get("quarantine") as JsonObject ?? []).Select(p => p.Key).ToHashSet();
        var cands = sw.SwitchableAccountNumbers().Where(n => n != current && !quarantined.Contains(n)).ToList();
        var view = Collect(current, cands);
        Emit(PollEventOf(current, view));
        CheckModels(current, cands, view);
        if (sw.AccountKind(current) == "api_key" && !s.IncludeApiKeyAccounts) return NoSwitch("active-api-key");

        var (trigger, ended) = Trigger(current, view);
        if (trigger is null) return ended;
        var now = _clock();
        if (trigger != "at-limit" && AsText(state.Get(AutoSwitch.ManualPin)) == current) return NoSwitch("manual-pin");
        if (!Ungated.Contains(trigger) && Cooling(state, now)) return NoSwitch("cooldown");

        var oauth = cands.Where(n => sw.AccountKind(n) != "api_key").ToList();
        var api = s.IncludeApiKeyAccounts && trigger != "consume-first"
            ? cands.Where(n => !oauth.Contains(n)).ToList() : [];
        List<string> targets;
        if (trigger == "consume-first")
        {
            if (oauth.Count == 0) return NoSwitch("below-threshold", BelowDetail(view.Values[current]));
            (targets, var why) = RankConsume(current, oauth, view, state, now);
            if (targets.Count > 0 && !targets.All(t => Fresh(view, t, now)))
            {
                view = CollectAll(current, oauth, view); // second phase: re-decide on fresh readings
                (targets, why) = RankConsume(current, oauth, view, state, now);
                if (targets.Count > 0)
                {
                    targets = [.. targets.Where(t => Fresh(view, t, now))];
                    if (targets.Count == 0) return NoSwitch("stale-usage");
                }
            }
            if (targets.Count == 0) return NoSwitch(why);
        }
        else
        {
            if (oauth.Count == 0 && api.Count == 0)
            {
                _slow = true;
                return NoSwitch("no-candidates", outcome: TickOutcome.Blocked);
            }
            targets = Rank(trigger, current, oauth, view, state, now);
            if (targets.Count == 0) targets = api;
            if (targets.Count == 0) return NothingRanked(current, oauth, view, now);
        }
        return TryTargets(current, targets, trigger, view);
    }

    /// <summary>The trigger, or (null) the outcome the tick ends with.</summary>
    private (string? Trigger, TickOutcome Ended) Trigger(string current, View view)
    {
        var (s, now) = (Settings, _clock());
        var value = view.Values[current];
        if (view.Heads[current] is { } head)
        {
            (_unhealthy, _idleSince) = (0, null);
            var used = PollPolicy.BindingPct(value as JsonNode, Models)!.Value;
            if (used < s.Threshold)
                return s.Strategy == "consume-first" ? ("consume-first", default) : (null, NoSwitch("below-threshold", BelowDetail(value)));
            return (head <= 0 ? "at-limit" : "proactive", default);
        }
        if (value is JsonOutput.UsageTokenExpired) // a live Claude Code owns this login and will refresh it
        {
            _idleSince ??= now;
            if (now - _idleSince <= IdleHoldMaxS)
            {
                _slow = true;
                return (null, NoSwitch("active-idle"));
            }
        }
        else _idleSince = null;
        _unhealthy++;
        return _unhealthy < s.UnhealthyTicks
            ? (null, NoSwitch("active-usage-unknown", $"{_unhealthy}/{s.UnhealthyTicks} before failover"))
            : ("failover", default);
    }

    private string BelowDetail(object? value) =>
        $"{AutoSwitchEvent.PctLabel(PollPolicy.BindingPct(value as JsonNode, Models)!.Value)}% < {AutoSwitchEvent.PctLabel(Settings.Threshold)}%";

    private static double? Real(JsonNode? value) => value.Bool() is { } b ? (b ? 1 : 0) : value.Num();

    private bool Cooling(JsonObject state, double now) =>
        Real(state.Get("lastSwitchAt")) is { } last && now - last < Settings.CooldownSeconds;

    private static bool Fresh(View view, string slot, double now) => view.Entry(slot).Fresh(now, FreshS);

    /// <summary>str() of a value from the state file.</summary>
    private static string AsText(JsonNode? value) => value.Str() ?? PyCompat.Repr(value);

    // ---- usage collection ----

    private View Read(IEnumerable<string> slots, Dictionary<string, UsageEntry> entries)
    {
        var values = new Dictionary<string, object?>();
        var heads = new Dictionary<string, double?>();
        foreach (var n in slots)
        {
            var value = (entries.GetValueOrDefault(n) ?? new UsageEntry()).DecisionValue();
            values[n] = value;
            heads[n] = value is JsonObject usage ? PollPolicy.AccountHeadroom(usage, Models) : null;
        }
        return new View(entries, values, heads);
    }

    /// <summary>Phase A: read the store, fetch the active if due plus one due candidate; phase B: escalate near the line.</summary>
    private View Collect(string current, List<string> cands)
    {
        var (sw, now, s) = (_switcher, _clock(), Settings);
        var entries = sw.UsageEntriesByAccount(new HashSet<string>(), scheduled: true);
        var active = entries.GetValueOrDefault(current) ?? new UsageEntry();
        var age = EntryAge(active, now);
        var pct = PollPolicy.BindingPct(active.LastGood, Models);
        var overdue = (active.PollIntervalS ?? 0) > PollPolicy.ActiveMaxInterval && (age ?? 0) >= 300 && (pct ?? 0) < 100;
        var due = active.FetchedAt is null
                  || now >= active.NextPollAt
                  || (active.NextPollAt is null && (age ?? 0) >= PollPolicy.ServeTtlS)
                  || UsageStore.PlanOversleepsInterval(active, now);
        var holding = _idleSince is { } since && now - since <= IdleHoldMaxS;
        var extra = holding ? null : UsageStore.DueCandidate(cands, entries, now);
        var scheduled = new HashSet<string>();
        if (due && !overdue) scheduled.Add(current);
        if (extra is not null) scheduled.Add(extra);
        if (scheduled.Count > 0) entries = sw.UsageEntriesByAccount(scheduled, scheduled: true);
        if (overdue) entries = sw.UsageEntriesByAccount(new HashSet<string> { current }, scheduled: false);
        var view = Read([current, .. cands], entries);
        var head = view.Heads[current];
        if (cands.Count > 0 && ((head is null && view.Values[current] is not JsonOutput.UsageTokenExpired)
                                || 100 - head >= s.Threshold - PollPolicy.EscalationMarginPct))
            view = CollectAll(current, cands, view);
        _activePlan = view.Entry(current).NextPollAt;
        return view;
    }

    private static double? EntryAge(UsageEntry entry, double now) =>
        entry.AgeS ?? (entry.FetchedAt is { } at ? Math.Max(0.0, now - at) : null);

    /// <summary>Refetch the active and every candidate, except exhausted ones carrying a wide post-429 plan.</summary>
    private View CollectAll(string current, List<string> cands, View view)
    {
        var now = _clock();
        var wide = cands.Where(n => view.Heads[n] <= 0 && (view.Entry(n).NextPollAt ?? 0) > now + PollPolicy.ExhaustedIntervalS)
            .ToHashSet();
        var fetch = new HashSet<string>(cands) { current };
        fetch.ExceptWith(wide);
        var entries = _switcher.UsageEntriesByAccount(fetch, scheduled: false);
        return Read([current, .. cands], entries);
    }

    private static long SlotNumber(string num) => long.Parse(num, CultureInfo.InvariantCulture);

    private JsonObject Ref(string num) => JsonOutput.AccountRef(SlotNumber(num), _switcher.AccountEmail(num));

    private PollEvent PollEventOf(string current, View view)
    {
        var heads = new JsonObject();
        var errors = new JsonObject();
        var windows = new JsonObject();
        foreach (var (n, head) in view.Heads)
        {
            heads[n] = head is { } h ? PyCompat.Round(h, 1) : null;
            var value = view.Values[n];
            if (value is null && view.Entry(n).LastError is { Length: > 0 } error) errors[n] = error;
            var found = PollPolicy.RelevantWindows(value as JsonNode, Models);
            if (found.Count == 0) continue;
            var block = new JsonObject();
            foreach (var (label, window) in found) block[label] = PyCompat.Round(window.Get("pct").Num()!.Value, 1);
            windows[n] = block;
        }
        return new PollEvent
        {
            Active = Ref(current), HeadroomPct = heads, Threshold = Settings.Threshold, FetchErrors = errors, WindowsPct = windows,
        };
    }

    private void CheckModels(string current, List<string> cands, View view)
    {
        var names = Models.Where(m => PyCompat.CaseFold(m) != "all").ToList();
        if (_modelsChecked || names.Count == 0) return;
        var slots = new[] { current }.Concat(cands).Where(n => _switcher.AccountKind(n) != "api_key").ToList();
        if (!slots.All(n => view.Values[n] is JsonObject)) return;
        _modelsChecked = true;
        var reported = slots.SelectMany(n => ((JsonObject)view.Values[n]!).Get("scoped") as JsonArray ?? [])
            .OfType<JsonObject>()
            .Select(i => PyCompat.CaseFold(i.Has("name") ? i.Get("name").Str() ?? PyCompat.Repr(i.Get("name")) : ""))
            .ToHashSet();
        var missing = names.Where(m => !reported.Contains(PyCompat.CaseFold(m))).ToList();
        if (missing.Count > 0)
            Emit(new ConfigWarningEvent { Message = $"model(s) {string.Join(", ", missing)} match no account's usage windows (typo?)" });
    }

    // ---- ranking ----

    /// <summary>The account the engine last left stays out of proactive moves until it is clearly better than when it left.</summary>
    private string? Barred(JsonObject state, string current, View view)
    {
        if (state.Get("lastSwitchFrom") is not { } from
            || (state.Has("lastSwitchTo") && AsText(state.Get("lastSwitchTo")) != current))
            return null;
        var left = AsText(from);
        var head = view.Heads.GetValueOrDefault(left);
        if (Real(state.Get("leftHeadroom")) is not { } then || head >= then + Settings.HysteresisPct) return null;
        return left;
    }

    private double BindingReset(object? value, double now)
    {
        var windows = PollPolicy.RelevantWindows(value as JsonNode, Models);
        if (windows.Count == 0) return double.PositiveInfinity;
        var top = windows.MaxBy(w => w.Window.Get("pct").Num()!.Value);
        return PollPolicy.ParseResetTs(top.Window.Get("resets_at")) is { } reset && reset > now ? reset : double.PositiveInfinity;
    }

    private List<string> Rank(string trigger, string current, List<string> cands, View view, JsonObject state, double now)
    {
        var (heads, s) = (view.Heads, Settings);
        var usable = cands.Where(c => heads[c] > 0).ToList();
        if (Ungated.Contains(trigger)) // no threshold, hysteresis or bar: any room will do
            return [.. usable.OrderByDescending(c => heads[c]!.Value)];
        var bar = Barred(state, current, view);
        var pool = usable.Where(c => c != bar).ToList();
        var mine = heads[current];
        var measured = cands.Where(c => heads[c] is not null).ToList();
        if (mine is not null && measured.Count > 0 && measured.All(c => 100 - heads[c] >= s.Threshold))
            return RankByRecovery(pool, view, current, now);
        return [.. pool.Where(c => 100 - heads[c] < s.Threshold && (mine is null || heads[c] - mine >= s.HysteresisPct))
            .OrderByDescending(c => heads[c]!.Value)];
    }

    /// <summary>Everyone is at the line, so hysteresis is unmeetable: prefer whoever comes back sooner.</summary>
    private List<string> RankByRecovery(List<string> pool, View view, string current, double now)
    {
        var heads = view.Heads;
        var mine = heads[current]!.Value;
        var mineReset = BindingReset(view.Values[current], now);
        var spent = pool.Count > 0 && mine <= SpentPct && pool.Max(c => heads[c]!.Value) <= SpentPct;
        var byReset = new List<(double Reset, double Head, string Slot)>();
        var byRoom = new List<(double Head, double Reset, string Slot)>();
        foreach (var c in pool)
        {
            var reset = BindingReset(view.Values[c], now);
            var horizon = now + RecoveryHorizonS;
            if (spent || reset <= horizon || mineReset <= horizon)
            {
                if (reset <= mineReset - RecoveryGainS) byReset.Add((reset, -heads[c]!.Value, c));
            }
            else if (heads[c] >= 2 * mine) byRoom.Add((-heads[c]!.Value, reset, c));
        }
        return
        [
            .. byReset.OrderBy(t => t.Reset).ThenBy(t => t.Head).ThenBy(t => t.Slot, StringComparer.Ordinal).Select(t => t.Slot),
            .. byRoom.OrderBy(t => t.Head).ThenBy(t => t.Reset).ThenBy(t => t.Slot, StringComparer.Ordinal).Select(t => t.Slot),
        ];
    }

    /// <summary>Below the line: move to the account whose weekly window resets soonest.</summary>
    private (List<string> Targets, string Why) RankConsume(string current, List<string> cands, View view, JsonObject state, double now)
    {
        double? Weekly(object? value) =>
            (value as JsonObject).Get("seven_day") is JsonObject window
            && PollPolicy.ParseResetTs(window.Get("resets_at")) is { } ts && ts > now ? ts : null;

        if (Weekly(view.Values[current]) is not { } mine) return ([], "reset-unknown");
        var bar = Barred(state, current, view);
        var found = new List<(double Reset, double Head, string Slot)>();
        foreach (var c in cands)
        {
            var head = view.Heads[c];
            var reset = Weekly(view.Values[c]);
            if (c != bar && head > 0 && 100 - head < Settings.Threshold && reset < mine)
                found.Add((reset!.Value, -head!.Value, c));
        }
        return ([.. found.OrderBy(t => t.Reset).ThenBy(t => t.Head).ThenBy(t => t.Slot, StringComparer.Ordinal).Select(t => t.Slot)],
            "already-consuming-soonest");
    }

    private TickOutcome NothingRanked(string current, List<string> oauth, View view, double now)
    {
        var known = oauth.Where(c => view.Heads[c] is not null).ToList();
        if (known.Count == 0) return NoSwitch("no-comparison", "no candidate has readable usage", TickOutcome.Blocked);
        if (known.Count == oauth.Count && known.All(c => view.Heads[c] <= 0))
        {
            var (ts, iso) = EarliestReset([current, .. oauth], view, now);
            Emit(new AllExhaustedEvent { EarliestResetAt = iso });
            if (ts is null) _slow = true;
            else _until = ts + PollPolicy.ResetSlack;
            return TickOutcome.Blocked;
        }
        return NoSwitch("no-qualifying-candidate", outcome: TickOutcome.Blocked);
    }

    /// <summary>A reset string as UTC with a trailing Z (fractional seconds kept when present).</summary>
    private static string UtcIso(string raw)
    {
        var text = PyCompat.IsoFormatUtc(PyCompat.UtcFromUnix(PyCompat.FromIsoFormat(raw.Trim())!.Value.Timestamp));
        return text[..^"+00:00".Length] + "Z";
    }

    /// <summary>When the first exhausted account is usable again (each: the last of its full windows to reset).</summary>
    private (double? Ts, string? Iso) EarliestReset(List<string> slots, View view, double now)
    {
        var found = new List<(double Ts, string Raw)>();
        foreach (var n in slots)
        {
            if (view.Heads[n] is not { } head || head > 0) continue;
            var full = new List<(double Ts, string Raw)>();
            foreach (var (_, window) in PollPolicy.RelevantWindows(view.Values[n] as JsonNode, Models))
                if (window.Get("pct").Num() >= 100 && window.Get("resets_at").Str() is { } raw
                    && PollPolicy.ParseResetTs(raw) is { } ts)
                    full.Add((ts, raw));
            if (full.Count == 0) return (null, null);
            var last = full.OrderByDescending(t => t.Ts).ThenByDescending(t => t.Raw, StringComparer.Ordinal).First();
            if (last.Ts <= now) return (null, null);
            found.Add(last);
        }
        if (found.Count == 0) return (null, null);
        var first = found.OrderBy(t => t.Ts).ThenBy(t => t.Raw, StringComparer.Ordinal).First();
        return (first.Ts, UtcIso(first.Raw));
    }

    // ---- acting ----

    private TickOutcome TryTargets(string current, List<string> targets, string trigger, View view)
    {
        var sw = _switcher;
        var systemic = new List<string>();
        var transient = false;
        foreach (var target in targets)
        {
            if (_dryRun)
            {
                Emit(new SwitchEvent { Trigger = trigger, FromRef = Ref(current), ToRef = Ref(target), DryRun = true });
                return TickOutcome.Switched;
            }
            var kind = Freshen(target);
            if (kind is "identity-conflict" or "invalid_grant")
            {
                Quarantine(target, kind);
                continue;
            }
            if (kind == "transient")
            {
                transient = true;
                continue;
            }
            if (Systemic.Contains(kind))
            {
                systemic.Add(kind);
                continue;
            }
            if (kind != "ok") continue; // skip-live-session
            try { return Perform(current, target, trigger, view); }
            catch (SwitchError) when (sw.LiveSessionPidsFor(target, sw.AccountEmail(target)).Count > 0)
            {
                // its profile is ahead of the backup: try the next one
            }
        }
        if (systemic.Count > 0)
        {
            var worst = systemic.MinBy(k => Array.IndexOf(Systemic, k))!;
            Emit(new ErrorEvent { Message = $"could not freshen: {SystemicText[worst]}" });
            return TickOutcome.Error;
        }
        if (transient)
        {
            Emit(new ErrorEvent { Message = "could not freshen any candidate (network?)" });
            return TickOutcome.Error;
        }
        return NoSwitch("no-viable-target", outcome: TickOutcome.Blocked);
    }

    /// <summary>Make sure the target's stored login works before activating it (only the backup is touched).</summary>
    private string Freshen(string num)
    {
        var sw = _switcher;
        if (sw.AccountKind(num) == "api_key") return "ok";
        var email = sw.AccountEmail(num);
        if (sw.LiveSessionPidsFor(num, email).Count > 0) return Sys.IsMac ? "skip-live-session" : "ok";
        string creds;
        try { creds = sw.ReadAccountCredentials(num, email); }
        catch (Exception e) when (!Errors.IsFlow(e)) { return "transient"; }
        if (string.IsNullOrEmpty(creds)) return "transient";
        if (Oauth.ExtractOauthData(creds) is not { } data) return "invalid_grant";
        if (data.Get("expiresAt").Num() is not { } expires || expires - _clock() * 1000 > ExpirySoonMs) return "ok";
        var outcome = sw.ConsumeBackupGrant(num, email, creds);
        if (outcome.Error is null) return IdentityConflict(num, email, outcome.TokenAccount) ? "identity-conflict" : "ok";
        if (outcome.Error is "invalid_grant" or "no_refresh_token") return "invalid_grant";
        return Systemic.Contains(outcome.Error) ? outcome.Error : "transient";
    }

    private bool IdentityConflict(string num, string email, JsonObject? tokenAccount)
    {
        if (tokenAccount is null || tokenAccount.Count == 0) return false;
        var slot = _switcher.AccountIdentity(num) ?? new JsonObject();
        var slotOrg = slot.Get("organizationUuid").Str() ?? "";
        var gotOrg = tokenAccount.Get("organizationUuid").Str() ?? "";
        if (slotOrg.Length > 0 && gotOrg.Length > 0 && slotOrg != gotOrg) return true;
        var slotUuid = slot.Get("uuid").Str() ?? "";
        var gotUuid = tokenAccount.Get("uuid").Str() ?? "";
        if (slotUuid.Length > 0 && gotUuid.Length > 0 && slotUuid != gotUuid) return true;
        if (slotUuid.Length == 0 && gotUuid.Length > 0) _switcher.BackfillAccountUuid(num, gotUuid, email, slotOrg);
        return false;
    }

    /// <summary>Why the decision no longer holds after the buffer wait (null = still good).</summary>
    private string? Changed(string current, string target)
    {
        var sw = _switcher;
        if (_stop.IsSet) return "stopped";
        if (sw.CurrentAccountNumber() != current) return "active account changed";
        var state = AutoSwitch.ReadState(StatePath);
        if (!sw.SwitchableAccountNumbers().Contains(target) || state.Get("quarantine").Has(target)) return "target left rotation";
        return Freshen(target) != "ok" ? "target no longer freshens" : null;
    }

    private TickOutcome Perform(string current, string target, string trigger, View view)
    {
        var (sw, s) = (_switcher, Settings);
        var proactive = trigger is "proactive" or "consume-first";
        if (proactive && s.SwitchBufferSeconds > 0)
        {
            BufferWait(Sys.Uniform(0, s.SwitchBufferSeconds));
            if (Changed(current, target) is { } why) return NoSwitch("decision-changed", why);
            if (trigger == "consume-first" && !(sw.UsageEntriesByAccount(new HashSet<string>(), scheduled: true)
                    .GetValueOrDefault(target) ?? new UsageEntry()).Fresh(_clock(), FreshS))
                return NoSwitch("stale-usage");
        }
        JsonObject result;
        using (AutoSwitch.StateLock(StatePath).Enter())
        {
            var state = AutoSwitch.ReadState(StatePath);
            if (proactive && Cooling(state, _clock())) return NoSwitch("cooldown");
            if (sw.CurrentAccountNumber() != current) return NoSwitch("decision-changed", "active account changed");
            var answer = sw.SwitchTo(target, jsonOutput: true);
            if (answer is null || !answer.Get("switched").Truthy())
            {
                var reason = answer.Get("reason");
                return NoSwitch("already-active", reason.Truthy() ? AsText(reason) : "");
            }
            result = answer;
            state.Remove(AutoSwitch.ManualPin);
            state.Remove("leftRecoveryAt");
            state["lastSwitchAt"] = _clock();
            state["lastSwitchTo"] = target;
            state["lastSwitchFrom"] = SlotNumber(current);
            state["leftHeadroom"] = view.Heads.GetValueOrDefault(current) is { } left ? left : null;
            state["leftTrigger"] = trigger;
            AutoSwitch.WriteState(StatePath, state);
        }
        (_unhealthy, _idleSince) = (0, null);
        Emit(new SwitchEvent
        {
            Trigger = trigger,
            FromRef = result.Has("from") ? result.Get("from")?.DeepClone() : Ref(current),
            ToRef = result.Has("to") ? result.Get("to")?.DeepClone() : Ref(target),
            Warnings = [.. (result.Get("warnings") as JsonArray ?? []).Select(w => w?.DeepClone())],
        });
        return TickOutcome.Switched;
    }

    // ---- quarantine ----

    private string? Fingerprint(string num, string email)
    {
        try { return Oauth.CredentialFingerprint(_switcher.ReadAccountCredentials(num, email)); }
        catch (Exception e) when (!Errors.IsFlow(e)) { return null; }
    }

    private void Quarantine(string num, string reason)
    {
        var email = _switcher.AccountEmail(num);
        var entry = new JsonObject
        {
            ["email"] = email, ["reason"] = reason, ["at"] = JsonOutput.IsoZ(_clock()),
            ["refreshTokenFingerprint"] = Fingerprint(num, email),
        };
        using (AutoSwitch.StateLock(StatePath).Enter())
        {
            var state = AutoSwitch.ReadState(StatePath);
            if (state.Get("quarantine") is not JsonObject) state["quarantine"] = new JsonObject();
            state["quarantine"]!.AsObject()[num] = entry;
            AutoSwitch.WriteState(StatePath, state);
        }
        Emit(new QuarantineEvent { Number = num, Email = email, Reason = reason });
    }

    /// <summary>Let an account back in once its credential was replaced or the slot now holds another account.</summary>
    private void ReleaseQuarantines()
    {
        if (AutoSwitch.ReadState(StatePath).Get("quarantine") is not JsonObject { Count: > 0 } quarantine) return;
        var released = new List<(string Num, JsonObject Entry, string Reason)>();
        foreach (var (num, value) in quarantine)
        {
            var entry = value as JsonObject ?? new JsonObject();
            var email = _switcher.AccountEmail(num);
            if (string.IsNullOrEmpty(email) || entry.Get("email").Str() != email)
            {
                released.Add((num, entry, "account-replaced"));
                continue;
            }
            var recorded = entry.Get("refreshTokenFingerprint");
            var now = Fingerprint(num, email);
            if (recorded.Truthy() && now is not null && recorded.Str() != now)
                released.Add((num, entry, "credentials-replaced"));
        }
        if (released.Count == 0) return;
        using (AutoSwitch.StateLock(StatePath).Enter())
        {
            var state = AutoSwitch.ReadState(StatePath);
            foreach (var (num, _, _) in released) (state.Get("quarantine") as JsonObject)?.Remove(num);
            AutoSwitch.WriteState(StatePath, state);
        }
        foreach (var (num, entry, reason) in released)
            Emit(new UnquarantineEvent { Number = num, Email = entry.Get("email").Str() ?? "", Reason = reason });
    }

    // ---- loop ----

    internal double Delay(TickOutcome outcome)
    {
        var (interval, now) = (Settings.IntervalSeconds, _clock());
        if (_until is { } until) return Math.Min(Math.Max(until - now, interval), MaxSleepS);
        if (_slow) return Math.Max(interval, SlowIntervalS);
        var delay = interval * (0.9 + 0.2 * Sys.World.Random.NextDouble());
        if (_activePlan is { } plan && outcome != TickOutcome.Switched)
            delay = Math.Min(delay, Math.Max(plan - now, 60.0)); // honour an urgent plan, never lengthen
        return delay;
    }

    public int RunLoop()
    {
        while (!_stop.IsSet)
        {
            var outcome = Tick();
            if (_stop.IsSet) break;
            var delay = Delay(outcome);
            if (delay > 1.5 * Settings.IntervalSeconds)
                Emit(new SleepEvent { Seconds = PyCompat.Round(delay, 1), Until = JsonOutput.IsoZ(_clock() + delay) });
            TickWait(delay);
        }
        return 0;
    }
}

internal static class AutoSwitch
{
    public const string StateFilename = "autoswitch_state.json";
    public const string StateLockFilename = ".autoswitch_state.lock";
    public const string ManualPin = "manualPin";

    internal static FileLock StateLock(string statePath) => new(Paths.Join(Paths.Parent(statePath), StateLockFilename));

    internal static JsonObject ReadState(string path)
    {
        try { return PyJson.Parse(FsUtil.ReadTextWithRetry(path)) as JsonObject ?? new JsonObject(); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return new JsonObject(); }
    }

    internal static void WriteState(string path, JsonObject state)
    {
        state.SetDefault("schemaVersion", 1);
        Settings.AtomicWriteJson(path, state);
    }

    internal static string DefaultStatePath(string backupDir) => Paths.Join(backupDir, StateFilename);

    /// <summary>Run a switch made outside a tick under the tick's state lock; pin the new slot when manual.</summary>
    public static JsonObject? SwitchRecorded(ICliSwitcher switcher, Func<JsonObject?> run, bool manual, string? statePath = null)
    {
        var path = statePath is { Length: > 0 } ? Paths.Normalize(statePath) : DefaultStatePath(switcher.BackupDir);
        using var held = StateLock(path).Enter();
        var before = switcher.CurrentAccountNumber();
        try { return run(); }
        finally
        {
            var after = switcher.CurrentAccountNumber();
            if (after is not null && after != before)
            {
                var state = ReadState(path);
                if (manual) state[ManualPin] = long.Parse(after, CultureInfo.InvariantCulture);
                else state.Remove(ManualPin);
                WriteState(path, state);
            }
        }
    }

    internal static ArgParser BuildParser()
    {
        var p = new ArgParser("cswap auto", description: "Switch Claude accounts automatically before a limit hits.");
        p.AddFlag("--once", "run one tick; the exit code is the outcome");
        p.AddFlag("--json", "one JSON event per line on stdout");
        p.AddOption("--interval", "seconds between checks (15-3600)", type: ArgType.Float);
        p.AddOption("--threshold", "switch away at this usage percent (50-99.9)", type: ArgType.Float);
        p.AddOption("--cooldown", "minimum seconds between proactive switches", type: ArgType.Float);
        p.AddOption("--switch-buffer", "random wait of up to this many seconds (0-300) before a proactive switch", type: ArgType.Int);
        p.AddOption("--model", "comma-separated scoped-model names to watch, or 'all'");
        p.AddBoolOptional("--include-api-key-accounts");
        p.AddOption("--strategy", choices: ["best", "consume-first"]);
        p.AddFlag("--dry-run", "decide and report; never switch or write state");
        p.AddFlag("--debug");
        return p;
    }

    private static CliOverrides Overrides(Args args) => new(args.Float("threshold"), args.Float("interval"), args.Float("cooldown"),
        args.Int("switch_buffer"), args.OptBool("include_api_key_accounts"), args.Str("model"), args.Str("strategy"));

    /// <summary>`cswap auto` (argv after the word auto); returns the exit code.</summary>
    public static int RunAuto(IReadOnlyList<string> argv) => RunAuto(argv, debug => new ClaudeAccountSwitcher(debug));

    internal static int RunAuto(IReadOnlyList<string> argv, Func<bool, IAutoSwitcher> factory)
    {
        var words = argv.Count > 0 && argv[0] == "auto" ? argv.Skip(1).ToList() : argv.ToList();
        var args = BuildParser().Parse(words);
        var json = args.Bool("json");

        void Line(string text)
        {
            Sys.Print(text);
            Sys.Out.Flush();
        }

        IAutoSwitcher switcher;
        AutoSwitchSettings settings;
        try
        {
            if (Sys.World.EUid() == 0 && !Paths.Exists("/.dockerenv")) throw new ClaudeSwitchError("cswap auto must not run as root");
            switcher = factory(args.Bool("debug"));
            settings = Cswap.Settings.MergedWithCli(Cswap.Settings.LoadSettings(switcher.BackupDir), Overrides(args));
        }
        catch (ClaudeSwitchError e)
        {
            if (json) Line(JsonOutput.Dumps(JsonOutput.ErrorEnvelope(e), compact: true));
            else Sys.PrintErr($"\x1b[31m{e.Message}\x1b[0m");
            return 1;
        }

        void Show(AutoSwitchEvent e) => Line(json
            ? JsonOutput.Dumps(e.ToJson(), compact: true)
            : $"{PyCompat.LocalFromUnix(Sys.Time()).ToString("HH:mm:ss", CultureInfo.InvariantCulture)} {e.Human()}");

        var engine = new AutoSwitchEngine(switcher, settings, Show, dryRun: args.Bool("dry_run"));
        if (args.Bool("once")) return (int)engine.Tick();
        if (!json)
            Line($"Auto-switch running: threshold {AutoSwitchEvent.PctLabel(settings.Threshold)}%, every " +
                 $"{PyCompat.G(settings.IntervalSeconds)}s{(args.Bool("dry_run") ? " (dry-run)" : "")} — Ctrl-C to stop");
        using var terminate = OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            engine.Stop();
        });
        try { return engine.RunLoop(); }
        catch (KeyboardInterrupt)
        {
            Sys.PrintErr("Stopped.");
            return 130;
        }
    }
}
