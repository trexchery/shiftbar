// tests/test_handoff.py: made-up transcripts only; no network.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap.Tests;

public class HandoffTests : IDisposable
{
    private readonly TestHome _home;
    private readonly IDisposable _use;
    private readonly string _project;

    internal static readonly string[] Secrets =
    [
        "sk-ant-oat01-SYNTHETICabcdef123456", "Bearer SYNTHETICtoken1234567890", "sk-SYNTHETICopenaikey1234567890",
        "xai-SYNTHETICgrokkey1234567890", "eyJhbGciOiJub25lIn0.eyJzdWIiOiJzeW50aGV0aWMifQ.c2ln",
        "ghp_SYNTHETICgithubtoken0123456789", "github_pat_SYNTHETIC_finegrained_0123", "AKIAIOSFODNN7EXAMPLE",
        "xoxb-SYNTHETIC-slack-token", "AIzaSYNTHETICgooglekey0123456789ab", "sk_live_SYNTHETICstripe12345",
        "-----BEGIN RSA PRIVATE KEY-----\nSYNTHETICkeymaterial\n-----END RSA PRIVATE KEY-----",
    ];

    public HandoffTests()
    {
        _home = new TestHome();
        _use = Sys.Use(_home.World);
        _project = Path.Combine(_home.Cwd, "my.proj");
        Directory.CreateDirectory(_project);
    }

    public void Dispose()
    {
        _use.Dispose();
        _home.Dispose();
    }

    private static DateTime Ago(double seconds) => DateTime.UtcNow.AddSeconds(-seconds);

    private static JsonObject User(JsonNode content) => new() { ["type"] = "user", ["message"] = new JsonObject { ["content"] = content } };

    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    private static JsonObject ToolUse(string name, JsonObject input) => new() { ["type"] = "tool_use", ["name"] = name, ["input"] = input };

    private static JsonObject Assistant(params JsonNode[] content) =>
        new() { ["type"] = "assistant", ["message"] = new JsonObject { ["content"] = PyJson.Arr(content) } };

    private static List<JsonNode> ClaudeRecords(string first = "Build the parser", params string[] extra) =>
    [
        User("<system-reminder>ignore</system-reminder>"),
        User(first),
        Assistant(Text("ok"), ToolUse("Edit", new JsonObject { ["file_path"] = "src/parser.py", ["old_string"] = "x" }),
            ToolUse("Bash", new JsonObject { ["command"] = "pytest -q" })),
        User(new JsonArray((JsonNode)new JsonObject { ["type"] = "tool_result", ["content"] = "TOOL OUTPUT" })),
        .. extra.Select(t => User(new JsonArray((JsonNode)Text(t)))),
    ];

    private string ClaudeFile(string name) => _home.In(".claude", "projects", Encoded(_project), name);

    private static string Encoded(string folder) => Regex.Replace(Path.GetFullPath(folder), "[^A-Za-z0-9]", "-");

    private string Notes(string source, string? transcript = null) => FsUtil.ReadText(Handoff.Run(source, _project, transcript).Str("path"));

    [Fact]
    public void ClaudeDefaultProfile()
    {
        Kit.Jsonl(ClaudeFile("a.jsonl"), ClaudeRecords());
        var result = Handoff.Run("claude", _project);
        var text = FsUtil.ReadText(result.Str("path"));
        Assert.Equal("claude", result.Str("source"));
        Assert.Equal(Handoff.Length(text), result.Int("chars"));
        Assert.Contains("Build the parser", text);
        Assert.Contains("- Edit: src/parser.py", text);
        Assert.Contains("- Bash: pytest -q", text);
        Assert.DoesNotContain("TOOL OUTPUT", text);
        Assert.DoesNotContain("ignore", text);
        Assert.Contains("not a resume", text);
        Assert.Contains("ask the user", text);
    }

    [Fact]
    public void ClaudePerAccountProfileWinsWhenNewer()
    {
        Kit.Jsonl(ClaudeFile("old.jsonl"), ClaudeRecords("OLD task"), Ago(100));
        var profile = _home.Store("sessions", "2-x_example.com", "projects", Encoded(_project), "new.jsonl");
        Kit.Jsonl(profile, ClaudeRecords("NEW task"), Ago(0));
        var result = Handoff.Run("claude", _project);
        Assert.Equal(profile, result.Str("transcript"));
        Assert.Contains("NEW task", FsUtil.ReadText(result.Str("path")));
    }

    private static JsonObject Item(JsonObject payload) => new() { ["type"] = "response_item", ["payload"] = payload };

