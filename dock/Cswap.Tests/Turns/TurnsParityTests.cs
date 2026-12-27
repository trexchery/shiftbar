// The same `check` and `machines` commands on both engines in two equal made-up homes: equal output, exit
// code and files.
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap.Tests;

/// <summary>Both engines on one case. Seed gets each home in turn; what it returns is disposed after the run.</summary>
internal static class Both
{
    public static string PythonExe => Path.Combine(RealHome.Variables("x")["PATH"].Split(Path.PathSeparator)[1],
        OperatingSystem.IsWindows() ? "python.exe" : "python3");

    public static string Script(string name) => Path.Combine(AppContext.BaseDirectory, "parity", name);

    public sealed record Result(string Text, int Code);

    public static void Same(string[] argv, Action<RealHome>? seed = null, Dictionary<string, string>? env = null, string stdin = "",
        List<IDisposable>? held = null, int? expect = null, [System.Runtime.CompilerServices.CallerMemberName] string test = "")
    {
        var said = Recorded.Said($"{test} {PyJson.Dumps(PyJson.Strings(argv))} {PyJson.Dumps(PyJson.Strings((env ?? new()).OrderBy(e => e.Key).Select(e => e.Key + "=" + e.Value)))}", () =>
        {
            var asked = Run(argv, seed, env, stdin, python: true);
            return $"{asked.Code}\n{asked.Text}";
        }).Split('\n', 2);
        var python = new Result(said[1], int.Parse(said[0]));
        var csharp = Run(argv, seed, env, stdin, python: false);
        var theirs = python.Text.Split('\n');
        var ours = csharp.Text.Split('\n');
        var at = Enumerable.Range(0, Math.Min(theirs.Length, ours.Length)).FirstOrDefault(i => theirs[i] != ours[i], Math.Min(theirs.Length, ours.Length));
        Assert.True(python.Text == csharp.Text,
            $"cswap {string.Join(' ', argv)}: the engines differ at line {at}: {(at < theirs.Length ? theirs[at] : "(end)")} | {(at < ours.Length ? ours[at] : "(end)")}\n########## Python ##########\n{python.Text}\n########## C# ##########\n{csharp.Text}");
        if (expect is { } code) Assert.Equal(code, csharp.Code);
    }

    private static Result Run(string[] argv, Action<RealHome>? seed, Dictionary<string, string>? env, string stdin, bool python)
    {
        var started = new RealClock().Time();
        using var real = new RealHome();
        var home = real.Home;
        foreach (var (k, v) in env ?? new()) home.World.Env[k] = v.Replace("{root}", home.Root);
        var held = new List<IDisposable>();
        Seeding = held;
        try
        {
            seed?.Invoke(real);
            var filled = argv.Select(a => a.Replace("{work}", home.Cwd).Replace("{root}", home.Root)).ToArray();
            int code;
            string output, errors;
            var fake = Script("fake_ssh.py");
            if (python)
            {
                var variables = new Dictionary<string, string>(home.World.Env)
                {
                    ["CSWAP_TEST_SERVER"] = "http://127.0.0.1:9", ["CSWAP_TEST_SECRETS"] = Path.Combine(home.Root, "secrets.json"),
                    ["CSWAP_TEST_FORBIDDEN"] = string.Join(Path.PathSeparator, Guard.Forbidden), ["CSWAP_TEST_SSH"] = fake,
                };
                (code, output, errors) = Tests.Python.Run(new[] { Script("py_turns.py") }.Concat(filled), variables, home.Cwd, stdin);
            }
            else
            {
                home.World.Local<MachinesHooks>().SshCommand = (host, _) => [PythonExe, fake, host];
                home.World.In = new StringReader(stdin);
                var run = home.Run(filled);
                (code, output, errors) = (run.Code, run.Out, run.Err);
            }
            var normalize = new Normalize(home.Root, started);
            var text = new StringBuilder($"exit {code}\n--- stdout\n{Plain(normalize, output)}\n--- stderr\n{Plain(normalize, errors)}\n");
            foreach (var path in Directory.EnumerateFileSystemEntries(home.Root, "*", SearchOption.AllDirectories)
                         .OrderBy(p => Plain(normalize, Path.GetRelativePath(home.Root, p).Replace('\\', '/')), StringComparer.Ordinal))
            {
                var name = Path.GetRelativePath(home.Root, path).Replace('\\', '/');
                if (name.StartsWith("tmp/") || name.StartsWith("bin/") || name is "secrets.json" or "tmp" or "bin" || name.Contains("/.git/")
                    || Regex.IsMatch(name, @"\.git/") || name.Contains("link-keys") || name.StartsWith("home/AppData/Local/Microsoft")) continue;
                text.Append("--- ").Append(Plain(normalize, name));
                if (Directory.Exists(path)) text.Append("/\n");
                else
                {
                    string content;
                    try
                    {
                        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        content = name.EndsWith(".lock") ? "" : new StreamReader(file, new UTF8Encoding(false)).ReadToEnd();
                    }
                    catch (IOException) { content = "(in use)"; }
                    // this engine's own certificate, and names and secrets made anew each time
                    if (name.EndsWith("links.json"))
                        content = Regex.Replace(Regex.Replace(content, ",\\s*\"(cert|private)\": \"[^\"]*\"", ""), "\"(id|local)\": \"[0-9a-f]+\"", "\"$1\": \"<$1>\"");
                    text.Append('\n').Append(Plain(normalize, content)).Append('\n');
                }
            }
            return new Result(text.ToString(), code);
        }
        finally
        {
            foreach (var each in held) each.Dispose();
        }
    }

