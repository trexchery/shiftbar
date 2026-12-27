// turns.py: `cswap check`, heavy commands in turn.
//
// Each check is given a share of the processor (CHECK_JOBS), waits when the shares are out or memory is
// short, runs at low priority in the caller's folder, and passes its output and exit code through. A share
// counts as given out only as far as it is used: each check measures itself (Load.cs) and says so. The queue
// is a folder of small records, one per check, that Shiftbar's agents column reads; a record whose process is
// gone counts as finished. Nothing runs in the background: with no checks there is no process.
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>The seams of `check`: what a test sets instead of the machine's own.</summary>
internal sealed class TurnsHooks
{
    /// <summary>(free, total) bytes of memory; null when unknown.</summary>
    public Func<(long Free, long Total)?> Reading = Turns.Memory;
    /// <summary>Cores in use, seconds since the person's last touch, and (processor seconds, MB) of the check so far.</summary>
    public Func<double?>? Busy, Idle;
    public Func<(double Cpu, double Mb)?>? Meter;
    public int? MeterEvery;
    /// <summary>
    /// The engine runs inside someone else's process (a test): it is not bound or lowered, and a command's
    /// output is passed on through Sys.Out and Sys.Err. Null: only a World that guards paths is a test's.
    /// </summary>
    public bool? InProcess;
    /// <summary>Takes the place of running the command (Python's turns._spawn).</summary>
    public Func<string, string, IDictionary<string, string>, double, int>? Spawn;
    public object? Bound;

    public static TurnsHooks Now => Sys.World.Local<TurnsHooks>();
    public bool Inside => InProcess ?? Sys.World.PathGuard is not null;
}

internal sealed class Queue
{
    public string Base { get; }
    public string Live { get; }
    public int Budget { get; }
    private readonly int _cores;
    public FileLock Lock { get; }
    private readonly Dictionary<string, FileLock> _mine = new(StringComparer.Ordinal);

    public Queue(string? baseDir = null, int? cores = null)
    {
        Base = baseDir ?? Turns.Root();
        Live = Paths.Join(Base, "live");
        Budget = Turns.Budget(cores);
        _cores = cores is null or 0 ? Turns.CpuCount() : cores.Value;
        Lock = new FileLock(Paths.Join(Base, "queue.lock"), 20);
    }

    private static readonly UTF8Encoding Utf8 = new(false);

