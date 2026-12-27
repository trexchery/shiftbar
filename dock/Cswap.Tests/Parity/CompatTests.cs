// The two engines side by side on the same files: locks exclude each other, sealed files open both ways,
// JSON and number texts are the same.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

public class CompatTests
{
    private static string Eval(TestHome home, string code, params string[] args)
    {
        var env = TestHome.Environment(home.Root, home.Home);
        var (exit, stdout, stderr) = Python.Run(new[] { "-c", code }.Concat(args), env, home.Cwd);
        Assert.True(exit == 0, stderr);
        return stdout.Replace("\r\n", "\n");
    }

    /// <summary>The same for code whose answer does not depend on this run.</summary>
    private static string Kept(TestHome home, string code, string file, [System.Runtime.CompilerServices.CallerMemberName] string test = "") =>
        Recorded.Said(test, () => Eval(home, code, file));

    [Fact]
    public void FileLockExcludesThePythonOneBothWays()
    {
        using var home = new TestHome(fixedClock: false);
        var path = home.Store(".lock");
        const string attempt = "import sys\nfrom claude_swap.locking import FileLock\nl=FileLock(sys.argv[1], timeout=0)\nprint(l.acquire())";
        using (var held = new FileLock(path, timeout: 0).Enter())
        {
            Assert.Equal("False\n", Eval(home, attempt, path));
            Assert.False(new FileLock(path, timeout: 0).Acquire());
        }
        Assert.Equal("True\n", Eval(home, attempt, path));
    }

    [Fact]
    public async Task APythonHolderKeepsTheCSharpLockOutUntilItEnds()
    {
        using var home = new TestHome(fixedClock: false);
        var path = home.Store(".lock");
        var marker = home.In("held");
        var release = home.In("release");
        const string hold = "import sys, time, pathlib\nfrom claude_swap.locking import FileLock\n" +
                            "from claude_swap.claude_locks import claude_config_lock\n" +
                            "with FileLock(sys.argv[1]), claude_config_lock():\n  pathlib.Path(sys.argv[2]).write_text('x')\n" +
                            "  end = time.time() + 60\n  while not pathlib.Path(sys.argv[3]).exists() and time.time() < end: time.sleep(0.05)\n";
        var holder = Task.Run(() => Eval(home, hold, path, marker, release));
        var watch = Stopwatch.StartNew();
        while (!File.Exists(marker) && watch.Elapsed.TotalSeconds < 60 && !holder.IsCompleted) Thread.Sleep(50);
        Assert.True(File.Exists(marker), "The Python holder did not take the lock");
        Assert.False(new FileLock(path, timeout: 0).Acquire());
        Assert.Throws<ClaudeCodeLockTimeout>(() => ClaudeLocks.ClaudeConfigLock(timeout: 0.2));
        File.WriteAllText(release, "");
        await holder.WaitAsync(TimeSpan.FromSeconds(60));
        using var again = new FileLock(path, timeout: 5).Enter();
        using var config = ClaudeLocks.ClaudeConfigLock(timeout: 2);
    }

    [Fact]
    public void SealedTextOpensInBothEngines()
    {
        using var home = new TestHome();
        const string secret = "{\"token\": \"synthetic é 😀\"}";
        var mine = Dpapi.Seal(secret);
        var theirs = Eval(home, "import sys, base64\nfrom claude_swap import dpapi\n" +
            "sys.stdout.write(dpapi.seal(dpapi.unseal(sys.argv[1])))", mine);
        Assert.Equal(secret, Dpapi.Unseal(theirs));
    }

    [Fact]
    public void JsonIsWrittenAsPythonWritesIt()
    {
        using var home = new TestHome();
        var documents = new[]
        {
            "{\"b\": 1, \"a\": [1.0, 1.50, -0.0, 1e5, 1E-7, 1e16, 123456789012345678.0, 0.1, 100, -0, 12345678901234567890123]}",
            "{\"text\": \"é \\u0001 \\\" \\\\ / < > + & ' 😀 \\ud800 \u007f\", \"e\": {}, \"f\": [], \"g\": [{}], \"n\": null, \"t\": true}",
            "{\"k\": 1, \"other\": 2, \"k\": 3}",
            "[NaN, Infinity, -Infinity, 1.7976931348623157e308, 5e-324, 2.5, 1e400]",
            "\"top\"",
        };
        var file = home.In("documents.json");
        home.Write(file, PyJson.Dumps(PyJson.Strings(documents)));
        const string code = "import sys, json\nfor d in json.load(open(sys.argv[1], encoding='utf-8')):\n" +
                            "  v = json.loads(d)\n  print(json.dumps(v))\n  print(json.dumps(v, indent=2))\n" +
                            "  print(json.dumps(v, separators=(',', ':')))\n  print(json.dumps(v, sort_keys=True))\n";
        var expected = new StringBuilder();
        foreach (var d in documents)
        {
            var v = PyJson.Parse(d);
            foreach (var text in new[]
                     { PyJson.Dumps(v), PyJson.Dumps(v, indent: 2), PyJson.Dumps(v, compact: true), PyJson.Dumps(v, sortKeys: true) })
                expected.Append(text).Append('\n');
        }
        Assert.Equal(Kept(home, code, file), expected.ToString());
    }

