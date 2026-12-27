// transfer.py: export, import and import-usage.
using System.Text.Json.Nodes;

namespace Cswap;

internal static class Transfer
{
    public const int FormatVersion = 1;

    public static JsonObject ParsePayload(string text, string label) => throw new NotImplementedException();
    /// <summary>Only oauthAccount: the rest carries the source machine's identity and settings.</summary>
    public static JsonObject SlimConfig(JsonObject config, string label = "config") => throw new NotImplementedException();
    /// <summary>Only claudeAiOauth; other shapes pass through.</summary>
    public static JsonObject SlimCredentials(JsonObject credentials) => throw new NotImplementedException();
    /// <summary>Write the archive to a path (0600) or stdout ("-"); returns the number of accounts.</summary>
    public static int ExportAccounts(ClaudeAccountSwitcher switcher, string destination, string? account = null, bool full = false) =>
        throw new NotImplementedException();
    /// <summary>Validate the whole archive, then write it. text supplies the document (enroll); source is then ignored.</summary>
    public static JsonObject ImportAccounts(ClaudeAccountSwitcher switcher, string source, bool force = false, string? text = null) =>
        throw new NotImplementedException();
    /// <summary>Adopt usage readings another machine took (`cswap list --json` rows); the newer reading wins.</summary>
    public static JsonObject ImportUsage(ClaudeAccountSwitcher switcher, string source, double? holdS = null) =>
        throw new NotImplementedException();
}
