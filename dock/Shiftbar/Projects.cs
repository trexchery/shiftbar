using System.Text.Json;

namespace Shiftbar;

/// A folder assigned to an account (one entry of the engine's mappings.json).
public sealed record ProjectMapping(string Folder, string Email, string Org)
{
    /// Last path segment, for compact labels.
    public string Leaf => Path.GetFileName(Folder.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : Folder;

    /// The engine's rule (switcher._find_account_slot): same email and same organization, "" when none.
    public bool Matches(Account a) => Email == a.Email && Org == (a.OrganizationUuid ?? "");
}

/// Read-only view of <backup root>/mappings.json. The engine owns the file and its path
/// normalization (mappings.py); the dock changes it only through `cswap map` / `cswap unmap`.
public static class ProjectMap
{
    static readonly object CacheLock = new();
    static string? _cachedPath;
    static DateTime _cachedMtime;
    static long _cachedLen = -1;
    static List<ProjectMapping> _cached = [];

    public static List<ProjectMapping> Load(string? path = null)
    {
        var file = path ?? Path.Combine(StoreSecurity.BackupRoot, "mappings.json");
        try
        {
            var fi = new FileInfo(file);
            if (!fi.Exists)
            {
                lock (CacheLock) { _cachedPath = file; _cachedMtime = DateTime.MinValue; _cachedLen = -1; _cached = []; }
                return [];
            }
            lock (CacheLock)
            {
                if (_cachedPath == file && _cachedMtime == fi.LastWriteTimeUtc && _cachedLen == fi.Length)
                    return _cached;
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement is not { ValueKind: JsonValueKind.Object } root
                || !root.TryGetProperty("mappings", out var m) || m.ValueKind != JsonValueKind.Object) return [];
            var list = new List<ProjectMapping>();
            foreach (var p in m.EnumerateObject())
            {
                var email = Str(p.Value, "email");
                if (p.Name.Length > 0 && email.Length > 0) list.Add(new(p.Name, email, Str(p.Value, "organizationUuid")));
            }
            var sorted = list.OrderBy(x => x.Folder, StringComparer.OrdinalIgnoreCase).ToList();
            lock (CacheLock) { _cachedPath = file; _cachedMtime = fi.LastWriteTimeUtc; _cachedLen = fi.Length; _cached = sorted; }
            return sorted;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    /// The account a Claude terminal in `folder` runs as: the nearest mapped ancestor's, as
    /// MappingStore.resolve picks it. Null when no mapping covers it or that account is gone.
    /// ponytail: no symlink resolution (the engine resolves them); map and use the real path.
    /// The account a terminal in `folder`, opened from the menu, is to run as; null: the default login as it is at launch.
    /// `assigned`: "Give folders their own account" is on. Off, a folder that has one still names the active login, or
    /// `cswap run` would take the assignment.
    public static Account? ForMenu(string folder, bool assigned, IReadOnlyList<Account> accounts, IReadOnlyList<ProjectMapping> maps) =>
        AccountFor(folder, accounts, maps) is not { } mapped ? null : assigned ? mapped : accounts.FirstOrDefault(a => a.Active);

    public static Account? AccountFor(string folder, IEnumerable<Account> accounts, IEnumerable<ProjectMapping> maps)
    {
        var dir = Path.GetFullPath(folder).TrimEnd('\\', '/');
        var best = maps.Select(m => (Map: m, Key: Path.GetFullPath(m.Folder).TrimEnd('\\', '/')))
            .Where(x => dir.Equals(x.Key, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || dir.StartsWith(x.Key + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .OrderByDescending(x => x.Key.Length)
            .Select(x => x.Map)
            .FirstOrDefault();
        return best == null ? null : accounts.FirstOrDefault(best.Matches);
    }
}

/// Engine arguments for starting Claude Code through `cswap run`.
public static class Launch
{
    /// `run [NUM] [--restore-rc] [-- claude args]`. Without NUM the engine resolves the working
    /// directory's mapping (else the default login). Engine flags go before `--`, which ends them.
    public static string[] Run(int? account, bool restoreRc, params string[] claudeArgs)
    {
        var a = new List<string> { "run" };
        if (account is { } n) a.Add(n.ToString());
        if (restoreRc) a.Add("--restore-rc");
        if (claudeArgs.Length > 0) { a.Add("--"); a.AddRange(claudeArgs); }
        return [.. a];
    }
}
