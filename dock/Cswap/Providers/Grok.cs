// providers/grok.py
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class GrokError(string message) : Exception(message);

internal static class Grok
{
    public static ProviderModule Module => new("grok", StoreDir, CmdList, CmdSwitch, Main);

    /// <summary>$GROK_HOME, else ~/.grok.</summary>
    public static string GrokHome() => throw new NotImplementedException();

    public static string StoreDir() => throw new NotImplementedException();
    public static JsonObject CmdList(bool refresh) => throw new NotImplementedException();
    public static JsonObject CmdAddCurrent() => throw new NotImplementedException();
    public static JsonObject CmdEnroll(string configDir) => throw new NotImplementedException();
    public static JsonObject CmdSwitch(long n) => throw new NotImplementedException();
    public static JsonObject CmdRemove(long n) => throw new NotImplementedException();
    public static JsonObject CmdRun(long n) => throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
