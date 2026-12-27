// One command (or several in a row) in a made-up home against fake services: stdout, stderr, exit code, the files of the
// home, the credential stores and the requests must be what they were (Recorded.cs, after Normalize).
//
// To add a case, put a [Fact] in a class of your own:
//
//   [Fact]
//   public void RemoveAsksFirst() => Parity.Same(new Case(["remove", "2"])
//   {
//       Seed = h => h.Claude.Managed(1, "a@example.com").Managed(2, "b@example.com").Live("a@example.com"),
//       Routes = s => s.On(Oauth.UsageUrl, new JsonObject { ... }),   // the fake services
//       Stdin = "n\n",
//   });
//
// "{home}" and "{work}" in arguments become its home and current folder. Env adds variables.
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
    private static readonly AsyncLocal<double> When = new();

    /// <summary>When the case started, for data that must lie before or after it; again the same when a recording is compared.</summary>
    public static double Now => When.Value == 0 ? new RealClock().Time() : When.Value;

    public static void Same(Case c, [CallerMemberName] string test = "")
    {
        var key = Recorded.Key(test, c);
        if (Recorded.Recording)
        {
            var now = Math.Floor(new RealClock().Time());
            Recorded.Add(key, now, Run(c, null, now));
            return;
        }
        var kept = Recorded.Of(key);
        Assert.True(kept.Count > 0, $"nothing is recorded for {key}: run it once with CSWAP_RECORD=1");
        Exception? first = null;
        foreach (var (at, answer) in kept)
            try { Compare(c, answer, Run(c, at)); return; }
            catch (Xunit.Sdk.XunitException e) { first ??= e; }
        throw first!;
    }

    private static void Compare(Case c, Outcome2 before, Outcome2 now)
    {
        // A case that made routes is meant to reach them: silence would prove nothing.
        if (c.Routes is not null && before.Requests.Count == 0) Assert.Fail("No request reached the fake services.");
        Equal("commands", string.Join("\n=====\n", before.Commands), string.Join("\n=====\n", now.Commands));
        Equal("files", Lines(before.Files), Lines(now.Files));
        Equal("credential stores", Lines(before.Secrets), Lines(now.Secrets));
        Equal("requests", string.Join("\n", before.Requests), string.Join("\n", now.Requests));
    }

    private static string Lines(SortedDictionary<string, string> map) => string.Join("\n", map.Select(p => $"--- {p.Key}\n{p.Value}"));

    private static void Equal(string what, string before, string now)
    {
        // the length of a text that names the made-up home, whose own name is longer on some computers
        (before, now) = (Chars(before), Chars(now));
        if (before != now)
            Assert.Fail($"Not the recorded {what}.\n########## Recorded ##########\n{before}\n########## Now ##########\n{now}");
    }

    private static string Chars(string text) => System.Text.RegularExpressions.Regex.Replace(text, "(\"chars\": )\\d+", "$1<count>");

    private static string[] Fill(string[] argv, TestHome home) =>
        [.. argv.Select(a => a.Replace("{home}", home.Home).Replace("{work}", home.Cwd))];

    private static Outcome2 Run(Case c, double? then, double now = 0)
    {
        var started = When.Value = then ?? now;
        using var home = new TestHome(fixedClock: false);
        if (then is { } at) home.World.Clock = new ClockAt(at);
        foreach (var (k, v) in c.Env) home.World.Env[k] = v;
        c.Routes?.Invoke(home.Server);
        c.Seed?.Invoke(home);
        var normalize = new Normalize(home.Root, started);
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
            // a lock, and the process id of the window that is open
            if (System.Text.RegularExpressions.Regex.IsMatch(name, @"/providers/[a-z]+/(\.lock|homes/\d+/\.pid)$")) continue;
            // git's own store records inodes and times of its files; the commands only read it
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
            // a `run` writes its process id
            into[name] = Path.GetFileName(path) == ".pid" ? "<pid>" : n.Content(text);
        }
    }
}