    /// <summary>What a seed holds open until its run is over.</summary>
    public static List<IDisposable> Seeding { get => _seeding.Value!; set => _seeding.Value = value; }
    private static readonly AsyncLocal<List<IDisposable>> _seeding = new();

    private static string Plain(Normalize n, string text)
    {
        text = n.Content(text.Replace("\r\n", "\n"));
        text = Regex.Replace(text, @"\d{19}-[0-9a-f]{6}", "<id>");
        text = Regex.Replace(text, @"(?<![0-9a-f])[0-9a-f]{24}(?![0-9a-f])", "<hash>");
        text = Regex.Replace(text, @"( workers?, )\d+s\)", "$1<seconds>s)");
        text = Regex.Replace(text, "(\"pid\": ?)\\d+", "$1<pid>");
        text = Regex.Replace(text, "(\"client\": ?\")[0-9a-f]{16}", "$1<client>");
        text = Regex.Replace(text, "(remote/)[0-9a-f]{16}", "$1<client>");
        text = Regex.Replace(text, "(projects/)[0-9a-f]{16}", "$1<key>");
        text = Regex.Replace(text, @"\[\s*""[\d.]+""\s*\]|(""seconds"": \[)[\d., ]+\]", "$1<seconds>]");
        return text;
    }
}

public class CheckParityTests
{
    private static void Record(RealHome real, string id, string label, bool held = true, int workers = 3, bool waiting = false, double queued = 1)
    {
        var queue = new Queue(real.Checks.Replace('/', Path.DirectorySeparatorChar), 8);
        var record = new JsonObject
        {
            ["id"] = id, ["pid"] = Environment.ProcessId, ["queued"] = queued, ["start"] = 100, ["workers"] = workers,
            ["waiting"] = waiting, ["label"] = label.Length > 0 ? label : null, ["command"] = "npm test",
        };
        if (held)
        {
            queue.Hold(record);
            Both.Seeding.Add(new Undo(() => queue.Drop(record)));
        }
        queue.Write(record);
    }

