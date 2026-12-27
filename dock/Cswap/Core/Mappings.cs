// mappings.py: folder -> account mappings (<store>/mappings.json), keyed by (email, organizationUuid),
// never by slot.
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class MappingStore(string backupDirectory)
{
    public const int SchemaVersion = 1;
    public string Path { get; } = Paths.Join(backupDirectory, "mappings.json");

    public static string NormalizePath(string path) => Paths.NormCase(Paths.RealPath(Paths.ExpandUser(Paths.Normalize(path))));

    private static bool SameOrg(string? a, string? b) => (a ?? "") == (b ?? "");

    public JsonObject Load()
    {
        JsonNode? data;
        try { data = PyJson.Parse(FsUtil.ReadTextWithRetry(Path)); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return new JsonObject(); }
        if (data is JsonObject root && root.Get("mappings") is JsonObject entries)
        {
            root.Remove("mappings");
            return entries;
        }
        return new JsonObject();
    }

    private void Save(JsonObject entries)
    {
        var document = new JsonObject { ["schemaVersion"] = SchemaVersion, ["mappings"] = entries };
        FsUtil.AtomicWriteText(Path, PyJson.Dumps(document, indent: 2), prefix: ".mappings-", privateDir: true);
    }

    public JsonObject? Get(string path) => Load().Get(NormalizePath(path)) as JsonObject;

    public void Set(string path, string email, string? orgUuid = "")
    {
        var entries = Load();
        entries[NormalizePath(path)] = new JsonObject
        {
            ["email"] = email,
            ["organizationUuid"] = orgUuid ?? "",
            ["added"] = Models.GetTimestamp(),
        };
        Save(entries);
    }

    public bool Remove(string path)
    {
        var entries = Load();
        var key = NormalizePath(path);
        if (entries.Get(key) is null) return false;
        entries.Remove(key);
        Save(entries);
        return true;
    }

    public int PruneAccount(string email, string? orgUuid = "")
    {
        var entries = Load();
        var doomed = entries.Where(p => p.Value is JsonObject entry && entry.Get("email").Str() == email
            && SameOrg(entry.Get("organizationUuid").Str(), orgUuid)).Select(p => p.Key).ToList();
        foreach (var key in doomed) entries.Remove(key);
        if (doomed.Count > 0) Save(entries);
        return doomed.Count;
    }

    /// <summary>The mapping of the folder or of its closest mapped ancestor.</summary>
    public (string Folder, JsonObject Entry)? Resolve(string cwd)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var target = NormalizePath(cwd);
        (string, JsonObject)? best = null;
        var length = -1;
        foreach (var (key, value) in Load())
        {
            if (key.Length == 0 || value is not JsonObject entry) continue;
            var candidate = Paths.Normalize(key);
            var under = candidate.EndsWith(System.IO.Path.DirectorySeparatorChar) ? candidate : candidate + System.IO.Path.DirectorySeparatorChar;
            if (!target.Equals(candidate, comparison) && !target.StartsWith(under, comparison)) continue;
            if (key.Length > length)
            {
                best = (key, entry);
                length = key.Length;
            }
        }
        return best;
    }
}
