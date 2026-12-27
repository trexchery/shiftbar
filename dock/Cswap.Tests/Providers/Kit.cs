// What the provider tests share: a provider command run through its own main, as the Python tests do, and the
// check that no made-up secret reaches the output.
using System.Text.Json.Nodes;

namespace Cswap.Tests;

internal static class Kit
{
    public const string Secret = "SYNTHETIC-SECRET";

    public static (int Code, JsonObject Out) Run(TestHome home, Func<IReadOnlyList<string>, int> main, params string[] argv)
    {
        home.ClearOutput();
        var code = main([.. argv, "--json"]);
        var text = home.Stdout;
        Assert.DoesNotContain(Secret, text);
        Assert.Single(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        return (code, PyJson.ParseObject(text) ?? throw new InvalidOperationException("Not a JSON object: " + text));
    }

    public static JsonNode Json(string text) => PyJson.Parse(text)!;
    public static JsonNode ReadJson(string path) => PyJson.Parse(File.ReadAllText(path))!;
    public static string Str(this JsonObject o, params string[] path) => At(o, path).Str()!;
    public static long Int(this JsonObject o, params string[] path) => At(o, path).Int()!.Value;
    public static double Num(this JsonObject o, params string[] path) => At(o, path).Num()!.Value;
    public static bool Flag(this JsonObject o, params string[] path) => At(o, path).Bool()!.Value;

    public static JsonNode? At(JsonNode? node, params string[] path)
    {
        foreach (var part in path) node = node is JsonArray a ? a[int.Parse(part)] : node.Get(part);
        return node;
    }

    public static string ErrorMessage(JsonObject o) => At(o, "error", "message").Str()!;

    public static void Jsonl(string path, IEnumerable<JsonNode> records, DateTime? modified = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Concat(records.Select(r => PyJson.Dumps(r) + "\n")));
        if (modified is { } m) File.SetLastWriteTimeUtc(path, m);
    }

    /// <summary>A clock that writes its sleeps into the same log as the requests.</summary>
    public sealed class LoggingClock(FakeClock inner, List<string> log) : IClock
    {
        public double Time() => inner.Time();
        public double Monotonic() => inner.Monotonic();
        public void Sleep(double seconds, CancellationToken cancel)
        {
            log.Add(PyCompat.Repr(seconds));
            inner.Sleep(seconds, cancel);
        }
    }

    public sealed class Highest : Random
    {
        public override double NextDouble() => 1.0;
    }

    public static void Pace(TestHome home, List<string> log)
    {
        home.World.UsageGapS = [2.0, 7.0];
        home.World.Random = new Highest();
        home.World.Clock = new LoggingClock(home.Clock, log);
    }
}