    /// <summary>Every live check, oldest first. Records of ended processes are cleared away.</summary>
    public List<JsonObject> Records()
    {
        var found = new List<JsonObject>();
        Sys.CheckPath(Live);
        if (!Directory.Exists(Live)) return found;
        foreach (var file in Directory.GetFiles(Live, "*.json"))
        {
            if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                if (PyJson.Parse(FsUtil.ReadText(file)) is not JsonObject record || Turns.ToInt(record["pid"]) is not { } pid) continue;
                if (Turns.Alive(pid) && Held(file)) found.Add(record);
                else
                {
                    FsUtil.Unlink(file);
                    FsUtil.Unlink(Path.ChangeExtension(file, ".lock"));
                }
            }
            catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { } // being written this instant; read next time
        }
        return [.. found.OrderBy(r => r["queued"].Num() ?? 0).ThenBy(r => r["id"].Str() ?? "", StringComparer.Ordinal)];
    }

    /// <summary>
    /// Whether the check that wrote this record still runs: it holds a lock beside it, which no other process
    /// that later got its number does.
    /// </summary>
    private bool Held(string file)
    {
        if (_mine.ContainsKey(Path.GetFileNameWithoutExtension(file))) return true;
        var held = new FileLock(Path.ChangeExtension(file, ".lock"), 0);
        if (!held.Acquire()) return true;
        held.Release();
        return false;
    }

    public void Hold(JsonObject record)
    {
        FsUtil.MakeDirs(Live);
        var id = record["id"].Str()!;
        var held = new FileLock(Paths.Join(Live, id + ".lock"), 1);
        if (held.Acquire()) _mine[id] = held;
    }

    public void Write(JsonObject record)
    {
        FsUtil.MakeDirs(Live);
        FsUtil.AtomicWriteText(Paths.Join(Live, record["id"].Str() + ".json"), PyJson.Dumps(record, ensureAscii: false));
    }

    public void Drop(JsonObject record)
    {
        var id = record["id"].Str()!;
        if (_mine.Remove(id, out var held)) held.Release();
        try
        {
            FsUtil.Unlink(Paths.Join(Live, id + ".json"));
            FsUtil.Unlink(Paths.Join(Live, id + ".lock"));
        }
        catch (Exception e) when (Errors.IsOs(e)) { } // read this instant by the panel; its process is gone, so the next look clears it
    }

    /// <summary>Workers for a check, and the cores it is taken to keep busy with them. No workers: it waits.</summary>
    public readonly record struct Offer(int Jobs, int Holds);

    private const double Settled = 45; // seconds until a check is taken for what it uses, not for what it was given
    private const int First = 4; // workers for a command never seen: half of all commands keep one core busy, nine in ten under two
    private const double SomeWork = 30; // core seconds a check of unknown size is taken for
    private const double SomeMb = 1024; // what a check whose size is unknown is taken to need

    /// <summary>The cores a running check counts for.</summary>
    internal static int Holds(JsonObject r, double now) =>
        r["uses"].Num() is { } uses && now - (r["start"].Num() ?? now) >= Settled ? Load.Whole(uses)
        : (int)(Turns.ToInt(r["holds"]) ?? Turns.ToInt(r["workers"]) ?? 1);

    private static double? Left(JsonObject r, double now) =>
        r["estimate"].Num() is { } whole && (r["start"].Num() ?? now) + whole - now is > 0 and var left ? left : null;

    /// <summary>
    /// What other programs take beyond the cores that are kept free for them anyway. `most`: the part of the room they can have. Here it is
    /// half: checks run at low priority and give way as it is, and on a computer that is always busy they would otherwise go one at a time.
    /// Another computer that is busy is not sent any.
    /// </summary>
    private static int Others(double? busy, IEnumerable<JsonObject> checks, int cores, int room, double most) =>
        busy is { } all ? (int)Math.Round(Math.Clamp(all - checks.Sum(r => r["uses"].Num() ?? Turns.ToInt(r["holds"]) ?? Turns.ToInt(r["workers"]) ?? 1) - (cores - room), 0, room * most)) : 0;

    /// <summary>It never keeps more than one core busy.</summary>
    internal static bool Single(Known? known) => known is { Cores: not null } && known.Holds(First) == 1;

    /// <summary>The most workers that suit the command and whose cores fit into `free`.</summary>
    private static Offer Most(Known? known, int room, int free, int? most)
    {
        var want = known is { Cores: not null } ? Math.Max(First, (int)(known.Scales ? known.Workers * 2 : known.Workers)) : First;
        var jobs = Math.Max(1, Math.Min((int)Math.Ceiling(room * 0.6), most is null or 0 ? want : most.Value));
        while (jobs > 1 && (known?.Holds(jobs) ?? jobs) > free) jobs--;
        return new(jobs, known?.Holds(jobs) ?? jobs);
    }

    /// <summary>What another computer has for the record now: what it last said of itself, less the checks sent from here.</summary>
    public Offer There(JsonObject record, JsonObject machine, int? most = null, Known? known = null, JsonObject? facts = null)
    {
        var host = machine["host"].Str();
        var id = record["id"].Str();
        var now = Sys.Time();
        var cores = (int)(Turns.ToInt(machine["cores"]) ?? 2);
        var room = Turns.Room(cores, facts?["idle"].Num());
        if (facts?["ramTotal"].Num() is { } total && facts["ramUsed"].Num() is { } used && Turns.MemoryShort(((long)(total - used), (long)total))) return default;
        var sent = Records().Where(r => r["id"].Str() != id && r["machine"].Str() == host).ToList();
        var free = room - sent.Sum(r => Holds(r, now)) - Others(facts?["load"].Num(), sent.Where(r => !(r["start"].Num() > facts?["at"].Num())), cores, room, 1); // one sent since is not in that load
        return free >= Math.Min(Single(known) ? 1 : 2, room) ? Most(known, room, free, most) : default;
    }

    public int Grant(JsonObject record, int? most = null, Func<(long Free, long Total)?>? reading = null) => Here(record, most, reading).Jobs;

    /// <summary>
    /// What there is for the record here now. First come, first served, and the free cores are split with those that wait; a small
    /// known check may pass them when it is over before the next cores come free, so that nobody waits longer for it.
    /// </summary>
    public Offer Here(JsonObject record, int? most = null, Func<(long Free, long Total)?>? reading = null, Known? known = null)
    {
        var memory = (reading ?? TurnsHooks.Now.Reading)();
        var id = record["id"].Str();
        var now = Sys.Time();
        var others = Records().Where(r => r["id"].Str() != id && Turns.Here(r)).ToList();
        var waiting = others.Where(r => r["waiting"].Truthy()).ToList();
        var running = others.Where(r => !r["waiting"].Truthy()).ToList();
        var mine = (Queued: record["queued"].Num() ?? 0, Id: id ?? "");
        var room = Turns.Room(_cores, Load.Idle());
        var free = room - running.Sum(r => Holds(r, now)) - Others(Load.Busy(), running, _cores, room, 0.5);
        var one = Single(known);
        if (running.Count > 0 && (free < Math.Min(one ? 1 : 2, room) || !Fits(memory, running, known, now))) return default;
        var before = waiting.Where(r =>
        {
            var q = r["queued"].Num() ?? 0;
            return q < mine.Queued || (q == mine.Queued && string.CompareOrdinal(r["id"].Str() ?? "", mine.Id) < 0);
        }).ToList();
        // Those before it are passed only where the cores that are free are too few for any of them: else it is their turn now.
        if (before.Count > 0 && !(one && free < Math.Min(2, room) && !before.Any(r => r["one"].Truthy())
            && running.Count > 0 && running.All(r => Left(r, now) > known!.Seconds))) return default;
        // Shared with those that wait: by how much there is to do in each, so that a big one does not crawl along after the small ones.
        double Work(double? told) => told is > 0 and var work ? work : SomeWork;
        var part = Work(known?.Work) / (Work(known?.Work) + waiting.Sum(r => Work(r["work"].Num())));
        // It keeps its workers to the end, so none starts with fewer than it can do with: one never seen may be a big one.
        var least = known?.Cores is null ? 2 : known.Scales ? First : 1;
        Offer Of(int cores) => Most(known, room, Math.Max(Math.Min(least, cores), (int)Math.Ceiling(cores * part - 1e-9)), most);
        var offer = Of(free);
        if (known is not { Scales: true }) return offer;
        // Where more cores come free so soon that it would be over earlier with them, it waits for those.
        var soon = free;
        foreach (var (left, holds) in running.Select(r => (Left: Left(r, now), Holds: Holds(r, now))).Where(r => r.Left is not null).OrderBy(r => r.Left))
        {
            soon = Math.Min(room, soon + holds);
            if (left + known.Lasts(Of(soon).Jobs) < 0.8 * known.Lasts(offer.Jobs)) return default;
        }
        return offer;
    }

    /// <summary>Whether memory is left for one more, once those that run have grown to their size.</summary>
    private static bool Fits((long Free, long Total)? reading, List<JsonObject> running, Known? known, double now)
    {
        if (reading is not { } memory) return true;
        double Coming(JsonObject r) => Math.Max(0, (r["mb"].Num() ?? (now - (r["start"].Num() ?? 0) < 2 * Settled ? SomeMb : 0)) - (r["mbNow"].Num() ?? 0));
        return !Turns.MemoryShort((memory.Free - (long)((running.Sum(Coming) + (known?.Needs(First) ?? SomeMb)) * (1 << 20)), memory.Total));
    }

    /// <summary>Whether one more check now could bring the computer to a halt: then even one that has waited its time waits on, for as long as others run.</summary>
    public bool Critical(JsonObject record) =>
        TurnsHooks.Now.Reading() is { } memory && memory.Free < Math.Max(0.75 * (1L << 30), memory.Total * 0.04)
        && Records().Any(r => r["id"].Str() != record["id"].Str() && !r["waiting"].Truthy() && Turns.Here(r));

    /// <summary>Seconds until a running check is likely to make room; null: nobody knows.</summary>
    public double? Wait(JsonObject record)
    {
        var now = Sys.Time();
        var here = Records().Where(r => r["id"].Str() != record["id"].Str() && Turns.Here(r)).ToList();
        var soonest = here.Where(r => !r["waiting"].Truthy()).Select(r => Left(r, now)).Min();
        return soonest * (1 + here.Count(r => r["waiting"].Truthy() && (r["queued"].Num() ?? 0) < (record["queued"].Num() ?? 0)));
    }

    /// <summary>Whether the check would have this computer's room to itself: nothing else runs, and other programs leave it be.</summary>
    public bool Quiet(JsonObject record, Offer here) =>
        here.Jobs >= Math.Min(First, Budget) && !Records().Any(r => r["id"].Str() != record["id"].Str() && !r["waiting"].Truthy() && Turns.Here(r));
}

/// <summary>How long each command took. Kept under a hash: the command itself is never written down.</summary>
internal sealed class History(string baseDir)
{
    private readonly string _file = Paths.Join(baseDir, "times.json");

    private (DateTime At, long Size, JsonObject Data)? _read; // a check that waits asks twice a second

    private JsonObject Read()
    {
        try
        {
            Sys.CheckPath(_file);
            var file = new FileInfo(_file);
            if (_read is { } last && file.Exists && last.At == file.LastWriteTimeUtc && last.Size == file.Length) return last.Data;
            var data = PyJson.Parse(FsUtil.ReadText(_file)) as JsonObject ?? new JsonObject();
            if (file.Exists) _read = (file.LastWriteTimeUtc, file.Length, data);
            return data;
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return new JsonObject(); }
    }

    public double? Estimate(string key)
    {
        if (Read()[key].Get("seconds") is not JsonArray seconds) return null;
        var times = seconds.Select(s => s.Num() ?? 0).Order().ToList();
        return times.Count > 0 ? times[times.Count / 2] : null;
    }

    /// <summary>What the command took the last times; null: never seen.</summary>
    public Known? Known(string key)
    {
        if (Estimate(key) is not { } seconds) return null;
        var runs = (Read()[key].Get("runs") as JsonArray)?.OfType<JsonObject>().Where(r => r["workers"].Num() > 0).ToList() ?? [];
        if (runs.Count == 0) return new(seconds);
        // Of the runs with the most workers the middle one: its time, cores and workers belong together.
        var most = runs.Max(r => r["workers"].Num()!.Value);
        var widest = runs.Where(r => r["workers"].Num() == most).OrderBy(r => r["seconds"].Num() ?? seconds).ToList();
        var run = widest[widest.Count / 2];
        return new(run["seconds"].Num() ?? seconds, run["cores"].Num(), most, runs.Max(r => r["mb"].Num()));
    }

