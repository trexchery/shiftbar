// One command (or several in a row) on both engines in two equal made-up homes, against the same fake
// services; then stdout, stderr, exit code, the files of the home, the credential stores and the requests
// must be equal (after Normalize).
//
// To add a case, put a [Fact] in a class of your own:
//
//   [Fact]
//   public void RemoveAsksFirst() => Parity.Same(new Case(["remove", "2"])
//   {
//       Seed = h => h.Claude.Managed(1, "a@example.com").Managed(2, "b@example.com").Live("a@example.com"),
//       Routes = s => s.On(Oauth.UsageUrl, new JsonObject { ... }),   // the fake services, for both engines
//       Stdin = "n\n",
//   });
//
// "{home}" and "{work}" in arguments become each side's home and current folder. Env adds variables to both.
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

internal sealed class Case(params string[][] commands)
{
    /// <summary>The argv of each command, run one after the other in the same home.</summary>
    public string[][] Commands { get; } = commands;
    public Action<TestHome>? Seed { get; init; }
    public Action<FakeServer>? Routes { get; init; }
    public Dictionary<string, string> Env { get; init; } = new();
    public string Stdin { get; init; } = "";
}

internal sealed record Outcome2(List<string> Commands, SortedDictionary<string, string> Files,
    SortedDictionary<string, string> Secrets, List<string> Requests);

internal static class Parity
{
    private static readonly AsyncLocal<double> When = new(); // it goes along to the thread of the local server

    /// <summary>When the case started, for data that must lie before or after it: the same for both sides, and again when it is repeated.</summary>
    public static double Now => When.Value == 0 ? new RealClock().Time() : When.Value;

    public static void Same(Case c, [CallerMemberName] string test = "")
    {
        var key = Recorded.Key(test, c);
        if (!Recorded.Recording && Recorded.Of(key) is { Count: > 0 } kept)
        {
            Exception? first = null;
            foreach (var (at, answer) in kept)
                try { Compare(c, answer, CSharp(c, at)); return; }
                catch (Xunit.Sdk.XunitException e) { first ??= e; }
            throw first!;
        }
        var now = Math.Floor(new RealClock().Time());
        var python = Python(c, now);
        Compare(c, python, CSharp(c, null, now));
        if (Recorded.Recording) Recorded.Add(key, now, python);
    }

    private static void Compare(Case c, Outcome2 python, Outcome2 csharp)
    {
        // A case that made routes is meant to reach them: two silent engines would prove nothing.
        if (c.Routes is not null && python.Requests.Count == 0) Assert.Fail("No request reached the fake services.");
        Equal("commands", string.Join("\n=====\n", python.Commands), string.Join("\n=====\n", csharp.Commands));
        Equal("files", Lines(python.Files), Lines(csharp.Files));
        Equal("credential stores", Lines(python.Secrets), Lines(csharp.Secrets));
        Equal("requests", string.Join("\n", python.Requests), string.Join("\n", csharp.Requests));
    }

    private static string Lines(SortedDictionary<string, string> map) => string.Join("\n", map.Select(p => $"--- {p.Key}\n{p.Value}"));

    private static void Equal(string what, string python, string csharp)
    {
        if (python != csharp)
            Assert.Fail($"The engines differ in {what}.\n########## Python ##########\n{python}\n########## C# ##########\n{csharp}");
    }

    private static string[] Fill(string[] argv, TestHome home) =>
        [.. argv.Select(a => a.Replace("{home}", home.Home).Replace("{work}", home.Cwd))];

    private static Outcome2 CSharp(Case c, double? then, double now = 0)
    {
        var started = When.Value = then ?? now;
        using var home = new TestHome(fixedClock: false);
        if (then is { } at) home.World.Clock = new ClockAt(at);
        foreach (var (k, v) in c.Env) home.World.Env[k] = v;
        c.Routes?.Invoke(home.Server);
        c.Seed?.Invoke(home);
        var normalize = new Normalize(home.Root, started);
        // What Python's text mode writes: \r\n on Windows.
        var results = new List<string>();
        foreach (var command in c.Commands)
        {
            home.World.In = new StringReader(c.Stdin);
            var run = home.Run(Fill(command, home));
            results.Add(Command(normalize, command, run.Code, run.Out, run.Err));
        }
        var secrets = new Dictionary<string, string>();
        foreach (var ((service, account), value) in home.Keychain.Data) secrets[$"{service}\n{account}"] = value;
        foreach (var (target, blob) in home.WinCredentials.Data)
            secrets["wincred\n" + target.Split(':', 2)[1]] = Encoding.UTF8.GetString(blob);
        return Finish(results, home, normalize, secrets, home.Server.Requests);
    }

