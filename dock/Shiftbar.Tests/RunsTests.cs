using Shiftbar.Runs;
using Xunit;

namespace Shiftbar.Tests;

// Every process, chat and folder in this file is made up.

sealed class FakeProcs : IProcs
{
    public readonly Dictionary<int, Proc> All = [];
    readonly Dictionary<int, (string? Cmd, string? Dir, string? Path, Dictionary<string, string> Env)> _more = [];
    public readonly Dictionary<int, int> Exits = [];
    public HashSet<string> Asked { get; } = [];

    public FakeProcs Add(int pid, int parent, string name, DateTime started, string? cmd = null, string? dir = null, string? path = null, params (string, string)[] env)
    {
        All[pid] = new(pid, parent, name, started);
        _more[pid] = (cmd, dir, path, env.ToDictionary(e => e.Item1, e => e.Item2, StringComparer.OrdinalIgnoreCase));
        return this;
    }

    public IReadOnlyDictionary<int, Proc> List() => new Dictionary<int, Proc>(All);
    public string? CommandLine(int pid) => _more[pid].Cmd;
    public string? Folder(int pid) => _more[pid].Dir;
    public string? ImagePath(int pid) => _more[pid].Path;
    public IReadOnlyDictionary<string, string> Env(int pid, IReadOnlySet<string> names)
    {
        Asked.UnionWith(names);
        return _more[pid].Env.Where(e => names.Contains(e.Key)).ToDictionary(e => e.Key, e => e.Value, StringComparer.OrdinalIgnoreCase);
    }
    public readonly Dictionary<int, TimeSpan> Cpu = [];
    public TimeSpan? Used(int pid) => Cpu.TryGetValue(pid, out var c) ? c : null;
    public IExit? Watch(int pid) => new Exit(this, pid);
    sealed class Exit(FakeProcs p, int pid) : IExit { public int? Code => p.Exits.TryGetValue(pid, out var c) ? c : null; public void Dispose() { } }
}

public sealed class RunsTests : IDisposable
{
    static readonly DateTime Now = new(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
    static readonly Machine Here = new(LocalMachine.Id, "This PC", true, 20, 8e9, 32e9, 2e11, 1e12);
    readonly string _home = Directory.CreateTempSubdirectory("shiftbar-runs-").FullName;
    readonly FakeProcs _p = new();
    RunScan? _scan;

    public void Dispose() { try { Directory.Delete(_home, true); } catch (IOException) { } }

    void Write(string path, string text)
    {
        var f = Path.Combine(_home, path);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, text);
    }

    RunsView Look(DateTime at, IReadOnlyList<LiveSession>? claude = null, params Feed[] feeds) =>
        (_scan ??= new(_home, _p, new(Path.Combine(_home, "times.json")))).Scan(claude ?? [], feeds, Here, at);

    static string ClaudeShell(string command) =>
        "\"C:\\Program Files\\Git\\bin\\bash.exe\" -c \"source /c/Users/me/.claude/shell-snapshots/snapshot-bash-x.sh 2>/dev/null || true && eval '" + command.Replace("'", "'\\\"'\\\"'").Replace("\"npm", "\\\"npm") + "' < /dev/null && pwd -P >| /tmp/x\"";

    LiveSession ClaudeWindow(int pid, string id, string name, string source = "auto")
    {
        Write($".claude/sessions/{pid}.json", $$"""{"pid":{{pid}},"sessionId":"{{id}}","name":"{{name}}","nameSource":"{{source}}"}""");
        return new(pid, id, @"C:\work\shop", Path.Combine(_home, ".claude"), 1, "idle", Now.AddHours(-1));
    }

