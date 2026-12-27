// handoff.py: carry a session's notes from one CLI to another. Also the transcript readers transplant uses.
//
// `cswap handoff --from <claude|codex|grok|agy> --dir <project> [--transcript FILE] [--json]` builds local
// hand-off notes (a Markdown file under <backup root>/handoff) from the newest session transcript a CLI left
// for a project folder, so a different agent can start a new session with that context. Nothing is sent here.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

internal sealed class HandoffError(string message) : Exception(message);

internal static partial class Handoff
{
    public const int TranscriptCap = 6000;
    public const int KeepDays = 7;
    public static readonly string[] Sources = ["claude", "codex", "grok", "agy"];
    public static string Title(string source) => source switch
    {
        "claude" => "Claude Code", "codex" => "Codex", "grok" => "Grok Build", "agy" => "Antigravity",
        _ => throw new KeyNotFoundException(source),
    };

    // ---- redaction -----------------------------------------------------------------------------
    // Same patterns as the tray's Engine.Redact, plus generic sk-/xai- keys, JWTs, common GitHub / AWS / Slack /
    // Google / Stripe keys and PEM private keys: the notes go to another vendor's agent.
    // [\s\x1C-\x1F] is Python's \s; [\p{L}\p{N}_] its \w.
    private const string Space = @"[\s\x1C-\x1F]";
    private const string NotSpaceOrEnd = @"[^\s\x1C-\x1F""',;]";

    [GeneratedRegex(
        @"sk-ant-[A-Za-z0-9_\-]{6,}"
        + @"|(?i:bearer)" + Space + @"+[A-Za-z0-9._\-]{12,}"
        + @"|(?i:""(access|refresh|id)_?token""" + Space + "*:" + Space + @"*""[^""]*"")"
        + @"|(?i:(access|refresh|id)_?token[""']?" + Space + "*[=:]" + Space + @"*(?:""[^""]*""|'[^']*'|" + NotSpaceOrEnd + "+))"
        + @"|(?i:(api_?key|secret|password)[\p{L}\p{N}_]*[""']?" + Space + "*[=:]" + Space + @"*(?:""[^""]*""|'[^']*'|" + NotSpaceOrEnd + "+))"
        + @"|\b(sk|xai)-[A-Za-z0-9_\-]{16,}"
        + @"|eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]*"
        + @"|gh[pousr]_[A-Za-z0-9]{30,}"
        + @"|github_pat_[A-Za-z0-9_]{20,}"
        + @"|\b(?:AKIA|ASIA)[0-9A-Z]{16}\b"
        + @"|xox[abprs]-[A-Za-z0-9-]{10,}"
        + @"|AIza[0-9A-Za-z_\-]{30,}"
        + @"|\b[rs]k_(?:live|test)_[A-Za-z0-9]{16,}",
        RegexOptions.CultureInvariant)]
    private static partial Regex Secret();

    // Applied first: a "secret_key=" prefix would otherwise eat the BEGIN line and leak the key body.
    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Pem();

    public static string Redact(string text) => Secret().Replace(Pem().Replace(text, "[redacted]"), "[redacted]");

    // ---- text and paths as Python counts them --------------------------------------------------

    private static bool IsSpace(char c) => char.IsWhiteSpace(c) || c is >= '\u001c' and <= '\u001f';

    /// <summary>str.strip().</summary>
    internal static string Strip(string s) => StripEnd(StripStart(s));

    private static string StripStart(string s)
    {
        var i = 0;
        while (i < s.Length && IsSpace(s[i])) i++;
        return s[i..];
    }

    private static string StripEnd(string s)
    {
        var i = s.Length;
        while (i > 0 && IsSpace(s[i - 1])) i--;
        return s[..i];
    }

