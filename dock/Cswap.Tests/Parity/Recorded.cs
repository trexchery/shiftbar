// What the engine answers to every case of Parity.cs, kept in Parity/recorded-<system>.json.gz: a change that alters an answer,
// a file, a stored login or a request shows here. After an intended one, run those tests once with CSWAP_RECORD=1 on each system.
// The first recordings came from the Python engine this one replaced, so they also say that nothing changed for anyone.
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

internal static class Recorded
{
    public static readonly bool Recording = Guard.OriginalEnv.GetValueOrDefault("CSWAP_RECORD") == "1";

    private static readonly string Name =
        $"recorded-{(OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux")}.json.gz";

    private static readonly Lazy<JsonObject> Kept = new(() =>
    {
        var file = Path.Combine(AppContext.BaseDirectory, "parity", Name);
        if (!File.Exists(file)) return [];
        using var zip = new GZipStream(File.OpenRead(file), CompressionMode.Decompress);
        return JsonNode.Parse(zip)!.AsObject();
    });

    private static readonly SortedDictionary<string, List<JsonObject>> Fresh = new(StringComparer.Ordinal);

    public static string Key(string test, Case c) =>
        test + " " + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((PyJson.Dumps(PyJson.Arr(c.Commands.Select(x => PyJson.Strings(x))))
            + c.Stdin + string.Concat(c.Env.OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => $"\n{e.Key}={(e.Key == "PATH" ? "" : e.Value)}"))) // where a tool lies differs from one computer to the next
            .Replace("\r\n", "\n"))))[..12].ToLowerInvariant();

    /// <summary>The answers under this key, oldest first; cases of one test that differ only in their fake services share it.</summary>
    public static List<(double At, Outcome2 Outcome)> Of(string key) =>
        Kept.Value[key] is JsonArray all ? [.. all.Select(x => ((double)x!["at"]!, Read(x.AsObject())))] : [];

    public static void Add(string key, double at, Outcome2 o)
    {
        lock (Fresh)
        {
            if (!Fresh.TryGetValue(key, out var all)) Fresh[key] = all = [];
            all.Add(new JsonObject
            {
                ["at"] = at, ["commands"] = PyJson.Strings(o.Commands), ["files"] = Map(o.Files), ["secrets"] = Map(o.Secrets),
                ["requests"] = PyJson.Strings(o.Requests),
            });
            Save();
        }
    }

    /// <summary>A text of Python's own (JSON, numbers, times, a property list) that this engine must write or read alike.</summary>
    public static string Said([CallerMemberName] string key = "") =>
        (string?)Kept.Value["said " + key] ?? throw new InvalidOperationException($"{Name} holds nothing under '{key}'");

    private static readonly Dictionary<string, int> Asked = new(StringComparer.Ordinal);

    /// <summary>A test may give one command twice, on different homes: each has its own answer, in the order the test asks.</summary>
    private static string Nth(string key)
    {
        lock (Asked)
        {
            var n = Asked[key] = Asked.GetValueOrDefault(key) + 1;
            return n == 1 ? key : $"{key} #{n}";
        }
    }

    /// <summary>The kept answer of a command, or `now` while recording.</summary>
    public static string Answer(string key, string now)
    {
        key = Nth(key);
        if (!Recording) return Said(key);
        lock (Fresh)
        {
            Texts["said " + key] = now;
            Save();
        }
        return now;
    }

    private static readonly SortedDictionary<string, string> Texts = new(StringComparer.Ordinal);

    private static JsonObject Map(SortedDictionary<string, string> map) =>
        new(map.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value))));

    private static SortedDictionary<string, string> Map(JsonNode map) =>
        new(map.AsObject().ToDictionary(p => p.Key, p => (string)p.Value!), StringComparer.Ordinal);

    private static List<string> List(JsonNode list) => [.. list.AsArray().Select(x => (string)x!)];

    private static Outcome2 Read(JsonObject o) => new(List(o["commands"]!), Map(o["files"]!), Map(o["secrets"]!), List(o["requests"]!));

    /// <summary>The cases that ran, over those kept; the others stay. After every case: a test program is ended without notice.</summary>
    private static void Save([CallerFilePath] string here = "")
    {
        var all = new SortedDictionary<string, JsonNode?>(Kept.Value.ToDictionary(p => p.Key, p => p.Value?.DeepClone()), StringComparer.Ordinal);
        foreach (var (key, answers) in Fresh) all[key] = new JsonArray([.. answers.Select(a => a.DeepClone())]);
        foreach (var (key, text) in Texts) all[key] = text;
        using var zip = new GZipStream(File.Create(Path.Combine(Path.GetDirectoryName(here)!, Name)), CompressionLevel.SmallestSize);
        zip.Write(Encoding.UTF8.GetBytes(new JsonObject(all).ToJsonString()));
    }
}

/// <summary>The real clock, as if it were then.</summary>
internal sealed class ClockAt(double then) : IClock
{
    private readonly RealClock _real = new();
    private readonly double _off = new RealClock().Time() - then;
    public double Time() => _real.Time() - _off;
    public double Monotonic() => _real.Monotonic();
    public void Sleep(double seconds, CancellationToken cancel) => _real.Sleep(seconds, cancel);
}