    [Fact]
    public void A_claude_command_shows_under_its_window_with_claudes_own_description()
    {
        var w = ClaudeWindow(100, "aaaa", "Checkout page rework");
        Write(".claude/projects/C--work-shop/aaaa.jsonl",
            """{"message":{"content":[{"type":"tool_use","name":"Bash","input":{"command":"cd app && npm test -- --watch=false","description":"Run the unit tests"}}]}}""" + "\n");
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-10), ClaudeShell("cd app && npm test -- --watch=false"), @"C:\work\shop", env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        var v = Look(Now, [w]);
        var win = Assert.Single(v.Windows);
        Assert.Equal("Checkout page rework", win.Window.Name);
        Assert.Equal(AgentWindow.Busy, win.Window.Status);
        Assert.Equal("Run the unit tests", Assert.Single(win.Runs).Label);
    }

    [Fact]
    public void A_description_written_while_the_command_already_runs_is_still_found()
    {
        static string Said(string command, string says) => $$$"""{"message":{"content":[{"type":"tool_use","input":{"command":"{{{command}}}","description":"{{{says}}}"}}]}}""";
        var w = ClaudeWindow(100, "aaaa", "Checkout page rework");
        const string File_ = ".claude/projects/C--work-shop/aaaa.jsonl";
        Write(File_, Said("npm test", "An older run") + "\n" + Said("npm run lint", "Something else") + "\n");
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-10), ClaudeShell("npm run build"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        string Label(int second) => Assert.Single(Assert.Single(Look(Now.AddSeconds(second), [w]).Windows).Runs).Label;
        Assert.Equal("npm run build", Label(0));
        var line = Said("npm run build", "Build the site");
        File.AppendAllText(Path.Combine(_home, File_), line[..40]); // half a line, still being written
        Assert.Equal("npm run build", Label(5));
        File.AppendAllText(Path.Combine(_home, File_), line[40..] + "\n");
        Assert.Equal("Build the site", Label(10));
        _p.Add(102, 100, "bash.exe", Now, ClaudeShell("npm test"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        File.AppendAllText(Path.Combine(_home, File_), Said("npm test", "Test it again") + "\n");
        Assert.Contains("Test it again", Look(Now.AddSeconds(15), [w]).Windows[0].Runs.Select(r => r.Label)); // the latest that was said of it
        // One that begins as another did is not that one; and what was said a megabyte ago is of an older command.
        _p.Add(103, 100, "bash.exe", Now.AddSeconds(5), ClaudeShell("npm run build && node scripts/check-everything.mjs"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        Assert.DoesNotContain("Build the site", Look(Now.AddSeconds(20), [w]).Windows[0].Runs.Where(r => r.Id.StartsWith("p103")).Select(r => r.Label));
        File.AppendAllText(Path.Combine(_home, File_), new string('x', 3 << 20) + "\n" + Said("npm run lint", "Lint once more") + "\n");
        _p.Add(104, 100, "bash.exe", Now.AddSeconds(10), ClaudeShell("npm run lint"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"))
            .Add(105, 100, "bash.exe", Now.AddSeconds(10), ClaudeShell("npm test"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        var late = Look(Now.AddSeconds(25), [w]).Windows[0].Runs.ToDictionary(r => r.Id.Split('-')[0], r => r.Label);
        Assert.Equal(("Lint once more", "npm test"), (late["p104"], late["p105"]));
    }

    [Fact]
    public void The_process_list_says_what_each_process_says_of_itself()
    {
        var procs = new WindowsProcs();
        var all = procs.List();
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var mine = all[me.Id];
        Assert.Equal(me.StartTime.ToUniversalTime(), mine.StartedUtc);
        Assert.Equal(WindowsProcs.Started(me.Id), mine.StartedUtc);
        Assert.Equal(Path.GetFileName(Environment.ProcessPath), mine.Name, ignoreCase: true);
        Assert.True(all.ContainsKey(mine.Parent));
        Assert.Contains(Path.GetFileNameWithoutExtension(Environment.ProcessPath)!, procs.CommandLine(me.Id), StringComparison.OrdinalIgnoreCase);
        var before = procs.Used(me.Id)!.Value;
        for (var end = DateTime.UtcNow.AddMilliseconds(200); DateTime.UtcNow < end;) { }
        Assert.Equal(before, procs.Used(me.Id)); // as of the last list
        procs.List();
        var used = procs.Used(me.Id)!.Value;
        Assert.InRange(used, before + TimeSpan.FromMilliseconds(100), me.TotalProcessorTime + TimeSpan.FromSeconds(1));
        Assert.All(System.Diagnostics.Process.GetProcessesByName("explorer"), p => Assert.Equal("explorer.exe", all.GetValueOrDefault(p.Id)?.Name ?? "explorer.exe", ignoreCase: true));
    }

    [Fact]
    public void Hooks_and_brand_new_commands_do_not_show()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1))
            .Add(101, 100, "bash.exe", Now.AddSeconds(-60), "\"C:\\Program Files\\Git\\bin\\bash.exe\" -c \"node C:/hooks/stop.mjs\"", env: ("CLAUDE_CODE_SESSION_ID", "aaaa"))
            .Add(102, 100, "node.exe", Now.AddHours(-1), "node server.mjs")
            .Add(103, 100, "bash.exe", Now.AddSeconds(-1), ClaudeShell("ls"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        Assert.Empty(Look(Now).Windows);
    }

    [Fact]
    public void Quotes_in_a_command_read_as_they_were_typed()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-10), ClaudeShell("grep 'a b' notes.txt"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        Assert.Equal("grep 'a b' notes.txt", Look(Now).Windows[0].Runs[0].Label);
    }

    [Fact]
    public void Claudes_powershell_tool_is_read_from_its_launcher_variable()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1))
            .Add(101, 100, "cmd.exe", Now.AddSeconds(-20), "cmd.exe /d /s /c pwsh -Command x", env: [("CLAUDE_CODE_SESSION_ID", "aaaa"), ("CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT", "Set-Location C:\\work; dotnet test")]);
        Assert.Equal("dotnet test", Look(Now, [ClaudeWindow(100, "aaaa", "x")]).Windows[0].Runs[0].Label);
    }

    string CodexChat(string id, string? root, DateTime created, string cwd, string? tail = null)
    {
        var file = $".codex/sessions/2026/01/05/rollout-{id}.jsonl";
        Write(file, $$$"""{"timestamp":"{{{created:O}}}","type":"session_meta","payload":{"session_id":"{{{root ?? id}}}","id":"{{{id}}}","cwd":"{{{cwd.Replace("\\", "\\\\")}}}"}}""" + "\n" + tail);
        return Path.Combine(_home, file);
    }

    [Fact]
    public void A_codex_subagents_command_shows_under_its_window_though_a_background_server_runs_it()
    {
        var day = DateTime.UtcNow; // the chats' files are written now, so the windows open just before
        CodexChat("root1", null, day.AddMinutes(-29), @"C:\work\api");
        CodexChat("root2", null, day.AddMinutes(-19), @"C:\work\api");
        CodexChat("sub1", "root1", day.AddMinutes(-5), @"C:\work\api");
        Write(".codex/session_index.jsonl", """{"id":"root1","thread_name":"Old name"}""" + "\n" + """{"id":"root1","thread_name":"Tidy the parser"}""" + "\n" + """{"id":"root2","thread_name":"Audit the login"}""" + "\n");
        _p.Add(10, 1, "WindowsTerminal.exe", day.AddDays(-1)).Add(11, 10, "pwsh.exe", day.AddDays(-1)).Add(12, 10, "pwsh.exe", day.AddDays(-1))
            .Add(20, 11, "codex.exe", day.AddMinutes(-30), "codex", @"C:\work\api", @"C:\bin\codex.exe").Add(21, 12, "codex.exe", day.AddMinutes(-20), "codex", @"C:\work\api", @"C:\bin\codex.exe")
            .Add(30, 9999, "codex.exe", day.AddMinutes(-40), "codex app-server", @"C:\work", @"C:\x\app-server-daemon\codex.exe")
            .Add(31, 30, "pwsh.exe", day.AddSeconds(-30), "\"pwsh.exe\" -Command \"$env:CHECK_WHY='Parser tests'; pytest -q\"", @"C:\work\api", env: ("CODEX_THREAD_ID", "sub1"));
        var v = Look(day);
        Assert.Equal(2, v.Windows.Count); // the server is no window
        Assert.Equal(("Tidy the parser", 20), (v.Windows[0].Window.Name, v.Windows[0].Window.Pid));
        Assert.Equal("Parser tests", Assert.Single(v.Windows[0].Runs).Label);
        Assert.Equal(("Audit the login", 21), (v.Windows[1].Window.Name, v.Windows[1].Window.Pid));
    }

    /// A turn is noted once when it starts, and may write far more than any tail before it ends.
    [Fact]
    public void A_codex_window_works_until_its_turn_is_noted_as_over()
    {
        var now = DateTime.UtcNow;
        static string Note(string kind, DateTime at) => $$$"""{"timestamp":"{{{at:O}}}","ordinal":1,"type":"event_msg","payload":{"type":"{{{kind}}}"}}""" + "\n";
        var started = now.AddHours(-18);
        var file = CodexChat("root1", null, now.AddHours(-19), @"C:\work\api", Note("task_complete", now.AddHours(-19)) + Note("task_started", started) + string.Concat(Enumerable.Repeat(new string('x', 1000) + "\n", 3000)));
        File.SetLastWriteTimeUtc(file, started); // as Windows leaves it while Codex holds the file
        _p.Add(11, 1, "pwsh.exe", now.AddDays(-1)).Add(20, 11, "codex.exe", now.AddHours(-19).AddSeconds(-3), "codex", @"C:\work\api", @"C:\bin\codex.exe");
        // A window just opened has no chat yet: a check Codex makes of itself is not it.
        Write(".codex/sessions/2026/01/05/rollout-check.jsonl", $$$"""{"timestamp":"{{{now:O}}}","type":"session_meta","payload":{"id":"check","cwd":"C:\\work\\api","source":{"subagent":{"other":"guardian"} } } }""" + "\n");
        _p.Add(21, 11, "codex.exe", now.AddSeconds(-20), "codex", @"C:\work\api", @"C:\bin\codex.exe");
        Assert.Equal(("", AgentWindow.Unknown), Look(now).Windows.Where(w => w.Window.Pid == 21).Select(w => (w.Window.Session, w.Window.Status)).Single());
        AgentWindow Seen() => Assert.Single(Look(now).Windows, w => w.Window.Pid == 20).Window;
        Assert.Equal((AgentWindow.Busy, started), (Seen().Status, Seen().SinceUtc));
        File.AppendAllText(file, "more\n");
        Assert.Equal((AgentWindow.Busy, started), (Seen().Status, Seen().SinceUtc));
        File.AppendAllText(file, Note("turn_aborted", now));
        Assert.Equal((AgentWindow.Idle, now), (Seen().Status, Seen().SinceUtc));
        File.AppendAllText(file, Note("task_started", now));
        Assert.Equal(AgentWindow.Busy, Seen().Status);
    }

    [Fact]
    public void Grok_and_antigravity_windows_are_listed()
    {
        Write(".grok/active_sessions.json", """[{"pid":40,"session_id":"gggg","cwd":"C:\\work\\site"},{"pid":41,"session_id":"gone"}]""");
        Write(".gemini/antigravity-cli/cache/last_conversations.json", """{"c:\\work\\lab":"cccc"}""");
        var tasks = Path.Combine(_home, ".gemini", "antigravity-cli", "brain", "cccc", ".system_generated", "tasks");
        Directory.CreateDirectory(tasks);
        File.WriteAllText(Path.Combine(tasks, "task-7.log"), "");
        var now = DateTime.UtcNow;
        _p.Add(5, 1, "pwsh.exe", now.AddDays(-1)).Add(40, 5, "grok.exe", now.AddHours(-1), "grok").Add(50, 5, "agy.exe", now.AddHours(-1), "agy", @"C:\work\lab")
            .Add(51, 50, "pwsh.exe", now.AddSeconds(-5), "\"pwsh.exe\" -Command \"npm run build\"", @"C:\work\lab", env: ("ANTIGRAVITY_CONVERSATION_ID", "cccc"));
        var v = Look(now);
        Assert.Equal(["agy", "grok"], v.Windows.Select(w => w.Window.Cli).Order());
        Assert.Equal(AgentWindow.Unknown, v.Windows.Single(w => w.Window.Cli == "grok").Window.Status); // it tells nobody, so nor do we
        var run = Assert.Single(v.Windows.Single(w => w.Window.Cli == "agy").Runs);
        Assert.Equal(("npm run build", "task-7"), (run.Label, run.Task));
    }

    /// Two in one folder: the CLI notes one chat a folder, but each window's log says which it shows.
    [Fact]
    public void Two_antigravity_windows_in_one_folder_show_their_own_chats()
    {
        const string one = "11111111-0000-4000-8000-000000000001", two = "22222222-0000-4000-8000-000000000002";
        var now = DateTime.UtcNow;
        Write(".gemini/antigravity-cli/cache/last_conversations.json", $$"""{"c:\\work\\lab":"{{two}}"}""");
        void Log(int pid, DateTime at, string rest) => Write($".gemini/antigravity-cli/log/cli-{at.ToLocalTime():yyyyMMdd_HHmmss}.log", $"I1226 server.go:4119] Starting language server process with pid {pid}\n{rest}\n");
        var (first, second, third) = (now.AddHours(-3), now.AddMinutes(-9), now.AddMinutes(-1));
        Log(50, first, $"x] Streaming conversation {two}\ny\nx] Streaming conversation {one}"); // changed chats since
        Log(51, second.AddSeconds(1), $"x] Streaming conversation {two}");
        Log(52, third, "no chat yet");
        _p.Add(5, 1, "pwsh.exe", now.AddDays(-1)).Add(50, 5, "agy.exe", first, "agy", @"C:\work\lab").Add(51, 5, "agy.exe", second, "agy", @"C:\work\lab").Add(52, 5, "agy.exe", third, "agy", @"C:\work\lab");
        Assert.Equal([(50, one), (51, two), (52, "")], Look(now).Windows.Select(w => (w.Window.Pid, w.Window.Session)).Order());
    }

    [Fact]
    public void A_queues_report_replaces_what_the_process_list_says_of_the_same_run()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-30), ClaudeShell("check run"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"))
            .Add(102, 101, "python.exe", Now.AddSeconds(-29));
        var feed = Feed.Parse($$$"""
            {"machines":[{"id":"mini","name":"Mac mini","up":true,"cpu":12.5,"ramUsed":1,"ramTotal":2}],
             "runs":[{"id":"q1","machine":"mini","label":"Whole test suite","start":{{{new DateTimeOffset(Now.AddSeconds(-20)).ToUnixTimeSeconds()}}},"estimate":60,"workers":4,"pid":102},
                     {"id":"q2","machine":"mini","phase":"Waiting","waiting":true,"cli":"codex","session":"zz","window":"Release notes"}],
             "last":{"text":"lint · done in 9s","ok":true,"at":1767614000}}
            """)!;
        var v = Look(Now, [ClaudeWindow(100, "aaaa", "Shop")], feed);
        var run = Assert.Single(v.Windows[0].Runs);
        Assert.Equal(("Whole test suite", "mini", 4, 60d), (run.Label, run.Machine, run.Workers, run.Estimate!.Value));
        Assert.Equal(("Release notes", 0), (v.Windows[1].Window.Name, v.Windows[1].Window.Pid));
        Assert.Equal((1, 1), (v.Active, v.Queued));
        Assert.Equal(["This PC", "Mac mini"], v.Machines.Select(m => m.Name));
        Assert.Equal("lint · done in 9s", v.Last!.Text);
    }

    [Fact]
    public void Two_checks_of_one_command_are_two_runs_and_one_told_of_twice_is_one()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-30), ClaudeShell("check a & check b"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"))
            .Add(102, 101, "python.exe", Now.AddSeconds(-29)).Add(103, 101, "python.exe", Now.AddSeconds(-29));
        var feed = Feed.Parse("""{"runs":[{"id":"q1","label":"a","workers":2,"pid":102},{"id":"q2","label":"b","workers":3,"pid":103}]}""")!;
        var runs = Look(Now, [ClaudeWindow(100, "aaaa", "Shop")], feed, feed).Windows.SelectMany(w => w.Runs).ToList();
        Assert.Equal(["a", "b"], runs.Select(r => r.Label).Order());
        Assert.Equal(2, runs.Select(r => r.Id).Distinct().Count());
        var b = runs.Single(r => r.Label == "b").Id;
        _p.All.Remove(102);
        var left = Feed.Parse("""{"runs":[{"id":"q2","label":"b","workers":3,"pid":103}]}""")!;
        Assert.Equal(("b", b), Look(Now.AddSeconds(2), [ClaudeWindow(100, "aaaa", "Shop")], left, left).Windows.SelectMany(w => w.Runs).Select(r => (r.Label, r.Id)).Single()); // the other one is over: this one stays who it was
    }

    [Fact]
    public void A_waiting_check_that_may_go_elsewhere_is_on_no_computer_yet()
    {
        string Placed(string more) => Feed.Parse($$$"""{"runs":[{"id":"1","machine":"here","unplaced":true,{{{more}}}}]}""")!.Runs.Single().Machine;
        Assert.Equal((Run.Unplaced, LocalMachine.Id), (Placed("\"waiting\":true"), Placed("\"waiting\":false")));
        Write("checks/machines.json", """{"client":"x","machines":[]}""");
        Assert.False(Turns.HasComputers(Path.Combine(_home, "checks")));
        Write("checks/machines.json", """{"client":"x","machines":[{"host":"mini"}]}""");
        Assert.True(Turns.HasComputers(Path.Combine(_home, "checks")));
        Assert.False(Turns.HasComputers(Path.Combine(_home, "none")));
    }

    /// On a Mac nobody may read an Apple shell's environment, and a shell asked for one plain command becomes that command.
    [Fact]
    public void A_command_that_names_no_chat_is_its_windows()
    {
        _p.Add(5, 1, "zsh", Now.AddDays(-1)).Add(40, 5, "codex", Now.AddHours(-1), "codex", "/work/shop").Add(41, 40, "node", Now.AddHours(-1).AddSeconds(2), "node /opt/tools-mcp/server.js")
            .Add(42, 40, "node", Now.AddSeconds(-9), "node /opt/homebrew/bin/npm test", "/work/shop").Add(100, 5, "claude", Now.AddHours(-1))
            .Add(101, 100, "zsh", Now.AddSeconds(-30), "/bin/zsh -c -l source /home/.claude/shell-snapshots/s.sh && eval 'npm run lint' \\< /dev/null && pwd -P");
        _scan = new(_home, _p, new(Path.Combine(_home, "times.json"))) { ShellsStepAside = true };
        var v = Look(Now, [ClaudeWindow(100, "aaaa", "Shop")]);
        Assert.Equal([("claude", "npm run lint"), ("codex", "npm test")], v.Windows.Select(w => (w.Window.Cli, Assert.Single(w.Runs).Label)).Order());
        Assert.All(v.Windows, w => Assert.True(w.Window.Pid > 0));
    }

    [Theory]
    [InlineData(@"""C:\Program Files\nodejs\node.exe"" ""C:\Users\me\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code\cli.js"" --resume", true)]
    [InlineData("node C:/n/node_modules/@anthropic-ai/claude-code/cli.mjs", true)]
    [InlineData("node server.js", false)]
    [InlineData(null, false)]
    public void ClaudeCodeFromNpmRunsAsNode(string? command, bool is_) => Assert.Equal(is_, WindowsProcs.IsClaudeCode(command));

    [Theory]
    [InlineData("node /opt/homebrew/bin/npm test", "npm test")]
    [InlineData("node /usr/lib/node_modules/npm/bin/npm-cli.js run build", "npm run build")]
    [InlineData("/usr/bin/python3 -m pytest -q", "python3 -m pytest -q")]
    [InlineData("node scripts/check.js", "node scripts/check.js")]
    [InlineData("npx some-mcp-server", null)]
    public void A_command_without_its_shell_reads_as_it_was_typed(string line, string? said) => Assert.Equal(said, RunScan.Alone(line));

    [Fact]
    public void A_commands_cores_are_measured_over_everything_it_started()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-10), ClaudeShell("npm test"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"))
            .Add(102, 101, "node.exe", Now.AddSeconds(-9)).Add(103, 102, "node.exe", Now.AddSeconds(-9));
        (_p.Cpu[102], _p.Cpu[103]) = (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Assert.Equal((0, false), (Look(Now).Windows[0].Runs[0].Cores, Look(Now).Windows[0].Runs[0].Measured));
        (_p.Cpu[102], _p.Cpu[103]) = (TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5));
        Assert.Equal(3, Look(Now.AddSeconds(2)).Windows[0].Runs[0].Cores);
    }

    [Fact]
    public void A_report_whose_line_of_processes_is_cut_still_finds_its_shell()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-30), ClaudeShell("check run"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"))
            .Add(103, 100, "bash.exe", Now.AddSeconds(-300), ClaudeShell("npm run serve"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa"))
            .Add(202, 9999, "python.exe", Now.AddSeconds(-28));
        var feed = Feed.Parse("""{"runs":[{"id":"q1","label":"Whole test suite","cli":"Claude Code","session":"aaaa","workers":2,"command":"x","pid":202}]}""")!;
        Assert.Equal(["npm run serve", "Whole test suite"], Look(Now, [ClaudeWindow(100, "aaaa", "Shop")], feed).Windows[0].Runs.Select(r => r.Label));
    }

    [Fact]
    public void Checks_taking_turns_show_their_workers_and_who_waits()
    {
        var dir = Directory.CreateTempSubdirectory("turns").FullName;
        try
        {
            Assert.Null(Turns.Read(dir, (_, _) => true));
            var live = Directory.CreateDirectory(Path.Combine(dir, "live")).FullName;
            void Put(string id, int pid, string more) => File.WriteAllText(Path.Combine(live, id + ".json"),
                $$"""{"id":"{{id}}","pid":{{pid}},"machine":"here","queued":1767614000.5,"start":1767614000.5,"cli":"codex","session":"cccc","command":"npm test",{{more}}}""");
            Put("1", 11, "\"label\":\"Unit tests\",\"waiting\":false,\"workers\":6,\"estimate\":95.5");
            Put("2", 12, "\"label\":null,\"waiting\":true,\"workers\":0,\"estimate\":null");
            Put("3", 13, "\"waiting\":false,\"workers\":2");
            File.WriteAllText(Path.Combine(live, "4.json"), "{\"id\": \"4"); // half written
            var runs = Turns.Read(dir, (pid, _) => pid != 13)!.Runs;
            Assert.Equal([("Unit tests", 6, false, 95.5), (null, 0, true, null)], runs.Select(r => (r.Label, r.Workers, r.Waiting, r.Estimate)));
            Assert.All(runs, r => Assert.Equal(("here", "codex", "cccc"), (r.Machine, r.Cli, r.Session)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_later_process_with_the_same_number_is_not_the_check()
    {
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var began = me.StartTime.ToUniversalTime();
        Assert.True(Turns.Alive(me.Id, began.AddMinutes(1)));
        Assert.False(Turns.Alive(me.Id, began.AddMinutes(-1))); // written before this process was there
        Assert.True(Turns.Alive(me.Id, DateTime.MaxValue));
    }

    [Fact]
    public void A_command_that_ended_well_gives_the_next_one_its_estimate()
    {
        void Start(int pid, DateTime at) => _p.Add(pid, 100, "bash.exe", at, ClaudeShell("make all"), @"C:\w", env: ("CLAUDE_CODE_SESSION_ID", "aaaa"));
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1));
        Start(101, Now);
        Look(Now.AddSeconds(5));
        _p.All.Remove(101); _p.Exits[101] = 0;
        Assert.Equal((true, "make all · done in 60s"), (Look(Now.AddSeconds(60)).Last!.Ok, Look(Now.AddSeconds(60)).Last!.Text));
        Start(102, Now.AddSeconds(70));
        Assert.Equal(60, Look(Now.AddSeconds(80)).Windows[0].Runs[0].Estimate);
        Assert.True(Look(Now.AddSeconds(170)).Windows[0].Runs[0].Overdue(Now.AddSeconds(170)));
        _p.All.Remove(102); _p.Exits[102] = 1; // failed: no new time, and said so
        var v = Look(Now.AddSeconds(300));
        Assert.Equal((false, "make all · failed in 4m"), (v.Last!.Ok, v.Last.Text));
        Assert.DoesNotContain("make all", File.ReadAllText(Path.Combine(_home, "times.json"))); // only a hash is kept
    }

    [Fact]
    public void Only_the_named_variables_are_ever_asked_for()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-30), ClaudeShell("ls -R"), env: ("ANTHROPIC_API_KEY", "synthetic"));
        Look(Now);
        Assert.All(_p.Asked, n => Assert.DoesNotMatch("(?i)key|token|secret|password", n));
    }

    /// What Claude Code 2.1.3x puts round a PowerShell command is not the command.
    [Theory]
    [InlineData("npm run lint\nnpm test", "npm run lint\nnpm test")]
    [InlineData("if ($a) { 'x' }", "if ($a) { 'x' }")]
    public void The_shells_own_set_up_is_taken_off_a_script(string own, string left)
    {
        const string before = "try { $PSDefaultParameterValues['Out-File:Encoding'] = 'utf8' } catch {}; try { if ($PSVersionTable.PSVersion.Major -ge 7) { $ErrorView = 'ConciseView' } } catch {}; "
            + "if ($ExecutionContext.SessionState.LanguageMode -eq 'FullLanguage') { try { $OutputEncoding = [System.Text.UTF8Encoding]::new() } catch {}; if ($null -ne $PSStyle) { try { $PSStyle.OutputRendering = 'PlainText' } catch {} } }; ";
        const string after = "\n; $_ec = if ($null -ne $LASTEXITCODE) { $LASTEXITCODE } elseif ($?) { 0 } else { 1 }\n; (Get-Location).Path | Out-File -FilePath 'C:\\t\\claude-pwd-ps-935f'\n; if ($ExecutionContext.SessionState.LanguageMode -eq 'FullLanguage') { exit $_ec }";
        Assert.Equal(left, RunScan.Script(before + own + after));
        Assert.Equal(left, RunScan.Script(own));
    }

    [Fact]
    public void A_queued_run_is_one_run_from_choosing_a_computer_to_its_end()
    {
        _p.Add(100, 1, "claude.exe", Now.AddHours(-1)).Add(101, 100, "bash.exe", Now.AddSeconds(-30), ClaudeShell("check run"), env: ("CLAUDE_CODE_SESSION_ID", "aaaa")).Add(202, 101, "python.exe", Now.AddSeconds(-28));
        Feed Says(string id, string machine) => Feed.Parse($$"""{"runs":[{"id":"{{id}}","machine":"{{machine}}","label":"Whole test suite","cli":"Claude Code","session":"aaaa","command":"x","pid":202}]}""")!;
        var first = Assert.Single(Look(Now, [ClaudeWindow(100, "aaaa", "Shop")], Says("d1", "any")).Windows[0].Runs);
        Assert.Equal(Run.Unplaced, first.Machine);
        var placed = Assert.Single(Look(Now.AddSeconds(1), [ClaudeWindow(100, "aaaa", "Shop")], Says("m7", "mini")).Windows[0].Runs);
        Assert.Equal((first.Id, "mini"), (placed.Id, placed.Machine));
        var wrapping = Look(Now.AddSeconds(2), [ClaudeWindow(100, "aaaa", "Shop")]);
        Assert.Equal(first.Id, Assert.Single(wrapping.Windows[0].Runs).Id);
        Assert.Empty(wrapping.Ended);
        _p.All.Remove(101); _p.Exits[101] = 1;
        Assert.False(Look(Now.AddSeconds(4), [ClaudeWindow(100, "aaaa", "Shop")]).Ended[first.Id]);
    }

    [Theory]
    [InlineData("cd app && npm test", "npm test")]
    [InlineData("$ErrorActionPreference='Stop'; Set-Location C:\\x; dotnet build -c Release", "dotnet build -c Release")]
    [InlineData("try { [Console]::OutputEncoding=[System.Text.Encoding]::UTF8 } catch {} pytest -q", "pytest -q")]
    [InlineData("# Check the parser\npython -m unittest", "Check the parser")]
    [InlineData("CI=1 FORCE_COLOR=0 yarn build", "yarn build")]
    [InlineData("export A=1; export B=2\ncargo test --all", "cargo test --all")]
    [InlineData("cd somewhere", "cd somewhere")]
    [InlineData("cd C:/w && python - <<'EOF'\nimport json\nprint(1)\nEOF", "Python script")]
    [InlineData("python3 - <<'EOF'\n# Count the open orders\nprint(1)\nEOF\ngit status", "Count the open orders")]
    [InlineData("cat > x.js <<'EOF'\nconst a = 1;\nEOF\nnode x.js", "node x.js")]
    [InlineData("node -e \"console.log(1)\"", "JavaScript script")]
    [InlineData("for i in $(seq 1 11); do npm test -- $i; done", "npm test -- $i")]
    [InlineData("for i in $(seq 1 11); do sleep 30; done", "Waiting, looking again now and then")]
    [InlineData("S=/tmp/x; for i in $(seq 1 60); do [ -f $S/closing.done ] && break; sleep 10; done; tail -3 $S/closing.log", "Waiting for closing.done")]
    [InlineData("until grep -q DONE $S/red.log; do sleep 4; done; grep -a \"Tests\" $S/red.log | cut -c1-200 | tail -6", "Waiting for red.log")]
    [InlineData("echo start; npm test; tail -5 out.log", "npm test")]
    [InlineData("r() { node --import tsx research/back.mjs \"$1\"; }; r one", "node --import tsx research/back.mjs \"$1\"")]
    [InlineData("for i in $(seq 1 60); do [ -f $S/closing.done ] && break; sleep 10; done", "Waiting for closing.done")]
    [InlineData("until grep -aq \"same coin is not kept\" $S/red.log; do sleep 5; done", "Waiting for red.log")]
    [InlineData("[ -f package.json ] && npm test", "npm test")]
    [InlineData("grep -rn needle src", "grep -rn needle src")]
    [InlineData("python C:/Users/me/AppData/Local/Temp/x/check_all.py --fast", "python check_all.py --fast")]
    [InlineData("if ($ExecutionContext.SessionState.LanguageMode -eq 'FullLanguage') { try { $x = 1 } catch {} }; npm run lint", "npm run lint")]
    [InlineData("echo 'a; b' && ls", "echo 'a; b'")]
    [InlineData("& 'C:\\Program Files\\Git\\bin\\bash.exe' -lc 'bash research/level4/run.sh --fast'", "bash research/level4/run.sh --fast")]
    [InlineData("powershell -NoProfile -ExecutionPolicy Bypass -Command \"cd x; npm test\"", "npm test")]
    [InlineData("timeout 580 gh pr checks 71 --watch >/dev/null 2>&1", "gh pr checks 71 --watch")]
    [InlineData("cd /x && nohup nice -n 10 cargo test --all 2>&1", "cargo test --all")]
    [InlineData("timeout 60 bash -c 'make lint'", "make lint")]
    [InlineData("bash -c ''", "bash -c ''")]
    public void The_command_is_named_without_its_set_up(string command, string label) => Assert.Equal(label, Labels.Short(command));

    [Fact]
    public void No_command_takes_long_to_name()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("curl x", Labels.Short("URL=\"https://h/x?client_id=1&response_type=2&redirect_uri=3&scope=4&state=5&nonce=6&prompt=7&display=8\" curl x"));
        Assert.Equal("npm test", Labels.Short(string.Concat(Enumerable.Range(0, 60).Select(i => $"V{i}=\"some value\" ")) + "npm test"));
        foreach (var part in new[] { "A=\"x ", "try { } catch { ", "cd 'a ", "timeout 5 nice ", "a=b;", "/a/b/c ", "FOO='b' " })
            Labels.Short(string.Concat(Enumerable.Repeat(part, 400)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), clock.Elapsed.ToString());
    }

    [Theory]
    [InlineData("CHECK_WHY='Unit tests' run 'x'", "Unit tests")]
    [InlineData("$env:ANY_CHECK_WHY=\"Read the logs\"; go", "Read the logs")]
    [InlineData("FOO_CHECK_WHY=no run", null)]
    public void The_words_an_agent_gave_a_command_win(string command, string? why) => Assert.Equal(why, Labels.Why(command));

    [Theory]
    [InlineData("nonsense")]
    [InlineData("[]")]
    [InlineData("{\"runs\":[{\"machine\":\"x\"}],\"machines\":7}")]
    public void A_broken_report_never_throws(string json) => Assert.True(Feed.Parse(json) is null or { Runs.Count: 0, Machines.Count: 0 });
}