    /// <summary>`workers` and `use`: what it was given and what it took, where that was measured.</summary>
    public void Record(string key, double seconds, int workers = 0, (double Cores, double Mb)? use = null)
    {
        var data = Read();
        _read = null; // changed below, and written or not
        if (data[key] is not JsonObject entry) data[key] = entry = new JsonObject();
        var kept = (entry["seconds"] as JsonArray)?.Select(s => s?.DeepClone()).ToList() ?? [];
        kept.Add(PyCompat.Round(seconds, 1));
        entry["seconds"] = PyJson.Arr(kept.TakeLast(Turns.KeepTimes));
        if (workers > 0)
        {
            var run = new JsonObject { ["workers"] = workers, ["seconds"] = PyCompat.Round(seconds, 1) };
            if (use is { } u) (run["cores"], run["mb"]) = (PyCompat.Round(u.Cores, 2), PyCompat.Round(u.Mb));
            var runs = (entry["runs"] as JsonArray)?.Select(r => r?.DeepClone()).ToList() ?? [];
            runs.Add(run);
            entry["runs"] = PyJson.Arr(runs.TakeLast(Turns.KeepTimes));
        }
        entry["at"] = (long)Sys.Time();
        foreach (var old in data.OrderByDescending(p => p.Value.Get("at").Num() ?? 0).Skip(Turns.KeepCommands).Select(p => p.Key).ToList())
            data.Remove(old);
        FsUtil.AtomicWriteText(_file, PyJson.Dumps(data));
    }
}

/// <summary>
/// The other computers one check could go to. It goes where it should be over first: waiting, sending and how
/// long it took in either place count. Where one of these is unknown, it goes when this computer is busy.
/// </summary>
internal sealed class Elsewhere
{
    private readonly Queue _queue;
    private readonly History _history;
    private readonly Machines _machines;
    private readonly Project _project;
    private readonly string _command, _key;
    public List<JsonObject> Left { get; }
    private string? _failedOn;
    private readonly Known? _here;

    public Elsewhere(Queue queue, History history, Machines machines, Project project, string command, Known? here = null)
    {
        _here = here;
        (_queue, _history, _machines, _project, _command) = (queue, history, machines, project, command);
        _key = Turns.HistoryKey($"{project.Key}/{project.Rel}", command);
        Left = [.. machines.All().Where(m => machines.Trust(_key, m["host"].Str()!) != "bad" && !machines.Down(m["host"].Str()!))];
    }

    private const double Trip = 5; // seconds a project takes to get there, until it is known
    private string TripKey(string host) => $"trip@{_project.Key}@{host}";
    /// <summary>What it took there. The cores are not measured there: as many as here, for its workers.</summary>
    private Known? There(string host) => _history.Known($"{_key}@{host}") is { } there
        ? there with { Cores = there.Cores ?? (_here is { Scales: true } ? _here.Cores * there.Workers / _here.Workers : _here?.Cores) } : null;

    /// <summary>Seconds from now until it would be over there; null: it never ran there.</summary>
    private double? Over(string host, int jobs) => There(host)?.Lasts(jobs) + (_history.Estimate(TripKey(host)) ?? Trip);

    private bool Worth(JsonObject record, string host, Queue.Offer there, int? workers)
    {
        var here = _queue.Here(record, workers, known: _here);
        var wait = here.Jobs > 0 ? 0 : _queue.Wait(record);
        if (wait is null) return true; // it would only wait here, nobody knows how long
        if (_here is not null && Over(host, there.Jobs) is { } over)
            return over < (wait.Value + _here.Lasts(Math.Max(1, here.Jobs))) * (Load.Idle() < Load.Away ? 1 : 0.8); // a tie goes to the computer nobody sits at
        if (here.Jobs == 0) return wait > 3 * Trip;
        return !(_here?.Seconds < 15) && !_queue.Quiet(record, here);
    }

    private static void Restore(JsonObject record, JsonObject before)
    {
        record.Clear();
        foreach (var (k, v) in before) record[k] = v?.DeepClone();
    }

    /// <summary>The check's exit code when it ran elsewhere and that settles it; null: it is to run here.</summary>
    public int? Attempt(JsonObject record, int? workers, double timeout)
    {
        // Where it should be over first; of those where nobody knows, the one with the most room.
        var ways = Left.Select(m => (Machine: m, Host: m["host"].Str()!, Offer: _queue.There(record, m, workers, _here, _machines.Seen(m["host"].Str()!))))
            .Where(w => w.Offer.Jobs > 0).OrderBy(w => Over(w.Host, w.Offer.Jobs) ?? double.MaxValue).ThenByDescending(w => w.Offer.Jobs).ToList();
        foreach (var (machine, host, _) in ways)
        {
            var name = machine["name"].Str() ?? host;
            int jobs;
            JsonObject before;
            try
            {
                using (_queue.Lock.Enter())
                {
                    var offer = _queue.There(record, machine, workers, _here, _machines.Seen(host)); // again: another check may have taken it
                    jobs = offer.Jobs > 0 && Worth(record, host, offer, workers) ? offer.Jobs : 0;
                    if (jobs == 0) continue;
                    before = (JsonObject)record.DeepClone();
                    record["machine"] = host;
                    record["waiting"] = false;
                    record["workers"] = jobs;
                    record["holds"] = offer.Holds;
                    record["start"] = Sys.Time();
                    record["estimate"] = There(host)?.Lasts(jobs);
                    record["phase"] = "Sending";
                    _queue.Write(record);
                }
            }
            catch (Exception e) when (e is LockError || Errors.IsOs(e)) { return null; }
            Turns.BindToMe();
            double? trip = null;

            void Phase(string? text)
            {
                record["phase"] = text;
                if (text is null)
                {
                    trip = Sys.Time() - (record["start"].Num() ?? 0);
                    record["start"] = Sys.Time();
                }
                try { _queue.Write(record); }
                catch (Exception e) when (e is LockError || Errors.IsOs(e)) { } // only what the lists show: the check goes on
            }

            var id = record["id"].Str()!;
            var tell = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var variable in Turns.JobVars) tell[variable] = jobs.ToString(CultureInfo.InvariantCulture);
            tell[Turns.Nested] = id;
            var done = MachinesHooks.Now.RunThere(machine, _project, _command, tell, id, _machines.Client(), timeout, Phase, _machines.Trust(_key, host) == "ok");
            var took = Sys.Time() - (record["start"].Num() ?? 0);
            if (done.Code is { } code)
            {
                if (code == Machines.Lost && done.Why.Length > 0)
                {
                    Sys.PrintErr($"shiftbar: {done.Why}");
                    _machines.Down(host, true);
                    return code;
                }
                if (code == 0)
                {
                    try
                    {
                        _machines.Learn(_key, host, "ok");
                        _history.Record($"{_key}@{host}", took, jobs);
                        if (trip is { } sending) _history.Record(TripKey(host), sending);
                    }
                    catch (Exception e) when (e is LockError || Errors.IsOs(e)) { } // only what is remembered: the check passed
                    return 0;
                }
                if (code is 124 or 130 || _machines.Trust(_key, host) == "ok") return code;
                // The first time it runs there, a failure may only mean that something is missing there.
                Sys.PrintErr($"shiftbar: that was on {name}, where this command never passed before; running it here to be sure");
                _failedOn = host;
                Left.Clear(); // here, not on a third one
                Restore(record, before);
                return null;
            }
            if (done.Why.StartsWith("unreachable", StringComparison.Ordinal)) _machines.Down(host, true);
            else Sys.PrintErr($"shiftbar: runs here, not on {name}: {done.Why}");
            Left.Remove(machine);
            Restore(record, before);
        }
        return null;
    }

    /// <summary>
    /// It failed there and passes here: that computer lacks something. When it fails here too, nothing is
    /// learned: something may be missing there all the same.
    /// </summary>
    public void Settle(int code)
    {
        if (_failedOn is null || code != 0) return;
        try { _machines.Learn(_key, _failedOn, "bad"); }
        catch (Exception e) when (Errors.IsOs(e)) { }
    }
}

