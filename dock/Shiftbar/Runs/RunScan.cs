using System.Text.Json;

namespace Shiftbar.Runs;

/// A command an agent is running (or has waiting in a queue).
public sealed record Run(string Id, string Cli, string Session, string Label, string? Command, string? Folder, string Machine, DateTime StartedUtc,
    double? Estimate = null, int Workers = 0, string? Phase = null, bool Waiting = false, string? Task = null)
{
    /// The machine of a run whose computer is not chosen yet.
    public const string Unplaced = "any";

    /// Between this computer and the one it runs on: its project is on the way there or being set up, or its results come back.
    public bool Going => Phase is "Sending" or "Setting up" or "Getting ready";
    public bool Returning => Phase is "Bringing results back";
    /// How many processor cores it keeps busy, measured; where no one told how many workers it has.
    public int Cores { get; init; }
    /// Whether that was measured at all: none may also mean that nobody looked yet.
    public bool Measured { get; init; }
    /// Well past its usual time: a quarter over, and at least half a minute.
    public bool Overdue(DateTime nowUtc) => !Waiting && Estimate is { } e && (nowUtc - StartedUtc).TotalSeconds - e > Math.Max(30, e * 0.25);
}

/// A window with what it has running; `Window.Pid` 0: a chat with a run but no window of its own here.
public sealed record WindowRuns(AgentWindow Window, IReadOnlyList<Run> Runs, LiveSession? Claude = null);

/// All the Runs panel shows, at one moment.
public sealed record RunsView(IReadOnlyList<Machine> Machines, IReadOnlyList<WindowRuns> Windows, Finished? Last)
{
    public static readonly RunsView Empty = new([], [], null);
    static readonly Dictionary<string, bool> None = [];
    /// Whether a run that is no longer listed ended well, by its id; one nobody saw end is not here.
    public IReadOnlyDictionary<string, bool> Ended { get; init; } = None;
    /// A computer that does not answer says nothing true about its runs any more.
    public bool Known(Run r) => Machines.FirstOrDefault(m => m.Id == r.Machine)?.Up != false;
    public int Active => Windows.Sum(w => w.Runs.Count(r => !r.Waiting && Known(r)));
    public int Unknown => Windows.Sum(w => w.Runs.Count(r => !Known(r)));
    public int Queued => Windows.Sum(w => w.Runs.Count(r => r.Waiting && Known(r)));
}

