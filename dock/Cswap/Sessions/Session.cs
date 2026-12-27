// session.py: `cswap run` and the profile lifecycle, on top of a ClaudeAccountSwitcher.
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>parse_run_args: the flags before "--"; Tail goes to claude untouched.</summary>
internal sealed record RunArgs(string? Account, bool NoShare, bool ShareHistory, bool RequireSession, bool RestoreRc, bool Debug,
    List<string> Tail);

internal static class Session
{
    public static readonly string[] AuthOverrideEnvVars =
    [
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR",
    ];
    public const string RunMarkers = ".cswap-runs";

    /// <summary>Folder-safe spelling of an email.</summary>
    public static string SlugifyEmail(string email) => throw new NotImplementedException();
    public static string SessionDirFor(string backupDir, string num, string email) => throw new NotImplementedException();
    public static string StaleMarkerFor(string profile) => throw new NotImplementedException();
    public static string KeychainServiceName(string configDir) => throw new NotImplementedException();
    /// <summary>Claude's folder name for a project path.</summary>
    public static string ProjectDirName(string path) => throw new NotImplementedException();
    public static bool IsSessionStale(string profile) => throw new NotImplementedException();
    public static bool MarkSessionStale(string profile) => throw new NotImplementedException();
    public static bool ClearSessionStale(string profile) => throw new NotImplementedException();
    /// <summary>(email, org uuid or "") the profile is logged in as; null when unreadable.</summary>
    public static (string Email, string Org)? ReadSessionIdentity(string profile) => throw new NotImplementedException();
    public static bool SessionIdentityDrifted(string profile, string email, string org) => throw new NotImplementedException();
    /// <summary>Drop the profile's credential; keep history and config.</summary>
    public static void InvalidateProfile(string profile) => throw new NotImplementedException();
    public static string? ReadConfigDirCredentials(string configDir, bool strictKeychain = false, string? keychainService = null) =>
        throw new NotImplementedException();
    public static string? ReadSessionCredentials(string profile) => throw new NotImplementedException();
    public static void DeleteMacosKeychainEntry(string profile) => throw new NotImplementedException();
    public static bool ProfileIsQuiescent(string profile) => throw new NotImplementedException();
    public static (List<ClaudeSession> Sessions, int Unreadable) ScanLiveSessions(string profile) => throw new NotImplementedException();
    /// <summary>PIDs of live `cswap run` wrappers on the profile.</summary>
    public static List<long> LiveRunMarkerPids(string profile, long? ignore = null) => throw new NotImplementedException();
    public static bool LiveRunMarkers(string profile, long? ignore = null) => throw new NotImplementedException();
    public static bool LastSessionUsedRemoteControl(string configDir, string? cwd = null) => throw new NotImplementedException();
    public static List<string> WithRestoredRc(IReadOnlyList<string> args, string configDir, bool restore) => throw new NotImplementedException();
    public static RunArgs ParseRunArgs(IReadOnlyList<string> argv) => throw new NotImplementedException();
    /// <summary>Entry for `cswap run` (argv after "run"). Never returns: ends with SystemExit.</summary>
    public static void RunCommand(IReadOnlyList<string> argv, Func<bool, ClaudeAccountSwitcher> switcherFactory) =>
        throw new NotImplementedException();
}

internal sealed class SessionManager(ClaudeAccountSwitcher switcher)
{
    internal ClaudeAccountSwitcher Switcher { get; } = switcher;

    public void ExecDefault(IReadOnlyList<string> claudeArgs, bool restoreRc = false) => throw new NotImplementedException();
    public void Run(string? identifier, IReadOnlyList<string> claudeArgs, bool share = true, bool shareHistory = false,
        bool requireSession = false, bool restoreRc = false) => throw new NotImplementedException();
    /// <summary>Make sure the account's profile exists and holds a verified login.</summary>
    public (string Profile, string Num, string Email) SetupSession(string identifier, bool share, bool shareHistory = false) =>
        throw new NotImplementedException();
    /// <summary>Windows: seal every profile nobody uses. Silent.</summary>
    public void SealIdleProfiles() => throw new NotImplementedException();
}