    [Fact]
    public void BrokenJsonIsRefusedWithPythonsWords()
    {
        using var home = new TestHome();
        var texts = new[]
        {
            "", "{", "{\"a\"", "{\"a\":", "{\"a\": 1,", "{\"a\": 1 \"b\": 2}", "[1,", "[1 2]", "[1,]", "{\"a\":1,}", "\"abc", "\"a\nb\"", "\"\\x\"",
            "01", "1.", "1.e5", "+1", "tru", "{'a': 1}", "{}x", "\n\n  nope", "\ufeff{}", "[\"\\u12\"]",
        };
        var file = home.In("texts.json");
        home.Write(file, PyJson.Dumps(PyJson.Strings(texts)));
        const string code = "import sys, json\nfor t in json.load(open(sys.argv[1])):\n" +
                            "  try: json.loads(t); print('ok')\n  except ValueError as e: print(e)\n";
        var mine = string.Concat(texts.Select(t =>
        {
            try { PyJson.Parse(t); return "ok\n"; }
            catch (JsonError e) { return e.Message + "\n"; }
        }));
        Assert.Equal(Kept(home, code, file), mine);
    }

    [Fact]
    public void NumbersRoundAndPrintAsPythonDoes()
    {
        using var home = new TestHome();
        var random = new Random(7);
        var numbers = new List<double>
        {
            0.05, 0.15, 0.25, 0.35, 2.675, 1.005, -2.5, 1e-5, 1e-4, 9999999999999998.0, 1e16, 1e22, 100.0 * 3 / 7, 0.1 + 0.2, -0.0,
        };
        for (var i = 0; i < 400; i++)
            numbers.Add((random.NextDouble() - 0.3) * Math.Pow(10, random.Next(-8, 20)));
        for (var i = 0; i < 200; i++) numbers.Add(random.Next(0, 2000) / 20.0 + 0.05);
        var file = home.In("numbers.txt");
        home.Write(file, string.Join("\n", numbers.Select(n => n.ToString("R", CultureInfo.InvariantCulture))));
        const string code = "import sys\nfor line in open(sys.argv[1]):\n  x = float(line)\n" +
                            "  print(repr(x), repr(round(x, 1)), repr(round(x, 3)), format(x, 'g'), format(x, '.10g'), repr(float(round(x))))\n";
        var mine = string.Concat(numbers.Select(x => string.Join(" ", PyCompat.Repr(x), PyCompat.Repr(PyCompat.Round(x, 1)),
            PyCompat.Repr(PyCompat.Round(x, 3)), PyCompat.G(x), PyCompat.G(x, 10), PyCompat.Repr(PyCompat.Round(x))) + "\n"));
        var theirs = Kept(home, code, file);
        Assert.Equal(theirs.Replace("-0.0\n", "0.0\n"), mine.Replace("-0.0\n", "0.0\n"));
    }

    [Fact]
    public void IsoTimesAreReadAsPythonReadsThem()
    {
        using var home = new TestHome();
        var texts = new[]
        {
            "2030-01-01T00:00:00Z", "2030-01-01T00:00:00+00:00", "2030-06-15T12:30:45.123456789+05:30", "2030-06-15 12:30",
            "2030-06-15T12", "2030-06-15", "20300615T123045Z", "2030-06-15T123045.5-0800", "2030-W24-6", "2030-06-15T12:30:45,5+01",
            "2030-06-15t12:30:00", "2030-6-15", "2030-13-01", "2030-06-15T24:00", "2030-06-15T12:30:45.", "nope", "", "2030-06-15T12:30:45+25:00x",
            "2030-03-30T12:00:00", "2030-10-27T02:30:00", "2030-06-15T24:00:00", "2030-06-15T1230:00", "2030-06-15T12:3000",
            "2030-06-15T12:30+24:00", "2030-06-15T12:30+01:60", "20300615 12", "2030W246", "2030-06-15T24:01",
        };
        var file = home.In("times.json");
        home.Write(file, PyJson.Dumps(PyJson.Strings(texts)));
        const string code = "import sys, json\nfrom datetime import datetime\nfor t in json.load(open(sys.argv[1])):\n" +
                            "  try: print(repr(datetime.fromisoformat(t).timestamp()))\n  except (ValueError, OverflowError, OSError): print('None')\n";
        var mine = string.Concat(texts.Select(t => (PyCompat.FromIsoFormat(t) is { } v ? PyCompat.Repr(v.Timestamp) : "None") + "\n"));
        Assert.Equal(Kept(home, code, file), mine);
    }

    [WindowsFact("its accounts lie in this process's Keychain")]
    public void ProviderStoresWrittenByTheRigAreReadByThePythonEngine()
    {
        using var home = new TestHome();
        home.Codex.Managed(1, "c@example.com");
        home.Grok.Managed(1, "g@example.com");
        home.Agy.Managed(1, "y@example.com");
        home.Claude.Managed(1, "a@example.com");
        const string code = "from claude_swap.providers import codex, grok, antigravity\nfrom claude_swap.switcher import ClaudeAccountSwitcher\n" +
                            "print(codex.identity(codex._unseal_auth(1))['email'], codex._roster()[0]['number'])\n" +
                            "print(grok._unseal(1)[1]['email'], grok._roster()[0]['userId'])\n" +
                            "print(antigravity._unseal(1)['id_token_email'], antigravity._roster()[0]['email'])\n" +
                            "print(ClaudeAccountSwitcher()._read_account_credentials('1', 'a@example.com'))\n";
        Assert.Equal($"c@example.com 1\ng@example.com user-1\ny@example.com y@example.com\n{Made.Creds("1")}\n", Eval(home, code));
    }
}
