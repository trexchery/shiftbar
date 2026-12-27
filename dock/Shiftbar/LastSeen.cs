using System.Text.Json;

namespace Shiftbar;

/// The accounts as they were last read, kept so that a start shows them at once instead of a word that they are being read. Only
/// ever shown, until the first reading: nothing is decided by it. Addresses and percentages, never a login.
public static class LastSeen
{
    static string FilePath => Path.Combine(DockSettings.Dir, "last-seen.json");

    public static void Save(IEnumerable<(string Provider, Snapshot Snap)> read, string? path = null)
    {
        try { AtomicFile.WriteAllText(path ?? FilePath, JsonSerializer.Serialize(read.ToDictionary(r => r.Provider, r => r.Snap), Json.Options)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the next start says "Loading…"
    }

    /// Empty when there is none, or it cannot be read.
    public static IReadOnlyDictionary<string, Snapshot> Load(string? path = null)
    {
        try
        {
            return Json.Parse<Dictionary<string, Snapshot>>(File.ReadAllText(path ?? FilePath)).Where(s => s.Value?.Accounts is { Count: > 0 })
                .ToDictionary(s => s.Key, s => s.Value with { Accounts = [.. s.Value.Accounts.Select(a => a with { Provider = s.Key })] });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { return new Dictionary<string, Snapshot>(); }
    }
}
