// providers/_stops.py: sessions of the other CLIs that stopped at a usage limit (read-only).
//
// - Codex: its session file ($CODEX_HOME/sessions/**/rollout-*.jsonl) ends a turn with task_complete whose
//   error.codex_error_info is usage_limit_exceeded.
// - Grok Build: $GROK_HOME/logs/unified.jsonl logs shell.turn.inference_failed with status 402.
// - Antigravity: each process logs to ~/.gemini/antigravity-cli/log/cli-*.log; a limit is RESOURCE_EXHAUSTED.
//
// A stop counts only while it is the session's last word. live says whether the session's process still runs
// (null: cannot tell).
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

internal static partial class ProviderStops
{
    public const double WindowS = 24 * 3600;
    public const int SchemaVersion = 1;

    private static string Iso(double ts) => PyCompat.IsoFormatUtc(PyCompat.UtcFromUnix(ts)).Replace("+00:00", "Z");

    private static double? ParseIso(JsonNode? text) =>
        text.Str() is { Length: > 0 } s ? PyCompat.FromIsoFormat(s.Replace("Z", "+00:00"))?.Timestamp : null;

    private static bool Recent(string path, double now, double window) => ProviderFiles.Mtime(path) is { } m && now - m <= window;

    private static IEnumerable<JsonObject> Records(string path)
    {
        foreach (var line in ProviderFiles.Lines(path))
            if (PyJson.TryParse(line, out var node) && node is JsonObject o)
                yield return o;
    }

    private static JsonObject Stop(JsonNode? sessionId, JsonNode? cwd, double at, double? resets, JsonNode? message, string? transcript,
        long? pid, bool? live) => new()
    {
        ["sessionId"] = sessionId.Clone(), ["cwd"] = cwd.Clone(), ["stoppedAt"] = Iso(at), ["resetsAt"] = resets is { } r ? Iso(r) : null,
        ["message"] = message.Clone(), ["transcript"] = transcript, ["pid"] = pid, ["live"] = live,
    };

    // ---- Codex -------------------------------------------------------------------------------

    [GeneratedRegex(@"(^|/)codex(\s|$)")]
    private static partial Regex CodexProgram();

    /// <summary>
    /// Command lines of interactive codex processes (the desktop app's app-server and helpers excluded); null
    /// when they cannot be listed.
    /// </summary>
    internal static List<string>? CodexCliCmdlines()
    {
        var spec = Sys.IsWindows
            ? new ProcessSpec("powershell", "-NoProfile", "-NonInteractive", "-Command",
                "Get-CimInstance Win32_Process -Filter \"Name='codex.exe'\" | ForEach-Object { $_.CommandLine }") { TimeoutS = 20 }
            : new ProcessSpec("ps", "-axo", "command=") { TimeoutS = 10 };
        string output;
        try { output = Sys.World.Processes.Run(spec).Stdout; }
        catch (Exception e) when (e is ProcessTimeout || Errors.IsOs(e)) { return null; }
        var lines = output.Split('\n').Where(l => Sys.IsWindows ? l.Trim().Length > 0 : CodexProgram().IsMatch(l));
        string[] skip = ["app-server", " mcp", "exec ", "proto", "login"];
        return [.. lines.Where(l => !skip.Any(s => l.Contains(s, StringComparison.Ordinal)))];
    }