    private static Outcome2 Python(Case c, double now)
    {
        var started = When.Value = now;
        var requests = new List<SentRequest>();
        var secretsFile = "";
        TestHome home;
        // Seeding goes through the engine's sealing, so it needs a World; the engine under test is Python.
        using (home = new TestHome(fixedClock: false))
        {
            c.Routes?.Invoke(home.Server);
            c.Seed?.Invoke(home);
            secretsFile = Path.Combine(home.Root, "secrets.json");
            var seeded = new JsonObject();
            foreach (var ((service, account), value) in home.Keychain.Data) seeded[$"{service}\n{account}"] = value;
            foreach (var (target, blob) in home.WinCredentials.Data)
                seeded["wincred\n" + target.Split(':', 2)[1]] = Encoding.UTF8.GetString(blob);
            File.WriteAllText(secretsFile, PyJson.Dumps(seeded));

            using var server = new LocalServer(home.Server);
            var env = TestHome.Environment(home.Root, home.Home);
            foreach (var (k, v) in c.Env) env[k] = v;
            env["CSWAP_TEST_SERVER"] = server.Url;
            env["CSWAP_TEST_SECRETS"] = secretsFile;
            env["CSWAP_TEST_FORBIDDEN"] = string.Join(Path.PathSeparator, Guard.Forbidden);
            env["NO_PROXY"] = "127.0.0.1,localhost";
            var wrapper = Path.Combine(AppContext.BaseDirectory, "parity", "py_engine.py");
            var normalize = new Normalize(home.Root, started);
            var results = new List<string>();
            foreach (var command in c.Commands)
            {
                var (code, stdout, stderr) = Tests.Python.Run(new[] { wrapper }.Concat(Fill(command, home)), env, home.Cwd, c.Stdin);
                results.Add(Command(normalize, command, code, stdout, stderr));
            }
            var secrets = File.Exists(secretsFile)
                ? PyJson.ParseObject(File.ReadAllText(secretsFile))!.ToDictionary(p => p.Key, p => p.Value.Str()!)
                : new Dictionary<string, string>();
            return Finish(results, home, normalize, secrets, home.Server.Requests);
        }
    }

    private static string Command(Normalize n, string[] argv, int code, string stdout, string stderr) =>
        $"$ cswap {string.Join(' ', argv)}\nexit {code}\n--- stdout\n{n.Content(stdout)}\n--- stderr\n{n.Content(stderr)}";

    private static Outcome2 Finish(List<string> commands, TestHome home, Normalize n, Dictionary<string, string> secrets,
        List<SentRequest> requests)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        Walk(home.Root, home.Home, n, files);
        Walk(home.Root, home.Cwd, n, files);
        var stores = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in secrets) stores[n.Text(key)] = n.Content(value);
        var sent = requests.Select(r =>
        {
            var headers = r.Headers.Where(h => !Normalize.TransportHeaders.Contains(h.Key, StringComparer.OrdinalIgnoreCase))
                .Select(h => $"  {h.Key.ToLowerInvariant()}: {n.Text(h.Value)}").Order(StringComparer.Ordinal);
            return $"{r.Method} {n.Text(r.Url)}\n{string.Join('\n', headers)}\n  {n.Content(r.Text)}";
        }).ToList();
        return new Outcome2(commands, files, stores, sent);
    }

    private static string? Opened(string sealedText)
    {
        try { return Dpapi.Unseal(sealedText); }
        catch (Exception e) when (e is ValueError or IOException) { return null; } // a damaged file of a failure case
    }

    /// <summary>Every folder and file; sealed credentials are opened, so their contents are compared.</summary>
    private static void Walk(string root, string folder, Normalize n, SortedDictionary<string, string> into)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
        {
            var name = n.Text(Path.GetRelativePath(root, path).Replace('\\', '/'));
            // the C# engine locks a provider's accounts while it changes them, and tidies up its .pid
            if (System.Text.RegularExpressions.Regex.IsMatch(name, @"/providers/[a-z]+/(\.lock|homes/\d+/\.pid)$")) continue;
            // git's own store records inodes and times of each side's files; the commands only read it
            if (name.Contains("/.git/")) continue;
            name = System.Text.RegularExpressions.Regex.Replace(name, @"(\.(?:write|mappings|auto)-?\.?)[^/]*\.tmp$", "$1<temp>.tmp");
            if (Directory.Exists(path))
            {
                into[name + "/"] = "";
                continue;
            }
            var bytes = File.ReadAllBytes(path);
            string text;
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException)
            {
                into[name] = "binary " + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                continue;
            }
            if (Path.GetFileName(path).Contains(".enc") && !text.StartsWith(ProviderCredentials.Prefix, StringComparison.Ordinal))
                text = "sealed " + (Opened(text) ?? "unreadable " + text);
            // a `run` writes the process id of whichever engine ran it
            into[name] = Path.GetFileName(path) == ".pid" ? "<pid>" : n.Content(text);
        }
    }
}
