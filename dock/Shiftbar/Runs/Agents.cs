using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shiftbar.Runs;

/// One open agent window. `Name` is what its tab calls it (the chat's title); null until it has one. `Session` is the chat
/// id its commands carry.
public sealed record AgentWindow(string Cli, int Pid, string Session, string? Name, string? Folder, string Status, DateTime StartedUtc)
{
    /// Since when it is in this state, where the CLI writes it down.
    public DateTime? SinceUtc { get; init; }
    /// Its short name, two characters that stay as long as the chat does: on its card and first on its terminal's tab.
    public string? Tag { get; init; }

    /// The start of the chat's id (Claude Code's own short names are that too). Codex's ids all start with the time, so the end
    /// of it; Antigravity gives a new window no id at once, so its process stands for it.
    internal static string? TagOf(string cli, int pid, string session) => cli switch
    {
        "agy" => pid > 0 ? Two(pid) : null,
        _ when session.Length < 2 => null,
        "codex" => session[^2..],
        _ => session[..2],
    };

    static string Two(int pid)
    {
        const string letters = "0123456789abcdefghijklmnopqrstuvwxyz";
        var n = (int)(unchecked((uint)pid * 2654435761u) % 1296);
        return $"{letters[n / 36]}{letters[n % 36]}";
    }

    /// `Unknown`: its CLI does not tell, and nothing is claimed.
    public const string Busy = "busy", Idle = "idle", Waiting = "waiting", Unknown = "";
}

