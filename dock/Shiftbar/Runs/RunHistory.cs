using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Shiftbar.Runs;

/// How long each command took before, so a card can say what is left. Kept on this computer only, and by a hash: the
/// commands themselves are never written down.
public sealed class RunHistory(string path)
{
    const int Keep = 7, Most = 600;
    /// Shorter commands are over before an estimate would help.
    public const double MinSeconds = 8;

    sealed class Entry { public List<double> Seconds { get; set; } = []; public DateTime At { get; set; } }
    Dictionary<string, Entry>? _all;

    Dictionary<string, Entry> All
    {
        get
        {
            if (_all != null) return _all;
            try { _all = JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(path)); }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
            return _all ??= [];
        }
    }

    public static string Key(string command, string? folder) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes((folder ?? "").ToLowerInvariant() + "\n" + Labels.Bare(command))))[..24];

    /// The middle one of its last times; null for a command not seen to its end before.
    public double? Estimate(string key)
    {
        if (!All.TryGetValue(key, out var e) || e.Seconds.Count == 0) return null;
        var s = e.Seconds.Order().ToList();
        return s[s.Count / 2];
    }

    /// A run that ended well. A failed or stopped one says nothing about how long the command takes.
    public void Record(string key, double seconds, DateTime nowUtc)
    {
        if (seconds < MinSeconds) return;
        if (!All.TryGetValue(key, out var e)) All[key] = e = new();
        e.Seconds.Add(Math.Round(seconds, 1));
        if (e.Seconds.Count > Keep) e.Seconds.RemoveAt(0);
        e.At = nowUtc;
        foreach (var old in All.OrderByDescending(x => x.Value.At).Skip(Most).Select(x => x.Key).ToList()) All.Remove(old);
        try { AtomicFile.WriteAllText(path, JsonSerializer.Serialize(All)); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
}
