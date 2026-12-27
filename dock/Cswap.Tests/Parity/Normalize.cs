// EVERY difference the comparison forgives is in this file. Both sides go through the same rules.
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap.Tests;

internal sealed class Normalize(string root, double started)
{
    /// <summary>A time within this of the case's start was made by the run; any other is data and must match.</summary>
    private const double Window = 900;

    /// <summary>Request headers the two HTTP libraries choose for themselves.</summary>
    public static readonly string[] TransportHeaders = ["Host", "Connection", "Accept-Encoding", "Content-Length", "Transfer-Encoding"];

    private bool Recent(double seconds) => Math.Abs(seconds - started) < Window;

    public string Text(string text)
    {
        // 1. Each side's folder: plain, with forward slashes, JSON-escaped, and lower-cased (normcase).
        foreach (var form in new[] { root.Replace("\\", "\\\\"), root, root.Replace('\\', '/') })
        {
            text = text.Replace(form, "<root>");
            text = text.Replace(form.ToLowerInvariant(), "<root>");
        }
        // 1b. The folder inside a name: percent-quoted (Grok's sessions) and with '-' for every other
        // character (Claude's project folders).
        text = text.Replace(Uri.EscapeDataString(root), "<root>").Replace(Regex.Replace(root, "[^A-Za-z0-9]", "-"), "<root>");
        // The process of the tests, which stands for a live window.
        text = Regex.Replace(text, $@"(?<![\w.]){Environment.ProcessId}(?![\w])", "<pid>");
        // 1c. Names that carry the time of the run: hand-off notes and Codex rollouts.
        text = Regex.Replace(text, @"\b\d{8}-\d{6}-(claude|codex|grok|agy)\b", "<stamp>-$1");
        text = Regex.Replace(text, @"rollout-\d{4}-\d\d-\d\dT\d\d-\d\d-\d\d-(?=[0-9a-f]{8}-)", "rollout-<time>-");
        // 1d. Ids and marks only the run makes: message ids, agy's release (size and time of the made-up
        // program), and the engine's own path in Codex's config.
        text = Regex.Replace(text, @"\bmsg_[0-9a-f]{24}\b", "msg_<hex>");
        text = Regex.Replace(text, @"\b\d+-1\d{18}\b", "<release>");
        text = Regex.Replace(text, @"^command = "".*""$", "command = <engine>");
        text = text.Replace(@"args = [""-m"", ""claude_swap"", ""codex"", ""token""]", @"args = [""codex"", ""token""]");
        // 2. ISO times made during the run.
        text = Regex.Replace(text, @"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?(Z|[+-]\d\d:\d\d)?", m =>
            PyCompat.FromIsoFormat(m.Value) is { } t && Recent(t.Timestamp) ? "<time>" : m.Value);
        // 3. Log lines' local times.
        text = Regex.Replace(text, @"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d,\d{3}", "<time>");
        // 4. Epoch times made during the run, in seconds or milliseconds.
        text = Regex.Replace(text, @"(?<![\w.])(1\d{9}(?:\.\d+)?|1\d{12})(?![\w.])", m =>
        {
            var n = double.Parse(m.Value, CultureInfo.InvariantCulture);
            return Recent(n > 1e11 ? n / 1000 : n) ? "<epoch>" : m.Value;
        });
        // 4b. Epoch times in microseconds.
        text = Regex.Replace(text, @"(?<![\w.])1\d{15}(?![\w.])", m =>
            Recent(double.Parse(m.Value, CultureInfo.InvariantCulture) / 1e6) ? "<epoch>" : m.Value);
        // 5. Random ids: UUIDs and 32-digit hex generations.
        text = Regex.Replace(text, @"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", "<uuid>");
        text = Regex.Replace(text, @"(?<![0-9a-zA-Z])[0-9a-f]{32}(?![0-9a-zA-Z])", "<hex32>");
        // Ids of stashed credentials: a time stamp and six random digits around the digest of the bytes.
        text = Regex.Replace(text, @"\d{8}T\d{6}-([0-9a-f]{12})-[0-9a-f]{6}", "<stash>-$1");
        // 6. The digest of a Keychain service name that holds this side's folder.
        text = Regex.Replace(text, @"(PatchGoblins\.Provider\.)[0-9a-f]{64}", "$1<digest>");
        return text;
    }

    /// <summary>A JSON value written so that equal means: equal values in the same key order.</summary>
    public string Json(JsonNode? node)
    {
        var copy = node?.DeepClone();
        Ages(copy);
        return Text(PyJson.Dumps(copy, indent: 1));
    }

    // 7. Ages are measured from "now": only their presence and type are compared.
    private static void Ages(JsonNode? node)
    {
        if (node is JsonObject o)
            foreach (var key in o.Select(p => p.Key).ToList())
            {
                if (key is "usageAgeSeconds" or "lastGoodAgeSeconds" && o[key] is not null) o[key] = "<age>";
                else Ages(o[key]);
            }
        else if (node is JsonArray a)
            foreach (var item in a) Ages(item);
    }

    /// <summary>Output or file text: whole JSON, else JSON lines, else text.</summary>
    public string Content(string text)
    {
        text = text.Replace("\r\n", "\n");
        if (PyJson.TryParse(text, out var whole) && whole is JsonObject or JsonArray) return "JSON " + Json(whole) + End(text);
        var sb = new StringBuilder();
        foreach (var line in text.Split('\n'))
            sb.Append(PyJson.TryParse(line, out var one) && one is JsonObject ? "JSON " + Json(one) : Text(line)).Append('\n');
        return sb.ToString();
    }

    private static string End(string text) => text.EndsWith('\n') ? " +newline" : "";
}