internal static partial class Turns
{
    public const string Nested = "SHIFTBAR_CHECK"; // set inside a check: one it starts itself runs at once, on its share
    public static readonly (string Cli, string Variable)[] SessionVars =
    [
        ("claude", "CLAUDE_CODE_SESSION_ID"), ("codex", "CODEX_THREAD_ID"), ("agy", "ANTIGRAVITY_ROOT_CONVERSATION_ID"),
        ("agy", "ANTIGRAVITY_CONVERSATION_ID"), ("grok", "GROK_SESSION_ID"),
    ];
    /// <summary>What common tools read for their worker count, so a command that never heard of CHECK_JOBS keeps to its share too.</summary>
    public static readonly string[] JobVars =
    [
        "CHECK_JOBS", "ANY_CHECK_JOBS", "CARGO_BUILD_JOBS", "CMAKE_BUILD_PARALLEL_LEVEL", "GOMAXPROCS", "OMP_NUM_THREADS",
        "OPENBLAS_NUM_THREADS", "MKL_NUM_THREADS", "RAYON_NUM_THREADS", "PYTEST_XDIST_AUTO_NUM_WORKERS", "VITEST_MAX_THREADS",
        "VITEST_MAX_FORKS", "UV_CONCURRENT_BUILDS",
    ];
    public const double MaxWait = 10 * 60; // a check never waits longer than this for room: it then starts with one worker
    private const double Poll = 0.5;
    public const int KeepTimes = 7, KeepCommands = 600;

    /// <summary>The folder the checks keep their state in.</summary>
    public static string Root()
    {
        var over = Sys.Env("SHIFTBAR_CHECKS");
        if (string.IsNullOrEmpty(over)) return Paths.Join(Sys.Home, ".shiftbar", "checks");
        var path = Paths.FromCwd(over);
        Sys.CheckPath(path);
        return path;
    }

    // ---- the computer ----------------------------------------------------------------------

    [DllImport("kernel32.dll")] private static extern int GetActiveProcessorCount(ushort group);

    /// <summary>Set by the tests, whose kept answers name a number of cores.</summary>
    internal static int? Cores;

    /// <summary>os.cpu_count()</summary>
    public static int CpuCount() =>
        Cores is { } set ? set : OperatingSystem.IsWindows() ? GetActiveProcessorCount(0xffff) : Environment.ProcessorCount;

    /// <summary>The cores checks may use between them: some always stay free for the person.</summary>
    public static int Budget(int? cores = null)
    {
        var n = cores is null or 0 ? CpuCount() : cores.Value;
        if (n == 0) n = 2;
        return Math.Max(1, n - Math.Max(1, (int)Math.Ceiling(n / 6.0)));
    }

