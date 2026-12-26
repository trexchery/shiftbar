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
    public const string Busy = "busy", Idle = "idle", Waiting = "waiting";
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
        return found;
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
        string? name = null;
        DateTime? since = null;
        var rec = Path.Combine(s.ConfigDir, "sessions", s.Pid + ".json");
        using (var doc = JsonDocument.Parse(ReadShared(rec)))
        {
            // A "derived" name is only the folder and a number: the tab shows no title then.
            if (Str(doc.RootElement, "nameSource") != "derived") name = Str(doc.RootElement, "name");
            if (doc.RootElement.TryGetProperty("statusUpdatedAt", out var at) && at.ValueKind == JsonValueKind.Number && at.GetDouble() is > 0 and < 1e14 and var ms) since = DateTime.UnixEpoch.AddMilliseconds(ms);
        }
        return new(ProviderSwitch.Claude, s.Pid, s.SessionId, Clean(name), s.Cwd, State(s.Status), s.StartedUtc) { SinceUtc = since };
    }

    // ---- Codex ----

    sealed record Thread(string Id, string File, string Root, string? Cwd, DateTime Created);
    readonly Dictionary<string, Thread?> _threads = []; // by file
    readonly Dictionary<string, Thread> _byId = new(StringComparer.OrdinalIgnoreCase);
    DateTime _listed;
    (DateTime At, Dictionary<string, string> Names) _codexNames = (default, []);

    string CodexHome => Path.Combine(home, ".codex");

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
            var roots = full ? [dir] : new[] { DateTime.Now, DateTime.Now.AddDays(-1) }.Select(d => new DirectoryInfo(Path.Combine(dir.FullName, d.ToString("yyyy"), d.ToString("MM"), d.ToString("dd")))).Where(d => d.Exists).ToArray();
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
        var rows = Sqlite.Query(db.FullName, "select t.id, t.rollout_path, t.cwd, t.created_at, e.parent_thread_id from threads t left join thread_spawn_edges e on e.child_thread_id = t.id where t.updated_at > cast(? as integer) order by t.updated_at desc limit 900", since);
        if (rows.Count == 0) return false;
        var parents = rows.Where(r => r[0] != null && r[4] != null).ToDictionary(r => r[0]!, r => r[4]!, StringComparer.OrdinalIgnoreCase);
        _byId.Clear();
        foreach (var r in rows)
        {
            if (r[0] is not { } id || r[1] is not { } file) continue;
            var root = id;
            for (var n = 0; n < 10 && parents.TryGetValue(root, out var up); n++) root = up;
            _byId[id] = new(id, file, root, r[2], long.TryParse(r[3], out var at) ? DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime : default);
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
        return new(id, f.FullName, root, F("cwd"), DateTime.TryParse(F("timestamp"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) ? at : f.CreationTimeUtc);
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
        lock (_threads) chats = [.. _byId.Values.Where(t => t.Root == t.Id)];
        var taken = new HashSet<string>();
        var found = new List<AgentWindow>();
        foreach (var (p, at) in windows.Select(p => (p, At: StartOf(p))).OrderByDescending(x => x.At))
        {
            var cwd = procs.Folder(p.Pid);
            var mine = chats.Where(t => !taken.Contains(t.Id) && SameFolder(t.Cwd, cwd)).Select(t => (T: t, Wrote: File.GetLastWriteTimeUtc(t.File))).Where(x => x.Wrote >= at).ToList();
            var chat = mine.Where(x => x.T.Created >= at.AddSeconds(-5) && x.T.Created < at.AddMinutes(10)).OrderBy(x => x.T.Created).FirstOrDefault().T
                ?? mine.OrderByDescending(x => running.Contains(x.T.Id)).ThenByDescending(x => x.Wrote).FirstOrDefault().T;
            if (chat == null) { found.Add(new("codex", p.Pid, "", null, cwd, AgentWindow.Idle, at)); continue; }
            taken.Add(chat.Id);
            var busy = running.Contains(chat.Id) || CodexBusy(chat.File);
            found.Add(new("codex", p.Pid, chat.Id, CodexName(chat.Id), cwd, busy ? AgentWindow.Busy : AgentWindow.Idle, at) { SinceUtc = busy ? null : File.GetLastWriteTimeUtc(chat.File) });
        }
        return found;
    }

    /// The name of a chat no listed window shows (its window is another program's, or not matched yet).
    public string? NameOf(string cli, string session) => Try(() => cli switch { "codex" => CodexName(session), "agy" => AgyTitle(session), _ => null });

    static bool CodexBusy(string file)
    {
        // A turn's end is written when it ends; without one in the tail, a log written to in the last two minutes is a turn going.
        foreach (var line in Tail(file, 256 * 1024).Reverse())
        {
            if (line.Contains("\"type\":\"task_complete\"", StringComparison.Ordinal) || line.Contains("\"type\":\"turn_aborted\"", StringComparison.Ordinal)) return false;
            if (line.Contains("\"type\":\"task_started\"", StringComparison.Ordinal)) return true;
        }
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromMinutes(2);
    }

    // ---- Antigravity ----

    string AgyHome => Path.Combine(home, ".gemini", "antigravity-cli");
    readonly Dictionary<string, (DateTime At, string? Title, bool Busy)> _agy = [];

    List<AgentWindow> Antigravity(List<Proc> windows)
    {
        if (windows.Count == 0) return [];
        // The CLI's own note of the last chat in each folder: the one its window there shows.
        using var doc = JsonDocument.Parse(ReadShared(Path.Combine(AgyHome, "cache", "last_conversations.json")));
        var last = doc.RootElement.EnumerateObject().ToList();
        return [.. windows.Select(p =>
        {
            var cwd = procs.Folder(p.Pid);
            var id = last.FirstOrDefault(x => SameFolder(x.Name, cwd)).Value is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";
            var (_, title, busy) = id.Length > 0 ? AgyChat(id) : default;
            return new AgentWindow("agy", p.Pid, id, title, cwd, busy ? AgentWindow.Busy : AgentWindow.Idle, StartOf(p));
        })];
    }

    string? AgyTitle(string id) => AgyChat(id).Title;

    (DateTime At, string? Title, bool Busy) AgyChat(string id)
    {
        lock (_agy)
        {
            if (_agy.TryGetValue(id, out var c) && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(6)) return c;
            var r = Sqlite.Query(Path.Combine(AgyHome, "conversation_summaries.db"), "select title, status, not_fully_idle from conversation_summaries where conversation_id = ?", id).FirstOrDefault();
            return _agy[id] = (DateTime.UtcNow, Clean(r?[0]) ?? c.Title, r != null && (r[1]?.EndsWith("RUNNING", StringComparison.Ordinal) == true || r[2] == "1"));
        }
    }

    // ---- Grok ----

    List<AgentWindow> Grok(IReadOnlyDictionary<int, Proc> all)
    {
        var file = Path.Combine(home, ".grok", "active_sessions.json");
        if (!File.Exists(file)) return [];
        using var doc = JsonDocument.Parse(ReadShared(file));
        var found = new List<AgentWindow>();
        foreach (var s in doc.RootElement.EnumerateArray())
        {
            if (!s.TryGetProperty("pid", out var p) || !p.TryGetInt32(out var pid) || !all.TryGetValue(pid, out var proc) || CliOf(proc.Name) != "grok" || Str(s, "session_id") is not { } id) continue;
            found.Add(new("grok", pid, id, Clean(Str(s, "title") ?? Str(s, "name")), Str(s, "cwd") ?? procs.Folder(pid), AgentWindow.Idle, StartOf(proc)));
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