    /// <summary>Path.rglob: the matching files of a folder, then its folders (links not followed).</summary>
    private static IEnumerable<string> Rollouts(string folder, int depth = 0)
    {
        foreach (var entry in ProviderFiles.Entries(folder))
        {
            var name = Paths.Name(entry);
            if (ProviderFiles.IsDirectory(entry))
            {
                if (depth < 40 && new DirectoryInfo(Paths.FromCwd(entry)).LinkTarget is null)
                    foreach (var found in Rollouts(entry, depth + 1)) yield return found;
            }
            else if (name.Length >= 14 && name.StartsWith("rollout-", Comparison) && name.EndsWith(".jsonl", Comparison)) yield return entry;
        }
    }

    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static List<JsonObject> ScanCodex(double? now = null, double window = WindowS, Func<List<string>?>? cmdlines = null,
        double since = 0)
    {
        var at = now ?? Sys.Time();
        var root = Paths.Join(Codex.CodexHome(), "sessions");
        var stops = new List<JsonObject>();
        foreach (var file in ProviderFiles.IsDirectory(root) ? Rollouts(root) : [])
        {
            if (!Recent(file, at, window)) continue;
            JsonNode? sid = null, cwd = null;
            (double? At, JsonNode? Message)? stop = null;
            try
            {
                foreach (var d in Records(file))
                {
                    var payload = d.Get("payload") as JsonObject ?? new JsonObject();
                    var type = d.Get("type").Str();
                    if (type == "session_meta")
                    {
                        sid = payload.Get("session_id").Truthy() ? payload.Get("session_id") : payload.Get("id").Truthy() ? payload.Get("id") : sid;
                        cwd = payload.Get("cwd").Truthy() ? payload.Get("cwd") : cwd;
                    }
                    else if (type == "turn_context" && payload.Get("cwd").Truthy()) cwd = payload.Get("cwd");
                    else if (type == "event_msg")
                    {
                        var kind = payload.Get("type").Str();
                        var error = payload.Get("error") as JsonObject;
                        var failed = error is { Count: > 0 };
                        if (kind == "task_complete" && failed && error.Get("codex_error_info").Str() == "usage_limit_exceeded")
                            stop = (ParseIso(d.Get("timestamp")),
                                error.Get("message").Truthy() ? error.Get("message") : JsonValue.Create("usage limit"));
                        else if (kind is "task_started" or "user_message" || (kind == "task_complete" && !failed))
                            stop = null; // carried on after it
                    }
                }
            }
            catch (Exception e) when (Errors.IsOs(e)) { continue; }
            if (stop is { At: { } stopped } s && stopped != 0 && sid.Truthy() && cwd.Truthy() && at - stopped <= window)
                stops.Add(Stop(sid, cwd, stopped, null, s.Message, file, null, null));
        }
        var fresh = stops.Where(s => (ParseIso(s["stoppedAt"]) ?? 0) >= since).ToList();
        if (fresh.Count > 0) // listing processes costs a second: only for stops the tray may act on
        {
            var lines = (cmdlines ?? CodexCliCmdlines)();
            foreach (var s in fresh)
            {
                if (lines is null) s["live"] = null;
                else if (lines.Count == 0) s["live"] = false;
                else if (lines.Any(l => l.Contains(ProviderFiles.PyStr(s["sessionId"]), StringComparison.Ordinal))) s["live"] = true;
                // else: some codex runs but it does not name this session: cannot tell (null)
            }
        }
        return stops;
    }

    // ---- Grok Build ----------------------------------------------------------------------------

    private static string? GrokSessionDir(string sid)
    {
        var root = Paths.Join(Grok.GrokHome(), "sessions");
        if (!ProviderFiles.IsDirectory(root) || sid.IndexOfAny(['/', '\\']) >= 0 || sid is "." or "..") return null;
        foreach (var folder in ProviderFiles.Entries(root))
            if (ProviderFiles.IsDirectory(folder) && Paths.Exists(Paths.FromCwd(Paths.Join(folder, sid))))
                return Paths.Join(folder, sid);
        return null;
    }