/// Finds what every agent is running, from the processes under it: no hook, no wrapper, nothing to set up. A command carries
/// its chat's id in its environment, which ties it to the right window. Not thread-safe: one scan at a time.
public sealed class RunScan(string home, IProcs procs, RunHistory history)
{
    /// Commands shorter than this never show: a card that flashes by tells nobody anything.
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "bash", "sh", "zsh", "dash", "fish", "pwsh", "powershell", "cmd", "nu" };
    internal static bool IsShell(string name) => Shells.Contains(Path.GetFileNameWithoutExtension(name));
    static readonly HashSet<string> Vars = new(Agents.SessionVars, StringComparer.OrdinalIgnoreCase) { "CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT", "CHECK_WHY", "ANY_CHECK_WHY" };

    sealed class Tracked
    {
        public required string Id, Cli, Command, Key;
        public required string Session;
        /// The CLI's processes above it, nearest first: one of them is its window's.
        public required int[] Under;
        public required DateTime Started;
        public string? Why, Label, Folder, Task, Window;
        public IExit? Exit;
        public bool Fed; // a queue reports it: its waiting and set-up time is no measure of the command
        public DateTime Labelled;
        public int Looks;
        public readonly Dictionary<int, TimeSpan> Used = [];
        public DateTime Measured;
        public double Cores;
        public bool Looked;
    }

    readonly Dictionary<int, Tracked> _tracked = [];
    readonly HashSet<(int, DateTime)> _ignored = [];
    readonly Agents _agents = new(home, procs);
    /// How long the parts of the last scan took, for the peek test.
    internal string Took = "";
    Finished? _last;
    /// How the runs of the last minute ended, by the run's id.
    readonly Dictionary<string, (bool Ok, DateTime At)> _ended = [];

    /// Which reported run goes by its shell's id: of two under one shell only the first, for as long as it is told of.
    readonly Dictionary<string, string> _named = [];
    HashSet<string> _toldBefore = [];

    public RunsView Scan(IReadOnlyList<LiveSession> claude, IReadOnlyList<Feed> feeds, Machine here, DateTime nowUtc)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var all = procs.List();
        var t0 = sw.ElapsedMilliseconds;
        Follow(all, nowUtc);
        Measure(all, nowUtc);
        var t1 = sw.ElapsedMilliseconds;
        foreach (var t in _tracked.Values.Where(t => t.Session.Length == 0 && t.Cli == ProviderSwitch.Claude))
            t.Session = claude.FirstOrDefault(c => t.Under.Contains(c.Pid))?.SessionId ?? "";
        var shown = _tracked.Where(t => nowUtc - t.Value.Started >= Settle).ToDictionary(t => t.Key, t => t.Value);

        // A queue's own report of a run replaces what the process list says of it: machine, workers, time, phase.
        var runs = new List<Run>();
        var told = new HashSet<int>();
        var windowOf = new Dictionary<string, string>();
        // One process is one run, whoever tells of it; without one, a feed's own number is good for that feed alone.
        var fed = feeds.SelectMany((f, i) => f.Runs.Select(r => (Run: r, Key: r.Pid > 0 ? $"pid {r.Pid}" : $"{i} {r.Id}"))).DistinctBy(x => x.Key).ToList();
        foreach (var gone in _named.Where(n => fed.All(x => x.Key != n.Value)).Select(n => n.Key).ToList()) _named.Remove(gone);
        foreach (var (f, key) in fed)
        {
            var under = ShellOf(f, all, told);
            var t = under > 0 ? _tracked[under] : null;
            if (t != null) { told.Add(under); t.Fed = true; }
            var cli = t?.Cli ?? Cli(f.Cli);
            var session = t?.Session is { Length: > 0 } s ? s : f.Session is { } id && cli is { } c ? _agents.SessionOf(c, Env(c, id)) ?? id : "";
            // A run keeps its shell's id whatever its queue calls it on the way: waiting, placed, running, wrapping up.
            if (t != null && !_toldBefore.Contains(key)) _named.TryAdd(t.Id, key); // one already known by its own stays who it is
            var name = t != null && _named.GetValueOrDefault(t.Id) == key ? t.Id : feeds.Count > 1 ? key : f.Id;
            if (f.Window != null) windowOf[name] = f.Window;
            runs.Add(new(name, cli ?? "", session, f.Label ?? t?.Why ?? t?.Label ?? (f.Command is { } cmd ? Labels.Short(cmd) : "Unnamed run"), f.Command ?? t?.Command,
                f.Folder ?? t?.Folder, f.Machine, f.StartedUtc, f.Estimate, f.Workers, f.Phase, f.Waiting, t?.Task) { Cores = t != null && f.Workers == 0 && f.Machine == LocalMachine.Id ? Cores(t) : 0, Measured = t is { Looked: true } && f.Machine == LocalMachine.Id });
        }
        _toldBefore = [.. fed.Select(x => x.Key)];
        foreach (var (pid, t) in shown)
            if (!told.Contains(pid))
                runs.Add(new(t.Id, t.Cli, t.Session, t.Why ?? t.Label ?? Labels.Short(t.Command), t.Command, t.Folder, LocalMachine.Id, t.Started, history.Estimate(t.Key), 0, null, false, t.Task) { Cores = Cores(t), Measured = t.Looked });

        var running = runs.Select(r => r.Session).Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var windows = _agents.Windows(all, claude, running);
        // A command that does not say which chat it is of belongs to the window it runs under.
        foreach (var t in _tracked.Values.Where(t => t.Session.Length == 0))
            if (windows.FirstOrDefault(w => w.Cli == t.Cli && w.Session.Length > 0 && t.Under.Contains(w.Pid)) is { } its)
            {
                t.Session = its.Session;
                runs = [.. runs.Select(r => r.Id == t.Id ? r with { Session = its.Session } : r)];
            }
        var unnamed = _tracked.Values.Where(t => t.Session.Length == 0).ToDictionary(t => t.Id, t => t.Under);
        Took = $"list {t0}, commands {t1 - t0}, windows {sw.ElapsedMilliseconds - t1}";
        var groups = new List<WindowRuns>();
        var left = runs.OrderBy(r => r.Waiting).ThenBy(r => r.StartedUtc).ToList();
        foreach (var w in windows)
        {
            var mine = w.Session.Length == 0 ? left.Where(r => r.Cli == w.Cli && unnamed.TryGetValue(r.Id, out var pids) && pids.Contains(w.Pid)).ToList() : left.Where(r => r.Cli == w.Cli && string.Equals(r.Session, w.Session, StringComparison.OrdinalIgnoreCase)).ToList();
            left.RemoveAll(mine.Contains);
            foreach (var t in _tracked.Values.Where(t => t.Cli == w.Cli && string.Equals(t.Session, w.Session, StringComparison.OrdinalIgnoreCase))) t.Window = w.Name;
            groups.Add(new(mine.Count > 0 ? w with { Status = AgentWindow.Busy } : w, mine, w.Cli == ProviderSwitch.Claude ? claude.FirstOrDefault(c => c.Pid == w.Pid && c.SessionId == w.Session) : null));
        }
        // Runs of a chat with no window here (a desktop app's, a scheduled one's, a person's own) keep a card of their own.
        foreach (var g in left.GroupBy(r => (r.Cli, Key: r.Session.Length > 0 ? r.Session : r.Folder ?? "")))
        {
            var first = g.First();
            var name = windowOf.GetValueOrDefault(first.Id) ?? (first.Session.Length > 0 ? _agents.NameOf(first.Cli, first.Session) : null);
            groups.Add(new(new(first.Cli, 0, first.Session, name, first.Folder, AgentWindow.Busy, first.StartedUtc), [.. g]));
        }
        // What was seen to end here is told with its window's name; a queue's word on the same end is not.
        var last = feeds.Select(f => f.Last).Append(_last).OfType<Finished>().MaxBy(l => l == _last ? l.AtUtc.AddSeconds(20) : l.AtUtc);
        return new([here, .. feeds.SelectMany(f => f.Machines).Where(m => m.Id != LocalMachine.Id).DistinctBy(m => m.Id)], Order(groups), last) { Ended = _ended.ToDictionary(e => e.Key, e => e.Value.Ok) };
    }

    /// A stop at a limit first, then a window waiting for its person, then a run gone long, then those with something running (longest first), those working, then the rest by age.
    static List<WindowRuns> Order(IEnumerable<WindowRuns> w) =>
        [.. w.OrderByDescending(x => x.Claude?.AtLimit == true).ThenByDescending(x => x.Window.Status == AgentWindow.Waiting).ThenByDescending(x => x.Runs.Any(r => r.Overdue(DateTime.UtcNow))).ThenByDescending(x => x.Runs.Any(r => !r.Waiting)).ThenByDescending(x => x.Runs.Count > 0)
            .ThenBy(x => x.Runs.Count > 0 ? x.Runs.Min(r => r.StartedUtc) : DateTime.MaxValue)
            .ThenByDescending(x => x.Window.Status == AgentWindow.Busy).ThenByDescending(x => x.Window.StartedUtc).ThenBy(x => x.Window.Session, StringComparer.Ordinal)];

    static string? Cli(string? name) => name?.ToLowerInvariant() switch
    {
        null or "" => null,
        var n when n.StartsWith("claude") => ProviderSwitch.Claude,
        var n when n.StartsWith("codex") => "codex",
        var n when n.StartsWith("antigravity") || n.StartsWith("agy") => "agy",
        var n when n.StartsWith("grok") => "grok",
        _ => null,
    };

    static Dictionary<string, string> Env(string cli, string id) => new(StringComparer.OrdinalIgnoreCase)
    {
        [cli switch { "codex" => "CODEX_THREAD_ID", "agy" => "ANTIGRAVITY_CONVERSATION_ID", "grok" => "GROK_SESSION_ID", _ => "CLAUDE_CODE_SESSION_ID" }] = id,
    };

    /// The agent's shell a reported run came from: the one above its process, else (Git Bash starts itself anew, which cuts
    /// that line) one of the same chat that holds the run's command or began just before its process.
    int ShellOf(FedRun f, IReadOnlyDictionary<int, Proc> all, HashSet<int> told)
    {
        if (f.Pid <= 0) return 0;
        if (Above(f.Pid, all).FirstOrDefault(_tracked.ContainsKey) is > 0 and var above) return above;
        if (f.Session == null || Cli(f.Cli) is not { } cli || _agents.SessionOf(cli, Env(cli, f.Session)) is not { } chat) return 0;
        var mine = _tracked.Where(t => t.Value.Cli == cli && !told.Contains(t.Key) && string.Equals(t.Value.Session, chat, StringComparison.OrdinalIgnoreCase)).ToList();
        if (f.Command is { } c && Labels.Bare(c, 80) is { Length: > 7 } bare && mine.FirstOrDefault(t => Labels.Bare(t.Value.Command).Contains(bare, StringComparison.Ordinal)) is { Key: > 0 } holds) return holds.Key;
        var began = all.TryGetValue(f.Pid, out var p) ? Start(p) : default;
        return began == default ? 0 : mine.Where(t => began >= t.Value.Started && began - t.Value.Started < TimeSpan.FromSeconds(20)).OrderBy(t => began - t.Value.Started).FirstOrDefault().Key;
    }

    static IEnumerable<int> Above(int pid, IReadOnlyDictionary<int, Proc> all)
    {
        for (var n = 0; n < 40 && pid > 0; n++)
        {
            yield return pid;
            if (!all.TryGetValue(pid, out var p) || p.Parent == pid) yield break;
            pid = p.Parent;
        }
    }

    static int Cores(Tracked t) => (int)Math.Round(t.Cores);

    /// The processor time everything under each command used since the last look, as a number of cores, smoothed.
    void Measure(IReadOnlyDictionary<int, Proc> all, DateTime nowUtc)
    {
        if (_tracked.Count == 0) return;
        var under = all.Values.ToLookup(p => p.Parent);
        foreach (var (pid, t) in _tracked)
        {
            if (nowUtc - t.Measured < TimeSpan.FromSeconds(1.4)) continue;
            double used = 0;
            var seen = new HashSet<int>();
            var next = new Stack<int>([pid]);
            while (next.TryPop(out var p) && seen.Count < 400)
            {
                if (!seen.Add(p)) continue;
                foreach (var c in under[p]) next.Push(c.Pid);
                if (procs.Used(p) is not { } now) continue;
                if (t.Used.TryGetValue(p, out var before) && now > before) used += (now - before).TotalSeconds;
                t.Used[p] = now;
            }
            foreach (var gone in t.Used.Keys.Where(k => !seen.Contains(k)).ToList()) t.Used.Remove(gone);
            if (t.Measured != default) { t.Looked = true; var c = used / (nowUtc - t.Measured).TotalSeconds; t.Cores = t.Cores == 0 ? c : t.Cores * 0.6 + c * 0.4; }
            t.Measured = nowUtc;
        }
    }

    // ---- The commands themselves ----

    /// Adds the shells agents started since the last look and closes those that ended.
    void Follow(IReadOnlyDictionary<int, Proc> all, DateTime nowUtc)
    {
        foreach (var pid in _tracked.Keys.Where(p => !all.ContainsKey(p) || Start(all[p]) != _tracked[p].Started).ToList()) Close(pid, nowUtc);
        foreach (var p in all.Values)
        {
            if (_tracked.ContainsKey(p.Pid) || !IsShell(p.Name) && !ShellsStepAside) continue;
            if (!all.TryGetValue(p.Parent, out var up) || Agents.CliOf(up.Name) is not { } cli) continue;
            if (!IsShell(p.Name) && (cli == ProviderSwitch.Claude || Agents.CliOf(p.Name) != null || Start(p) - Start(up) < TimeSpan.FromSeconds(10) || nowUtc - Start(p) < Settle)) continue;
            var started = Start(p);
            if (started == default || _ignored.Contains((p.Pid, started)) || Start(up) is var upAt && upAt > started) continue; // the parent's pid was reused
            var line = procs.CommandLine(p.Pid);
            var env = procs.Env(p.Pid, Vars);
            if (line == null || (IsShell(p.Name) ? Command(cli, line, env) : Alone(line)) is not { } command)
            {
                if (_ignored.Count > 5000) _ignored.Clear();
                if (line != null || nowUtc - started > TimeSpan.FromSeconds(10)) _ignored.Add((p.Pid, started));
                continue;
            }
            var folder = Labels.Folder(command) is { } cd && Path.IsPathRooted(cd) ? cd : procs.Folder(p.Pid);
            var session = _agents.SessionOf(cli, env) ?? "";
            _tracked[p.Pid] = new()
            {
                Id = $"p{p.Pid}-{started.Ticks}", Cli = cli, Session = session, Under = [.. Above(p.Pid, all).Skip(1).Where(a => all.TryGetValue(a, out var x) && Agents.CliOf(x.Name) == cli)], Command = command, Key = RunHistory.Key(command, folder), Started = started,
                Why = Labels.Why(command) ?? env.GetValueOrDefault("CHECK_WHY") ?? env.GetValueOrDefault("ANY_CHECK_WHY"), Folder = folder, Exit = procs.Watch(p.Pid),
            };
        }
        foreach (var t in _tracked.Values.Where(t => nowUtc - t.Started >= Settle && t.Looks < 4 && nowUtc - t.Labelled > TimeSpan.FromSeconds(4)))
        {
            // Both are written about when the command starts: a few looks find them, or nothing will.
            if (t.Cli == "agy" ? t.Task != null : t.Cli != ProviderSwitch.Claude || t.Why != null || t.Label != null) { t.Looks = 4; continue; }
            t.Looks++;
            t.Labelled = nowUtc;
            try
            {
                if (t.Cli == "agy") t.Task = AgyTask(t); else t.Label = Described(t);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    DateTime Start(Proc p) => p.StartedUtc != default ? p.StartedUtc : WindowsProcs.Started(p.Pid);

    void Close(int pid, DateTime nowUtc)
    {
        var t = _tracked[pid];
        _tracked.Remove(pid);
        var code = t.Exit?.Code;
        t.Exit?.Dispose();
        var seconds = (nowUtc - t.Started).TotalSeconds;
        foreach (var old in _ended.Where(e => nowUtc - e.Value.At > TimeSpan.FromMinutes(1)).Select(e => e.Key).ToList()) _ended.Remove(old);
        if (code is { } said) _ended[t.Id] = (said == 0, nowUtc);
        if (t.Fed || nowUtc - t.Started < Settle) return;
        // macOS does not say how it ended: one far quicker than usual has most likely failed, and would teach a wrong time.
        if (code == 0 || code == null && OperatingSystem.IsMacOS() && !(seconds < history.Estimate(t.Key) * 0.6)) history.Record(t.Key, seconds, nowUtc);
        _last = new($"{t.Why ?? t.Label ?? Labels.Short(t.Command)} · {(code is null ? "ended" : code == 0 ? "done" : "failed")} in {Clock.Short(seconds)}", code is null or 0, nowUtc, t.Window, t.Cli) { Sure = code != null };
    }

    /// Where a shell asked for one plain command becomes that command, no shell is left to see (macOS's zsh and bash).
    internal bool ShellsStepAside = OperatingSystem.IsMacOS();

    /// Such a command as it was typed: "node /opt/homebrew/bin/npm test" was "npm test". Null for a CLI's own helpers, which
    /// are there from its start or serve it tools.
    internal static string? Alone(string line)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count == 0 || line.Contains("mcp", StringComparison.OrdinalIgnoreCase) || line.Contains("--stdio", StringComparison.Ordinal)) return null;
        string Bare(string w) => w[(w.LastIndexOf('/') + 1)..];
        if (words.Count > 1 && Bare(words[0]) is "node" or "bun" or "sh" or "bash" && words[1].Contains('/') && !Path.HasExtension(Bare(words[1]))) words.RemoveAt(0);
        if (words.Count > 1 && Bare(words[0]) == "node" && System.Text.RegularExpressions.Regex.Match(words[1], @"/(npm|npx)-cli\.js$") is { Success: true } m) words = [m.Groups[1].Value, .. words.Skip(2)];
        words[0] = Bare(words[0]);
        return string.Join(' ', words);
    }

    /// The command itself out of the shell's arguments; null for a shell that is none (a hook, an idle prompt).
    internal static string? Command(string cli, string line, IReadOnlyDictionary<string, string> env)
    {
        if (cli == ProviderSwitch.Claude)
        {
            // Claude Code's PowerShell tool hands the script over in a variable; its Bash tool evals it after its own set-up.
            if (env.GetValueOrDefault("CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT") is { Length: > 0 } script) return Script(script);
            if (!line.Contains("shell-snapshots", StringComparison.Ordinal)) return null; // a hook or the status line
            var at = line.IndexOf("eval '", StringComparison.Ordinal);
            if (at < 0) return null;
            var end = Math.Max(line.LastIndexOf("' < /dev/null", StringComparison.Ordinal), line.LastIndexOf("' \\< /dev/null", StringComparison.Ordinal));
            if (end <= at) end = line.LastIndexOf("' && pwd", StringComparison.Ordinal);
            return (end > at ? line[(at + 6)..end] : line[(at + 6)..]).Replace("\\\"", "\"").Replace("'\"'\"'", "'").Replace("'\\''", "'").Trim();
        }
        // The first of them is the shell's own; a later one is the command's.
        foreach (var (flag, i) in new[] { " -Command ", " -c ", " -lc ", " /c " }.Select(f => (f, line.IndexOf(f, StringComparison.OrdinalIgnoreCase))).Where(x => x.Item2 >= 0).OrderBy(x => x.Item2).Take(1))
        {
            var c = line[(i + flag.Length)..].Trim();
            if (c.Length > 1 && c[0] == '"' && c[^1] == '"') c = c[1..^1];
            c = c.Replace("\\\"", "\"").Trim();
            return c.Length > 0 ? c : null;
        }
        return null;
    }

    /// The person's own part of the script Claude Code hands to PowerShell: its set-up goes before it, the hand-back of the
    /// exit code and the folder after it.
    internal static string Script(string script)
    {
        const string mark = "SessionState.LanguageMode -eq 'FullLanguage')";
        var end = System.Text.RegularExpressions.Regex.Match(script, @"\r?\n; \$_ec = if ");
        if (end.Success) script = script[..end.Index];
        if (!script.StartsWith("try {", StringComparison.Ordinal) || script.IndexOf(mark, StringComparison.Ordinal) is not (> 0 and < 1500 and var at)) return script.Trim();
        var depth = 0;
        for (var i = at + mark.Length; i < script.Length; i++)
            if (script[i] == '{') depth++;
            else if (script[i] == '}' && --depth == 0) return script[(i + 1)..].TrimStart(' ', ';').Trim() is { Length: > 0 } own ? own : script.Trim();
        return script.Trim();
    }

    /// The description Claude wrote beside the command, from the end of its transcript.
    string? Described(Tracked t)
    {
        if (t.Session.Length == 0) return null;
        var bare = Labels.Bare(t.Command, 160);
        if (bare.Length == 0) return null;
        // Commands that begin alike are told apart by their longest word.
        var word = System.Text.RegularExpressions.Regex.Matches(t.Command.Length > 400 ? t.Command[..400] : t.Command, "[A-Za-z0-9_-]+").Select(m => m.Value).MaxBy(w => w.Length) ?? "";
        foreach (var file in Transcripts(t.Session))
            for (var (said, i) = (Said(file), 0); i < said.Count; i++)
                if (said[^(i + 1)] is var s && Same(s.Bare, bare) && s.Command.Contains(word, StringComparison.Ordinal)) return s.Says;
        return null;
    }

    readonly record struct Description(long At, string Command, string Bare, string Says);
    readonly Dictionary<string, (long Read, List<Description> Said)> _said = [];
    /// Only what a transcript ends with is looked at: an old description is of an old command.
    const int Lately = 1 << 20;

    /// What the end of a transcript says of its commands, in the order they came. Between two looks only what was added is read.
    List<Description> Said(string file)
    {
        using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        var length = f.Length;
        var known = _said.TryGetValue(file, out var k) && k.Read <= length && length - k.Read <= Lately; // shorter than it was: another file by now
        if (!known) { if (_said.Count > 200) _said.Clear(); k = (Math.Max(0, length - Lately), []); }
        var whole = known || k.Read == 0; // else it starts inside a line
        var buf = new byte[length - k.Read];
        f.Seek(k.Read, SeekOrigin.Begin);
        var end = Array.LastIndexOf(buf, (byte)'\n', f.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false) is > 0 and var n ? n - 1 : 0) + 1; // a line still being written waits
        for (var (from, to) = (0, 0); from < end; from = to + 1)
        {
            to = Array.IndexOf(buf, (byte)'\n', from);
            var line = buf.AsMemory(from, to - from);
            if (!whole) { whole = true; continue; }
            if (line.Span.IndexOf("\"tool_use\""u8) < 0 || line.Span.IndexOf("\"command\""u8) < 0) continue; // a line can be megabytes: most are passed over unparsed
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("content", out var c) || c.ValueKind != JsonValueKind.Array) continue;
                foreach (var b in c.EnumerateArray().Reverse())
                    if (b.TryGetProperty("input", out var i) && i.ValueKind == JsonValueKind.Object && i.TryGetProperty("command", out var cmd) && cmd.GetString() is { } text
                        && i.TryGetProperty("description", out var d) && d.GetString() is { Length: > 0 } says)
                        k.Said.Add(new(k.Read + from, text.Length > 1000 ? text[..1000] : text, Labels.Bare(text, 160), Labels.Tidy(says)));
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { }
        }
        k.Said.RemoveAll(x => x.At < length - Lately);
        _said[file] = (k.Read + end, k.Said);
        return k.Said;
    }

    static bool Same(string a, string b) => a.Length > 0 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal) && a.Length >= Math.Min(12, b.Length));

    readonly Dictionary<string, string[]> _chatDirs = [];

    /// The chat's transcript and its subagents', newest first.
    IEnumerable<string> Transcripts(string session)
    {
        if (!_chatDirs.TryGetValue(session, out var dirs))
        {
            var root = Path.Combine(home, ".claude", "projects");
            if (!Directory.Exists(root)) yield break;
            dirs = [.. Directory.EnumerateDirectories(root).Where(d => File.Exists(Path.Combine(d, session + ".jsonl")))];
            if (dirs.Length > 0) _chatDirs[session] = dirs;
        }
        foreach (var dir in dirs)
        {
            var main = Path.Combine(dir, session + ".jsonl");
            if (File.Exists(main)) yield return main;
            var subs = Path.Combine(dir, session, "subagents");
            if (Directory.Exists(subs))
                foreach (var f in new DirectoryInfo(subs).EnumerateFiles("*.jsonl", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).Take(6)) yield return f.FullName;
        }
    }

    /// Antigravity's own number for a background command ("task-350"): the log it opened as the command started.
    string? AgyTask(Tracked t)
    {
        if (t.Session.Length == 0) return null;
        var dir = new DirectoryInfo(Path.Combine(home, ".gemini", "antigravity-cli", "brain", t.Session, ".system_generated", "tasks"));
        if (!dir.Exists) return null;
        return dir.EnumerateFiles("task-*.log").Select(f => (f, Off: Math.Abs((f.CreationTimeUtc - t.Started).TotalSeconds))).Where(x => x.Off < 15)
            .OrderBy(x => x.Off).Select(x => Path.GetFileNameWithoutExtension(x.f.Name)).FirstOrDefault();
    }
}

/// Times as the cards write them.
public static class Clock
{
    /// "0:15", "25:32", "1:30:10".
    public static string Ticker(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    /// "40s", "4m", "1h 20m".
    public static string Short(double seconds) => seconds < 90 ? $"{Math.Max(1, (int)Math.Round(seconds))}s" : seconds < 5400 ? $"{(int)Math.Round(seconds / 60)}m" : $"{(int)(seconds / 3600)}h {(int)(seconds % 3600 / 60)}m";
}
