// providers/codex.py
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed class CodexError(string message) : Exception(message);

internal static class Codex
{
    public static ProviderModule Module => new("codex", StoreDir, CmdList, CmdSwitch, Main);

    /// <summary>$CODEX_HOME, else ~/.codex.</summary>
    public static string CodexHome() => throw new NotImplementedException();
    public static JsonObject CmdSeamless(string action) => throw new NotImplementedException();
    /// <summary>`cswap codex token`: prints the active access token and nothing else.</summary>
    public static int CmdToken() => throw new NotImplementedException();

    public static string StoreDir() => throw new NotImplementedException();
    public static JsonObject CmdList(bool refresh) => throw new NotImplementedException();
    public static JsonObject CmdAddCurrent() => throw new NotImplementedException();
    public static JsonObject CmdEnroll(string configDir) => throw new NotImplementedException();
    public static JsonObject CmdSwitch(long n) => throw new NotImplementedException();
    public static JsonObject CmdRemove(long n) => throw new NotImplementedException();
    public static JsonObject CmdRun(long n) => throw new NotImplementedException();
    public static int Main(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