    /// <summary>" ".join(s.split()).</summary>
    internal static string Squeeze(string s)
    {
        var sb = new StringBuilder(s.Length);
        var gap = false;
        foreach (var c in s)
        {
            if (IsSpace(c))
            {
                gap = sb.Length > 0;
                continue;
            }
            if (gap) sb.Append(' ');
            gap = false;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>len(): characters, not UTF-16 units.</summary>
    internal static int Length(string s)
    {
        var n = s.Length;
        for (var i = 1; i < s.Length; i++)
            if (char.IsLowSurrogate(s[i]) && char.IsHighSurrogate(s[i - 1])) n--;
        return n;
    }

    /// <summary>s[:n].</summary>
    internal static string Head(string s, int n)
    {
        if (n < 0) n = Math.Max(0, Length(s) + n);
        var i = 0;
        for (var taken = 0; taken < n && i < s.Length; taken++)
            i += i + 1 < s.Length && char.IsHighSurrogate(s[i]) && char.IsLowSurrogate(s[i + 1]) ? 2 : 1;
        return s[..i];
    }

    private static string Clip(string s, int n)
    {
        s = n <= 200 ? Squeeze(s) : Strip(s);
        return Length(s) <= n ? s : Head(s, n - 1) + "…";
    }

    /// <summary>os.path.abspath.</summary>
    internal static string AbsPath(string path) =>
        path.Length == 0 || path == "." ? Sys.Cwd : Path.GetFullPath(Paths.FromCwd(path));

    private static bool SameDir(string a, string b)
    {
        static string Norm(string p) => Paths.NormCase(AbsPath(p)).TrimEnd('\\', '/');
        return string.Equals(Norm(a), Norm(b), StringComparison.Ordinal);
    }

    public static string? Newest(IEnumerable<string> paths)
    {
        (long Time, string Path)? best = null;
        foreach (var p in paths)
        {
            if (ProviderFiles.MtimeTicks(p) is not { } time) continue;
            if (best is null || time > best.Value.Time) best = (time, p);
        }
        return best?.Path;
    }

    /// <summary>The objects of a .jsonl file, unreadable lines left out.</summary>
    public static IEnumerable<JsonObject> ReadJsonl(string path)
    {
        foreach (var line in ProviderFiles.Lines(path))
            if (PyJson.TryParse(line, out var node) && node is JsonObject o)
                yield return o;
    }

    // ---- discovery -------------------------------------------------------------------------------

    private static StringComparison NameComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>glob("prefix*suffix") of one folder, files and folders alike.</summary>
    internal static IEnumerable<string> Glob(string directory, string prefix, string suffix) =>
        ProviderFiles.Entries(directory).Where(p =>
        {
            var name = Paths.Name(p);
            return name.Length >= prefix.Length + suffix.Length
                   && name.StartsWith(prefix, NameComparison) && name.EndsWith(suffix, NameComparison);
        });

    /// <summary>Every Claude projects/ root: default, CLAUDE_CONFIG_DIR, and the per-account profiles of `cswap run N`.</summary>
    private static List<string> ClaudeProjectDirs()
    {
        var roots = new List<string> { Paths.GetDefaultClaudeConfigHome(), Paths.GetClaudeConfigHome() };
        roots.AddRange(ProviderFiles.Sorted(ProviderFiles.Entries(Paths.Join(Paths.GetBackupRoot(), "sessions"))));
        return [.. roots.Select(r => Paths.Join(r, "projects")).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Claude Code names the folder after the cwd with every non-alphanumeric character as '-'.</summary>
    public static string ProjectDirName(string project)
    {
        var sb = new StringBuilder();
        foreach (var rune in AbsPath(project).EnumerateRunes())
            sb.Append(rune.IsAscii && char.IsAsciiLetterOrDigit((char)rune.Value) ? (char)rune.Value : '-');
        return sb.ToString();
    }

    public static string? FindClaude(string project)
    {
        var encoded = ProjectDirName(project);
        return Newest(ClaudeProjectDirs().SelectMany(root => Glob(Paths.Join(root, encoded), "", ".jsonl")));
    }

    private static List<string> ProviderSessionDirs(string standard, string current, string store)
    {
        var homes = new List<string> { Paths.Join(Sys.Home, standard), current };
        homes.AddRange(ProviderFiles.Sorted(ProviderFiles.Entries(Paths.Join(store, "homes"))));
        return [.. homes.Select(h => Paths.Join(h, "sessions")).Distinct(ProviderFiles.PathComparer)];
    }

    /// <summary>The cwd of a rollout; session_meta is always the first record.</summary>
    private static string? CodexCwd(string path)
    {
        foreach (var record in ReadJsonl(path))
            return record.Get("type").Str() == "session_meta" && record.Get("payload") is JsonObject payload
                ? payload.Get("cwd").Str() : null;
        return null;
    }

    public static string? FindCodex(string project)
    {
        var files = new List<string>();
        foreach (var root in ProviderSessionDirs(".codex", Codex.CodexHome(), Codex.StoreDir()))
            foreach (var year in ProviderFiles.Entries(root))
                foreach (var month in ProviderFiles.Entries(year))
                    foreach (var day in ProviderFiles.Entries(month))
                        files.AddRange(Glob(day, "rollout-", ".jsonl"));
        foreach (var file in files.OrderByDescending(f => ProviderFiles.MtimeTicks(f) ?? long.MinValue))
        {
            string? cwd;
            try { cwd = CodexCwd(file); }
            catch (Exception e) when (Errors.IsOs(e)) { continue; }
            if (!string.IsNullOrEmpty(cwd) && SameDir(cwd, project)) return file;
        }
        return null;
    }

    /// <summary>Grok keeps sessions/&lt;url-quoted cwd&gt;/&lt;session id&gt;/chat_history.jsonl.</summary>
    public static string? FindGrok(string project)
    {
        var files = new List<string>();
        foreach (var root in ProviderSessionDirs(".grok", Grok.GrokHome(), Grok.StoreDir()))
            foreach (var folder in ProviderFiles.Entries(root))
            {
                if (!ProviderFiles.IsDirectory(folder) || !SameDir(ProviderStops.Unquote(Paths.Name(folder)), project)) continue;
                foreach (var session in ProviderFiles.Entries(folder))
                {
                    var chat = Paths.Join(session, "chat_history.jsonl");
                    if (Paths.Exists(Paths.FromCwd(chat))) files.Add(chat);
                }
            }
        return Newest(files);
    }

    // ---- transcript parsing ------------------------------------------------------------------------

    private static string ToolLine(string name, JsonNode? args)
    {
        if (args.Str() is { } raw)
        {
            if (!PyJson.TryParse(raw, out args)) return $"{name}: {raw}";
        }
        var target = "";
        if (args is JsonObject o)
            foreach (var key in new[] { "file_path", "path", "notebook_path", "command", "cmd", "pattern", "url", "query", "description" })
            {
                var value = o.Get(key);
                if (!value.Truthy()) continue;
                target = value is JsonArray list ? string.Join(" ", list.Select(ProviderFiles.PyStr)) : ProviderFiles.PyStr(value);
                break;
            }
        return target.Length > 0 ? $"{name}: {target}" : name;
    }

    private static string ToolName(JsonNode? name, string fallback = "tool") => name.Truthy() ? ProviderFiles.PyStr(name) : fallback;

    /// <summary>What the user typed; null for harness-injected context (reminders, command tags, AGENTS.md, environment).</summary>
    public static string? UserText(JsonNode? text)
    {
        if (text.Str() is not { } s) return null;
        var t = Strip(s);
        if (t.Length == 0 || t.StartsWith('<') || t.StartsWith("# AGENTS.md", StringComparison.Ordinal)
            || t.StartsWith("[Request interrupted", StringComparison.Ordinal)) return null;
        return t;
    }

    public static (List<string> Users, List<string> Tools) ParseClaude(string path)
    {
        List<string> users = [], tools = [];
        foreach (var record in ReadJsonl(path))
        {
            if (record.Get("isMeta").Truthy() || record.Get("isSidechain").Truthy()) continue;
            var content = record.Get("message").Get("content");
            var items = content.Str() is { } only ? new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = only })
                : content as JsonArray;
            if (items is null) continue;
            var type = record.Get("type").Str();
            foreach (var item in items)
            {
                if (item is not JsonObject it) continue;
                if (type == "user" && it.Get("type").Str() == "text")
                {
                    if (UserText(it.Get("text")) is { } text) users.Add(text);
                }
                else if (type == "assistant" && it.Get("type").Str() == "tool_use")
                    tools.Add(ToolLine(ToolName(it.Get("name")), it.Get("input")));
            }
        }
        return (users, tools);
    }

    public static (List<string> Users, List<string> Tools) ParseCodex(string path)
    {
        List<string> users = [], tools = [];
        foreach (var record in ReadJsonl(path))
        {
            if (record.Get("type").Str() != "response_item" || record.Get("payload") is not JsonObject p) continue;
            var kind = p.Get("type").Str();
            if (kind == "message" && p.Get("role").Str() == "user")
            {
                foreach (var item in p.Get("content") as JsonArray ?? [])
                    if (item is JsonObject it && UserText(it.Get("text")) is { } text) users.Add(text);
            }
            else if (kind is "function_call" or "custom_tool_call")
                tools.Add(ToolLine(ToolName(p.Get("name")), p.Has("arguments") ? p.Get("arguments") : p.Get("input")));
            else if (kind == "local_shell_call") tools.Add(ToolLine("shell", p.Get("action")));
        }
        return (users, tools);
    }

    [GeneratedRegex(@"<user_query>\s*(.*?)\s*</user_query>", RegexOptions.Singleline)]
    private static partial Regex UserQuery();

    /// <summary>
    /// Grok Build wraps what the user typed in &lt;user_query&gt; tags (its other user lines are context): the typed
    /// text, unwrapped; anything else as it is.
    /// </summary>
    public static string GrokQuery(string text) => UserQuery().Match(text) is { Success: true } m ? m.Groups[1].Value : text;

    private static JsonNode? GrokText(JsonNode? text) =>
        text.Str() is { } s ? JsonValue.Create(GrokQuery(s)) : text;

    public static (List<string> Users, List<string> Tools) ParseGrok(string path)
    {
        List<string> users = [], tools = [];
        foreach (var record in ReadJsonl(path))
        {
            var type = record.Get("type").Str();
            if (type == "user" && !record.Get("synthetic_reason").Truthy())
            {
                var content = record.Get("content");
                var items = content.Str() is { } only ? new JsonArray((JsonNode)new JsonObject { ["text"] = only }) : content as JsonArray;
                foreach (var item in items ?? [])
                    if (item is JsonObject it && UserText(GrokText(it.Get("text"))) is { } text) users.Add(text);
            }
            else if (type == "assistant")
                foreach (var item in record.Get("tool_calls") as JsonArray ?? [])
                    if (item is JsonObject call) tools.Add(ToolLine(ToolName(call.Get("name")), call.Get("arguments")));
        }
        return (users, tools);
    }

    /// <summary>_READERS[source]: (find, parse) for claude, codex and grok.</summary>
    public static (Func<string, string?> Find, Func<string, (List<string> Users, List<string> Tools)> Parse) Reader(string source) =>
        source switch
        {
            "claude" => (FindClaude, ParseClaude),
            "codex" => (FindCodex, ParseCodex),
            "grok" => (FindGrok, ParseGrok),
            _ => throw new KeyNotFoundException(source),
        };

    private static string AgyHome() => Paths.Join(Sys.Home, ".gemini", "antigravity-cli");

    private static string Stem(string path)
    {
        var name = Paths.Name(path);
        var dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[..dot] : name;
    }

    /// <summary>
    /// Antigravity keeps its steps as protobuf, but every prompt typed in it as text in history.jsonl (with the
    /// conversation id and workspace) and each conversation's title in conversation_summaries.db. The transcript is
    /// the stopped conversation's conversations/&lt;id&gt;.db, or null: then the folder's prompts.
    /// </summary>
    public static (string? Source, List<string> Users, string Title) ReadAgy(string project, string? transcript)
    {
        var history = Paths.Join(AgyHome(), "history.jsonl");
        var conversation = string.IsNullOrEmpty(transcript) ? null : Stem(transcript);
        var prompts = new List<string>();
        var has = ProviderFiles.IsFile(history);
        foreach (var record in has ? ReadJsonl(history) : [])
        {
            if (record.Get("type").Str() == "slash_command" || record.Get("display").Str() is null) continue;
            if (conversation is not null && record.Get("conversationId").Str() != conversation) continue;
            if (conversation is null
                && !SameDir(record.Get("workspace").Truthy() ? ProviderFiles.PyStr(record.Get("workspace")) : "", project)) continue;
            if (UserText(record.Get("display")) is { } text) prompts.Add(text);
        }
        var title = conversation is null ? "" : Sqlite.Title(Paths.Join(AgyHome(), "conversation_summaries.db"), conversation);
        return (has ? history : null, prompts, title);
    }

    /// <summary>The system's own SQLite, read only.</summary>
    private static class Sqlite
    {
        private const int Ok = 0, Row = 100, Text = 3, ReadOnly = 0x1, Uri = 0x40;

        public static string Title(string database, string conversation)
        {
            try
            {
                var full = Paths.FromCwd(database);
                Sys.CheckPath(full);
                var name = Utf8($"file:{full.Replace('\\', '/')}?mode=ro");
                IntPtr db = 0, statement = 0;
                try
                {
                    if (Open(name, out db, ReadOnly | Uri) != Ok) return "";
                    BusyTimeout(db, 2000);
                    if (Prepare(db, Utf8("select title from conversation_summaries where conversation_id = ?"), out statement) != Ok) return "";
                    var id = Encoding.UTF8.GetBytes(conversation);
                    if (Bind(statement, id) != Ok || Step(statement) != Row || ColumnType(statement) != Text) return "";
                    return ColumnText(statement);
                }
                finally
                {
                    if (statement != 0) Finalize(statement);
                    if (db != 0) Close(db);
                }
            }
            catch (Exception e) when (!Errors.IsFlow(e)) { return ""; } // a locked or reshaped database: no title
        }

        private static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s + "\0");

        private static int Open(byte[] name, out IntPtr db, int flags) =>
            OperatingSystem.IsWindows() ? Win.sqlite3_open_v2(name, out db, flags, 0) : Unix.sqlite3_open_v2(name, out db, flags, 0);
        private static void BusyTimeout(IntPtr db, int ms)
        {
            if (OperatingSystem.IsWindows()) Win.sqlite3_busy_timeout(db, ms);
            else Unix.sqlite3_busy_timeout(db, ms);
        }
        private static int Prepare(IntPtr db, byte[] sql, out IntPtr statement) =>
            OperatingSystem.IsWindows() ? Win.sqlite3_prepare_v2(db, sql, -1, out statement, 0) : Unix.sqlite3_prepare_v2(db, sql, -1, out statement, 0);
        // -1 is SQLITE_TRANSIENT: SQLite copies the value at once
        private static int Bind(IntPtr statement, byte[] value) =>
            OperatingSystem.IsWindows()
                ? Win.sqlite3_bind_text(statement, 1, value, value.Length, -1)
                : Unix.sqlite3_bind_text(statement, 1, value, value.Length, -1);
        private static int Step(IntPtr statement) => OperatingSystem.IsWindows() ? Win.sqlite3_step(statement) : Unix.sqlite3_step(statement);
        private static int ColumnType(IntPtr statement) =>
            OperatingSystem.IsWindows() ? Win.sqlite3_column_type(statement, 0) : Unix.sqlite3_column_type(statement, 0);
        private static string ColumnText(IntPtr statement)
        {
            var pointer = OperatingSystem.IsWindows() ? Win.sqlite3_column_text(statement, 0) : Unix.sqlite3_column_text(statement, 0);
            var length = OperatingSystem.IsWindows() ? Win.sqlite3_column_bytes(statement, 0) : Unix.sqlite3_column_bytes(statement, 0);
            if (pointer == 0) return "";
            var bytes = new byte[length];
            Marshal.Copy(pointer, bytes, 0, length);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        private static void Finalize(IntPtr statement)
        {
            if (OperatingSystem.IsWindows()) Win.sqlite3_finalize(statement);
            else Unix.sqlite3_finalize(statement);
        }
        private static void Close(IntPtr db)
        {
            if (OperatingSystem.IsWindows()) Win.sqlite3_close(db);
            else Unix.sqlite3_close(db);
        }

        private static class Win
        {
            private const string Library = "winsqlite3.dll";
            [DllImport(Library)] public static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
            [DllImport(Library)] public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
            [DllImport(Library)] public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
            [DllImport(Library)] public static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] value, int length, IntPtr destructor);
            [DllImport(Library)] public static extern int sqlite3_step(IntPtr statement);
            [DllImport(Library)] public static extern int sqlite3_column_type(IntPtr statement, int column);
            [DllImport(Library)] public static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
            [DllImport(Library)] public static extern int sqlite3_column_bytes(IntPtr statement, int column);
            [DllImport(Library)] public static extern int sqlite3_finalize(IntPtr statement);
            [DllImport(Library)] public static extern int sqlite3_close(IntPtr db);
        }

        private static class Unix
        {
            private const string Library = "sqlite3";
            [DllImport(Library)] public static extern int sqlite3_open_v2(byte[] name, out IntPtr db, int flags, IntPtr vfs);
            [DllImport(Library)] public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
            [DllImport(Library)] public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int length, out IntPtr statement, IntPtr tail);
            [DllImport(Library)] public static extern int sqlite3_bind_text(IntPtr statement, int index, byte[] value, int length, IntPtr destructor);
            [DllImport(Library)] public static extern int sqlite3_step(IntPtr statement);
            [DllImport(Library)] public static extern int sqlite3_column_type(IntPtr statement, int column);
            [DllImport(Library)] public static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
            [DllImport(Library)] public static extern int sqlite3_column_bytes(IntPtr statement, int column);
            [DllImport(Library)] public static extern int sqlite3_finalize(IntPtr statement);
            [DllImport(Library)] public static extern int sqlite3_close(IntPtr db);
        }
    }

    private static List<string> Texts(JsonNode? items)
    {
        if (items.Str() is { } only) return [only];
        var texts = new List<string>();
        foreach (var item in items as JsonArray ?? [])
            if (item is JsonObject it && it.Get("text").Str() is { } text
                && (it.Get("type") is null || it.Get("type").Str() is "text" or "output_text"))
                texts.Add(text);
        return texts;
    }

    /// <summary>What the previous agent last told the user, newest last: the replies' text, no tool calls.</summary>
    private static List<string> Said(string source, string path)
    {
        var said = new List<string>();
        foreach (var record in ReadJsonl(path))
        {
            var type = record.Get("type").Str();
            if (source == "claude")
            {
                if (type != "assistant" || record.Get("isSidechain").Truthy() || record.Get("isApiErrorMessage").Truthy()) continue;
                said.AddRange(Texts(record.Get("message").Get("content")));
            }
            else if (source == "codex")
            {
                if (type == "response_item" && record.Get("payload") is JsonObject p && p.Get("type").Str() == "message"
                    && p.Get("role").Str() == "assistant")
                    said.AddRange(Texts(p.Get("content")));
            }
            else if (source == "grok" && type == "assistant") said.AddRange(Texts(record.Get("content")));
        }
        return [.. said.Select(Strip).Where(t => t.Length > 0)];
    }

    // ---- notes ---------------------------------------------------------------------------------------

    internal static string Git(string project)
    {
        // The folder's repo config is untrusted: core.fsmonitor, external diff and textconv could run its commands.
        // --no-optional-locks: no index write, so no post-index-change hook and no index.lock under a live session.
        ProcessOutcome Run(params string[] args) => Sys.World.Processes.Run(
            new ProcessSpec("git", ["--no-optional-locks", "-c", "core.fsmonitor=false", "-C", project, .. args]) { TimeoutS = 20 });
        ProcessOutcome status, stat, branch, log;
        try
        {
            status = Run("status", "--short");
            if (status.ExitCode != 0) return "_Not a git repository._";
            stat = Run("diff", "--stat", "--no-ext-diff", "--no-textconv");
            branch = Run("rev-parse", "--abbrev-ref", "HEAD");
            log = Run("log", "--oneline", "-5", "--no-decorate");
        }
        catch (Exception e) when (e is ProcessTimeout || Errors.IsOs(e)) { return "_git not available._"; }
        var head = branch.ExitCode == 0 && Strip(branch.Stdout).Length > 0 ? $"branch: {Strip(branch.Stdout)}\n" : "";
        var commits = log.ExitCode == 0 && Strip(log.Stdout).Length > 0 ? "\n\nrecent commits:\n" + Strip(log.Stdout) : "";
        var text = head + (Strip(status.Stdout).Length > 0 ? StripEnd(status.Stdout) : "(clean)")
                   + (Strip(stat.Stdout).Length > 0 ? "\n\n" + Strip(stat.Stdout) : "") + commits;
        return "```\n" + Clip(text, 3000) + "\n```";
    }

    private static string BuildNotes(string source, string project, string? transcript, List<string> users, List<string> tools,
        List<string> words)
    {
        // Redact before clipping, so a cut can't shorten a secret below the patterns' minimum length.
        users = [.. users.Select(Redact)];
        tools = [.. tools.Select(Redact)];
        words = [.. words.Select(Redact)];
        var parts = new List<string>();
        if (users.Count > 0)
        {
            parts.Add("## Original request\n\n" + Clip(users[0], 2000));
            var recent = users.Skip(1).TakeLast(3).ToList();
            if (recent.Count > 0) parts.Add("## Latest user messages\n\n" + string.Join("\n\n", recent.Select(u => "- " + Clip(u, 800))));
        }
        if (tools.Count > 0)
            parts.Add("## Last actions of the previous agent\n\n" + string.Join("\n", tools.TakeLast(15).Select(t => "- " + Clip(t, 160))));
        if (words.Count > 0)
            parts.Add("## What the previous agent last said\n\n"
                      + string.Join("\n\n", words.TakeLast(2).Select(w => "> " + Clip(w, 1200).Replace("\n", "\n> "))));
        var body = string.Join("\n\n", parts);
        if (body.Length == 0)
            body = transcript is not null
                ? "_The transcript had no readable user messages._"
                : "_The previous session's conversation could not be read: ask the user what the task was._";
        if (Length(body) > TranscriptCap) body = Head(body, TranscriptCap - 1) + "…";
        var notes = "# Hand-off notes (interrupted work)\n\n"
                    + $"Work in `{project}` was interrupted in a {Title(source)} session and is being picked up by a different agent "
                    + "in a new session. This is not a resume: only these notes carry over, and the previous agent's "
                    + "unfinished reasoning is lost.\n\n"
                    + $"{body}\n\n## Working tree now\n\n{Git(project)}\n\n"
                    + "## What to do\n\n"
                    + "1. Re-read the files involved; do not trust these notes over the code.\n"
                    + "2. Verify the current state (build, tests, git status) before changing anything.\n"
                    + "3. Continue the original task from there.\n"
                    + "4. If something is unclear or looks half-done in a risky way, ask the user first.\n";
        return Redact(notes);
    }

    public static string HandoffDir() => Paths.Join(Paths.GetBackupRoot(), "handoff"); // the engine's store: this user only

    internal static void Cleanup(string directory, double? now = null)
    {
        var cutoff = (now is { } n && n != 0 ? n : Sys.Time()) - KeepDays * 86400;
        foreach (var file in Glob(directory, "", ".md"))
        {
            try
            {
                if (ProviderFiles.Mtime(file) is { } time && time < cutoff) ProviderFiles.Unlink(file);
            }
            catch (Exception e) when (Errors.IsOs(e)) { }
        }
    }

    /// <summary>write_text to the file beside it, then a rename: the target CLI never sees a half-written file.</summary>
    internal static void WriteNotes(string path, string text)
    {
        var temp = Paths.Join(Paths.Parent(path), Stem(path) + ".tmp");
        var full = Paths.FromCwd(temp);
        Sys.CheckPath(full);
        File.WriteAllBytes(full, ProviderFiles.TextBytes(new UTF8Encoding(false).GetString(new UTF8Encoding(false).GetBytes(text)))); // no half emoji
        FsUtil.Replace(full, Paths.FromCwd(path));
    }

    public static JsonObject Run(string source, string project, string? transcript = null)
    {
        if (!ProviderFiles.IsDirectory(project)) throw new HandoffError($"folder not found: {project}");
        string? input = null;
        List<string> users = [], tools = [];
        if (source is "claude" or "codex" or "grok")
        {
            var (find, parse) = Reader(source);
            input = string.IsNullOrEmpty(transcript) ? find(project) : Paths.Normalize(transcript);
            if (input is null || !ProviderFiles.IsFile(input)) throw new HandoffError("no recent session found for this folder");
            (users, tools) = parse(input);
        }
        else if (source == "agy")
        {
            (input, users, var title) = ReadAgy(project, transcript);
            if (title.Length > 0 && users.Count > 0) users[0] = $"(conversation \"{title}\")\n\n{users[0]}";
        }
        var words = input is not null && source is "claude" or "codex" or "grok" ? Said(source, input) : [];
        var notes = BuildNotes(source, AbsPath(project), input, users, tools, words);
        var directory = HandoffDir();
        FsUtil.MakeDirs(directory);
        Cleanup(directory);
        var stamp = PyCompat.LocalFromUnix(Sys.Time()).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var path = Paths.Join(directory, $"{stamp}-{source}.md");
        WriteNotes(path, notes);
        return new JsonObject
        {
            ["schemaVersion"] = JsonOutput.SchemaVersion, ["path"] = path, ["source"] = source, ["transcript"] = input,
            ["chars"] = Length(notes),
        };
    }

    public static int Main(IReadOnlyList<string> argv)
    {
        var parser = new ArgParser("cswap handoff");
        parser.AddOption("--from", dest: "source", choices: Sources, required: true);
        parser.AddOption("--dir", required: true);
        parser.AddOption("--transcript");
        parser.AddFlag("--json");
        Args args;
        try { args = parser.Parse(argv); }
        catch (SystemExit)
        {
            Sys.Print(PyJson.Dumps(JsonOutput.ErrorEnvelope("HandoffError", "invalid arguments")));
            return 1;
        }
        JsonObject result;
        try { result = Run(args.Str("source")!, args.Str("dir")!, args.Str("transcript")); }
        catch (Exception e) when (e is HandoffError || Errors.IsOs(e))
        {
            Sys.Print(args.Bool("json") ? PyJson.Dumps(JsonOutput.ErrorEnvelope(e)) : $"error: {e.Message}");
            return 1;
        }
        Sys.Print(args.Bool("json") ? PyJson.Dumps(result) : result["path"].Str()!);
        return 0;
    }
}
