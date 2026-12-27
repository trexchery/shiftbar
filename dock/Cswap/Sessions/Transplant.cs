// transplant.py: move a whole session from one CLI to another.
//
// `cswap transplant --from X --to Y --dir <folder> [--transcript FILE] [--account N] [--json]` carries a stopped
// conversation into another CLI as that CLI's own session, so the next agent resumes it natively and has the
// whole history. The source session is only read. The conversation is rewritten as plain user and assistant
// messages (tool calls and results become text), secrets are redacted, the oldest turns after the first request
// are dropped to fit, and an Antigravity target gets the hand-off notes with the whole conversation appended.
// Any failure falls back to the hand-off notes ("mode": "notes").
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class TransplantError(string message) : Exception(message);

internal static class Transplant
{
    public static readonly string[] Targets = ["claude", "codex", "grok", "agy"];
    // Characters the carried conversation may take, about 100k tokens: room for the target's own prompt and work.
    public const int Budget = 360000;
    public const int CallCap = 1500;
    public const int ResultCap = 3000;
    public const int TextCap = 40000;
    public const string Prompt = "You were carried over to this CLI because the previous one reached its usage limit. " +
                                 "Continue the task where the conversation above left off.";

    internal sealed record Event(string Kind, string Text);

    internal sealed class Turn(string role, string text)
    {
        public string Role { get; } = role;
        public string Text { get; set; } = text;
    }

    private static string Clip(string text, int n)
    {
        text = Handoff.Strip(text);
        return Handoff.Length(text) <= n ? text : Handoff.Head(text, n - 1) + "…";
    }

    // ---- reading: every source as events ("user" | "assistant" | "call" | "result", text) ------------

    private static List<string> ContentTexts(JsonNode? content, params string[] kinds)
    {
        if (content.Str() is { } only) return [only];
        var texts = new List<string>();
        foreach (var item in content as JsonArray ?? [])
        {
            if (item is not JsonObject it) continue;
            var type = it.Has("type") ? it.Get("type").Str() : "text";
            if (type is not null && kinds.Contains(type) && it.Get("text").Str() is { } text) texts.Add(text);
        }
        return texts;
    }

    private static List<string> MessageTexts(JsonNode? content) => ContentTexts(content, "text", "output_text", "input_text");

    private static Event Call(JsonNode? name, JsonNode? args)
    {
        var text = args.Str() ?? (args is not null ? PyJson.Dumps(args, ensureAscii: false) : "");
        return new("call", Handoff.Strip($"{(name.Truthy() ? ProviderFiles.PyStr(name) : "tool")} {Clip(text, CallCap)}"));
    }

    private static Event Result(JsonNode? content)
    {
        var texts = content.Str() is { } only ? [only] : ContentTexts(content, "text", "output_text", "input_text", "tool_result");
        if (texts.Count == 0 && content is not null && content.Str() is null && content is not JsonArray)
            texts = [PyJson.Dumps(content, ensureAscii: false)];
        return new("result", Clip(string.Join("\n", texts), ResultCap));
    }

