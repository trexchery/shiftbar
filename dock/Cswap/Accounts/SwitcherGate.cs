// switcher_gate.py: the gate every spent refresh token goes through, and keeping logins in step.
using System.Text.Json.Nodes;

namespace Cswap;

internal static class SwitcherGate
{
    public const long FollowRefreshMs = 20 * 60 * 1000;
    public const double ActiveRefreshTimeoutS = 6.0;

    public static JsonObject OauthDict(string? text) => throw new NotImplementedException();
    public static double? ExpiresAt(string? text) => throw new NotImplementedException();
    public static bool HasRefresh(string? text) => throw new NotImplementedException();
    public static bool IsComplete(string? text) => throw new NotImplementedException();
    public static bool IsExpired(string? text) => throw new NotImplementedException();
    /// <summary>A login Claude Code emptied after invalid_grant: an OAuth blob with neither token.</summary>
    public static bool IsWiped(string? text) => throw new NotImplementedException();
    public static string? Fp(string? text) => throw new NotImplementedException();
    public static bool OrgCompatible(string? a, string? b) => throw new NotImplementedException();
}

internal sealed partial class ClaudeAccountSwitcher
{
    internal void WarnOnce(string key, string message) => throw new NotImplementedException();
    internal void Remember(string num, string email, string creds, bool ours) => throw new NotImplementedException();
    internal bool? Recall(string num, string email, string creds) => throw new NotImplementedException();
    /// <summary>Whose token is this? One profile call; every failure is null (advisory).</summary>
    internal static JsonObject? ProbeIdentity(string creds) => throw new NotImplementedException();
    /// <summary>True: same account. False: provably another one. Null: unverifiable.</summary>
    internal static bool? OracleMatches(JsonObject record, JsonObject resolved) => throw new NotImplementedException();
    internal string Stash(string creds, string reason, string? num = null, JsonObject? extra = null) => throw new NotImplementedException();
    internal bool StashQuietly(string creds, string reason, string? num, JsonObject? extra = null) => throw new NotImplementedException();
    public void PersistBackupCredentials(string num, string email, string creds) => throw new NotImplementedException();
    /// <summary>Fill an EMPTY uuid, only while the slot still has the expected identity.</summary>
    public bool BackfillAccountUuid(string num, string uuid, string? expectedEmail = null, string? expectedOrg = null) =>
        throw new NotImplementedException();
    /// <summary>The one serialized way an INACTIVE slot's refresh token is spent. Never throws; no store lock held.</summary>
    public RefreshOutcome ConsumeBackupGrant(string num, string email, string snapshot) => throw new NotImplementedException();
    /// <summary>True: the profile's newer generation now sits in the backup. False: not ahead. Null: undecidable.</summary>
    internal bool? AdoptSessionCredential(string num, string email, string org, bool live = false) => throw new NotImplementedException();
    internal void ResyncRotatedBackup(string num, string email, string org, string live) => throw new NotImplementedException();
    /// <summary>
    /// Recover the active login whose access token expired: (credential to use, error, usage sentinel,
    /// fingerprint of the grant the server rejected).
    /// </summary>
    internal (string? Used, string? Error, string? Sentinel, string? StruckFp) RefreshActive(string num, string email, string org,
        string seen) => throw new NotImplementedException();
    public bool FollowsLogins() => throw new NotImplementedException();
    /// <summary>Keep the default login and a live `cswap run` window on the same account identical.</summary>
    public JsonObject FollowLogins() => throw new NotImplementedException();
}