    /// <summary>
    /// The cores for checks now: two thirds of a computer someone sits at, all of one nobody does. `idle`: seconds since
    /// the last touch; null: unknown, the budget.
    /// </summary>
    public static int Room(int cores, double? idle) =>
        idle is not { } still ? Budget(cores) : still >= Load.Away ? Math.Max(1, cores) : Math.Max(1, (int)Math.Round(cores * 2 / 3.0));

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Size, Load;
        public ulong Total, Free, PageTotal, PageFree, VirtualTotal, VirtualFree, Extended;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>(free, total) bytes; null when unknown.</summary>
    public static (long Free, long Total)? Memory()
    {
        try
        {
            if (Sys.IsWindows)
            {
                if (!OperatingSystem.IsWindows()) return null;
                var status = new MemoryStatus { Size = (uint)Marshal.SizeOf<MemoryStatus>() };
                return GlobalMemoryStatusEx(ref status) ? ((long)status.Free, (long)status.Total) : null;
            }
            if (Sys.IsMac)
            {
                long Sysctl(string name)
                {
                    var done = Sys.World.Processes.Run(new ProcessSpec("sysctl", "-n", name) { TimeoutS = 5 });
                    return PyCompat.TryInt(done.Stdout, out var value) ? value : throw new ValueError("sysctl");
                }

                var total = Sysctl("hw.memsize");
                var level = Sysctl("kern.memorystatus_level");
                return (total * level / 100, total);
            }
            var found = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var line in FsUtil.ReadText("/proc/meminfo").Split('\n'))
                if (line.Split(':', 2) is [var key, var rest]
                    && PyCompat.TryInt(rest.Trim().Split(' ')[0], out var kib))
                    found[key] = kib;
            return found.TryGetValue("MemAvailable", out var free) && found.TryGetValue("MemTotal", out var all)
                ? (free * 1024, all * 1024) : null;
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError or ProcessTimeout) { return null; }
    }

    public static bool MemoryShort((long Free, long Total)? reading) =>
        reading is { } r && r.Free < Math.Max(1.5 * (1L << 30), r.Total * 0.08);

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);

    public static bool Alive(long pid)
    {
        if (pid <= 0 || pid > int.MaxValue) return false;
        if (OperatingSystem.IsWindows())
        {
            var handle = OpenProcess(0x100000, false, (int)pid); // SYNCHRONIZE
            if (handle == IntPtr.Zero) return Marshal.GetLastPInvokeError() == 5; // there, but another user's
            try { return WaitForSingleObject(handle, 0) == 258; }
            finally { CloseHandle(handle); }
        }
        return Native.kill((int)pid, 0) == 0 || Marshal.GetLastPInvokeError() != 3; // ESRCH
    }

    /// <summary>int(value) of a parsed value; null where Python would refuse it.</summary>
    internal static long? ToInt(JsonNode? node) =>
        node.Int() ?? (node.Bool() is { } b ? (b ? 1 : 0)
            : node.Num() is { } n && double.IsFinite(n) ? (long)n
            : node.Str() is { } s && PyCompat.TryInt(s, out var v) ? v : (long?)null);

    /// <summary>record.get("machine", "here") == "here"</summary>
    internal static bool Here(JsonObject record) => !record.ContainsKey("machine") || record["machine"].Str() == "here";

    // ---- the queue -------------------------------------------------------------------------

    /// <summary>str.split() without arguments.</summary>
    private static string[] Words(string text) =>
        text.Split(text.Where(c => char.IsWhiteSpace(c) || c is >= '\x1c' and <= '\x1f').Distinct().DefaultIfEmpty(' ').ToArray(),
            StringSplitOptions.RemoveEmptyEntries);

    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static string HistoryKey(string folder, string command) =>
        Sha256Hex($"{Paths.NormCase(folder)}\n{string.Join(' ', Words(command))}")[..24];

    // ---- the command -----------------------------------------------------------------------

    private const string Text = "SHIFTBAR_COMMAND";
    private const string FromText = Text + "_=$" + Text + "; unset " + Text + "; eval \"$" + Text + "_\"";

    /// <summary>
    /// (what to start, variables it needs; for the system's own shell the start is one command line). Bash
    /// where there is one (Git's on Windows, never WSL's): agents write commands for it. Git's bash gets the
    /// text in a variable: as an argument, its double backslashes would be halved.
    /// </summary>
    public static (List<string>? Start, string? Line, Dictionary<string, string> More) ShellCommand(string command)
    {
        if (!Sys.IsWindows) return ([Sys.World.Processes.Which("bash") ?? "/bin/sh", "-c", command], null, []);
        var candidates = new List<string>();
        foreach (var (variable, tail) in new[]
                 {
                     ("ProgramFiles", "Git/bin/bash.exe"), ("LOCALAPPDATA", "Programs/Git/bin/bash.exe"), ("ProgramFiles(x86)", "Git/bin/bash.exe"),
                 })
            if (Sys.Env(variable) is { Length: > 0 } folder) candidates.Add(Paths.Join(folder, tail));
        if (Sys.World.Processes.Which("git") is { } git)
        {
            var folder = Paths.RealPath(git);
            for (var i = 0; i < 4; i++)
            {
                var parent = Paths.Parent(folder);
                if (parent == folder) break;
                folder = parent;
                candidates.Add(Paths.Join(folder, "bin", "bash.exe"));
            }
        }
        foreach (var bash in candidates)
            if (File.Exists(bash)) return ([bash, "-c", FromText], null, new() { [Text] = command });
        if (command.Trim().Contains('\n'))
            throw new ClaudeSwitchError("this command has several lines and needs Git for Windows' bash, which is not installed");
        return (null, $"{Sys.Env("COMSPEC") ?? "cmd.exe"} /d /s /c \"{command}\"", []);
    }

    private sealed class Job(IntPtr handle) : IDisposable
    {
        private IntPtr _handle = handle;
        public IntPtr Handle => _handle;
        // No finalizer: the job of this process itself must stay open until the process ends.
        public void Dispose()
        {
            if (_handle != IntPtr.Zero) CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint Flags;
        public nuint MinimumSet, MaximumSet;
        public uint ActiveProcesses;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobTimes
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Processes, Active, Terminated;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobMemory
    {
        public ulong Now, Peak;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobRate
    {
        public uint Flags, Rate;
    }

    [DllImport("kernel32.dll")] private static extern bool QueryInformationJobObject(IntPtr job, int kind, out JobTimes into, int length, IntPtr back);
    [DllImport("kernel32.dll")] private static extern bool QueryInformationJobObject(IntPtr job, int kind, out JobMemory into, int length, IntPtr back);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobRate rate, int length);

    /// <summary>Windows: the processor seconds and the MB of this check and all it started, also of what has ended.</summary>
    internal static (double Cpu, double Mb)? JobUse()
    {
        if (TurnsHooks.Now.Bound is not Job job || !QueryInformationJobObject(job.Handle, 1, out JobTimes times, Marshal.SizeOf<JobTimes>(), 0)) return null;
        return ((times.User + times.Kernel) / 1e7, QueryInformationJobObject(job.Handle, 28, out JobMemory memory, Marshal.SizeOf<JobMemory>(), 0) ? Math.Min(memory.Now, Touched(job.Handle) ?? memory.Now) / 1048576.0 : 0);
    }

    /// <summary>
    /// The memory the job's processes really have, in bytes. What Windows counts for a job is what they reserved: a Java program that
    /// asks for 8 GB and uses one would never find room. Null: unknown.
    /// </summary>
    private static ulong? Touched(IntPtr job)
    {
        var ids = new long[1025]; // two counts of 4 bytes, then the ids
        if (!QueryInformationJobObject(job, 3, ids, ids.Length * 8, 0)) return null;
        var sum = 0UL;
        foreach (var id in ids.AsSpan(1, (int)Math.Min(1024, ids[0] >> 32)))
        {
            var process = OpenProcess(0x1000, false, (int)id);
            if (process == IntPtr.Zero) continue; // it has ended
            try
            {
                if (K32GetProcessMemoryInfo(process, out var memory, Marshal.SizeOf<ProcessMemory>())) sum += memory.Working;
            }
            finally { CloseHandle(process); }
        }
        return sum;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemory
    {
        public uint Size, Faults;
        public nuint PeakWorking, Working, PeakPaged, Paged, PeakNonPaged, NonPaged, PageFile, PeakPageFile;
    }

    [DllImport("kernel32.dll")] private static extern bool K32GetProcessMemoryInfo(IntPtr process, out ProcessMemory into, int length);
    [DllImport("kernel32.dll")] private static extern bool QueryInformationJobObject(IntPtr job, int kind, [Out] long[] into, int length, IntPtr back);

    internal static double JobPeak() =>
        TurnsHooks.Now.Bound is Job job && QueryInformationJobObject(job.Handle, 28, out JobMemory memory, Marshal.SizeOf<JobMemory>(), 0) ? memory.Peak / 1048576.0 : 0;

    /// <summary>Windows: this check gets no more than this share of the processor; null: as much as it finds.</summary>
    internal static bool CapJob(double? share)
    {
        var rate = share is { } s ? new JobRate { Flags = 5, Rate = (uint)Math.Clamp(s * 10000, 1, 10000) } : default; // enabled, a hard cap
        return TurnsHooks.Now.Bound is Job job && SetInformationJobObject(job.Handle, 15, ref rate, Marshal.SizeOf<JobRate>());
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int kind, ref ExtendedLimits limits, int length);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetPriorityClass(IntPtr process, uint priority);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("libc", SetLastError = true)] private static extern int nice(int increment);

    /// <summary>Windows: the process and all it starts end when the handle given back is disposed.</summary>
    public static IDisposable? JobOf(Process process) => JobOfHandle(process.Handle);

    internal static IDisposable? JobOfHandle(IntPtr process)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (job == IntPtr.Zero) return null;
        var limits = new ExtendedLimits();
        limits.Basic.Flags = 0x2000; // kill on close
        if (SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()) && AssignProcessToJobObject(job, process))
            return new Job(job);
        CloseHandle(job);
        return null;
    }

    /// <summary>Everything this check starts runs at low priority and ends with it, however it ends.</summary>
    public static void BindToMe()
    {
        var hooks = TurnsHooks.Now;
        if (hooks.Bound is not null || hooks.Inside) return;
        hooks.Bound = true;
        if (!OperatingSystem.IsWindows())
        {
            nice(5);
            return;
        }
        var me = GetCurrentProcess();
        SetPriorityClass(me, 0x4000); // below normal
        hooks.Bound = JobOfHandle(me) ?? (object)true; // never closed but by this process ending
    }

    private static (string? Cli, string? Session) Identity(IReadOnlyDictionary<string, string> env)
    {
        foreach (var (cli, name) in SessionVars)
            if (env.TryGetValue(name, out var value) && value.Length > 0) return (cli, value);
        return (null, null);
    }

    private static Dictionary<string, string> Copy(IEnumerable<KeyValuePair<string, string>> env)
    {
        var copy = new Dictionary<string, string>(Sys.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (k, v) in env) copy[k] = v;
        return copy;
    }

    private static Dictionary<string, string> ChildEnvironment(int jobs, string checkId)
    {
        var env = Copy(Sys.World.Env);
        env[Nested] = checkId;
        if (env.GetValueOrDefault("MSYS2_ARG_CONV_EXCL") == "*") env.Remove("MSYS2_ARG_CONV_EXCL"); // set for our own command line, see Instructions
        foreach (var name in JobVars)
        {
            long asked = jobs; // a smaller number someone set stays
            if (env.TryGetValue(name, out var said) && !PyCompat.TryInt(said, out asked)) asked = jobs;
            env[name] = (name is "CHECK_JOBS" or "ANY_CHECK_JOBS" ? jobs : Math.Min(jobs, Math.Max(1, asked)))
                .ToString(CultureInfo.InvariantCulture);
        }
        return env;
    }

    // ---- running it ------------------------------------------------------------------------

    private static Child Begin(List<string>? start, string? line, string cwd, Dictionary<string, string> env)
    {
        var inside = TurnsHooks.Now.Inside;
        if (!OperatingSystem.IsWindows() && Sys.World.Processes is RealProcesses)
            return Spawn.Posix(start ?? ["/bin/sh", "-c", line!], env, cwd, pipeOut: inside, pipeErr: inside);
        ProcessStartInfo info;
        if (start is not null)
        {
            info = new ProcessStartInfo(start[0]);
            foreach (var argument in start.Skip(1)) info.ArgumentList.Add(argument);
        }
        else
        {
            // the line is "<program> /d /s /c "..."": the program and the rest, as CreateProcess would read it
            var shell = Sys.Env("COMSPEC") ?? "cmd.exe";
            info = new ProcessStartInfo(shell, line![(shell.Length + 1)..]);
        }
        info.UseShellExecute = false;
        info.WorkingDirectory = cwd;
        info.Environment.Clear();
        foreach (var (k, v) in env) info.Environment[k] = v;
        info.RedirectStandardOutput = info.RedirectStandardError = inside;
        return Child.Of(Sys.World.Processes.Start(info));
    }

    private static Task Relay(Stream? from, TextWriter to)
    {
        if (from is null) return Task.CompletedTask;
        var world = Sys.World;
        return Task.Run(() =>
        {
            var decoder = Encoding.UTF8.GetDecoder();
            var bytes = new byte[8192];
            var chars = new char[8200];
            int n;
            while ((n = from.Read(bytes, 0, bytes.Length)) > 0)
            {
                var count = decoder.GetChars(bytes, 0, n, chars, 0);
                lock (world) to.Write(new string(chars, 0, count));
            }
        });
    }

    /// <summary>Ends the command's process group when this process goes without a word (kill -9, a closed terminal). It waits on a
    /// pipe that only this process holds; told "done", it leaves at once.</summary>
    private static Child? Guard(int group, string cwd)
    {
        if (OperatingSystem.IsWindows() || Sys.World.Processes is not RealProcesses) return null; // the job object does it
        try
        {
            return Spawn.Posix(
                ["/bin/sh", "-c", $"read -r said; [ \"$said\" = done ] && exit 0; kill -TERM -{group} 2>/dev/null; sleep 5; kill -KILL -{group} 2>/dev/null"],
                Copy(Sys.World.Env), cwd, pipeIn: true, quiet: true);
        }
        catch (Exception e) when (Errors.IsOs(e)) { return null; }
    }

    /// <summary>Ends the command and what it started: asked first, then, five seconds on, made to.</summary>
    private static void End(Child child)
    {
        if (OperatingSystem.IsWindows())
        {
            // The whole tree, now: what a job object would do at our own end, a check inside a check never gets.
            try { Sys.World.Processes.Run(new ProcessSpec("taskkill", "/T", "/F", "/PID", child.Id.ToString(CultureInfo.InvariantCulture))); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            if (!child.HasExited) child.Kill();
            return;
        }
        Spawn.SignalGroup(child.Id, Spawn.SigTerm);
        var until = Stopwatch.StartNew();
        while (until.Elapsed.TotalSeconds < 5)
        {
            if (!Spawn.GroupLives(child.Id)) return; // nobody is left
            Thread.Sleep(100);
        }
        Spawn.SignalGroup(child.Id, Spawn.SigKill);
    }

    private static int RunCommand(string command, string cwd, IDictionary<string, string> env, double timeout)
    {
        if (TurnsHooks.Now.Spawn is { } instead) return instead(command, cwd, env, timeout);
        var (start, line, more) = ShellCommand(command);
        var merged = Copy(env);
        foreach (var (k, v) in more) merged[k] = v;
        Sys.Out.Flush();
        using var child = Begin(start, line, cwd, merged);
        using var guard = Guard(child.Id, cwd);
        var relays = new[] { Relay(child.Stdout, Sys.Out), Relay(child.Stderr, Sys.Err) };
        var told = 0;
        var signals = new List<PosixSignalRegistration>();
        if (!OperatingSystem.IsWindows())
            foreach (var (signal, number) in new[] { (PosixSignal.SIGTERM, 15), (PosixSignal.SIGHUP, 1) })
                signals.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    Interlocked.Exchange(ref told, number);
                }));
        try
        {
            var taken = Stopwatch.StartNew();
            while (!child.Exited.Wait(50))
            {
                if (Sys.World.Interrupt.IsCancellationRequested)
                {
                    End(child);
                    return 130;
                }
                if (told != 0)
                {
                    End(child);
                    return 128 + told;
                }
                if (timeout > 0 && taken.Elapsed.TotalSeconds > timeout)
                {
                    End(child);
                    Sys.PrintErr($"shiftbar: stopped after {PyCompat.Round(timeout / 60).ToString("F0", CultureInfo.InvariantCulture)} minutes (--timeout)");
                    return 124;
                }
            }
            if (Sys.World.Interrupt.IsCancellationRequested) return 130; // Ctrl+C reached the command first
            var code = child.Exited.Result;
            return code < 0 && !OperatingSystem.IsWindows() ? 128 - code : code; // ended by a signal: as a shell says it
        }
        finally
        {
            foreach (var each in signals) each.Dispose();
            Task.WaitAll(relays, TimeSpan.FromSeconds(5));
            if (guard?.Stdin is { } pipe)
            {
                try
                {
                    pipe.Write("done\n"u8);
                    pipe.Flush();
                    pipe.Dispose();
                }
                catch (IOException) { }
                guard.Exited.Wait();
            }
        }
    }

    private static Elsewhere? Away(Queue queue, History history, string command, string cwd, Known? known)
    {
        var machines = new Machines(queue.Base);
        if (machines.All().Count == 0 || !Machines.Portable(command) || Sys.World.Processes.Which("git") is null) return null;
        try
        {
            var found = new Elsewhere(queue, history, machines, new Project(cwd, queue.Base), command, known);
            return found.Left.Count > 0 ? found : null;
        }
        catch (Exception e) when (e is Stays or ValueError || Errors.IsOs(e)) { return null; }
    }

    // What looks like a password or token. The same patterns as turns.py.
    private const string Named = @"(?:[\w-]*(?:password|passwd|passphrase)[\w-]*|[\w-]*(?:access|auth|api|secret|private|refresh|client|bearer)[_-]?(?:key|token|secret)"
        + @"|(?:[\w-]*[_-])?(?:pass|pwd|auth|secret|token|credentials?|key)(?:[_-][\w-]+)?)";
    private const string Value = @"(""[^""]*""|'[^']*'|[^\s'""]+)";
    private const string Assigns = @"((?:^|[\s;&|(""'])-{0,2}(" + Named + @")=)" + Value;
    private const string Option = @"((?:^|\s)--?(" + Named + @")\s+)(?!-)" + Value;

    [GeneratedRegex(Assigns, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex AssignsPattern();
    [GeneratedRegex(Option, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex OptionPattern();
    [GeneratedRegex(@"(\b[a-z][a-z0-9+.-]*://[^\s/:@]+:)[^\s/@]+(@)", RegexOptions.CultureInvariant)] private static partial Regex AddressPattern();
    [GeneratedRegex(@"^(?:[\d.]*|true|false|yes|no|on|off|none|null)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Plain();
    [GeneratedRegex(@"^\$\{?\w+\}?\z", RegexOptions.CultureInvariant)] private static partial Regex Variable();
    [GeneratedRegex(@"(?:^|[_-])key\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex EndsInKey();
    [GeneratedRegex(@"(?:access|auth|api|secret|private|encrypt\w*|sign\w*)[_-]?key\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex SecretKey();

    /// <summary>The command as it may be written down: what looks like a password or token is blotted out.</summary>
    public static string Masked(string command)
    {
        static string Blot(Match m)
        {
            var value = m.Groups[3].Value.Trim('"', '\'');
            var name = m.Groups[2].Value;
            if (Plain().IsMatch(value) || Variable().IsMatch(value)) return m.Value;
            // Many a `key` is no secret (`--sort-key name`): that one has to look like one.
            var dull = EndsInKey().IsMatch(name) && !SecretKey().IsMatch(name);
            var looks = value.Length >= 12 && value.Any(char.IsDigit) && value.Any(char.IsAsciiLetter);
            return dull && !looks ? m.Value : m.Groups[1].Value + "***";
        }

        var said = OptionPattern().Replace(AssignsPattern().Replace(command, Blot), Blot);
        return AddressPattern().Replace(said, "${1}***${2}");
    }

    /// <summary>text[:count], counting characters as Python does.</summary>
    internal static string Cut(string text, int count)
    {
        var at = 0;
        for (var n = 0; n < count && at < text.Length; n++)
            at += char.IsSurrogatePair(text, at) ? 2 : 1;
        return text[..at];
    }

    /// <summary>type(error).__name__ for a folder that cannot be made or written.</summary>
    private static string OsName(Exception error, string path)
    {
        for (var at = path; at.Length > 0 && at != Paths.Parent(at); at = Paths.Parent(at))
            if (File.Exists(at)) return Sys.IsWindows ? "FileExistsError" : "NotADirectoryError";
        return Errors.PyName(error);
    }

    public static int Run(string command, string? why = null, int? workers = null, double timeout = 3600, string? cwd = null,
        Queue? queue = null, double maxWait = MaxWait, bool here = false)
    {
        cwd ??= Sys.Cwd;
        if (!string.IsNullOrEmpty(Sys.Env(Nested))) return RunCommand(command, cwd, Copy(Sys.World.Env), timeout);
        queue ??= new Queue();
        var history = new History(queue.Base);
        var key = HistoryKey(cwd, command);
        var known = history.Known(key);
        Load.Busy(); // begins to count
        var (cli, session) = Identity(Sys.World.Env);
        var now = Sys.Time();
        var label = !string.IsNullOrEmpty(why) ? why
            : Sys.Env("CHECK_WHY") is { Length: > 0 } check ? check : Sys.Env("ANY_CHECK_WHY");
        var nanoseconds = (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100;
        var record = new JsonObject
        {
            ["id"] = $"{nanoseconds.ToString(CultureInfo.InvariantCulture)}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}",
            ["pid"] = System.Environment.ProcessId,
            ["machine"] = "here",
            ["queued"] = now,
            ["start"] = now,
            ["waiting"] = true,
            ["label"] = label,
            ["command"] = Cut(Masked(command), 2000),
            ["folder"] = cwd,
            ["cli"] = cli,
            ["session"] = session,
            ["estimate"] = known?.Seconds,
            ["workers"] = 0,
        };
        if (known?.Work is { } work) record["work"] = PyCompat.Round(work, 1);
        if (Queue.Single(known)) record["one"] = true;
        var told = false;
        var shown = false;
        try
        {
            queue.Hold(record);
        }
        catch (Exception error) when (Errors.IsOs(error)) // a sandboxed agent may write only in its own project
        {
            Sys.PrintErr($"shiftbar: running without a turn ({OsName(error, queue.Live)}: the queue folder cannot be written)");
            BindToMe();
            var share = Math.Max(1, Math.Min(workers is null or 0 ? queue.Budget : workers.Value, queue.Budget / 4));
            return RunCommand(command, cwd, ChildEnvironment(share, record["id"].Str()!), timeout);
        }
        var away = here || !string.IsNullOrEmpty(Sys.Env("SHIFTBAR_HERE")) ? null : Away(queue, history, command, cwd, known);
        if (away is not null) record["unplaced"] = true; // while it waits: another computer may still take it
        try
        {
            int jobs;
            while (true)
            {
                if (away is not null && away.Attempt(record, workers, timeout) is { } there) return there;
                if (away is not null && away.Left.Count == 0) record.Remove("unplaced");
                try
                {
                    using (queue.Lock.Enter())
                    {
                        (jobs, var holds) = queue.Here(record, workers, known: known);
                        if (jobs == 0 && Sys.Time() - now > maxWait && !queue.Critical(record)) jobs = holds = 1;
                        if (jobs != 0)
                        {
                            if (holds != jobs) record["holds"] = holds;
                            if (known?.Needs(jobs) is { } mb) record["mb"] = PyCompat.Round(mb);
                            if (known is not null) record["estimate"] = known.Lasts(jobs);
                            record["waiting"] = false;
                            record["workers"] = jobs;
                            record["start"] = Sys.Time();
                        }
                        if (jobs != 0 || !shown || away is not null)
                        {
                            queue.Write(record);
                            shown = true;
                        }
                    }
                }
                catch (Exception e) when (e is LockError || Errors.IsOs(e))
                {
                    jobs = Sys.Time() - now > maxWait ? 1 : 0; // a stuck queue must not keep a check from ever running
                }
                if (jobs != 0) break;
                if (!told)
                {
                    told = true;
                    Sys.PrintErr("shiftbar: waiting for a turn; other checks are using this computer");
                }
                Sys.Sleep(Poll);
            }
            BindToMe();
            var began = record["start"].Num() ?? 0; // the meter writes to the record from here on
            using var meter = new Meter(queue, record);
            var code = RunCommand(command, cwd, ChildEnvironment(jobs, record["id"].Str()!), timeout);
            var took = Sys.Time() - began;
            var use = meter.Stop();
            away?.Settle(code);
            if (code == 0)
            {
                try
                {
                    using (queue.Lock.Enter()) history.Record(key, took, use is null ? 0 : jobs, use);
                }
                catch (Exception e) when (e is LockError || Errors.IsOs(e)) { } // only the estimate: the command's own result stands
            }
            return code;
        }
        finally
        {
            queue.Drop(record);
        }
    }

    // ---- telling the agents ----------------------------------------------------------------

    public const string BeginMark = "<!-- shiftbar: turns, begin (Shiftbar writes this part; turn it off in its settings) -->";
    public const string EndMark = "<!-- shiftbar: turns, end -->";

    /// <summary>Each installed CLI's own file of standing instructions.</summary>
    public static List<(string Cli, string File)> InstructionFiles(string? home = null)
    {
        home ??= Sys.Home;
        var places = new[] { ("claude", ".claude", "CLAUDE.md"), ("codex", ".codex", "AGENTS.md"), ("agy", ".gemini", "GEMINI.md"), ("grok", ".grok", "AGENTS.md") };
        return [.. places.Where(p => Directory.Exists(Paths.Join(home, p.Item2))).Select(p => (p.Item1, Paths.Join(home, p.Item2, p.Item3)))];
    }

    public static string Instructions(string program)
    {
        var bash = program.Replace("'", "'\\''");
        var shell = program.Replace("'", "''");
        var prefix = Sys.IsWindows ? "MSYS2_ARG_CONV_EXCL='*' " : "";
        return $"""
            {BeginMark}
            ## Heavy commands take turns

            Several agents share this computer. Run tests, builds, type checks, benchmarks and anything else that keeps the processor
            busy through Shiftbar, as one quoted command:

            - Bash: `CHECK_WHY='Unit tests for the import' {prefix}'{bash}' check 'npm test'`
            - PowerShell: `$env:CHECK_WHY='Unit tests for the import'; & '{shell}' check 'npm test'`

            It runs in bash in the current folder and gives back the command's output and exit code. `CHECK_WHY` is what the person sees
            while it runs: a few plain words. Inside the command, use `$CHECK_JOBS` as the number of workers. It may first wait its turn,
            so allow it a long timeout or run it in the background, and never start the same check twice. Quick commands (git, listing,
            searching, reading) do not need it. Put variables the command needs inside the quotes. When the person added other computers,
            a test may run on one of them; `check --here` keeps it on this one, for a command that needs something only this one has. If that program is not there, run the command directly.
            {EndMark}
            """.Replace("\r\n", "\n");
    }

    /// <summary>How an agent's instructions name this program.</summary>
    public static string ProgramPath()
    {
        var own = System.Environment.ProcessPath;
        var path = own is not null && Path.GetFileNameWithoutExtension(own) == "cswap" ? own
            : Sys.World.Processes.Which("cswap") ?? Sys.World.Argv0;
        return Paths.RealPath(path).Replace('\\', '/');
    }

    // The bytes of a file as one character each, so the person's own are never re-encoded.
    private static Regex Part()
    {
        var begin = Regex.Escape(Latin(BeginMark));
        var end = Regex.Escape(Latin(EndMark));
        return new Regex($"(?:\r?\n){{0,2}}{begin}(?:(?!{begin}|{end}).)*{end}(?:\r?\n)?", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    }

    private static string Latin(string text) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(text));

    /// <summary>The text with our part taken out. The lines above and below it never become one.</summary>
    private static string Without(string raw)
    {
        var rest = "";
        var at = 0;
        foreach (Match m in Part().Matches(raw))
        {
            rest = Joined(rest, raw[at..m.Index], m.Value);
            at = m.Index + m.Length;
        }
        return Joined(rest, raw[at..], raw);
    }

    private static string Joined(string above, string below, string was)
    {
        var together = above.Length > 0 && below.Length > 0 && !above.EndsWith('\n') && below[0] is not ('\n' or '\r');
        return above + (together ? (was.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n") : "") + below;
    }

    /// <summary>
    /// The text with our part added at the end (or, with null, taken out) and every other byte as it was.
    /// Null: one of our two marks stands alone, so what is ours and what is the person's cannot be told apart,
    /// and the file is not to be touched.
    /// </summary>
    private static string? Edit(string raw, string? part)
    {
        var rest = Without(raw);
        if (rest.Contains(Latin(BeginMark), StringComparison.Ordinal) || rest.Contains(Latin(EndMark), StringComparison.Ordinal)) return null;
        if (part is null) return rest;
        var line = rest.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var between = rest.Trim('\u00ef', '\u00bb', '\u00bf', ' ', '\t', '\r', '\n').Length > 0 ? line + line : "";
        return rest + between + Latin(part).Replace("\n", line) + line;
    }

    /// <summary>In place of the file a link points to, keeping who may read it.</summary>
    private static void Replace(string file, byte[] content)
    {
        var target = Paths.RealPath(file);
        Sys.CheckPath(target);
        UnixFileMode? mode = null;
        if (!OperatingSystem.IsWindows())
            mode = File.Exists(target) ? File.GetUnixFileMode(target) & (UnixFileMode)511
                : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        var draft = $"{target}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}.tmp";
        try
        {
            File.WriteAllBytes(draft, content);
            if (!OperatingSystem.IsWindows() && mode is { } m) File.SetUnixFileMode(draft, m);
            FsUtil.ReplaceWithRetry(draft, target);
        }
        finally
        {
            try { File.Delete(draft); }
            catch (Exception e) when (Errors.IsOs(e)) { }
        }
    }

    /// <summary>
    /// Adds our part to each CLI's instructions, or takes it out again leaving the rest as it was. (files
    /// changed, files that could not be, with why).
    /// </summary>
    public static (List<string> Changed, List<string> Left) SetUp(bool on, string? home = null, string? program = null)
    {
        var changed = new List<string>();
        var left = new List<string>();
        foreach (var (_, file) in InstructionFiles(home))
        {
            var denied = "Permission denied";
            try
            {
                var bytes = Paths.Exists(file) ? FsUtil.ReadBytes(file) : [];
                FsUtil.DecodeText(bytes); // only plain text is edited
                var raw = Encoding.Latin1.GetString(bytes);
                var next = Edit(raw, on ? Instructions(program ?? ProgramPath()) : null);
                if (next is null) left.Add($"{file}: one of Shiftbar's two marker lines is missing; delete its part by hand");
                else if (next != raw)
                {
                    denied = "Access is denied";
                    var link = new FileInfo(file).LinkTarget is not null;
                    if (next.Length > 0 || link)
                    {
                        FsUtil.MakeDirs(Paths.Parent(file));
                        Replace(file, Encoding.Latin1.GetBytes(next));
                    }
                    else FsUtil.Unlink(file); // it held nothing but our part
                    changed.Add(file);
                }
            }
            catch (DecodeError) { left.Add($"{file}: it is not plain text"); }
            catch (Exception error) when (Errors.IsOs(error))
            {
                var why = Directory.Exists(file) ? (Sys.IsWindows ? "Permission denied" : "Is a directory")
                    : error is UnauthorizedAccessException ? (Sys.IsWindows ? denied : "Permission denied") : error.Message;
                left.Add($"{file}: {why}");
            }
        }
        return (changed, left);
    }

    public static bool IsSetUp(string? home = null)
    {
        foreach (var (_, file) in InstructionFiles(home))
        {
            try
            {
                if (Encoding.UTF8.GetString(FsUtil.ReadBytes(file)).Contains(BeginMark, StringComparison.Ordinal)) return true;
            }
            catch (Exception e) when (Errors.IsOs(e)) { }
        }
        return false;
    }

    // ---- command line ----------------------------------------------------------------------

    public static int Main(IReadOnlyList<string> argv)
    {
        var parser = new ArgParser("cswap check", description: "Run a heavy command in turn with the other agents on this computer. "
            + "Its output and exit code pass through; it finds its worker count in CHECK_JOBS.");
        parser.AddOption("--why", help: "what it is for, in a few words (default: $CHECK_WHY)");
        parser.AddOption("--workers", type: ArgType.Int, metavar: "N", help: "at most this many workers");
        parser.AddOption("--timeout", type: ArgType.Float, fallback: 60.0, metavar: "MINUTES", help: "stop it after this long (default 60; 0: never)");
        parser.AddFlag("--here", help: "never on another computer (also: SHIFTBAR_HERE=1)");
        parser.AddFlag("--status", help: "list the checks running and waiting (--json)");
        parser.AddFlag("--json", help: ArgParser.Suppress);
        parser.AddOption("--setup", choices: ["on", "off", "status"], help: "tell the installed CLIs to run heavy commands this way, or stop telling them");
        parser.AddPositional("command", nargs: "...", help: "the command, quoted as one");
        var args = parser.Parse(argv);
        var setup = args.Str("setup");
        if (setup == "status")
        {
            Sys.Print(IsSetUp() ? "on" : "off");
            return 0;
        }
        if (!string.IsNullOrEmpty(setup))
        {
            var (changed, left) = SetUp(setup == "on");
            foreach (var file in changed) Sys.Print(file);
            foreach (var why in left) Sys.PrintErr($"shiftbar: left alone: {why}");
            return 0;
        }
        if (args.Bool("status"))
        {
            var queue = new Queue();
            var records = queue.Records();
            if (args.Bool("json"))
            {
                Sys.Print(PyJson.Dumps(new JsonObject { ["budget"] = queue.Budget, ["runs"] = PyJson.Arr(records) }, ensureAscii: false));
                return 0;
            }
            if (records.Count == 0) Sys.Print("No check is running.");
            foreach (var r in records)
            {
                var workers = r["workers"];
                var state = r["waiting"].Truthy() ? "waiting"
                    : $"{Shown(workers)} worker{(workers.Num() != 1 ? "s" : "")}, {(long)(Sys.Time() - (r["start"].Num() ?? 0))}s";
                Sys.Print($"{Shown(r["label"].Truthy() ? r["label"] : r["command"])}  ({state})");
            }
            return 0;
        }
        var words = args.List("command");
        if (words.Count > 0 && words[0] == "--") words = words[1..];
        if (words.Count == 0) parser.Error("no command given");
        var minutes = args.Float("timeout") ?? 60;
        return Run(words.Count == 1 ? words[0] : string.Join(' ', words.Select(PyCompat.ShlexQuote)), why: args.Str("why"),
            workers: args.Int("workers") is { } n ? (int)Math.Clamp(n, int.MinValue, int.MaxValue) : null,
            timeout: minutes > 0 ? minutes * 60 : 0, here: args.Bool("here"));
    }

    /// <summary>str(value) of a parsed value.</summary>
    private static string Shown(JsonNode? node) => node.Str() ?? (node is null ? "None" : PyCompat.Repr(node));
}
