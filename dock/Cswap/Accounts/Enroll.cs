// enroll.py: adopt the login held in a separate Claude config directory.
using System.Text.Json.Nodes;

namespace Cswap;

internal static class Enroll
{
    /// <summary>One-account export envelope from a Claude Code config directory.</summary>
    public static JsonObject BuildEnvelope(string configDir, long slot) => throw new NotImplementedException();
    /// <summary>enroll(switcher, config_dir): imports the login; returns the enrolled email.</summary>
    public static string Run(ClaudeAccountSwitcher switcher, string configDir) => throw new NotImplementedException();
}
