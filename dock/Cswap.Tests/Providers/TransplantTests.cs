// tests/test_transplant.py: made-up transcripts only; no network, no real CLI.
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class TransplantTests : IDisposable
{
    private const string Secret = "sk-ant-oat01-SYNTHETICabcdef123456";
    private readonly TestHome _home;
    private readonly IDisposable _use;
    private readonly string _project;

    public TransplantTests()
    {
        _home = new TestHome();
        _use = Sys.Use(_home.World);
        foreach (var name in new[] { "CODEX_HOME", "GROK_HOME", "CLAUDE_CONFIG_DIR" })
            _home.World.Env[name] = _home.In(name.ToLowerInvariant());
        _project = Path.Combine(_home.Cwd, "my.proj");
        Directory.CreateDirectory(_project);
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private string Write(string relative, params string[] lines)
    {
        var path = _home.In(relative.Split('/'));
        Kit.Jsonl(path, lines.Select(Kit.Json));
        return path;
    }

    private static List<JsonNode> Lines(string path) =>
        [.. File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(Kit.Json)];

    // One conversation per source: the request, a reply with a tool call, its result, and a final reply.
    private string Source(string source) => source switch
    {
        "claude" => Write("src/c.jsonl",
            """{"type": "user", "isMeta": true, "message": {"role": "user", "content": "<system-reminder>skip</system-reminder>"}}""",
            $$$"""{"type": "user", "message": {"role": "user", "content": "Build the parser, key {{{Secret}}}"}}""",
            """{"type": "assistant", "message": {"content": [{"type": "thinking", "thinking": "hidden"}, {"type": "text", "text": "Reading it."}, {"type": "tool_use", "id": "t1", "name": "Read", "input": {"file_path": "p.py"}}]}}""",
            """{"type": "user", "message": {"content": [{"type": "tool_result", "tool_use_id": "t1", "content": [{"type": "text", "text": "def parse(): pass"}]}]}}""",
            """{"type": "assistant", "message": {"content": [{"type": "text", "text": "Parser stub found."}]}}"""),
        "codex" => Write("src/rollout.jsonl",
            """{"type": "session_meta", "payload": {"id": "x", "cwd": "C:/w"}}""",
            """{"type": "response_item", "payload": {"type": "message", "role": "developer", "content": [{"type": "input_text", "text": "system stuff"}]}}""",
            """{"type": "response_item", "payload": {"type": "message", "role": "user", "content": [{"type": "input_text", "text": "# AGENTS.md instructions"}]}}""",
            $$$"""{"type": "response_item", "payload": {"type": "message", "role": "user", "content": [{"type": "input_text", "text": "Build the parser, key {{{Secret}}}"}]}}""",
            """{"type": "response_item", "payload": {"type": "reasoning", "summary": [], "encrypted_content": "zzz"}}""",
            """{"type": "response_item", "payload": {"type": "message", "role": "assistant", "content": [{"type": "output_text", "text": "Reading it."}]}}""",
            """{"type": "response_item", "payload": {"type": "function_call", "name": "shell", "arguments": "{\"command\":[\"cat\",\"p.py\"]}", "call_id": "c1"}}""",
            """{"type": "response_item", "payload": {"type": "function_call_output", "call_id": "c1", "output": "def parse(): pass"}}""",
            """{"type": "response_item", "payload": {"type": "message", "role": "assistant", "content": [{"type": "output_text", "text": "Parser stub found."}]}}"""),
        _ => Write("src/chat_history.jsonl",
            """{"type": "system", "content": "You are Grok"}""",
            """{"type": "user", "content": [{"type": "text", "text": "<user_info>OS</user_info>"}]}""",
            """{"type": "user", "content": [{"type": "text", "text": "<system-reminder>x</system-reminder>"}], "synthetic_reason": "system_reminder"}""",
            $$$"""{"type": "user", "content": [{"type": "text", "text": "<user_query>\nBuild the parser, key {{{Secret}}}\n</user_query>"}], "prompt_index": 0}""",
            """{"type": "reasoning", "summary": [], "encrypted_content": "zzz"}""",
            """{"type": "assistant", "content": "Reading it.", "tool_calls": [{"id": "c1", "name": "read_file", "arguments": "{\"target_file\":\"p.py\"}"}]}""",
            """{"type": "tool_result", "tool_call_id": "c1", "content": "def parse(): pass"}""",
            """{"type": "assistant", "content": "Parser stub found."}"""),
    };

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("grok")]
    public void EverySourceReadsAsRequestReplyToolCallAndResult(string source)
    {
        var events = Transplant.Events(source, Source(source));
        Assert.Equal(["user", "assistant", "call", "result", "assistant"], events.Select(e => e.Kind));
        Assert.StartsWith("Build the parser", events[0].Text);
        Assert.Contains("def parse(): pass", events[3].Text);
        Assert.DoesNotContain(events, e => new[] { "hidden", "zzz", "system stuff", "AGENTS" }.Any(e.Text.Contains));
    }

    [Theory]
    [InlineData("claude", "claude")]
    [InlineData("claude", "codex")]
    [InlineData("claude", "grok")]
    [InlineData("codex", "claude")]
    [InlineData("codex", "codex")]
    [InlineData("codex", "grok")]
    [InlineData("grok", "claude")]
    [InlineData("grok", "codex")]
    [InlineData("grok", "grok")]
    public void EachSourceLandsInEachTargetAsAlternatingTurnsWithoutSecrets(string source, string target)
    {
        var src = Source(source);
        var before = SHA256.HashData(File.ReadAllBytes(src));
        var r = Transplant.Run(source, target, _project, src, now: 1_800_000_000);
        Assert.Equal("transplant", r.Str("mode"));
        var args = ((JsonArray)r["args"]!).Select(a => a.Str()!).ToList();
        Assert.Equal(Transplant.Prompt, args[^1]);
        Assert.Equal([target == "codex" ? "resume" : "--resume", r.Str("sessionId")], args.Take(2));
        var path = r.Str("path");
        var text = File.ReadAllText(path);
        Assert.DoesNotContain(Secret, text);
        Assert.Contains("[redacted]", text);
        Assert.Contains("Build the parser", text);
        Assert.Contains("def parse(): pass", text);
        Assert.Contains("Parser stub found.", text);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(src))); // never changed
        var roles = target == "codex"
            ? Lines(path).Where(x => x.Get("type").Str() == "response_item").Select(x => x.Get("payload").Get("role").Str())
            : Lines(path).Select(x => x.Get("type").Str());
        Assert.Equal(["user", "assistant"], roles); // one request, one reply carrying the tool call and result
    }

    [Fact]
    public void AClaudeTargetIsAResumableChainUnderItsProjectFolder()
    {
        var r = Transplant.Run("grok", "claude", _project, Source("grok"));
        var sid = r.Str("sessionId");
        Assert.Equal(Paths.Join(_home.In("claude_config_dir"), "projects", Handoff.ProjectDirName(_project), sid + ".jsonl"), r.Str("path"));
        var records = Lines(r.Str("path"));
        Assert.Null(records[0].Get("parentUuid"));
        Assert.Equal(records[0].Get("uuid").Str(), records[1].Get("parentUuid").Str());
        Assert.All(records, x => Assert.Equal((sid, _project), (x.Get("sessionId").Str()!, x.Get("cwd").Str()!)));
        Assert.Equal("assistant", records[1].Get("message").Get("role").Str());
        var content = records[1].Get("message").Get("content")![0]!;
        Assert.Equal("text", content.Get("type").Str());
        Assert.Contains("[tool call] read_file", content.Get("text").Str());
    }

    [Fact]
    public void ACodexTargetIsADatedRolloutWithItsSessionMetaFirst()
    {
        var r = Transplant.Run("claude", "codex", _project, Source("claude"), now: 1_800_000_000);
        var path = r.Str("path");
        Assert.StartsWith("rollout-2027-01-15T", Path.GetFileName(path));
        Assert.EndsWith(r.Str("sessionId") + ".jsonl", path);
        Assert.StartsWith(Paths.Join(_home.In("codex_home"), "sessions", "2027", "01", "15"), path);
        var meta = Lines(path)[0];
        Assert.Equal("session_meta", meta.Get("type").Str());
        Assert.Equal(r.Str("sessionId"), meta.Get("payload").Get("id").Str());
        Assert.Equal(_project, meta.Get("payload").Get("cwd").Str());
    }

    [Fact]
    public void AGrokTargetHasItsSummaryUpdatesAndAModel()
    {
        var old = _home.In("grok_home", "sessions", "x", "old");
        _home.Write(Path.Combine(old, "chat_history.jsonl"), "");
        _home.Write(Path.Combine(old, "summary.json"), """{"current_model_id": "grok-9"}""");
        var r = Transplant.Run("codex", "grok", _project, Source("codex"));
        var folder = Path.GetDirectoryName(r.Str("path"))!;
        Assert.Equal(Paths.Join(_home.In("grok_home"), "sessions", Uri.EscapeDataString(_project), r.Str("sessionId")), folder);
        var summary = Kit.ReadJson(Path.Combine(folder, "summary.json"));
        Assert.Equal(r.Str("sessionId"), summary.Get("info").Get("id").Str());
        Assert.Equal(_project, summary.Get("info").Get("cwd").Str());
        Assert.Equal("grok-9", summary.Get("current_model_id").Str());
        Assert.StartsWith("Build the parser", summary.Get("generated_title").Str());
        Assert.Equal(["user_message_chunk", "agent_message_chunk"],
            Lines(Path.Combine(folder, "updates.jsonl")).Select(u => u.Get("params").Get("update").Get("sessionUpdate").Str()));
        Assert.StartsWith("<user_query>", Lines(r.Str("path"))[0].Get("content")![0]!.Get("text").Str());
        // Grok's own hand-off reader reads the transplanted session back
        Assert.StartsWith("Build the parser", Handoff.ParseGrok(r.Str("path")).Users[0]);
    }

    [Fact]
    public void AnAntigravityTargetGetsTheNotesWithTheWholeConversation()
    {
        var r = Transplant.Run("claude", "agy", _project, Source("claude"));
        Assert.Equal("file", r.Str("mode"));
        Assert.Null(r["sessionId"]);
        var text = FsUtil.ReadText(r.Str("path"));
        Assert.StartsWith("# Hand-off notes", text);
        Assert.Contains("## The whole earlier conversation", text);
        Assert.Contains("def parse(): pass", text);
        Assert.DoesNotContain(Secret, text);
    }

    [Fact]
    public void TheOldestTurnsAfterTheRequestDropToFit()
    {
        static JsonObject User(string text) => new()
        {
            ["type"] = "user",
            ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = $"<user_query>\n{text}\n</user_query>" }),
        };
        static JsonObject Reply(string text) => new() { ["type"] = "assistant", ["content"] = text };
        var records = new List<JsonNode> { User("FIRST REQUEST") };
        for (var i = 0; i < 30; i++)
        {
            records.Add(Reply($"reply {i} " + new string('x', 1000)));
            records.Add(User($"follow-up {i}"));
        }
        records.Add(Reply("LAST REPLY"));
        var src = _home.In("src", "chat_history.jsonl");
        Kit.Jsonl(src, records);
        var r = Transplant.Run("grok", "claude", _project, src, budget: 10_000);
        var turns = Lines(r.Str("path")).Select(x => (Type: x.Get("type").Str()!, Text: x.Get("type").Str() == "user"
            ? x.Get("message").Get("content").Str()! : x.Get("message").Get("content")![0]!.Get("text").Str()!)).ToList();
        Assert.StartsWith("FIRST REQUEST", turns[0].Text);
        Assert.Contains("earlier messages were left out", turns[0].Text);
        Assert.Equal(("assistant", "LAST REPLY"), turns[^1]);
        Assert.DoesNotContain(turns, t => t.Text.Contains("reply 0 "));
        Assert.Equal(Enumerable.Range(0, turns.Count).Select(i => i % 2 == 0 ? "user" : "assistant"), turns.Select(t => t.Type));
        Assert.True(turns.Sum(t => t.Text.Length) < 12_000);
    }

    [Fact]
    public void ASessionStoppedBeforeItsReplyEndsWithANote()
    {
        var src = Write("src/chat_history.jsonl", """{"type": "user", "content": [{"type": "text", "text": "<user_query>\nDo it\n</user_query>"}]}""");
        var r = Transplant.Run("grok", "codex", _project, src);
        Assert.Equal(["user", "assistant"], Lines(r.Str("path")).Where(x => x.Get("type").Str() == "response_item")
            .Select(x => x.Get("payload").Get("role").Str()));
    }

    /// <summary>A text cut in the middle of an emoji leaves half of it, which cannot be written as UTF-8.</summary>
    [Fact]
    public void HalfAnEmojiDoesNotStopTheMove()
    {
        var src = Source("claude");
        File.WriteAllText(src, File.ReadAllText(src).Replace("\"content\": \"", "\"content\": \"\\ud83d "));
        Assert.Contains("\\ud83d", File.ReadAllText(src));
        var r = Transplant.RunOrNotes("claude", "codex", _project, src);
        Assert.False(r.ContainsKey("fallback"), PyJson.Dumps(r));
        Transplant.RunOrNotes("claude", "agy", _project, src);
    }

    [Fact]
    public void AnyFailureFallsBackToTheHandOffNotes()
    {
        var src = Source("claude");
        File.WriteAllText(_home.World.Env["CODEX_HOME"], "a file where the folder should be");
        var r = Transplant.RunOrNotes("claude", "codex", _project, src);
        Assert.Equal("notes", r.Str("mode"));
        Assert.Empty((JsonArray)r["args"]!);
        Assert.NotEmpty(r.Str("fallback"));
        Assert.StartsWith("# Hand-off notes", FsUtil.ReadText(r.Str("path")));
    }

    [Fact]
    public void TheClaudeTargetWithoutAnAccountIsTheConfigDir()
    {
        Assert.Equal(Paths.GetClaudeConfigHome(), Transplant.ClaudeConfigDir(null));
        _home.World.Env.Remove("CLAUDE_CONFIG_DIR");
        _home.Claude.Managed(1, "a@example.com").Managed(2, "b@example.com").Live("a@example.com");
        Assert.Equal(Paths.GetClaudeConfigHome(), Transplant.ClaudeConfigDir("1")); // the active login: plain claude
    }

    [Fact]
    public void TheCommandPrintsJsonAndRefusesBadArguments()
    {
        _home.ClearOutput();
        Assert.Equal(0, Transplant.Main(["--from", "grok", "--to", "codex", "--dir", _project, "--transcript", Source("grok"), "--json"]));
        var result = PyJson.ParseObject(_home.Stdout)!;
        Assert.Equal("transplant", result.Str("mode"));
        Assert.Equal("codex", result.Str("target"));
        _home.ClearOutput();
        Assert.Equal(1, Transplant.Main(["--from", "nope", "--to", "codex", "--dir", "x", "--json"]));
        Assert.Equal("invalid arguments", Kit.ErrorMessage(PyJson.ParseObject(_home.Stdout)!));
    }

    [Fact]
    public void Uuid7IsTimeOrderedAndVersioned()
    {
        var (a, b) = (Transplant.Uuid7(1_800_000_000), Transplant.Uuid7(1_800_000_001));
        Assert.True(string.CompareOrdinal(a, b) < 0);
        Assert.Equal('7', a[14]);
        Assert.Contains(a[19], "89ab");
        Assert.Equal(36, a.Length);
    }
}