    /// <summary>urllib.parse.unquote.</summary>
    internal static string Unquote(string text)
    {
        if (!text.Contains('%')) return text;
        var result = new StringBuilder();
        var bytes = new List<byte>();
        void Flush()
        {
            if (bytes.Count == 0) return;
            result.Append(Encoding.UTF8.GetString([.. bytes]));
            bytes.Clear();
        }
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length && char.IsAsciiHexDigit(text[i + 1]) && char.IsAsciiHexDigit(text[i + 2]))
            {
                bytes.Add(byte.Parse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                i += 2;
                continue;
            }
            Flush();
            result.Append(text[i]);
        }
        Flush();
        return result.ToString();
    }

    internal static List<JsonObject> ScanGrok(double? now = null, double window = WindowS, Func<long, bool>? alive = null, double since = 0)
    {
        alive ??= ProcessDetection.IsPidAlive;
        var at = now ?? Sys.Time();
        var log = Paths.Join(Grok.GrokHome(), "logs", "unified.jsonl");
        if (!ProviderFiles.IsFile(log)) return [];
        var last = new List<(string Key, JsonNode Sid, double? At, JsonNode? Pid, string Message)>(); // in insertion order
        var cwds = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
        try
        {
            foreach (var d in Records(log))
            {
                if (d.Get("sid") is not { } sid || !sid.Truthy()) continue;
                var key = PyJson.Dumps(sid);
                var ctx = d.Get("ctx") as JsonObject ?? new JsonObject();
                if (ctx.Get("cwd").Truthy()) cwds[key] = ctx.Get("cwd")!;
                var msg = d.Get("msg").Str();
                var index = last.FindIndex(s => s.Key == key);
                if (msg == "shell.turn.inference_failed"
                    && (ctx.Get("status_code").Num() == 402
                        || (ctx.Has("message") ? ProviderFiles.PyStr(ctx.Get("message")) : "").ToLowerInvariant().Contains("exhausted")))
                {
                    var message = ctx.Get("message").Truthy() ? ProviderFiles.PyStr(ctx.Get("message")) : "usage balance exhausted";
                    var entry = (key, sid, ParseIso(d.Get("ts")), d.Get("pid"), message);
                    if (index < 0) last.Add(entry);
                    else last[index] = entry;
                }
                else if (msg == "shell.turn.inference_done" && index >= 0) last.RemoveAt(index); // a later turn went through
            }
        }
        catch (Exception e) when (Errors.IsOs(e)) { return []; }
        var stops = new List<JsonObject>();
        foreach (var s in last)
        {
            if (s.At is not { } stopped || stopped == 0 || at - stopped > window) continue;
            var directory = GrokSessionDir(ProviderFiles.PyStr(s.Sid));
            var cwd = cwds.GetValueOrDefault(s.Key)
                      ?? (directory is null ? null : JsonValue.Create(Unquote(Paths.Name(Paths.Parent(directory)))));
            if (!cwd.Truthy()) continue;
            var pid = s.Pid.Int();
            var transcript = directory is null ? null : Paths.Join(directory, "chat_history.jsonl");
            stops.Add(Stop(s.Sid, cwd, stopped, null, JsonValue.Create(s.Message),
                transcript is not null && ProviderFiles.IsFile(transcript) ? transcript : null,
                pid, pid is { } p && p != 0 ? alive(p) : null));
        }
        return stops;
    }

    // ---- Antigravity ---------------------------------------------------------------------------

    private static string AgyDir() => Paths.Join(Sys.Home, ".gemini", "antigravity-cli");

    [GeneratedRegex(@"^[IWEF]([0-9]{2})([0-9]{2}) ([0-9]{2}):([0-9]{2}):([0-9]{2})")]
    private static partial Regex Glog();
    [GeneratedRegex(@"Resets in (?:([0-9]+)h)?(?:([0-9]+)m)?(?:([0-9]+)s)?")]
    private static partial Regex Resets();
    [GeneratedRegex("cascade(?:_id)?[:= \"]+([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})")]
    private static partial Regex Cascade();
    [GeneratedRegex("\\bworkspace ([A-Za-z]:\\\\[^\\s\"]+|/[^\\s\"]+)")]
    private static partial Regex Workspace();
    [GeneratedRegex("^cli-([0-9]{4})([0-9]{2})([0-9]{2})_")]
    private static partial Regex LogDay();

    /// <summary>Whether a running agy holds the presence lock. On Windows a free lock can be renamed.</summary>
    internal static bool LockHeld(string path)
    {
        if (!Paths.Exists(path)) return false;
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                using var held = new FileLock(path, 0);
                return !held.Acquire();
            }
            catch (Exception e) when (Errors.IsOs(e)) { return false; }
        }
        var probe = path + ".probe";
        try { Rename(path, probe); }
        catch (Exception e) when (Errors.IsOs(e)) { return true; }
        try { Rename(probe, path); }
        catch (Exception e) when (Errors.IsOs(e)) { }
        return false;

        static void Rename(string from, string to)
        {
            Sys.CheckPath(from);
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
        }
    }

    internal static List<JsonObject> ScanAgy(double? now = null, double window = WindowS, Func<string, bool>? held = null, double since = 0)
    {
        held ??= LockHeld;
        var at = now ?? Sys.Time();
        var logs = Paths.Join(AgyDir(), "log");
        if (!ProviderFiles.IsDirectory(logs)) return [];
        var stops = new List<(string Cascade, string Workspace, double At, double? Resets)>(); // in insertion order
        var files = ProviderFiles.Sorted(ProviderFiles.Entries(logs).Where(f =>
            Paths.Name(f) is var n && n.Length >= 8 && n.StartsWith("cli-", Comparison) && n.EndsWith(".log", Comparison)));
        foreach (var file in files)
        {
            if (!Recent(file, at, window)) continue;
            var day = LogDay().Match(Paths.Name(file));
            var year = day.Success ? int.Parse(day.Groups[1].Value, CultureInfo.InvariantCulture) : PyCompat.LocalFromUnix(Sys.Time()).Year;
            string? cascade = null, workspace = null;
            try
            {
                foreach (var line in ProviderFiles.Lines(file))
                {
                    if (Cascade().Match(line) is { Success: true } c) cascade = c.Groups[1].Value;
                    if (Workspace().Match(line) is { Success: true } w) workspace = w.Groups[1].Value;
                    if (!line.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal)
                        && !line.Contains("ResourceExhausted", StringComparison.Ordinal)) continue;
                    var t = Glog().Match(line);
                    if (!(t.Success && cascade is not null && workspace is not null)) continue;
                    int G(int i) => int.Parse(t.Groups[i].Value, CultureInfo.InvariantCulture);
                    double stamp;
                    try { stamp = PyCompat.LocalToUnix(new DateTime(year, G(1), G(2), G(3), G(4), G(5))); }
                    catch (ArgumentOutOfRangeException) { continue; }
                    var r = Resets().Match(line);
                    double? resets = null;
                    if (r.Success && (r.Groups[1].Success || r.Groups[2].Success || r.Groups[3].Success))
                    {
                        double N(int i) => r.Groups[i].Success ? double.Parse(r.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
                        resets = stamp + N(1) * 3600 + N(2) * 60 + N(3);
                    }
                    var entry = (cascade, workspace, stamp, resets);
                    var index = stops.FindIndex(s => s.Cascade == cascade);
                    if (index < 0) stops.Add(entry);
                    else stops[index] = entry;
                }
            }
            catch (Exception e) when (Errors.IsOs(e)) { }
        }
        var result = new List<JsonObject>();
        foreach (var s in stops)
        {
            if (at - s.At > window) continue;
            if (s.Resets is { } r && r != 0 && r <= at) continue; // the quota came back: nothing stopped any more
            var live = held(Paths.Join(AgyDir(), "presence", $"{s.Cascade}.lock"));
            var conversation = Paths.Join(AgyDir(), "conversations", $"{s.Cascade}.db"); // the hand-off reads its prompts by id
            result.Add(Stop(JsonValue.Create(s.Cascade), JsonValue.Create(s.Workspace), s.At, s.Resets is { } x && x != 0 ? x : null,
                JsonValue.Create("Individual quota reached"), ProviderFiles.IsFile(conversation) ? conversation : null, null, live));
        }
        return result;
    }

    /// <summary>provider "codex" | "grok" | "agy"; since: older stops are listed without the liveness check.</summary>
    public static JsonObject CmdStops(string provider, double since = 0)
    {
        var stops = provider switch
        {
            "codex" => ScanCodex(since: since),
            "grok" => ScanGrok(since: since),
            "agy" => ScanAgy(since: since),
            _ => [],
        };
        var sorted = stops.OrderBy(s => s["stoppedAt"].Str(), StringComparer.Ordinal).Select(s => (JsonNode?)s);
        return new JsonObject { ["schemaVersion"] = SchemaVersion, ["provider"] = provider, ["stops"] = PyJson.Arr(sorted) };
    }
}
