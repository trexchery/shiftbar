// providers/antigravity.py
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class AgyError(string message) : Exception(message);

internal static class Antigravity
{
    public static ProviderModule Module => new("antigravity", StoreDir, CmdList, CmdSwitch, Main);

    public static string StoreDir() => throw new NotImplementedException();
    public static JsonObject CmdList(bool refresh) => throw new NotImplementedException();
    public static JsonObject CmdAddCurrent() => throw new NotImplementedException();
    public static JsonObject CmdEnroll(string configDir) => throw new NotImplementedException();
    public static JsonObject CmdSwitch(long n) => throw new NotImplementedException();
    public static JsonObject CmdRemove(long n) => throw new NotImplementedException();
    /// <summary>Environment the tray sets on agy before `enroll <dir>`.</summary>
    public static JsonObject CmdLoginEnv(string configDir) => throw new NotImplementedException();
    public static JsonObject CmdRun(long n) => throw new NotImplementedException();
    public static Dictionary<string, string> LoginEnv(string home) => throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
