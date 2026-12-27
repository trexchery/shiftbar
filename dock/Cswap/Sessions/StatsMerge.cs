// stats_merge.py: count every account's usage in the default login's /stats. Its own logger in Python
// (claude_swap.stats_merge).
using System.Text.Json.Nodes;

namespace Cswap;

internal static class StatsMerge
{
    public const int Format = 5;
    public const string Ledger = "stats-merge.json";
    public const string Before = "stats-cache.pre-merge.json";

    /// <summary>One pass: add every finished day the profiles have that the default cache lacks.</summary>
    public static JsonObject Sync(bool dryRun = false, double? now = null) => throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
