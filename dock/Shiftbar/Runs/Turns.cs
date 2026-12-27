using System.Text;

namespace Shiftbar.Runs;

/// The checks taking turns on this computer (`cswap check`, turns.py): one small record each, in a folder they keep
/// themselves. They run without Shiftbar; this only reads what they wrote.
public static class Turns
{
    public static string Folder(string home) => Environment.GetEnvironmentVariable("SHIFTBAR_CHECKS") is { Length: > 0 } dir ? dir : Path.Combine(home, ".shiftbar", "checks");

    /// The checks as a report, or null when there are none. A record whose process is gone is left out.
    public static Feed? Read(string folder, Func<int, DateTime, bool> alive)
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
                    if (Feed.Parse($$"""{"runs":[{{text}}]}""") is { Runs: [{ Pid: > 0 } run] } && alive(run.Pid, QueuedAt(text))) records.Append(records.Length > 0 ? "," : "").Append(text);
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

    static DateTime QueuedAt(string record)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(record);
            return doc.RootElement.TryGetProperty("queued", out var q) && q.TryGetDouble(out var at) && at is > 0 and < 1e11 ? DateTime.UnixEpoch.AddSeconds(at) : DateTime.MaxValue;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return DateTime.MaxValue; }
    }

    /// Whether the process that wrote a record still runs: one that began after it only got the same number.
    public static bool Alive(int pid, DateTime written)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            try { return written == DateTime.MaxValue || p.StartTime.ToUniversalTime() <= written.AddSeconds(5); }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or NotSupportedException) { return true; } // it does not say
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }
}