    [Fact]
    public void CodexMatchesCwd()
    {
        JsonObject Meta(string cwd) => new() { ["type"] = "session_meta", ["payload"] = new JsonObject { ["id"] = "s", ["cwd"] = cwd } };
        JsonObject Message(string t) => Item(new JsonObject
        {
            ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray((JsonNode)new JsonObject { ["type"] = "input_text", ["text"] = t }),
        });
        var call = Item(new JsonObject { ["type"] = "function_call", ["name"] = "shell", ["arguments"] = """{"command": ["git", "status"]}""" });
        var mine = _home.In(".codex", "sessions", "2026", "10", "01", "rollout-a.jsonl");
        Kit.Jsonl(mine, [Meta(_project), Message("<environment_context>x</environment_context>"), Message("Fix the bug"), call], Ago(50));
        Kit.Jsonl(_home.In(".codex", "sessions", "2026", "10", "02", "rollout-b.jsonl"), [Meta(_home.In("other")), Message("Other")], Ago(0));
        var result = Handoff.Run("codex", _project);
        var text = FsUtil.ReadText(result.Str("path"));
        Assert.Equal(mine, result.Str("transcript"));
        Assert.Contains("Fix the bug", text);
        Assert.Contains("- shell: git status", text);
        Assert.DoesNotContain("Other", text);
    }

    [Fact]
    public void NoSessionErrors()
    {
        _home.ClearOutput();
        Assert.Equal(1, Handoff.Main(["--from", "claude", "--dir", _project, "--json"]));
        Assert.Contains("no recent session found", Kit.ErrorMessage(PyJson.ParseObject(_home.Stdout)!));
        _home.ClearOutput();
        Assert.Equal(1, Handoff.Main(["--from", "claude", "--dir", _project]));
        Assert.Equal("error: no recent session found for this folder\n", _home.Stdout);
        Assert.Throws<HandoffError>(() => Handoff.Run("grok", _project));
        Assert.Throws<HandoffError>(() => Handoff.Run("claude", Path.Combine(_project, "gone")));
    }

    private static string GrokFolder(string folder) => Uri.EscapeDataString(folder);

    private static JsonObject GrokUser(string text) => new() { ["type"] = "user", ["content"] = new JsonArray((JsonNode)Text(text)) };

    [Fact]
    public void GrokReadsTheFoldersNewestSession()
    {
        var root = _home.In(".grok", "sessions");
        var tool = new JsonObject
        {
            ["type"] = "assistant", ["content"] = "",
            ["tool_calls"] = new JsonArray((JsonNode)new JsonObject { ["id"] = "1", ["name"] = "run_command", ["arguments"] = """{"command": "npm test"}""" }),
        };
        var reminder = GrokUser("reminder");
        reminder["synthetic_reason"] = "system_reminder";
        Kit.Jsonl(Path.Combine(root, GrokFolder(_project), "old", "chat_history.jsonl"), [GrokUser("OLD task")], Ago(100));
        var mine = Path.Combine(root, GrokFolder(_project), "new", "chat_history.jsonl");
        Kit.Jsonl(mine, [reminder, GrokUser("Ship the fix"), tool], Ago(0));
        Kit.Jsonl(Path.Combine(root, GrokFolder(_home.In("other")), "x", "chat_history.jsonl"), [GrokUser("Other")], Ago(-50));
        var result = Handoff.Run("grok", _project);
        var text = FsUtil.ReadText(result.Str("path"));
        Assert.Equal(mine, result.Str("transcript"));
        Assert.Contains("Ship the fix", text);
        Assert.Contains("- run_command: npm test", text);
        Assert.DoesNotContain("OLD task", text);
        Assert.DoesNotContain("Other", text);
        Assert.DoesNotContain("reminder", text);
    }

    [Fact]
    public void AGivenTranscriptWinsAndAgyHasNoTranscript()
    {
        Kit.Jsonl(ClaudeFile("newest.jsonl"), ClaudeRecords("NEWEST"), Ago(0));
        var stopped = ClaudeFile("stopped.jsonl");
        Kit.Jsonl(stopped, ClaudeRecords("THE STOPPED ONE"), Ago(500));
        Assert.Contains("THE STOPPED ONE", Notes("claude", stopped));
        var result = Handoff.Run("agy", _project);
        var text = FsUtil.ReadText(result.Str("path"));
        Assert.Null(result["transcript"]);
        Assert.Contains("Antigravity", text);
        Assert.Contains("could not be read", text);
        Assert.Contains("Working tree now", text);
    }