    internal sealed class Undo(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    [Theory]
    [InlineData("check", "--help")]
    [InlineData("check", "-h")]
    [InlineData("check")]
    [InlineData("check", "--")]
    [InlineData("check", "--workers", "x", "true")]
    [InlineData("check", "--timeout", "soon", "true")]
    [InlineData("check", "--setup", "maybe")]
    [InlineData("check", "--status")]
    [InlineData("check", "--status", "--json")]
    [InlineData("check", "--setup", "status")]
    public void WordsOnly(params string[] argv) => Both.Same(argv);

    [Theory]
    [InlineData("check", "echo hi; echo wrong >&2; exit 3")]
    [InlineData("check", "--", "echo", "a b", "c'd", "$HOME")]
    [InlineData("check", "echo", "one two")]
    [InlineData("check", "--why", "Unit tests", "--workers", "2", "--timeout", "0", "echo $CHECK_JOBS $OMP_NUM_THREADS $ANY_CHECK_JOBS $SHIFTBAR_CHECK | grep -c -")]
    [InlineData("check", "--workers", "0", "echo $CHECK_JOBS")]
    [InlineData("check", "--here", "true")]
    [InlineData("check", "--wor=1", "echo $CHECK_JOBS")]
    [InlineData("check", "sleep 8", "--timeout", "0.001")]
    [InlineData("check", "--timeout", "0.001", "sleep 8")]
    public void Runs(params string[] argv) => Both.Same(argv);

    [Fact]
    public void Status()
    {
        Action<RealHome> two = real =>
        {
            Record(real, "a", "Ünit tests", queued: 2);
            Record(real, "b", "", queued: 1, workers: 1);
            Record(real, "c", "Waits", queued: 3, waiting: true, workers: 0);
            Record(real, "stale", "gone", held: false);
            File.WriteAllText(Path.Combine(real.Checks, "live", "damaged.json"), "{");
        };
        Both.Same(["check", "--status"], two, expect: 0);
        Both.Same(["check", "--status", "--json"], two, expect: 0);
    }

    [Fact]
    public void DamagedTimesAndAQueueThatCannotBeWritten()
    {
        Both.Same(["check", "true"], real => RealHome.Put(real.Checks, "times.json", "{not json"), expect: 0);
        Both.Same(["check", "exit 4"], real => RealHome.Put(real.Home.Root, "checks", "a file"), expect: 4);
    }

    [Fact]
    public void InsideAnotherCheck() =>
        Both.Same(["check", "echo $CHECK_JOBS in $SHIFTBAR_CHECK"], env: new() { ["SHIFTBAR_CHECK"] = "outer", ["CHECK_JOBS"] = "3" }, expect: 0);

    private static void Instructions(RealHome real)
    {
        RealHome.Put(real.Home.Root, "bin/cswap.exe", "");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(real.Home.Root, "bin", "cswap.exe"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        real.Home.Write(".claude/CLAUDE.md", "# Mine\r\n\r\nkeep ü\r\n");
        Directory.CreateDirectory(real.Home.In(".codex"));
        real.Home.Write(".gemini/GEMINI.md", "before\n<!-- shiftbar: turns, end -->\n");
        Directory.CreateDirectory(real.Home.In(".grok"));
        File.WriteAllBytes(real.Home.In(".grok", "AGENTS.md"), [0xff, 0xfe, 0x00]);
    }

    [Fact]
    public void SetupOnOffStatus()
    {
        Both.Same(["check", "--setup", "on"], Instructions, expect: 0);
        Both.Same(["check", "--setup", "off"], Instructions, expect: 0);
        Both.Same(["check", "--setup", "status"], Instructions, expect: 0);
        Both.Same(["check", "--setup", "off"], real =>
        {
            Instructions(real);
            Turns.SetUp(true, real.Home.Home, "C:/x/cswap.exe");
        }, expect: 0);
        Both.Same(["check", "--setup", "status"], real =>
        {
            Instructions(real);
            Turns.SetUp(true, real.Home.Home, "C:/x/cswap.exe");
        }, expect: 0);
    }
}

public class MachinesParityTests
{
    private static void Two(RealHome real) =>
        RealHome.Put(real.Checks, "machines.json", "{\"client\": \"cccccccccccccccc\", \"other\": 1, \"machines\": [{\"host\": \"mini\", \"name\": \"Mïni\", \"cores\": 12, \"system\": \"Darwin arm64\"}, {\"host\": \"-bad\"}]}");

    private static void Ssh(RealHome real) =>
        real.Home.Write(".ssh/config", "Host github.com\n  User git\nHost mini studio\nHost *\n  User me\nInclude more*\nHOST=Kay\n");

    [Theory]
    [InlineData("machines", "--help")]
    [InlineData("machines")]
    [InlineData("machines", "bogus")]
    [InlineData("machines", "list", "--help")]
    [InlineData("machines", "add", "--help")]
    [InlineData("machines", "add")]
    [InlineData("machines", "add", "a b")]
    [InlineData("machines", "add", "--", "-oProxyCommand=x")]
    [InlineData("machines", "remove", "nobody")]
    [InlineData("machines", "why", "--help")]
    [InlineData("machines", "connect", "--help")]
    [InlineData("machines", "reach", "--help")]
    [InlineData("machines", "watch", "--help")]
    [InlineData("machines", "list")]
    [InlineData("machines", "list", "--json")]
    public void Words(params string[] argv) => Both.Same(argv);

    [Fact]
    public void Listing()
    {
        Action<RealHome> seeded = real =>
        {
            Two(real);
            Ssh(real);
            real.Home.Write(".ssh/more.conf", "Host attic\n");
        };
        Both.Same(["machines", "list"], seeded, expect: 0);
        Both.Same(["machines", "list", "--json"], seeded, expect: 0);
        Both.Same(["machines", "list"], Ssh, expect: 0);
        Both.Same(["machines", "list"], Two, expect: 0);
    }

    [Fact]
    public void DamagedFiles()
    {
        Action<RealHome> damaged = real =>
        {
            RealHome.Put(real.Checks, "machines.json", "[");
            RealHome.Put(real.Checks, "links.json", "{");
        };
        Both.Same(["machines", "list", "--json"], damaged, expect: 0);
        Both.Same(["machines", "add", "good"], damaged, expect: 0);
        Both.Same(["machines", "reach", "link-0123456789abcdef", "true"], damaged, expect: 255);
        Both.Same(["machines", "connect"], real => RealHome.Put(real.Checks, "links.json", "{"), expect: 1);
    }

    [Theory]
    [InlineData("good")]
    [InlineData("nogit")]
    [InlineData("odd")]
    [InlineData("gone")]
    [InlineData("silent")]
    public void Adding(string host)
    {
        Both.Same(["machines", "add", host], Two);
        Both.Same(["machines", "add", host, "--name", "My box"]);
    }

    [Fact]
    public void Removing()
    {
        Both.Same(["machines", "remove", "mini"], Two, expect: 0);
        Both.Same(["machines", "remove", "gone"], real => RealHome.Put(real.Checks, "machines.json",
            "{\"client\": \"cccccccccccccccc\", \"machines\": [{\"host\": \"gone\", \"name\": \"Gone\", \"cores\": 1}]}"), expect: 0);
    }

    private static void Repository(RealHome real, Action<string>? more = null)
    {
        var folder = real.Home.Cwd;
        RealHome.Git(folder, "init", "-q");
        RealHome.Put(folder, "a.py", "x = 1\n");
        more?.Invoke(folder);
    }

    [Fact]
    public void Why()
    {
        Both.Same(["machines", "why"], expect: 1);
        Both.Same(["machines", "why", "{work}"], real => Repository(real), expect: 0);
        Both.Same(["machines", "why", "."], real => Repository(real, f => RealHome.Put(f, ".env", "A=1\n")), expect: 1);
        Both.Same(["machines", "why"], real => Repository(real, f => RealHome.Put(f, ".shiftbar-local", "")), expect: 1);
        Both.Same(["machines", "why"], real => Repository(real, f => RealHome.Put(f, "photo.jpg", "x")), expect: 1);
        Both.Same(["machines", "why", "nowhere"], expect: 1);
    }

    [Theory]
    [InlineData("machines", "allow", "a.py")]
    [InlineData("machines", "reach", "mini", "true")]
    [InlineData("machines", "reach", "--awake", "link-0123456789abcdef", "sh -s")]
    public void Refusals(params string[] argv) => Both.Same(argv, expect: argv[1] == "allow" ? 1 : 255);

    [Theory]
    [InlineData("machines", "connect")]
    [InlineData("machines", "connect", "--json")]
    public void ConnectingWithNobodyToAnswer(params string[] argv) => Both.Same(argv, expect: 1);

    /// <summary>The list of connected computers held by another program past its time limit.</summary>
    [Fact]
    public void ALockedListOfConnectedComputers()
    {
        static void Locked(RealHome real)
        {
            RealHome.Put(real.Checks, "links.json", "{\"links\": {\"0123456789abcdef\": {\"key\": \"00\", \"dials\": true}}}");
            var held = new FileLock(Paths.Join(real.Checks, "links.lock"), 1).Enter();
            Both.Seeding.Add(held);
        }

        Both.Same(["machines", "remove", "link-0123456789abcdef"], Locked, expect: 1);
        Both.Same(["machines", "connect"], Locked, expect: 1);
    }

    /// <summary>Shiftbar reads one report per line, and `watch` ends once nobody reads. Both run as programs here.</summary>
    [Fact]
    public async Task WatchReportsAndEndsWithItsReader()
    {
        if (RealHome.Program() is not { } program) return; // needs Cswap.Cli built
        using var real = new RealHome();
        var said = new List<string>();
        foreach (var command in new[] { [Both.PythonExe, "-m", "claude_swap"], program })
        {
            var info = new ProcessStartInfo(command[0])
            {
                UseShellExecute = false, WorkingDirectory = real.Home.Cwd, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in command.Skip(1).Concat(["machines", "watch"])) info.ArgumentList.Add(argument);
            info.Environment.Clear();
            foreach (var (k, v) in real.Home.World.Env) info.Environment[k] = v;
            info.Environment["PYTHONPATH"] = Path.Combine(Tests.Python.Repository, "src");
            using var watch = Process.Start(info)!;
            try
            {
                var first = await watch.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40));
                said.Add(first!);
                watch.StandardOutput.Close();
                Assert.True(watch.WaitForExit(30000), string.Join(' ', command) + " did not end with its reader");
                // Python's own end after a broken pipe is 120: its last flush fails
                if (command == program) Assert.Equal(0, watch.ExitCode);
            }
            finally
            {
                if (!watch.HasExited) watch.Kill(entireProcessTree: true);
            }
        }
        Assert.Equal(said[0], said[1]);
    }
}