/// The open windows of every CLI, from the records each keeps on this machine. Read-only; one CLI's change of format or a
/// file being written loses only that window for a moment. A CLI that is not installed costs nothing.
public sealed partial class Agents(string home, IProcs procs)
{
    /// The variables by which a command says which chat started it.
    public static readonly IReadOnlySet<string> SessionVars = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CLAUDE_CODE_SESSION_ID", "CODEX_THREAD_ID", "ANTIGRAVITY_ROOT_CONVERSATION_ID", "ANTIGRAVITY_CONVERSATION_ID", "GROK_SESSION_ID",
    };

    /// Folder and file names carry the common calendar's dates, whatever calendar the person uses.
    static readonly System.Globalization.CultureInfo Common = System.Globalization.CultureInfo.InvariantCulture;

    public static string? CliOf(string exe) => Path.GetFileNameWithoutExtension(exe).ToLowerInvariant() switch
    {
        "claude" => ProviderSwitch.Claude, "codex" => "codex", "agy" or "antigravity" => "agy", "grok" => "grok", _ => null,
    };

    static string? SessionVar(string cli, IReadOnlyDictionary<string, string> env) => (cli switch
    {
        "codex" => env.GetValueOrDefault("CODEX_THREAD_ID"),
        "agy" => env.GetValueOrDefault("ANTIGRAVITY_ROOT_CONVERSATION_ID") ?? env.GetValueOrDefault("ANTIGRAVITY_CONVERSATION_ID"),
        "grok" => env.GetValueOrDefault("GROK_SESSION_ID"),
        _ => env.GetValueOrDefault("CLAUDE_CODE_SESSION_ID"),
    }) is { Length: > 0 } s ? s : null;

    /// The chat a command belongs to: its own window's, also when a subagent started it.
    public string? SessionOf(string cli, IReadOnlyDictionary<string, string> env) =>
        SessionVar(cli, env) is not { } id ? null : cli == "codex" ? CodexRoot(id) : id;

    /// `claude`: the windows Shiftbar already lists (their pid, session, folder and state).
    public List<AgentWindow> Windows(IReadOnlyDictionary<int, Proc> all, IEnumerable<LiveSession> claude, IReadOnlySet<string> running)
    {
        var found = new List<AgentWindow>();
        foreach (var s in claude) found.Add(Try(() => Claude(s)) ?? new(ProviderSwitch.Claude, s.Pid, s.SessionId, null, s.Cwd, State(s.Status), s.StartedUtc));
        var tops = all.Values.Where(p => CliOf(p.Name) is { } c && c != ProviderSwitch.Claude && !(all.TryGetValue(p.Parent, out var up) && CliOf(up.Name) == c))
            .Where(p => IsTerminal(p, all)).ToList();
        found.AddRange(Try(() => Codex([.. tops.Where(p => CliOf(p.Name) == "codex")], running)) ?? []);
        found.AddRange(Try(() => Antigravity([.. tops.Where(p => CliOf(p.Name) == "agy")])) ?? []);
        found.AddRange(Try(() => Grok(all)) ?? []);
        return [.. found.Select(w => w.Tag != null ? w : w with { Tag = AgentWindow.TagOf(w.Cli, w.Pid, w.Session) })];
    }

    static T? Try<T>(Func<T?> read) where T : class
    {
        try { return read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException or ArgumentException) { return null; }
    }

    static string State(string s) => s switch { "busy" or "shell" => AgentWindow.Busy, "waiting" => AgentWindow.Waiting, _ => AgentWindow.Idle };

    /// A CLI someone has open in a terminal, not a desktop app's helper or a background server.
    bool IsTerminal(Proc p, IReadOnlyDictionary<int, Proc> all)
    {
        if (!all.ContainsKey(p.Parent)) return false; // a daemon outlives what started it; a terminal's shell does not leave its CLI
        var path = procs.ImagePath(p.Pid) ?? "";
        return !path.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) && !path.Contains("app-server", StringComparison.OrdinalIgnoreCase) && !path.Contains(".app/Contents/", StringComparison.Ordinal)
            && procs.CommandLine(p.Pid) is { } cmd && !cmd.Contains(" app-server", StringComparison.Ordinal) && !cmd.Contains(" exec ", StringComparison.Ordinal);
    }

    // ---- Claude Code ----

    AgentWindow Claude(LiveSession s)
    {
        string? name = null, tag = null;
        DateTime? since = null;
        var rec = Path.Combine(s.ConfigDir, "sessions", s.Pid + ".json");
        using (var doc = JsonDocument.Parse(ReadShared(rec)))
        {
            // A "derived" name is only the folder and a number: the tab shows no title then.
            if (Str(doc.RootElement, "nameSource") != "derived") name = Str(doc.RootElement, "name");
            else if (Str(doc.RootElement, "name")?.Split('-')[^1].Trim() is { Length: > 0 and <= 4 } number && !number.Contains(' ')) tag = number; // what other windows know it by
            if (doc.RootElement.TryGetProperty("statusUpdatedAt", out var at) && at.ValueKind == JsonValueKind.Number && at.GetDouble() is > 0 and < 1e14 and var ms) since = DateTime.UnixEpoch.AddMilliseconds(ms);
        }
        return new(ProviderSwitch.Claude, s.Pid, s.SessionId, Clean(name), s.Cwd, State(s.Status), s.StartedUtc) { SinceUtc = since, Tag = tag };
    }

    // ---- Codex ----

    sealed record Thread(string Id, string File, string Root, string? Cwd, DateTime Created, DateTime Updated = default)
    {
        /// Codex's own: a subagent, or a check it makes of itself. No window shows it.
        public bool Inner { get; init; }
    }
    readonly Dictionary<string, Thread?> _threads = []; // by file
    readonly Dictionary<string, Thread> _byId = new(StringComparer.OrdinalIgnoreCase);
    DateTime _listed;
    (DateTime At, Dictionary<string, string> Names) _codexNames = (default, []);

    string CodexHome => Its("CODEX_HOME", ".codex");

    /// A CLI's folder: where its own variable says, for the person this runs as.
    string Its(string variable, string folder) =>
        home == StoreSecurity.UserProfile && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } dir && Path.IsPathRooted(dir) ? dir : Path.Combine(home, folder);

    /// The chats Codex worked in lately, from its own index; from the logs' first lines where there is none (an older or
    /// newer Codex). Looked at again every few seconds.
    void ListThreads(bool now = false)
    {
        lock (_threads)
        {
            if (!now && DateTime.UtcNow - _listed < TimeSpan.FromSeconds(4)) return;
            if (now && DateTime.UtcNow - _listed < TimeSpan.FromSeconds(1)) return;
            var full = DateTime.UtcNow - _scanned > TimeSpan.FromMinutes(1);
            _listed = DateTime.UtcNow;
            if (FromIndex()) return;
            // Only today's and yesterday's folders between full looks: listing every chat ever is slow.
            var dir = new DirectoryInfo(Path.Combine(CodexHome, "sessions"));
            if (!dir.Exists) return;
            if (full) _scanned = DateTime.UtcNow;
            var roots = full ? [dir] : new[] { DateTime.Now, DateTime.Now.AddDays(-1) }.Select(d => new DirectoryInfo(Path.Combine(dir.FullName, d.ToString("yyyy", Common), d.ToString("MM", Common), d.ToString("dd", Common)))).Where(d => d.Exists).ToArray();
            foreach (var f in roots.SelectMany(r => r.EnumerateFiles("*.jsonl", SearchOption.AllDirectories)))
            {
                if (_threads.ContainsKey(f.FullName) || f.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-3)) continue;
                var t = Try(() => FirstLine(f));
                _threads[f.FullName] = t;
                if (t != null) _byId[t.Id] = t;
            }
        }
    }

    DateTime _scanned;

    bool FromIndex()
    {
        if (!Directory.Exists(CodexHome)) return true;
        var db = new DirectoryInfo(CodexHome).EnumerateFiles("state_*.sqlite").MaxBy(f => f.LastWriteTimeUtc);
        if (db == null) return false;
        var since = new DateTimeOffset(DateTime.UtcNow.AddDays(-3)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var rows = Sqlite.Query(db.FullName, "select t.id, t.rollout_path, t.cwd, t.created_at, e.parent_thread_id, t.updated_at, t.source from threads t left join thread_spawn_edges e on e.child_thread_id = t.id where t.updated_at > cast(? as integer) order by t.source like '%\"subagent\"%', t.updated_at desc limit 900", since);
        if (rows.Count == 0) return false;
        var parents = rows.Where(r => r[0] != null && r[4] != null).ToDictionary(r => r[0]!, r => r[4]!, StringComparer.OrdinalIgnoreCase);
        _byId.Clear();
        foreach (var r in rows)
        {
            if (r[0] is not { } id || r[1] is not { } file) continue;
            var root = id;
            for (var n = 0; n < 10 && parents.TryGetValue(root, out var up); n++) root = up;
            _byId[id] = new(id, file, root, r[2], long.TryParse(r[3], out var at) ? DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime : default,
                long.TryParse(r[5], out var upd) ? DateTimeOffset.FromUnixTimeSeconds(upd).UtcDateTime : default) { Inner = r[6]?.Contains("\"subagent\"", StringComparison.Ordinal) == true };
        }
        return true;
    }

    /// The head of a chat's log: its id, folder, and the window's own chat when a subagent wrote it (`session_id`). The line
    /// can be long (instructions), so its fields are looked for, not parsed.
    static Thread? FirstLine(FileInfo f)
    {
        using var s = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[32 * 1024];
        var n = s.ReadAtLeast(buf, buf.Length, throwOnEndOfStream: false);
        var head = Encoding.UTF8.GetString(buf, 0, n);
        string? F(string key) => Regex.Match(head, "\"" + key + "\":\"((?:[^\"\\\\]|\\\\.)*)\"") is { Success: true } m ? m.Groups[1].Value.Replace("\\\\", "\\") : null;
        if (F("id") is not { } id) return null;
        var root = F("session_id") ?? F("parent_thread_id") ?? id;
        return new(id, f.FullName, root, F("cwd"), DateTime.TryParse(F("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : f.CreationTimeUtc) { Inner = Regex.IsMatch(head, "\"source\":\\{\"subagent\"") };
    }

    string CodexRoot(string id)
    {
        ListThreads();
        lock (_threads) if (_byId.TryGetValue(id, out var t)) return t.Root;
        ListThreads(now: true); // a subagent just started
        lock (_threads) return _byId.TryGetValue(id, out var again) ? again.Root : id;
    }

    string? CodexName(string id)
    {
        var index = new FileInfo(Path.Combine(CodexHome, "session_index.jsonl"));
        if (index.Exists && index.LastWriteTimeUtc != _codexNames.At)
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in ReadShared(index.FullName).Split('\n'))
                try
                {
                    if (line.Length < 10) continue;
                    using var doc = JsonDocument.Parse(line);
                    if (Str(doc.RootElement, "id") is { } i && Str(doc.RootElement, "thread_name") is { } n) names[i] = n; // the last one is its name now
                }
                catch (JsonException) { }
            _codexNames = (index.LastWriteTimeUtc, names);
        }
        return Clean(_codexNames.Names.GetValueOrDefault(id));
    }

    /// Codex keeps no record of which window shows which chat. A window's chat is one in its folder: the one created just
    /// after the window opened, else the one written to last. `running` chats have a command going, so they are open.
    List<AgentWindow> Codex(List<Proc> windows, IReadOnlySet<string> running)
    {
        if (windows.Count == 0) return [];
        ListThreads();
        List<Thread> chats;
        lock (_threads) chats = [.. _byId.Values.Where(t => t.Root == t.Id && !t.Inner)];
        var found = new List<AgentWindow>();
        var open = windows.Select(p => (P: p, At: StartOf(p), Folder: procs.Folder(p.Pid))).OrderByDescending(x => x.At).ToList();
        // First every window's own chat, begun in it; only what is left over can be one that was resumed in another.
        var shows = new Dictionary<int, Thread>();
        foreach (var began in new[] { true, false })
            foreach (var (p, at, cwd) in open.Where(x => !shows.ContainsKey(x.P.Pid)))
            {
                var left = chats.Where(t => !shows.ContainsValue(t) && SameFolder(t.Cwd, cwd));
                var its = began ? left.Where(t => t.Created >= at.AddSeconds(-5) && t.Created < at.AddMinutes(10)).MinBy(t => t.Created)
                    : left.Where(t => Wrote(t) >= at).OrderByDescending(t => running.Contains(t.Id)).ThenByDescending(Wrote).FirstOrDefault();
                if (its != null) shows[p.Pid] = its;
            }
        foreach (var (p, at, cwd) in open)
        {
            if (!shows.TryGetValue(p.Pid, out var chat)) { found.Add(new("codex", p.Pid, "", null, cwd, AgentWindow.Unknown, at)); continue; }
            var turn = Try(() => TurnOf(chat.File));
            var busy = running.Contains(chat.Id) || (turn?.Going ?? DateTime.UtcNow - Wrote(chat) < TimeSpan.FromMinutes(2));
            found.Add(new("codex", p.Pid, chat.Id, CodexName(chat.Id), cwd, busy ? AgentWindow.Busy : AgentWindow.Idle, at) { SinceUtc = turn?.Going == busy ? turn.At : busy ? null : Wrote(chat) });
        }
        return found;
    }

    /// The name of a chat no listed window shows (its window is another program's, or not matched yet).
    public string? NameOf(string cli, string session) => Try(() => cli switch { "codex" => CodexName(session), "agy" => AgyTitle(session), _ => null });

    /// When a chat was last written to. Windows leaves the date of a file that is held open as it was, so Codex's index is asked too.
    static DateTime Wrote(Thread t) => File.GetLastWriteTimeUtc(t.File) is var f && f > t.Updated ? f : t.Updated;

    /// The last note of a turn's start or end in a chat's log, and how far the log was read.
    sealed record Turn(bool? Going, DateTime? At, long Read);
    readonly Dictionary<string, Turn> _turns = [];
    static readonly byte[][] Notes = [.. new[] { "task_started", "task_complete", "turn_aborted" }.Select(n => Encoding.UTF8.GetBytes($"\"type\":\"{n}\""))];

    /// Codex notes when a turn starts and when it ends, once each, and one turn can go on for a day and write a hundred
    /// megabytes in between. So the log is searched back to that note once; from then on only what was added is read.
    Turn TurnOf(string file)
    {
        const int Step = 1 << 20, Over = 512; // the overlap: a note cut by a step's edge, and the time at the start of its line
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        var length = s.Length;
        var known = _turns.GetValueOrDefault(file);
        if (known != null && known.Read > length) known = null; // another file by now
        if (known?.Read == length) return known;
        var floor = known == null ? 0 : Math.Max(0, known.Read - Over);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(Step + Over);
        try
        {
            for (var end = length; end > floor;)
            {
                var from = Math.Max(floor, end - Step);
                s.Seek(Math.Max(0, from - Over), SeekOrigin.Begin);
                var n = s.ReadAtLeast(buffer.AsSpan(0, (int)(end - s.Position)), (int)(end - s.Position), throwOnEndOfStream: false);
                var part = buffer.AsSpan(0, n);
                var (at, which) = (-1, 0);
                for (var i = 0; i < Notes.Length; i++)
                    if (part.LastIndexOf(Notes[i]) is var x && x > at) (at, which) = (x, i);
                if (at >= 0)
                {
                    var line = Encoding.UTF8.GetString(part[(part[..at].LastIndexOf((byte)'\n') + 1)..at]);
                    var when = Regex.Match(line, "\"timestamp\":\"([^\"]+)\"") is { Success: true } m && DateTime.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : (DateTime?)null;
                    return _turns[file] = new(which == 0, when, length);
                }
                end = from;
            }
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
        return _turns[file] = new(known?.Going, known?.At, length);
    }

    // ---- Antigravity ----

    string AgyHome => Path.Combine(home, ".gemini", "antigravity-cli");
    readonly Dictionary<string, (DateTime At, string? Title, bool Busy, string? Parent, DateTime? Since)> _agy = [];
    readonly Dictionary<int, (DateTime Start, string? Log, long Read, string? Shows)> _agyLogs = [];

    List<AgentWindow> Antigravity(List<Proc> windows)
    {
        if (windows.Count == 0) return [];
        // Each window's own log says which chat it shows; without one, the CLI's note of the last chat in the folder, for one window.
        List<JsonProperty>? last = null;
        using var doc = Try(() => JsonDocument.Parse(ReadShared(Path.Combine(AgyHome, "cache", "last_conversations.json"))));
        last = doc?.RootElement.EnumerateObject().ToList();
        var open = windows.Select(p => (P: p, At: StartOf(p), Folder: procs.Folder(p.Pid))).Select(w => (w.P, w.At, w.Folder, Log: Try(() => new AgyShown(AgyLog(w.P.Pid, w.At))))).ToList();
        var taken = open.Where(w => w.Log?.Id != null).Select(w => w.Log!.Id!).ToHashSet();
        var found = new List<AgentWindow>();
        foreach (var w in open.OrderByDescending(w => w.At))
        {
            var id = w.Log?.Id;
            if (id == null && w.Log?.Known != true && last?.FirstOrDefault(x => SameFolder(x.Name, w.Folder)).Value is { ValueKind: JsonValueKind.String } v && taken.Add(v.GetString()!)) id = v.GetString();
            var chat = id is { Length: > 0 } ? AgyChat(id) : default;
            found.Add(new("agy", w.P.Pid, id ?? "", chat.Title, w.Folder, chat.Busy ? AgentWindow.Busy : id != null ? AgentWindow.Idle : AgentWindow.Unknown, w.At) { SinceUtc = chat.Since });
        }
        return found;
    }

    /// The chat a window shows; `Known`: its log was found, so that none means none yet.
    sealed record AgyShown(string? Id, bool Known) { public AgyShown((string? Id, bool Known) x) : this(x.Id, x.Known) { } }

    /// A window's log is named by the second it opened, and its first lines say which process it is of. Only what was added is read.
    (string? Id, bool Known) AgyLog(int pid, DateTime start)
    {
        lock (_agyLogs)
        {
            foreach (var gone in _agyLogs.Where(l => l.Key == pid && l.Value.Start != start).Select(l => l.Key).ToList()) _agyLogs.Remove(gone);
            if (!_agyLogs.TryGetValue(pid, out var log) || log.Log == null)
            {
                var at = start.ToLocalTime();
                var file = Enumerable.Range(-1, 8).Select(s => Path.Combine(AgyHome, "log", $"cli-{at.AddSeconds(s).ToString("yyyyMMdd_HHmmss", Common)}.log")).FirstOrDefault(f => File.Exists(f) && Part(f, 0, 16 * 1024).Text.Contains($"process with pid {pid}\n", StringComparison.Ordinal));
                _agyLogs[pid] = log = (start, file, 0, null);
                if (file == null) return (null, false);
            }
            var (text, end) = Part(log.Log!, Math.Max(0, log.Read - 200), 64 << 20);
            foreach (var m in Regex.Matches(text, "Streaming conversation ([0-9a-f-]{36})").Reverse())
            {
                var id = m.Groups[1].Value;
                if (AgyChat(id).Parent is { Length: > 0 }) continue; // a subagent's: its window shows the chat it is of
                log.Shows = id;
                break;
            }
            _agyLogs[pid] = log with { Read = end };
            return (log.Shows, true);
        }
    }

    static (string Text, long End) Part(string file, long from, int most)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (from > s.Length) from = 0;
        var b = new byte[Math.Min(most, s.Length - from)];
        s.Seek(from, SeekOrigin.Begin);
        var n = s.ReadAtLeast(b, b.Length, throwOnEndOfStream: false);
        return (Encoding.UTF8.GetString(b, 0, n).Replace("\r\n", "\n"), from + n);
    }

    string? AgyTitle(string id) => AgyChat(id).Title;

    (DateTime At, string? Title, bool Busy, string? Parent, DateTime? Since) AgyChat(string id)
    {
        lock (_agy)
        {
            if (_agy.TryGetValue(id, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(6)) return c;
            var r = Sqlite.Query(Path.Combine(AgyHome, "conversation_summaries.db"), "select title, status, not_fully_idle, parent_conversation_id, last_user_input_time, last_modified_time from conversation_summaries where conversation_id = ?", id).FirstOrDefault();
            var busy = r != null && (r[1]?.EndsWith("RUNNING", StringComparison.Ordinal) == true || r[2] == "1");
            // It works since it was last told something, and rests since it last wrote.
            var since = DateTime.TryParse(r?[busy ? 4 : 5], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) && at.Year > 2000 ? at : (DateTime?)null;
            return _agy[id] = (DateTime.UtcNow, Clean(r?[0]) ?? c.Title, busy, r?[3], since);
        }
    }

    // ---- Grok ----

    List<AgentWindow> Grok(IReadOnlyDictionary<int, Proc> all)
    {
        var file = Path.Combine(Its("GROK_HOME", ".grok"), "active_sessions.json");
        if (!File.Exists(file)) return [];
        using var doc = JsonDocument.Parse(ReadShared(file));
        var found = new List<AgentWindow>();
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            if (!s.TryGetProperty("pid", out var p) || !p.TryGetInt32(out var pid) || !all.TryGetValue(pid, out var proc) || CliOf(proc.Name) != "grok" || Str(s, "session_id") is not { } id) continue;
            found.Add(new("grok", pid, id, Clean(Str(s, "title") ?? Str(s, "name")), Str(s, "cwd") ?? procs.Folder(pid), AgentWindow.Unknown, StartOf(proc)));
        }
        return found;
    }

    // ---- Helpers ----

    static DateTime StartOf(Proc p) => p.StartedUtc != default ? p.StartedUtc : WindowsProcs.Started(p.Pid);

    static string? Clean(string? name) => name is null || Labels.Tidy(name) is not { Length: > 0 } t ? null : t;

    internal static bool SameFolder(string? a, string? b) => a != null && b != null && string.Equals(Plain(a), Plain(b), StringComparison.OrdinalIgnoreCase);
    static string Plain(string p) => p.Replace('/', '\\').Replace(@"\\?\", "").TrimEnd('\\');

    static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    /// The CLIs keep these files open and rewrite them: read beside them, never locking them out.
    internal static string ReadShared(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    internal static string[] Tail(string file, int bytes)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var from = Math.Max(0, s.Length - bytes);
        s.Seek(from, SeekOrigin.Begin);
        using var r = new StreamReader(s);
        var lines = r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return from > 0 && lines.Length > 0 ? lines[1..] : lines;
    }
}
