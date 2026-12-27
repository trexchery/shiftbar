// providers/_stops.py: sessions stopped at a usage limit (read-only).
using System.Text.Json.Nodes;

namespace Cswap;

internal static class ProviderStops
{
    public const double WindowS = 24 * 3600;
    public const int SchemaVersion = 1;

    /// <summary>provider "codex" | "grok" | "agy"; since: older stops are listed without the liveness check.</summary>
    public static JsonObject CmdStops(string provider, double since = 0) => throw new NotImplementedException();
}