public class SnapshotParityTests
{
    [Fact]
    public void BothEnginesSayTheSameOfTexts()
    {
        using var real = new RealHome();
        var looks = new List<(byte[], string)>();
        var texts = new[]
        {
            "password = config.password1\ntoken = next_token(2)\n", "password: ${{ secrets.DB_1 }}\nsecretName: my-app-tls-2\n", "DB_PASSWORD=change-me-12345\n",
            "KEY = '" + "sk-ant-" + "api03-" + string.Concat(Enumerable.Repeat("Ab3", 30)) + "'\n", "-----BEGIN " + "PRIVATE KEY-----\n" + new string('A', 64),
            "-----BEGIN " + "RSA PRIVATE KEY-----\\n" + new string('A', 64), "//r.example.com/:_authToken=" + "a1b2c3d4e5" + "\n", "[db]\nDB_PASSWORD=" + "Tr0ub4dor" + "9xq\n",
            "token: " + "9f8e7d6c5b4a" + "\n", "password: " + "Tr0ub4dor9xq" + "\r\n", "{\"db\": {\"password\": \"" + "Tr0ub4dor" + "9xq\"}}\n", "{\"token\":\"" + "9f8e7d6c5b4a" + "\"}\n",
            "SECRET_KEY = '" + "k3J9sQ2mX7vB4nR8tY1w" + "z6'\n", "URL = 'postgres://" + "admin:Tr0ub4dor9" + "@db:5432/shop'\n", "SECRET_KEY: str = \"" + "k3J9sQ2mX7vB4nR8tY1w" + "z6\"\n",
            "K = os.environ.get(\"SECRET_KEY\", \"" + "k3J9sQ2mX7vB4nR8tY1w" + "z6\")\n", "{\"Default\": \"Server=db;User Id=sa;Password=" + "Tr0ub4dor" + "9xq;\"}\n",
            "AKIA" + "ABCDEFGH12345678" + " é", "é" + "AKIA" + "ABCDEFGH12345678", "ghp_" + new string('a', 36), "ftp://me:" + "secret@example.com/", "https://u:" + "Qm9x7Lp2zz@localhost/x",
            "https://u:" + "Qm9x7Lp2zz@host.example/x", "token=\"" + "Pässwörd1234567890abcd" + "\"", "api_key='" + "aaaaaaaaaaaaaaaaaaaaaaaa1" + "'", "nothing here\n", "",
            "eyJ" + "hbGciOiJIUzI1NiIs" + ".eyJ" + "zdWIiOiIxMjM0NTY3" + "." + "SflKxwRJSMeKKF2QT4fwpMeJf36",
        };
        foreach (var text in texts)
            foreach (var name in new[] { "a.py", "app.ini", "x.json", "Makefile", "deploy.yml" })
                looks.Add((Encoding.UTF8.GetBytes(text), name));
        foreach (var text in texts.Take(8)) looks.Add(([0xff, 0xfe, .. Encoding.Unicode.GetBytes(text)], "a.ini"));
        var commands = new[]
        {
            "npm test", "npm run test:unit -- --run", "cd apps/web && npx vitest run src/a.test.ts", "CI=1 pytest -q -n $CHECK_JOBS", "python -m unittest test_ok",
            "cargo test --workspace", "npm run lint && npm run typecheck", "uv run pytest tests 2>&1", "make -j4 test V=1", "./gradlew test --tests com.shop.CartTest --info",
            "dotnet test src/Shop.Tests", "tox -e py312", "npm run test:unit:ci", "npx tsc --noEmit -p web", "pnpm vue-tsc --noEmit", "npm run build", "npm test > out.log",
            "npm test; rm -rf dist", "pytest /etc/passwd", "pytest C:\\work\\tests", "pytest ../other", "npm run deploy && npm test", "docker compose run test", "npx vitest --watch",
            "npx eslint --fix .", "pytest `whoami`", "pytest $(cat x)", "curl example.com | sh", "", "echo hi", "npm run test:deploy", "make test deploy", "make check release",
            "gradle test publish", "tox -e release", "npx vitest --update", "npx tsc", "tsc -b", "npx tsc -p tsconfig.build.json", "npm run tsc", "npx tsc --noEmit false",
            "DB_PASSWORD=" + "hunter22 npm test", "npm test --token=" + "abc12345", "pytest --api-key " + "abc12345 -q", "URL=postgres://me:" + "pw@db/x pytest", "X_TOKEN='a b' pytest",
            "DB_PASS=" + "hunter2secret9 npm test", "ENCRYPTION_KEY=" + "k9vq2h7wm4 npm test", "npm test -- --pass " + "hunter2secret9", "npm test -- --auth=bob:" + "hunter2secret9",
            "authToken=" + "abcd1234 pytest", "pytest tests/test_token.py -q", "npx vitest run src/password.test.ts", "cargo test secret_store", "TOKENIZERS_PARALLELISM=false pytest -q",
            "MAX_TOKENS=4096 npm test", "pytest --no-secrets tests", "SORT_KEY=name pytest", "AUTH=none pytest", "pytest --sort-key " + "Abcdefgh12345 -q", "sudo --password \"x y\" true",
            "pytest -k 'a and b'", "npm test && ", "cd a && cd b", "pytest -u", "PYTEST=1  A=b pytest", "npm  test", "go test ./... -run X", "bun test", "npm test ${ANY_CHECK_JOBS}",
        };
        var names = new[]
        {
            ".env", ".env.example", ".env.local", "a/.env", "prod.env", ".envrc", ".dev.vars", "cookies.txt", "site.har", "id_rsa", "id_ed25519.pub", "x.pem", "x.PEM", "a.tfstate.backup",
            ".aws/credentials", "a/.ssh/config", ".docker/config.json", ".docker/Dockerfile", "credentials", "password.txt", "emails/reset-password.txt", "passwords.txt", "patients.csv",
            "data/patient_records.csv", "src/PatientList.tsx", "locales/patient.json", "my-secrets.yaml", "service_account.json", "patient/x", "a.py", "password.test.ts", "Makefile",
            "passport.jpg", "scan.png", "notes.pages", "dump.sql", "voice.m4a", ".gitignore", ".npmrc", "x.lock", ".claude/settings.json", ".mcp.json", ".vscode/tasks.json",
            ".husky/pre-commit", ".github/workflows/x.yml", "CLAUDE.md", "docs/AGENTS.md", "run.exe", "tools/go.ps1", "x.lnk", "shop.code-workspace", "site.pth", "snap.txt",
            ".git", ".GIT", "git~1", "GIT~12", ".g\u200cit", ".git.", ".git ", "gitx", "a.json5", "x.webmanifest", ".env.sh", "config", ".hidden", "a.b.c", "x\n",
        };
        var near = new[] { "127.0.0.1", "192.168.1.4", "10.0.0.9", "100.101.2.3", "169.254.1.1", "8.8.8.8", "::1", "x", "127.1", "01.2.3.4", "172.32.0.1", "172.31.255.255",
            "192.0.0.9", "192.0.0.10", "192.0.0.11", "240.0.0.1", "255.255.255.255", "0.0.0.0", "100.128.0.1", "198.19.0.1", "224.0.0.1", "300.1.1.1" };
        var tidy = new[] { "Mac\u001b[31m\n mini" + new string('x', 99), "  a \u00a0 b\u200b\t ", "", "né 😀 " + string.Concat(Enumerable.Repeat("😀", 50)), "a\u3000b\u2028c" };
        var facts = new[] { "system Linux x86_64\nname box\nram 5 10\ncores 8\nload 2,00 1 1\ndisk 3 9\n", "cores x\nram 1\ndisk a b\nload\ngit yes\nname  Mac mini \nzzz 1", "cores 0\r\nload { 1.5 2.0 }\n" };
        var history = new[] { new[] { "C:\\Work\\Shop", "npm  test" }, new[] { "/home/é", " a\tb\nc " } };
        var sign = new[] { new object[] { new string('a', 64), new string('1', 32), 48731 } };
        var programs = new[] { "C:/x/cswap.exe", "/Users/o'neil/cswap" };
        var asked = new JsonObject
        {
            ["looks"] = PyJson.Arr(looks.Select(l => (JsonNode?)PyJson.Arr([Convert.ToBase64String(l.Item1), l.Item2])).ToList()),
            ["commands"] = PyJson.Strings(commands), ["names"] = PyJson.Strings(names), ["near"] = PyJson.Strings(near), ["tidy"] = PyJson.Strings(tidy),
            ["facts"] = PyJson.Strings(facts),
            ["history"] = PyJson.Arr(history.Select(h => (JsonNode?)PyJson.Strings(h)).ToList()),
            ["sign"] = PyJson.Arr(sign.Select(s => (JsonNode?)PyJson.Arr([(string)s[0], (string)s[1], (int)s[2]])).ToList()),
            ["programs"] = PyJson.Strings(programs),
        };
        var output = Recorded.Said(nameof(BothEnginesSayTheSameOfTexts), () =>
        {
            var (code, text, errors) = Tests.Python.Run([Both.Script("py_pure.py")], new Dictionary<string, string>(real.Home.World.Env), real.Home.Cwd, PyJson.Dumps(asked));
            Assert.True(code == 0, errors);
            return text;
        });
        var said = PyJson.ParseObject(output)!;

        void Equal<T>(string what, IReadOnlyList<T> inputs, IEnumerable<JsonNode?> mine)
        {
            var theirs = (JsonArray)said[what]!;
            var all = mine.ToList();
            var wrong = all.Select((v, i) => (v, i)).Where(p => !PyJson.Same(p.v, theirs[p.i]))
                .Select(p => $"  {what}[{p.i}] {inputs[p.i]}: Python {PyJson.Dumps(theirs[p.i])}, C# {PyJson.Dumps(p.v)}").ToList();
            Assert.True(wrong.Count == 0, "\n" + string.Join("\n", wrong.Take(20)));
            Assert.Equal(theirs.Count, all.Count);
        }

        Equal("looks", looks.Select(l => Encoding.UTF8.GetString(l.Item1) + " / " + l.Item2).ToList(), looks.Select(l => (JsonNode?)Snapshot.LooksSecret(l.Item1, l.Item2)));
        Equal("masked", commands, commands.Select(c => (JsonNode?)Turns.Masked(c)));
        Equal("portable", commands, commands.Select(c => (JsonNode?)Machines.Portable(c)));
        Equal("names", names, names.Select(n => (JsonNode?)PyJson.Arr([
            Snapshot.Private().IsMatch(n), Snapshot.Source().IsMatch(n), Snapshot.Acts().IsMatch(n), Snapshot.Settings().IsMatch(n),
            Snapshot.Fields().IsMatch(n), Snapshot.GitsOwn(n)])));
        Equal("near", near, near.Select(a => (JsonNode?)Link.Near(a)));
        Equal("tidy", tidy, tidy.Select(t => (JsonNode?)Link.Tidy(t)));
        Equal("facts", facts, facts.Select(t => (JsonNode?)Machines.FactsOf(t)));
        Equal("history", history, history.Select(h => (JsonNode?)Turns.HistoryKey(h[0], h[1])));
        Equal("sign", sign, sign.Select(s => (JsonNode?)Link.Sign((string)s[0], "here", s[1], s[2])));
        Equal("scripts", ["LOAD", "LEARN", "FIRST", "RUN"], new[] { Machines.LoadScript, Machines.LearnScript, Machines.FirstScript, Machines.RunScript }.Select(s => (JsonNode?)s));
        Equal("instructions", programs, programs.Select(p => (JsonNode?)Turns.Instructions(p)));
    }

