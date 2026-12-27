// providers/_auto.py: auto switching, enable/disable and stops for the provider CLIs.
using System.Text.Json.Nodes;

namespace Cswap;

internal static class ProviderAuto
{
    public const double Full = 100.0;

    public static JsonObject LoadState(ProviderModule module) => throw new NotImplementedException();
    public static void SaveState(ProviderModule module, JsonObject state) => throw new NotImplementedException();
    /// <summary>Accounts a live `run N` holds.</summary>
    public static HashSet<long> InUse(ProviderModule module) => throw new NotImplementedException();
    public static double? Peak(JsonObject row) => throw new NotImplementedException();
    public static JsonObject Decide(IReadOnlyList<JsonObject> rows, double threshold, double hysteresis,
        IReadOnlySet<long>? disabled = null, long? pin = null) => throw new NotImplementedException();
    public static (int Code, JsonObject Event) CmdAuto(ProviderModule module, double threshold, double hysteresis, bool dryRun = false) =>
        throw new NotImplementedException();
    public static JsonObject CmdSetDisabled(ProviderModule module, long n, bool disabled) => throw new NotImplementedException();
    public static int Main(ProviderModule module, IReadOnlyList<string> argv) => throw new NotImplementedException();
}