    [Fact]
    public void CapsAndRedaction()
    {
        var big = string.Concat(Enumerable.Repeat("word ", 3000));
        var extra = Enumerable.Range(0, 6).Select(i => $"msg {i} " + string.Join(" ", Secrets)).Append(big).ToArray();
        var records = ClaudeRecords("start " + Secrets[0], extra);
        records.AddRange(Enumerable.Range(0, 40).Select(i =>
            Assistant(ToolUse("Bash", new JsonObject { ["command"] = $"curl -H 'Authorization: {Secrets[1]}' n{i}" }))));
        Kit.Jsonl(ClaudeFile("a.jsonl"), records);
        var text = Notes("claude");
        foreach (var secret in Secrets)
        {
            Assert.DoesNotContain(secret, text);
            Assert.Equal("[redacted]", Handoff.Redact(secret));
        }
        Assert.DoesNotContain("msg 0", text); // only the last 3 follow-ups
        Assert.Equal(15, Regex.Matches(text, "- Bash:").Count);
        Assert.True(text.Split("## Working tree now")[0].Length < Handoff.TranscriptCap + 600);
        Assert.Equal(3, Regex.Matches(Handoff.Redact("\"access_token\": \"abc\"  refresh_token=xyz id_token=j"), @"\[redacted\]").Count);
        const string ordinary = @"edit C:\Users\dev\my.proj\src\app.py, then mail dev@example.com";
        Assert.Equal(ordinary, Handoff.Redact(ordinary));
        Assert.DoesNotContain("MIIE", Handoff.Redact("secret_key=" + Secrets[^1].Replace("SYNTHETICkeymaterial", "MIIEsynthetic")));
        Assert.Equal("[redacted]", Handoff.Redact("-----BEGIN PRIVATE KEY-----\nMIIEtruncated"));
        // Quoted values (TOML, .env, JSON) are redacted whole, spaces included.
        foreach (var quoted in new[] { "password = \"hunter two\"", "access_token = 'abc def'", "{\"api_key\": \"abc 123\"}" })
        {
            var result = Handoff.Redact(quoted);
            Assert.DoesNotContain("hunter", result);
            Assert.DoesNotContain("abc", result);
        }
    }

    [Fact]
    public void GitMissingAndNotARepository()
    {
        _home.Processes.Answer = _ => throw new FileNotFoundException("git");
        Assert.Equal("_git not available._", Handoff.Git(_project));
        _home.Processes.Answer = _ => new(128, "", "fatal: not a git repository");
        Assert.Equal("_Not a git repository._", Handoff.Git(_project));
    }

    [Fact]
    public void GitRunsWithoutTheRepositorysHooks()
    {
        _home.Processes.Answer = spec => spec.Args.Contains("status") ? new(0, " M a.py\n", "")
            : spec.Args.Contains("diff") ? new(0, " a.py | 2 +-\n", "")
            : spec.Args.Contains("rev-parse") ? new(0, "main\n", "") : new(0, "abc first\n", "");
        Assert.Equal("```\nbranch: main\n M a.py\n\na.py | 2 +-\n\nrecent commits:\nabc first\n```", Handoff.Git(_project));
        Assert.All(_home.Processes.Runs, r => Assert.Equal(["--no-optional-locks", "-c", "core.fsmonitor=false", "-C", _project], r.Args.Take(5)));
        Assert.Contains(_home.Processes.Runs, r => r.Args.Contains("--no-ext-diff") && r.Args.Contains("--no-textconv"));
    }

    [Fact]
    public void CleanupOfOldFiles()
    {
        var folder = _home.In("notes");
        _home.Write(Path.Combine(folder, "old.md"), "x");
        _home.Write(Path.Combine(folder, "new.md"), "y");
        File.SetLastWriteTimeUtc(Path.Combine(folder, "old.md"), Ago(8 * 86400));
        Handoff.Cleanup(folder);
        Assert.False(File.Exists(Path.Combine(folder, "old.md")));
        Assert.True(File.Exists(Path.Combine(folder, "new.md")));
    }