    /// <summary>A check one engine runs is in the other's queue while it runs, and gone after.</summary>
    [Fact]
    public void ACheckOfOneEngineIsInTheOthersQueue()
    {
        using var real = new RealHome();
        var info = new ProcessStartInfo(Both.PythonExe) { UseShellExecute = false, WorkingDirectory = real.Home.Cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "-m", "claude_swap", "check", "--why", "From Python", "sleep 8" }) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var (k, v) in real.Home.World.Env) info.Environment[k] = v;
        info.Environment["PYTHONPATH"] = Path.Combine(Tests.Python.Repository, "src");
        var queue = new Queue(real.Checks.Replace('/', Path.DirectorySeparatorChar), 8);
        using var check = Process.Start(info)!;
        try
        {
            var waited = Stopwatch.StartNew();
            while (!queue.Records().Any(r => r["waiting"].Bool() == false) && waited.Elapsed.TotalSeconds < 30) Thread.Sleep(100);
            var record = Assert.Single(queue.Records());
            Assert.Equal(("From Python", "sleep 8"), (record["label"].Str(), record["command"].Str()));
            Assert.Equal(0, Turns.Run("true", queue: queue)); // and this one still gets its turn beside it
        }
        finally
        {
            if (!check.WaitForExit(30000)) check.Kill(entireProcessTree: true);
        }
        Assert.Empty(queue.Records());
    }

    private static JsonObject Project(RealHome real, string folder, string baseDir, params string[] more)
    {
        var (code, output, errors) = Tests.Python.Run(new[] { Both.Script("py_project.py"), folder, baseDir }.Concat(more),
            new Dictionary<string, string>(real.Home.World.Env), real.Home.Cwd);
        Assert.True(code == 0, errors);
        return PyJson.ParseObject(output)!;
    }

    /// <summary>One project, one folder of ours, both engines in turn: the same commit, and each brings back what the other sent.</summary>
    [Fact]
    public void BothEnginesMakeTheSameCommitAndShareTheSideRepository()
    {
        using var real = new RealHome();
        var folder = real.Folder("shop");
        RealHome.Git(folder, "init", "-q");
        RealHome.Put(folder, "src/test_ok.py", "x\n");
        RealHome.Put(folder, ".gitignore", "ignored.txt\n");
        RealHome.Put(folder, "ignored.txt", "mine\n");
        RealHome.Put(folder, "ünï.txt", "ü\n");
        var python = Project(real, folder, real.Checks, "take");
        var mine = new Project(folder, real.Checks.Replace('/', Path.DirectorySeparatorChar));
        var (commit, tree) = mine.Take();
        Assert.Equal((python["key"].Str(), python["commit"].Str(), python["tree"].Str()), (mine.Key, commit, tree));
        var sub = Project(real, Paths.Join(folder, "src"), real.Checks, "take");
        Assert.Equal(("src", mine.Key), (sub["rel"].Str(), new Project(Paths.Join(folder, "src"), real.Checks).Key));

        // what came back from "there": a change, a new file, one that acts by itself
        RealHome.Put(folder, "src/test_ok.py", "from there\n");
        RealHome.Put(folder, "new.txt", "new\n");
        RealHome.Put(folder, "run.cmd", "x\n");
        mine.Git(["add", "-A", "--", mine.Root]);
        var made = Encoding.UTF8.GetString(mine.Git(["commit-tree", Encoding.UTF8.GetString(mine.Git(["write-tree"])).Trim(), "-m", "result"])).Trim();
        void Reset()
        {
            RealHome.Put(folder, "src/test_ok.py", "edited here\n");
            foreach (var name in new[] { "new.txt", "run.cmd", "src/test_ok.py.result" }) File.Delete(Paths.Join(folder, name));
        }

        Reset();
        var theirs = Project(real, folder, real.Checks, "back", commit, made);
        var after = (Theirs: File.ReadAllText(Paths.Join(folder, "src/test_ok.py.result")), New: File.ReadAllText(Paths.Join(folder, "new.txt")));
        Reset();
        var (written, kept, refused) = mine.BringBack(commit, made);
        Assert.Equal(PyJson.Dumps(theirs), PyJson.Dumps(new JsonObject
        {
            ["written"] = PyJson.Strings(written),
            ["kept"] = PyJson.Arr(kept.Select(k => (JsonNode?)PyJson.Strings([k.Name, k.Copy])).ToList()),
            ["refused"] = PyJson.Strings(refused),
        }));
        Assert.Equal(after, (File.ReadAllText(Paths.Join(folder, "src/test_ok.py.result")), File.ReadAllText(Paths.Join(folder, "new.txt"))));

        RealHome.Put(folder, "app.ini", "DB_PASSWORD=" + "Tr0ub4dor" + "9xq\n");
        RealHome.Git(folder, "add", "-A");
        var stays = Project(real, folder, real.Checks, "take")["stays"].Str();
        Assert.Equal(stays, Assert.Throws<Stays>(() => mine.Take()).Message);
    }

    /// <summary>During an update both engines run on the same files: each must see the other's locks.</summary>
    [Fact]
    public void TheLocksExcludeEachOtherAcrossBoth()
    {
        using var real = new RealHome();
        var file = Paths.Join(real.Home.Root, "queue.lock");
        using (new FileLock(file, 1).Enter())
        {
            var (_, output, errors) = Tests.Python.Run([Both.Script("py_lock.py"), file, "try"], new Dictionary<string, string>(real.Home.World.Env), real.Home.Cwd);
            Assert.True(output.Trim() == "held", output + errors);
        }
        var queue = new Queue(real.Checks, 8);
        var record = new JsonObject { ["id"] = "r", ["pid"] = Environment.ProcessId, ["queued"] = 1 };
        queue.Write(record);
        var info = new ProcessStartInfo(Both.PythonExe) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        info.ArgumentList.Add(Both.Script("py_lock.py"));
        info.ArgumentList.Add(Paths.Join(queue.Live, "r.lock"));
        info.ArgumentList.Add("hold");
        info.Environment.Clear();
        foreach (var (k, v) in real.Home.World.Env) info.Environment[k] = v;
        info.Environment["PYTHONPATH"] = Path.Combine(Tests.Python.Repository, "src");
        using var holder = Process.Start(info)!;
        try
        {
            Assert.Equal("holding", holder.StandardOutput.ReadLine());
            Assert.Single(queue.Records()); // held by the Python engine
        }
        finally
        {
            holder.StandardInput.WriteLine();
            holder.WaitForExit(20000);
        }
        Assert.Empty(queue.Records());
    }
}
