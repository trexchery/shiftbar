using System.Text;

namespace Shiftbar.Runs;

/// Another of the person's computers, by its name in their SSH settings.
public sealed record Computer(string Host, string Name, int Cores);

/// The checks taking turns on this computer (`cswap check`, turns.py): one small record each, in a folder they keep
/// themselves. They run without Shiftbar; this only reads what they wrote.
public static class Turns
{
    public static string Folder(string home) => Environment.GetEnvironmentVariable("SHIFTBAR_CHECKS") is { Length: > 0 } dir ? dir : Path.Combine(home, ".shiftbar", "checks");

    /// The checks as a report, or null when there are none. A record whose process is gone is left out.
    public static Feed? Read(string folder, Func<int, bool> alive)
    {
        var records = new StringBuilder();
        try
        {
            var live = Path.Combine(folder, "live");
            if (!Directory.Exists(live)) return null;
            foreach (var f in Directory.EnumerateFiles(live, "*.json").Order().Take(200))
            {
                try
                {
                    using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); // never in a check's way
                    var text = new StreamReader(s, Encoding.UTF8).ReadToEnd();
                    if (Feed.Parse($$"""{"runs":[{{text}}]}""") is { Runs: [{ Pid: > 0 } run] } && alive(run.Pid)) records.Append(records.Length > 0 ? "," : "").Append(text);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // ending, or being written: the next look has it
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return records.Length == 0 ? null : Feed.Parse($$"""{"runs":[{{records}}]}""");
    }

    /// Whether other computers were added (`cswap machines add`).
    public static bool HasComputers(string folder)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "machines.json")));
            return doc.RootElement.TryGetProperty("machines", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Array && m.GetArrayLength() > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException) { return false; }
    }

    public static bool Alive(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return true; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }
}