    [Fact]
    public void OddRecordsDontCrash()
    {
        var file = ClaudeFile("a.jsonl");
        Kit.Jsonl(file,
        [
            User(5), User(new JsonArray((JsonNode)new JsonObject { ["type"] = "text", ["text"] = new JsonObject { ["x"] = 1 } })),
            new JsonObject { ["type"] = "user", ["message"] = PyJson.Strings(["not", "a", "dict"]) },
            Assistant(ToolUse("Bash", new JsonObject { ["command"] = new JsonArray("git", 1) })),
            User("[Request interrupted by user]"), .. ClaudeRecords(),
        ]);
        File.AppendAllText(file, "{broken\n" + new string('[', 100000) + "\n");
        var text = Notes("claude");
        Assert.Contains("Build the parser", text);
        Assert.Contains("- Bash: git 1", text);
        Assert.DoesNotContain("Request interrupted", text);
    }

    private void AgyHistory(params JsonNode[] records) => Kit.Jsonl(_home.In(".gemini", "antigravity-cli", "history.jsonl"), records);

    private static JsonObject Prompt(string display, string workspace, string conversation, string? type = null)
    {
        var record = new JsonObject { ["display"] = display, ["workspace"] = workspace, ["conversationId"] = conversation };
        if (type is not null) record["type"] = type;
        return record;
    }

    [Fact]
    public void AgyNotesCarryTheStoppedConversationsPromptsAndTitle()
    {
        AgyHistory(Prompt("/model", _project, "c1", "slash_command"), Prompt("Port the parser to Rust", _project, "c1"),
            Prompt("another chat entirely", _project, "c2"), Prompt("keep the tests green", _project, "c1"));
        // The title comes from the conversation database, made by the Python the comparison tests use.
        var database = _home.In(".gemini", "antigravity-cli", "conversation_summaries.db");
        var made = Python.Run(["-c",
                "import sqlite3,sys\ndb=sqlite3.connect(sys.argv[1])\n"
                + "db.execute('create table conversation_summaries (conversation_id text, title text)')\n"
                + "db.execute('insert into conversation_summaries values (?, ?)', ('c1', 'Parser port'))\ndb.commit()", database],
            TestHome.Environment(_home.Root, _home.Home), _home.Cwd);
        Assert.Equal(0, made.Code);
        var text = Notes("agy", _home.In(".gemini", "antigravity-cli", "conversations", "c1.db"));
        Assert.Contains("Port the parser to Rust", text);
        Assert.Contains("keep the tests green", text);
        Assert.Contains("conversation \"Parser port\"", text);
        Assert.DoesNotContain("another chat entirely", text);
        Assert.DoesNotContain("/model", text);
    }

    [Fact]
    public void AgyNotesWithoutAConversationTakeTheFoldersPrompts()
    {
        AgyHistory(Prompt("Fix the build", _project, "c1"), Prompt("elsewhere", _home.Cwd, "c3"));
        var text = Notes("agy");
        Assert.Contains("Fix the build", text);
        Assert.DoesNotContain("elsewhere", text);
    }

    [Fact]
    public void NotesSayWhatThePreviousAgentLastSaid()
    {
        var records = ClaudeRecords("Build it");
        records.Add(Assistant(Text("Next I will wire the CLI flag.")));
        Kit.Jsonl(ClaudeFile("s.jsonl"), records);
        var text = Notes("claude", ClaudeFile("s.jsonl"));
        Assert.Contains("## What the previous agent last said", text);
        Assert.Contains("> Next I will wire the CLI flag.", text);
    }

    [Fact]
    public void GrokReadsThePromptInsideItsUserQueryTags()
    {
        var file = _home.In(".grok", "sessions", GrokFolder(_project), "s", "chat_history.jsonl");
        var query = GrokUser("<user_query>\nCreate hello.txt containing hi.\n</user_query>\n<context>open files</context>");
        query["prompt_index"] = 0;
        Kit.Jsonl(file, [GrokUser("<user_info>\nOS Version: windows\nWorkspace Path: C:/w\n</user_info>"), query]);
        var text = Notes("grok", file);
        Assert.Contains("Create hello.txt containing hi.", text);
        Assert.DoesNotContain("OS Version", text);
        Assert.DoesNotContain("open files", text);
    }

    [Fact]
    public void TheCommandPrintsThePathAndRefusesBadArguments()
    {
        Kit.Jsonl(ClaudeFile("a.jsonl"), ClaudeRecords());
        var run = _home.Run("handoff", "--from", "claude", "--dir", _project);
        Assert.Equal(0, run.Code);
        Assert.EndsWith("-claude.md\n", run.Out);
        run = _home.Run("handoff", "--from", "nope", "--dir", _project);
        Assert.Equal(1, run.Code);
        Assert.Equal("invalid arguments", Kit.ErrorMessage(PyJson.ParseObject(run.Out)!));
        Assert.Contains("invalid choice", run.Err);
    }
}