    private static List<Event> EventsClaude(string path)
    {
        var events = new List<Event>();
        foreach (var record in Handoff.ReadJsonl(path))
        {
            var kind = record.Get("type").Str();
            if (kind is not ("user" or "assistant") || record.Get("isMeta").Truthy() || record.Get("isSidechain").Truthy()
                || record.Get("isApiErrorMessage").Truthy()) continue;
            var content = record.Get("message").Get("content");
            var items = content.Str() is { } only ? new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = only })
                : content as JsonArray;
            foreach (var item in items ?? [])
            {
                if (item is not JsonObject it) continue;
                var type = it.Get("type").Str();
                if (kind == "user" && type == "text")
                {
                    if (Handoff.UserText(it.Get("text")) is { } user) events.Add(new("user", user));
                }
                else if (kind == "user" && type == "tool_result") events.Add(Result(it.Get("content")));
                else if (kind == "assistant" && type == "text" && it.Get("text").Str() is { } said && Handoff.Strip(said).Length > 0)
                    events.Add(new("assistant", said));
                else if (kind == "assistant" && type == "tool_use") events.Add(Call(it.Get("name"), it.Get("input")));
            }
        }
        return events;
    }

    private static List<Event> EventsCodex(string path)
    {
        var events = new List<Event>();
        foreach (var record in Handoff.ReadJsonl(path))
        {
            if (record.Get("type").Str() != "response_item" || record.Get("payload") is not JsonObject p) continue;
            var kind = p.Get("type").Str();
            if (kind == "message" && p.Get("role").Str() == "user")
            {
                foreach (var text in MessageTexts(p.Get("content")))
                    if (Handoff.UserText(JsonValue.Create(text)) is { } user) events.Add(new("user", user));
            }
            else if (kind == "message" && p.Get("role").Str() == "assistant")
                events.AddRange(MessageTexts(p.Get("content")).Where(t => Handoff.Strip(t).Length > 0).Select(t => new Event("assistant", t)));
            else if (kind is "function_call" or "custom_tool_call")
                events.Add(Call(p.Get("name"), p.Has("arguments") ? p.Get("arguments") : p.Get("input")));
            else if (kind == "local_shell_call") events.Add(Call(JsonValue.Create("shell"), p.Get("action")));
            else if (kind is "function_call_output" or "custom_tool_call_output" or "local_shell_call_output")
            {
                var output = p.Get("output");
                if (output is JsonObject o && o.Has("content")) output = o.Get("content");
                events.Add(Result(output));
            }
        }
        return events;
    }

    private static List<Event> EventsGrok(string path)
    {
        var events = new List<Event>();
        foreach (var record in Handoff.ReadJsonl(path))
        {
            var kind = record.Get("type").Str();
            if (kind == "user" && !record.Get("synthetic_reason").Truthy())
            {
                foreach (var text in MessageTexts(record.Get("content")))
                    if (Handoff.UserText(JsonValue.Create(Handoff.GrokQuery(text))) is { } user) events.Add(new("user", user));
            }
            else if (kind == "assistant")
            {
                events.AddRange(MessageTexts(record.Get("content")).Where(t => Handoff.Strip(t).Length > 0).Select(t => new Event("assistant", t)));
                foreach (var item in record.Get("tool_calls") as JsonArray ?? [])
                    if (item is JsonObject call) events.Add(Call(call.Get("name"), call.Get("arguments")));
            }
            else if (kind == "tool_result") events.Add(Result(record.Get("content")));
        }
        return events;
    }

    internal static List<Event> Events(string source, string path) => source switch
    {
        "claude" => EventsClaude(path),
        "codex" => EventsCodex(path),
        "grok" => EventsGrok(path),
        _ => throw new KeyNotFoundException(source),
    };

    /// <summary>(source file, events oldest first, title). Antigravity keeps only its prompts readable.</summary>
    private static (string? Source, List<Event> Events, string Title) ReadEvents(string source, string project, string? transcript)
    {
        if (source == "agy")
        {
            var (history, prompts, title) = Handoff.ReadAgy(project, transcript);
            return (history, [.. prompts.Select(p => new Event("user", p))], title);
        }
        var path = string.IsNullOrEmpty(transcript) ? Handoff.Reader(source).Find(project) : Paths.Normalize(transcript);
        if (path is null || !ProviderFiles.IsFile(path)) throw new TransplantError("no recent session found for this folder");
        return (path, Events(source, path), "");
    }

    // ---- shaping: events into alternating turns, redacted and trimmed ----------------------------------

    /// <summary>Alternating turns, starting with the user: tool calls and results join the assistant's reply.</summary>
    private static List<Turn> TurnsOf(List<Event> events)
    {
        var turns = new List<(string Role, List<string> Pieces)>();
        foreach (var (kind, raw) in events)
        {
            var text = Handoff.Redact(raw); // before clipping, so a cut can't shorten a secret below the patterns' minimum length
            var role = kind == "user" ? "user" : "assistant";
            var piece = kind is "user" or "assistant" ? Clip(text, TextCap)
                : kind == "call" ? $"[tool call] {text}" : $"[tool result]\n{text}";
            if (turns.Count > 0 && turns[^1].Role == role) turns[^1].Pieces.Add(piece);
            else turns.Add((role, [piece]));
        }
        var result = turns.Select(t => new Turn(t.Role, string.Join("\n\n", t.Pieces))).ToList();
        if (result.Count > 0 && result[0].Role == "assistant")
            result.Insert(0, new Turn("user", "(The conversation's first request was not recorded.)"));
        return result;
    }

    /// <summary>
    /// Drops the oldest turns after the first request until the rest fits the budget: (turns, dropped). Turns drop
    /// in user+assistant pairs so the roles keep alternating.
    /// </summary>
    private static (List<Turn> Turns, int Dropped) Trim(List<Turn> turns, int budget)
    {
        long size = turns.Sum(t => (long)Handoff.Length(t.Text));
        if (size <= budget || turns.Count <= 2) return (turns, 0);
        var drop = 0;
        while (size > budget && turns.Count - 1 - drop > 2)
        {
            // an assistant reply and the user turn after it: the first request is still followed by a reply
            size -= Handoff.Length(turns[1 + drop].Text) + Handoff.Length(turns[2 + drop].Text);
            drop += 2;
        }
        var kept = turns.Take(1).Concat(turns.Skip(1 + drop)).ToList();
        if (size > budget) // one huge turn left: cut its middle
            foreach (var turn in kept)
            {
                var over = kept.Sum(x => (long)Handoff.Length(x.Text)) - budget;
                var length = Handoff.Length(turn.Text);
                if (over > 0 && length > over + 200) turn.Text = Handoff.Head(turn.Text, (int)(length - over - 100)) + "\n…(cut to fit)…";
            }
        return (kept, drop);
    }

    private static string Preamble(string source, string target, string project, int dropped, string title)
    {
        var note = dropped > 0
            ? $" {dropped.ToString(CultureInfo.InvariantCulture)} earlier messages were left out to fit this CLI's context; the first request is kept."
            : "";
        var named = title.Length > 0 ? $" (\"{title}\")" : "";
        return $"[Shiftbar] This conversation{named} was carried over from a {Handoff.Title(source)} session in {project} that stopped " +
               $"at a usage limit, and continues here in {Handoff.Title(target)}. The earlier agent's tool calls and their results " +
               $"are shown as text: they ran in that other CLI, so re-read files before relying on them.{note}";
    }

    private static List<Turn> Shape(string source, string target, string project, List<Event> events, string title, int budget)
    {
        var (turns, dropped) = Trim(TurnsOf(events), budget);
        if (turns.Count == 0) throw new TransplantError("the transcript had no readable messages");
        // The request first, so the target's session list shows the task; then where the conversation came from.
        turns[0].Text += "\n\n---\n\n" + Preamble(source, target, project, dropped, title);
        if (turns[^1].Role == "user") // stopped before it answered: the resume prompt must not be a second user turn in a row
            turns.Add(new Turn("assistant", "(Stopped here by the usage limit, before answering.)"));
        return turns;
    }

    // ---- writing: each target's own session format -----------------------------------------------------

    internal static string Uuid7(double? now = null)
    {
        var ms = (UInt128)(ulong)((now is { } n && n != 0 ? n : Sys.Time()) * 1000);
        UInt128 r = 0;
        foreach (var b in RandomNumberGenerator.GetBytes(10)) r = (r << 8) | b;
        var v = (ms << 80) | ((UInt128)0x7 << 76) | (((r >> 64) & 0xFFF) << 64) | ((UInt128)0b10 << 62)
                | (r & (((UInt128)1 << 62) - 1));
        var hex = ((ulong)(v >> 64)).ToString("x16", CultureInfo.InvariantCulture) + ((ulong)v).ToString("x16", CultureInfo.InvariantCulture);
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    private static string Iso(double t) =>
        PyCompat.UtcFromUnix(t).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static void WriteLines(string path, IEnumerable<JsonObject> records)
    {
        var full = Paths.FromCwd(path);
        FsUtil.MakeDirs(Paths.Parent(full));
        var temp = full + ".tmp";
        Sys.CheckPath(temp);
        var utf8 = new UTF8Encoding(false); // half an emoji, left by a cut text, becomes U+FFFD
        try
        {
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
                foreach (var record in records)
                    file.Write(utf8.GetBytes(PyJson.Dumps(record, ensureAscii: false) + "\n"));
            FsUtil.Replace(temp, full); // the target CLI never reads a half-written session
        }
        catch
        {
            try { FsUtil.Unlink(temp); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
    }

    /// <summary>The config dir `cswap run N` gives Claude Code for account N: the default one when N is the active login.</summary>
    internal static string ClaudeConfigDir(string? account)
    {
        if (string.IsNullOrEmpty(account)) return Paths.GetClaudeConfigHome();
        var switcher = new ClaudeAccountSwitcher();
        var (number, email, org) = switcher.ResolveAccount(account);
        if (switcher.GetCurrentAccount() == (email, org) && string.IsNullOrEmpty(Sys.Env("CLAUDE_CONFIG_DIR")))
            return Paths.GetClaudeConfigHome();
        return Session.SessionDirFor(switcher.BackupDir, number, email);
    }

    private static (string Id, string Path) WriteClaude(List<Turn> turns, string project, string configDir, double now)
    {
        var sid = Guid.NewGuid().ToString("D");
        string? parent = null;
        var records = new List<JsonObject>();
        for (var i = 0; i < turns.Count; i++)
        {
            var (role, text) = (turns[i].Role, turns[i].Text);
            var id = Guid.NewGuid().ToString("D");
            var record = new JsonObject
            {
                ["parentUuid"] = parent, ["isSidechain"] = false, ["type"] = role, ["uuid"] = id, ["timestamp"] = Iso(now + i * 0.001),
                ["userType"] = "external", ["entrypoint"] = "cli", ["cwd"] = project, ["sessionId"] = sid,
            };
            record["message"] = role == "user"
                ? new JsonObject { ["role"] = "user", ["content"] = text }
                : new JsonObject
                {
                    ["id"] = "msg_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant(),
                    ["type"] = "message", ["role"] = "assistant", ["model"] = "<synthetic>",
                    ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["stop_reason"] = "end_turn", ["stop_sequence"] = null,
                    ["usage"] = new JsonObject { ["input_tokens"] = 0, ["output_tokens"] = 0 },
                };
            records.Add(record);
            parent = id;
        }
        var path = Paths.Join(configDir, "projects", Handoff.ProjectDirName(project), $"{sid}.jsonl");
        WriteLines(path, records);
        return (sid, path);
    }

    private static (string Id, string Path) WriteCodex(List<Turn> turns, string project, string home, double now)
    {
        var sid = Uuid7(now);
        var ts = Iso(now);
        var records = new List<JsonObject>
        {
            new()
            {
                ["timestamp"] = ts, ["type"] = "session_meta",
                ["payload"] = new JsonObject
                {
                    ["id"] = sid, ["timestamp"] = ts, ["cwd"] = project, ["originator"] = "codex_cli_rs", ["cli_version"] = "0.0.0",
                    ["source"] = "cli", ["model_provider"] = "openai",
                },
            },
        };
        foreach (var turn in turns)
        {
            var kind = turn.Role == "user" ? "input_text" : "output_text";
            records.Add(new JsonObject
            {
                ["timestamp"] = ts, ["type"] = "response_item",
                ["payload"] = new JsonObject
                {
                    ["type"] = "message", ["role"] = turn.Role,
                    ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = kind, ["text"] = turn.Text }),
                },
            });
            records.Add(new JsonObject
            {
                ["timestamp"] = ts, ["type"] = "event_msg",
                ["payload"] = turn.Role == "user"
                    ? new JsonObject { ["type"] = "user_message", ["message"] = turn.Text, ["images"] = new JsonArray() }
                    : new JsonObject { ["type"] = "agent_message", ["message"] = turn.Text },
            });
        }
        var day = PyCompat.UtcFromUnix(now);
        var path = Paths.Join(home, "sessions", day.ToString("yyyy", CultureInfo.InvariantCulture),
            day.ToString("MM", CultureInfo.InvariantCulture), day.ToString("dd", CultureInfo.InvariantCulture),
            $"rollout-{day.ToString("yyyy-MM-dd'T'HH-mm-ss", CultureInfo.InvariantCulture)}-{sid}.jsonl");
        WriteLines(path, records);
        return (sid, path);
    }

    /// <summary>The model the newest Grok session used (a resumed session must name one), else Grok's general model.</summary>
    private static string GrokModel(string home)
    {
        var summaries = new List<string>();
        foreach (var folder in ProviderFiles.Entries(Paths.Join(home, "sessions")))
            foreach (var session in ProviderFiles.Entries(folder))
            {
                var summary = Paths.Join(session, "summary.json");
                if (Paths.Exists(Paths.FromCwd(summary))) summaries.Add(summary);
            }
        JsonNode? model = null;
        if (Handoff.Newest(summaries) is { } newest)
        {
            try
            {
                var data = PyJson.Parse(FsUtil.ReadText(Paths.FromCwd(newest))) as JsonObject
                           ?? throw new InvalidOperationException("summary.json is not an object");
                model = data.Get("current_model_id");
            }
            catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { }
        }
        return model.Str() is { Length: > 0 } name ? name : "grok-build";
    }

    /// <summary>urllib.parse.quote(text, safe="").</summary>
    private static string Quote(string text)
    {
        var sb = new StringBuilder();
        foreach (var b in new UTF8Encoding(false, true).GetBytes(text))
            if (char.IsAsciiLetterOrDigit((char)b) || (char)b is '_' or '.' or '-' or '~') sb.Append((char)b);
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private static (string Id, string Path) WriteGrok(List<Turn> turns, string project, string home, double now, string title)
    {
        var sid = Uuid7(now);
        var folder = Paths.Join(home, "sessions", Quote(project), sid);
        var chat = new List<JsonObject>();
        var updates = new List<JsonObject>();
        var prompt = 0;
        for (var i = 0; i < turns.Count; i++)
        {
            var (role, text) = (turns[i].Role, turns[i].Text);
            var ms = (long)(now * 1000) + i;
            JsonObject update;
            if (role == "user")
            {
                chat.Add(new JsonObject
                {
                    ["type"] = "user",
                    ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = $"<user_query>\n{text}\n</user_query>" }),
                    ["prompt_index"] = prompt,
                });
                update = new JsonObject
                {
                    ["sessionUpdate"] = "user_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
                    ["_meta"] = new JsonObject { ["promptIndex"] = prompt },
                };
                prompt++;
            }
            else
            {
                chat.Add(new JsonObject { ["type"] = "assistant", ["content"] = text });
                update = new JsonObject { ["sessionUpdate"] = "agent_message_chunk", ["content"] = new JsonObject { ["type"] = "text", ["text"] = text } };
            }
            updates.Add(new JsonObject
            {
                ["timestamp"] = ms / 1000, ["timestamp_us"] = ms * 1000, ["method"] = "session/update",
                ["params"] = new JsonObject
                {
                    ["sessionId"] = sid, ["update"] = update,
                    ["_meta"] = new JsonObject { ["eventId"] = $"{sid}-{i.ToString(CultureInfo.InvariantCulture)}", ["agentTimestampMs"] = ms },
                },
            });
        }
        WriteLines(Paths.Join(folder, "chat_history.jsonl"), chat);
        WriteLines(Paths.Join(folder, "updates.jsonl"), updates);
        var iso = Iso(now);
        var summary = new JsonObject
        {
            ["info"] = new JsonObject { ["id"] = sid, ["cwd"] = project }, ["session_summary"] = title, ["created_at"] = iso,
            ["updated_at"] = iso, ["last_active_at"] = iso, ["num_messages"] = chat.Count, ["num_chat_messages"] = chat.Count,
            ["chat_format_version"] = 1, ["current_model_id"] = GrokModel(home), ["next_trace_turn"] = prompt,
            ["generated_title"] = title, ["grok_home"] = home,
        };
        var temp = Paths.FromCwd(Paths.Join(folder, "summary.json.tmp"));
        File.WriteAllBytes(temp, ProviderFiles.TextBytes(PyJson.Dumps(summary, indent: 2, ensureAscii: false)));
        // written last: the session shows up only once complete
        FsUtil.Replace(temp, Paths.FromCwd(Paths.Join(folder, "summary.json")));
        return (sid, Paths.Join(folder, "chat_history.jsonl"));
    }

    private static string Markdown(List<Turn> turns) =>
        string.Join("\n\n", turns.Select(t => $"### {(t.Role == "user" ? "User" : "Agent")}\n\n{t.Text}"));

    private static List<string> ResumeArgs(string target, string sid) =>
        target == "codex" ? ["resume", sid, Prompt] : ["--resume", sid, Prompt];

    private static string TitleOf(List<Turn> turns, string fallback)
    {
        if (fallback.Length > 0) return fallback;
        var first = turns.Count > 0 ? turns[0].Text : "";
        var cut = first.LastIndexOf("\n\n---\n\n", StringComparison.Ordinal);
        if (cut >= 0) first = first[..cut];
        var title = Handoff.Head(Handoff.Squeeze(first), 60);
        return title.Length > 0 ? title : "Carried over";
    }

    public static JsonObject Run(string source, string target, string project, string? transcript = null, string? account = null,
        double? now = null, int budget = Budget)
    {
        if (!ProviderFiles.IsDirectory(project)) throw new TransplantError($"folder not found: {project}");
        project = Handoff.AbsPath(project);
        var at = now is { } n && n != 0 ? n : Sys.Time();
        var (input, events, title) = ReadEvents(source, project, transcript);
        var turns = Shape(source, target, project, events, title, budget);
        var result = new JsonObject
        {
            ["schemaVersion"] = JsonOutput.SchemaVersion, ["mode"] = "transplant", ["source"] = source, ["target"] = target,
            ["transcript"] = input, ["messages"] = turns.Count,
        };
        if (target == "agy")
        {
            var notes = Handoff.Run(source, project, transcript);
            var path = notes["path"].Str()!;
            var text = FsUtil.ReadText(path) + "\n\n## The whole earlier conversation\n\n" + Handoff.Redact(Markdown(turns)) + "\n";
            Handoff.WriteNotes(path, text);
            result["mode"] = "file";
            result["path"] = path;
            result["sessionId"] = null;
            result["args"] = new JsonArray();
            return result;
        }
        var (sid, written) = target switch
        {
            "claude" => WriteClaude(turns, project, ClaudeConfigDir(account), at),
            "codex" => WriteCodex(turns, project, Codex.CodexHome(), at),
            _ => WriteGrok(turns, project, Grok.GrokHome(), at, TitleOf(turns, title)),
        };
        result["sessionId"] = sid;
        result["path"] = written;
        result["args"] = PyJson.Strings(ResumeArgs(target, sid));
        return result;
    }

    /// <summary>The transplant, else hand-off notes ("mode": "notes", with why in "fallback").</summary>
    public static JsonObject RunOrNotes(string source, string target, string project, string? transcript = null, string? account = null)
    {
        try { return Run(source, target, project, transcript, account); }
        catch (Exception e) when (!Errors.IsFlow(e)) // any failure: the notes still carry the work over
        {
            var notes = Handoff.Run(source, project, transcript);
            notes["mode"] = "notes";
            notes["target"] = target;
            notes["sessionId"] = null;
            notes["args"] = new JsonArray();
            notes["fallback"] = Handoff.Head(Handoff.Redact($"{Errors.PyName(e)}: {e.Message}"), 300);
            return notes;
        }
    }

    public static int Main(IReadOnlyList<string> argv)
    {
        var parser = new ArgParser("cswap transplant");
        parser.AddOption("--from", dest: "source", choices: Handoff.Sources, required: true);
        parser.AddOption("--to", dest: "target", choices: Targets, required: true);
        parser.AddOption("--dir", required: true);
        parser.AddOption("--transcript");
        parser.AddOption("--account", help: "Claude target: the account `cswap run` will start it on");
        parser.AddFlag("--json");
        Args args;
        try { args = parser.Parse(argv); }
        catch (SystemExit)
        {
            Sys.Print(PyJson.Dumps(JsonOutput.ErrorEnvelope("TransplantError", "invalid arguments")));
            return 1;
        }
        JsonObject result;
        try
        {
            result = RunOrNotes(args.Str("source")!, args.Str("target")!, args.Str("dir")!, args.Str("transcript"), args.Str("account"));
        }
        catch (Exception e) when (e is HandoffError or TransplantError || Errors.IsOs(e))
        {
            Sys.Print(args.Bool("json") ? PyJson.Dumps(JsonOutput.ErrorEnvelope(e)) : $"error: {e.Message}");
            return 1;
        }
        Sys.Print(args.Bool("json") ? PyJson.Dumps(result) : result["path"].Str()!);
        return 0;
    }
}
