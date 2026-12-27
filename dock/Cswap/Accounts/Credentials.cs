// credentials.py: the live login and the per-slot backups, in files and the macOS Keychain.
using System.Text.Json.Nodes;

namespace Cswap;

internal sealed record ActiveCredentials(string? Value, bool KeychainUnavailable, bool Degraded = false);

internal static class Credentials
{
    public const string SecurityService = "claude-swap";
    public const string ClaudeCodeKeychainService = "Claude Code-credentials";
    public const string ClaudeCodeManagedKeychainService = "Claude Code";
    public const double KeychainRecheckCooldownS = 60.0;
    public static readonly string[] SharedCredentialKeys = ["mcpOAuth", "mcpOAuthClientConfig", "mcpXaaIdp", "mcpXaaIdpConfig", "pluginSecrets"];
    public static readonly string[] AccountCredentialKeys = ["claudeAiOauth", "trustedDeviceToken"];

    public static bool LooksLikeApiKey(string? credentials) => throw new NotImplementedException();
    public static string ApprovedForm(string apiKey) => throw new NotImplementedException();
    public static JsonObject? SharedCredentialFields(string? credentials) => throw new NotImplementedException();
    /// <summary>Carry the machine-shared keys of the live credential onto a slot's credential.</summary>
    public static string MergeSharedCredentialFields(string targetCredentials, JsonObject? sharedFields) => throw new NotImplementedException();
    /// <summary>"Claude Code-credentials-h": h = first 8 hex of sha256 of the NFC-normalised raw string.</summary>
    public static string KeychainServiceForConfigDir(string rawConfigDir) => throw new NotImplementedException();
}

internal sealed class CredentialStore(ClaudeAccountSwitcher host)
{
    internal ClaudeAccountSwitcher Host { get; } = host;
    /// <summary>"keychain" | "file" | null</summary>
    internal string? LastActiveCredentialsBackend { get; set; }

    internal ActiveCredentials ReadActiveCredentials() => throw new NotImplementedException();
    internal string? ReadCredentials() => throw new NotImplementedException();
    internal void WriteCredentials(string credentials) => throw new NotImplementedException();
    internal void ClearOauthCredential() => throw new NotImplementedException();
    internal (string Value, bool Failed) ReadAccountCredentialsEx(string num, string email) => throw new NotImplementedException();
    internal string ReadAccountCredentials(string num, string email, List<string>? failed = null) => throw new NotImplementedException();
    internal void WriteAccountCredentials(string num, string email, string creds) => throw new NotImplementedException();
    internal void DeleteAccountCredentials(string num, string email) => throw new NotImplementedException();
    public void DeleteAccountCredentialsStrict(string num, string email) => throw new NotImplementedException();
    public void DeletePreviousBackup(string num, string email) => throw new NotImplementedException();
    /// <summary>Safety copy of live bytes before they are overwritten; any failure throws (no copy, no overwrite).</summary>
    internal string WriteUnclaimedCredential(string credentials, JsonObject context) => throw new NotImplementedException();
    /// <summary>(entries, verdict) with verdict "ok" (absent counts), "unreadable" or "corrupt".</summary>
    internal (JsonObject Entries, string Verdict) ReadStashManifestEx() => throw new NotImplementedException();
    public bool HasUnclaimedFiles() => throw new NotImplementedException();
    internal JsonObject ListUnclaimedCredentials() => throw new NotImplementedException();
    internal (string Value, bool Failed) ReadUnclaimedCredential(string entryId) => throw new NotImplementedException();
    internal void RemoveUnclaimedCredential(string entryId) => throw new NotImplementedException();
}
