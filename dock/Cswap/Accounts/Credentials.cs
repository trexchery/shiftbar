// credentials.py: the live login and the per-slot backups, in files and the macOS Keychain.
// The store reads what it needs from its host at call time and never calls a host method. State here is
// process-local and in memory only.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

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

    private static readonly string[] OauthPrefixes = ["sk-ant-oat", "sk-ant-ort"];

    public static bool LooksLikeApiKey(string? credentials)
    {
        var text = credentials?.Trim() ?? "";
        return text.StartsWith("sk-ant-", StringComparison.Ordinal)
            && !OauthPrefixes.Any(p => text.StartsWith(p, StringComparison.Ordinal));
    }

    public static string ApprovedForm(string apiKey)
    {
        var text = apiKey.Trim();
        return text.Length > 20 ? text[^20..] : text;
    }

    public static JsonObject? SharedCredentialFields(string? credentials)
    {
        if (PyJson.ParseObject(credentials) is not { } data) return null;
        var shared = new JsonObject();
        foreach (var (key, value) in data)
            if (SharedCredentialKeys.Contains(key)) shared[key] = value?.DeepClone();
        return shared;
    }

    /// <summary>Carry the machine-shared keys of the live credential onto a slot's credential.</summary>
    public static string MergeSharedCredentialFields(string targetCredentials, JsonObject? sharedFields)
    {
        if (PyJson.ParseObject(targetCredentials) is not { } data || !data.ContainsKey("claudeAiOauth") || sharedFields is null)
            return targetCredentials;
        var merged = new JsonObject();
        foreach (var (key, value) in data)
            if (!SharedCredentialKeys.Contains(key)) merged[key] = value?.DeepClone();
        foreach (var (key, value) in sharedFields) merged[key] = value?.DeepClone();
        return PyJson.Dumps(merged);
    }

    /// <summary>"Claude Code-credentials-h": h = first 8 hex of sha256 of the NFC-normalised raw string.</summary>
    public static string KeychainServiceForConfigDir(string rawConfigDir)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(Nfc(rawConfigDir)));
        return $"{ClaudeCodeKeychainService}-{Convert.ToHexString(digest)[..8].ToLowerInvariant()}";
    }

    /// <summary>
    /// unicodedata.normalize("NFC", text). .NET's own does nothing under InvariantGlobalization, so non-ASCII
    /// text goes to the system's normaliser.
    /// </summary>
    private static string Nfc(string text)
    {
        if (text.All(c => c < 0x80)) return text;
        if (OperatingSystem.IsWindows())
        {
            var buffer = new char[text.Length * 3 + 16];
            var length = NormalizeString(1, text, text.Length, buffer, buffer.Length);
            return length > 0 ? new string(buffer, 0, length) : text;
        }
        if (OperatingSystem.IsMacOS()) return MacNfc(text);
        return text.Normalize(NormalizationForm.FormC);
    }

    private static string MacNfc(string text)
    {
        var source = CFStringCreateWithCharacters(IntPtr.Zero, text, text.Length);
        var mutable = CFStringCreateMutableCopy(IntPtr.Zero, 0, source);
        try
        {
            CFStringNormalize(mutable, 2); // kCFStringNormalizationFormC
            var length = (int)CFStringGetLength(mutable);
            var chars = new char[length];
            CFStringGetCharacters(mutable, new CFRange { Location = 0, Length = length }, chars);
            return new string(chars);
        }
        finally
        {
            CFRelease(mutable);
            CFRelease(source);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int NormalizeString(int form, string source, int sourceLength, [Out] char[] destination, int destinationLength);

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [StructLayout(LayoutKind.Sequential)]
    private struct CFRange
    {
        public nint Location;
        public nint Length;
    }
    [DllImport(CoreFoundation, CharSet = CharSet.Unicode)]
    private static extern IntPtr CFStringCreateWithCharacters(IntPtr allocator, string chars, nint length);
    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateMutableCopy(IntPtr allocator, nint maxLength, IntPtr source);
    [DllImport(CoreFoundation)] private static extern void CFStringNormalize(IntPtr text, nint form);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(IntPtr text);
    [DllImport(CoreFoundation, CharSet = CharSet.Unicode)]
    private static extern void CFStringGetCharacters(IntPtr text, CFRange range, [Out] char[] buffer);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr handle);
}

internal sealed class CredentialStore(ClaudeAccountSwitcher host)
{
    internal ClaudeAccountSwitcher Host { get; } = host;
    /// <summary>"keychain" | "file" | null</summary>
    internal string? LastActiveCredentialsBackend { get; set; }

    private static readonly Regex StashId = new(@"^[A-Za-z0-9_\-]+\n?\z", RegexOptions.CultureInvariant);

    private bool _failed; // a Keychain operation failed and no success has superseded it
    private double? _reprobeAt; // monotonic deadline for trying the Keychain again
    private bool _pinned; // file mode for the rest of the process

    // ---- host view ---------------------------------------------------------------------------

    private bool IsMac => Host.Platform == Platform.MacOS;
    private string Dir => Host.CredentialsDir;

    // ---- Keychain capability ------------------------------------------------------------------

    private bool UseKeychain()
    {
        if (!IsMac || _pinned) return false;
        if (_reprobeAt is null) return true;
        if (Sys.Monotonic() >= _reprobeAt)
        {
            (_failed, _reprobeAt) = (false, null); // lapse: probe again
            return true;
        }
        return false;
    }

    private bool KeychainUnreadable
    {
        get
        {
            UseKeychain(); // lets the re-probe lapse
            return _failed;
        }
    }

    private T Kc<T>(string operation, Func<T> call)
    {
        T result;
        try { result = call(); }
        catch (Exception error) when (MacKeychain.IsKeychainError(error))
        {
            _failed = true;
            _reprobeAt = Sys.Monotonic() + Credentials.KeychainRecheckCooldownS;
            Log.Warning($"Keychain {operation} failed: {error.Message}");
            throw;
        }
        if (_reprobeAt is null || Sys.Monotonic() >= _reprobeAt)
            (_failed, _reprobeAt) = (false, null); // inside the cooldown a stray success changes nothing
        return result;
    }

    private string? KcGet(string service, string account) => Kc("get_password", () => MacKeychain.GetPassword(service, account));

    private void KcSet(string service, string account, string value) =>
        Kc("set_password", () => { MacKeychain.SetPassword(service, account, value); return true; });

    private void KcDelete(string service, string account) =>
        Kc("delete_password", () => { MacKeychain.DeletePassword(service, account); return true; });

    /// <summary>After a fallback write: never trust the Keychain again this process (a stale item may remain).</summary>
    private void PinFileMode(bool oldItemDeleted)
    {
        _pinned = true;
        if (oldItemDeleted) (_failed, _reprobeAt) = (false, null);
        else _failed = true;
    }

    // ---- active credential: read --------------------------------------------------------------

    private static string Real(string path) => Paths.NormCase(Paths.RealPath(path));

    private static List<string> ActiveServices()
    {
        if (Sys.HasEnv("CLAUDE_SECURESTORAGE_CONFIG_DIR"))
        {
            var over = Sys.Env("CLAUDE_SECURESTORAGE_CONFIG_DIR");
            return [!string.IsNullOrEmpty(over) ? Credentials.KeychainServiceForConfigDir(over) : Credentials.ClaudeCodeKeychainService];
        }
        var raw = Sys.Env("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(raw)) return [Credentials.ClaudeCodeKeychainService];
        List<string> services = [Credentials.KeychainServiceForConfigDir(raw)];
        if (Real(raw) == Real(Paths.GetDefaultClaudeConfigHome())) services.Add(Credentials.ClaudeCodeKeychainService);
        return services;
    }

    private static bool IsDefaultProfile()
    {
        var raw = Sys.Env("CLAUDE_CONFIG_DIR");
        return string.IsNullOrEmpty(raw) || Real(raw) == Real(Paths.GetDefaultClaudeConfigHome());
    }

    /// <summary>First non-empty OAuth item; two attempts per item; a failure ends the walk (throws).</summary>
    private string ReadActiveKeychain()
    {
        var account = MacKeychain.AccountName();
        foreach (var service in ActiveServices())
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                string? value;
                try { value = KcGet(service, account); }
                catch (Exception error) when (MacKeychain.IsKeychainError(error))
                {
                    if (attempt > 0) throw;
                    Sys.Sleep(0.3);
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(value)) return value;
                break;
            }
        }
        return "";
    }

    private static string ReadGlobalConfigKey(string key) =>
        PyJson.ParseObject(TryRead(Paths.GetGlobalConfigPath())).Get(key).Str() ?? "";

    private static string? TryRead(string path)
    {
        try { return FsUtil.ReadTextWithRetry(path); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return null; }
    }

    /// <summary>Keychain (macOS), then .credentials.json, then the managed API key. Never mutates.</summary>
    internal ActiveCredentials ReadActiveCredentials()
    {
        if (UseKeychain())
        {
            try
            {
                var value = ReadActiveKeychain();
                if (value.Length > 0) return new ActiveCredentials(value, false, false);
            }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
        }
        string text;
        try { text = FsUtil.ReadTextWithRetry(Paths.GetCredentialsPath()); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { text = ""; }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
        {
            var broken = KeychainUnreadable;
            return new ActiveCredentials(null, broken, broken);
        }
        if (!string.IsNullOrWhiteSpace(text)) return new ActiveCredentials(text, false, KeychainUnreadable);
        if (IsDefaultProfile())
        {
            var key = "";
            if (UseKeychain())
            {
                try { key = KcGet(Credentials.ClaudeCodeManagedKeychainService, MacKeychain.AccountName()) ?? ""; }
                catch (Exception error) when (MacKeychain.IsKeychainError(error)) { key = ""; }
            }
            key = key.Trim();
            if (key.Length == 0) key = ReadGlobalConfigKey("primaryApiKey").Trim();
            if (key.Length > 0) return new ActiveCredentials(key, false, KeychainUnreadable);
        }
        var degraded = KeychainUnreadable;
        return new ActiveCredentials("", degraded, degraded);
    }

    internal string? ReadCredentials() => ReadActiveCredentials().Value;

    // ---- active credential: write -------------------------------------------------------------

    internal void WriteCredentials(string credentials)
    {
        if (Credentials.LooksLikeApiKey(credentials)) WriteManagedCredentials(credentials.Trim());
        else WriteOauthCredentials(credentials);
    }

    private static void WriteFile(string path, string text)
    {
        try { FsUtil.AtomicWriteText(path, text, durable: true); }
        catch (Exception error) when (Errors.IsOs(error))
        {
            throw new CredentialWriteError($"Could not write {path}: {error.Message}");
        }
    }

    private void WriteOauthCredentials(string credentials)
    {
        var path = Paths.GetCredentialsPath();
        var account = MacKeychain.AccountName();
        if (UseKeychain())
        {
            var stored = false;
            try
            {
                KcSet(ActiveServices()[0], account, credentials);
                stored = true;
            }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
            if (stored)
            {
                if (Paths.Exists(path)) WriteFile(path, credentials); // bump its mtime so running sessions reload; never create one
                LastActiveCredentialsBackend = "keychain";
                ClearManagedKey();
                return;
            }
        }
        WriteFile(path, credentials);
        LastActiveCredentialsBackend = "file";
        if (IsMac) PinFileMode(DeleteActiveKeychainItems()); // Claude reads the Keychain first: a stale item would shadow the file
        ClearManagedKey();
    }

    /// <summary>Best effort; true when every active item is confirmed gone.</summary>
    private bool DeleteActiveKeychainItems()
    {
        var account = MacKeychain.AccountName();
        var confirmed = true;
        foreach (var service in ActiveServices())
        {
            try { KcDelete(service, account); }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { confirmed = false; }
        }
        return confirmed;
    }

    private void WriteManagedCredentials(string apiKey)
    {
        var inKeychain = false;
        if (UseKeychain() && IsDefaultProfile())
        {
            try
            {
                KcSet(Credentials.ClaudeCodeManagedKeychainService, MacKeychain.AccountName(), apiKey);
                inKeychain = true;
            }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
        }

        UpdateGlobalConfig(config =>
        {
            var responses = config.Get("customApiKeyResponses") as JsonObject;
            if (responses is null) config["customApiKeyResponses"] = responses = new JsonObject();
            var approved = responses.Get("approved") as JsonArray;
            if (approved is null) responses["approved"] = approved = new JsonArray();
            var form = Credentials.ApprovedForm(apiKey);
            if (!approved.Any(item => item.Str() == form)) approved.Add((JsonNode?)JsonValue.Create(form));
            responses.SetDefault("rejected", new JsonArray());
            if (inKeychain) config.Remove("primaryApiKey");
            else config["primaryApiKey"] = apiKey;
        });
        LastActiveCredentialsBackend = inKeychain ? "keychain" : "file";
        if (IsMac && !inKeychain && IsDefaultProfile()) PinFileMode(false); // unverified residual
        ClearOauthCredential();
    }

    /// <summary>Remove the OAuth login (Keychain item and file) so only one auth axis stays active.</summary>
    internal void ClearOauthCredential()
    {
        if (UseKeychain())
        {
            var account = MacKeychain.AccountName();
            try
            {
                foreach (var service in ActiveServices()) KcDelete(service, account);
            }
            catch (Exception error) when (MacKeychain.IsKeychainError(error))
            {
                throw new CredentialWriteError($"Could not remove the OAuth Keychain item: {error.Message}");
            }
        }
        var path = Paths.GetCredentialsPath();
        try { FsUtil.Unlink(path); }
        catch (Exception error) when (Errors.IsOs(error))
        {
            throw new CredentialWriteError($"Could not remove {path}: {error.Message}");
        }
    }

    /// <summary>Drop the managed API key (Keychain item and primaryApiKey); never throws.</summary>
    private void ClearManagedKey()
    {
        if (UseKeychain() && IsDefaultProfile())
        {
            try { KcDelete(Credentials.ClaudeCodeManagedKeychainService, MacKeychain.AccountName()); }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
        }
        try { UpdateGlobalConfig(config => config.Remove("primaryApiKey"), onlyIf: "primaryApiKey"); }
        catch (CredentialWriteError error) { Log.Warning($"Could not clear primaryApiKey: {error.Message}"); }
    }

    /// <summary>Key-scoped read-modify-write of the global config. Refuses to overwrite what it cannot parse.</summary>
    private static void UpdateGlobalConfig(Action<JsonObject> mutate, string? onlyIf = null)
    {
        var path = Paths.GetGlobalConfigPath();
        JsonObject config;
        string? text = null;
        try { text = FsUtil.ReadTextWithRetry(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            if (onlyIf is not null) return;
        }
        catch (Exception error) when (Errors.IsOs(error) || error is ValueError)
        {
            throw new CredentialWriteError($"Cannot read {path}: {error.Message}");
        }
        if (text is null) config = new JsonObject();
        else config = PyJson.ParseObject(text)
            ?? throw new CredentialWriteError($"{path} is not a valid JSON object; refusing to overwrite it");
        if (onlyIf is not null && !config.ContainsKey(onlyIf)) return;
        mutate(config);
        WriteFile(path, PyJson.Dumps(config, indent: 2));
    }

    // ---- slot backups -------------------------------------------------------------------------

    private string BackupEncPath(string num, string email) => Paths.Join(Dir, $".creds-{num}-{email}.enc");
    private string PrevBackupPath(string num, string email) => Paths.Join(Dir, $".creds-{num}-{email}.enc.prev");
    private static string BackupUsername(string num, string email) => $"account-{num}-{email}";

    private static void WriteSealed(string path, string text)
    {
        try { FsUtil.AtomicWriteText(path, Dpapi.Seal(text), privateDir: true, durable: true); }
        catch (Exception error) when (Errors.IsOs(error))
        {
            throw new CredentialWriteError($"Could not write {Paths.Name(path)}: {error.Message}");
        }
    }

    /// <summary>(text, failed). Absent, empty or undecodable files give ("", false); OS errors give ("", true).</summary>
    private static (string Value, bool Failed) ReadSealed(string path)
    {
        string raw;
        try { raw = FsUtil.ReadTextWithRetry(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return ("", false); }
        catch (Exception e) when (Errors.IsOs(e)) { return ("", true); }
        catch (ValueError) { return ("", false); }
        try { return (Dpapi.Unseal(raw), false); }
        catch (Exception e) when (!Errors.IsFlow(e)) { return ("", false); }
    }

    /// <summary>.enc wins on every platform; on macOS a missing or corrupt one falls through to the Keychain.</summary>
    private (string Value, bool Failed) ReadEither(string encPath, string username)
    {
        var (value, failed) = ReadSealed(encPath);
        if (value.Length > 0) return (value, false);
        if (UseKeychain())
        {
            try
            {
                if (KcGet(Credentials.SecurityService, username) is { Length: > 0 } item) return (item, false);
            }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { failed = true; }
        }
        return ("", failed);
    }

    internal (string Value, bool Failed) ReadAccountCredentialsEx(string num, string email) =>
        ReadEither(BackupEncPath(num, email), BackupUsername(num, email));

    internal string ReadAccountCredentials(string num, string email, List<string>? failed = null)
    {
        var (value, unreadable) = ReadAccountCredentialsEx(num, email);
        if (unreadable) failed?.Add($"{num}\n{email}");
        return value;
    }

    internal string ReadPreviousBackup(string num, string email) =>
        ReadEither(PrevBackupPath(num, email), BackupUsername(num, email) + ".prev").Value;

    /// <summary>Keep the one previous generation. Best effort: never blocks the write.</summary>
    private void RetainPrevious(string num, string email, string newValue)
    {
        try
        {
            var (current, unreadable) = ReadAccountCredentialsEx(num, email);
            if (unreadable || current.Length == 0 || current == newValue) return;
            var prev = PrevBackupPath(num, email);
            if (UseKeychain())
            {
                try
                {
                    KcSet(Credentials.SecurityService, BackupUsername(num, email) + ".prev", current);
                    FsUtil.Unlink(prev); // a stale file would shadow the Keychain copy
                    return;
                }
                catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
            }
            WriteSealed(prev, current);
        }
        catch (Exception error) when (MacKeychain.IsKeychainError(error) || error is CredentialError)
        {
            Log.Debug($"Could not retain previous backup for slot {num}: {error.Message}");
        }
    }

    internal void WriteAccountCredentials(string num, string email, string creds)
    {
        var enc = BackupEncPath(num, email);
        var username = BackupUsername(num, email);
        RetainPrevious(num, email, creds);
        if (UseKeychain())
        {
            var stored = false;
            try
            {
                KcSet(Credentials.SecurityService, username, creds);
                stored = true;
            }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
            if (stored)
            {
                try { FsUtil.Unlink(enc); } // an old file would shadow the Keychain item on read
                catch (Exception e) when (Errors.IsOs(e)) { WriteSealed(enc, creds); }
                return;
            }
        }
        WriteSealed(enc, creds);
        if (IsMac)
        {
            try { KcDelete(Credentials.SecurityService, username); }
            catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
        }
    }

    /// <summary>Best effort: every file and Keychain copy, current and previous, also under the legacy None slot.</summary>
    internal void DeleteAccountCredentials(string num, string email)
    {
        foreach (var slot in new[] { num, "None" })
        {
            foreach (var path in new[] { BackupEncPath(slot, email), PrevBackupPath(slot, email) })
            {
                try { FsUtil.Unlink(path); }
                catch (Exception e) when (Errors.IsOs(e)) { }
            }
            if (!UseKeychain()) continue;
            foreach (var suffix in new[] { "", ".prev" })
            {
                try { KcDelete(Credentials.SecurityService, BackupUsername(slot, email) + suffix); }
                catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
            }
        }
    }

    /// <summary>Best-effort sweep, then delete the served copies with errors propagating; fail closed.</summary>
    public void DeleteAccountCredentialsStrict(string num, string email)
    {
        DeleteAccountCredentials(num, email);
        try
        {
            FsUtil.Unlink(BackupEncPath(num, email));
            if (IsMac) KcDelete(Credentials.SecurityService, BackupUsername(num, email));
        }
        catch (Exception error) when (MacKeychain.IsKeychainError(error))
        {
            throw new CredentialError($"Could not delete the backup for slot {num}: {error.Message}");
        }
        var (value, unreadable) = ReadAccountCredentialsEx(num, email);
        if (value.Length > 0 || unreadable) throw new CredentialError($"Backup for slot {num} could not be confirmed deleted");
    }

    public void DeletePreviousBackup(string num, string email)
    {
        try { FsUtil.Unlink(PrevBackupPath(num, email)); }
        catch (Exception e) when (Errors.IsOs(e)) { }
        if (!UseKeychain()) return;
        try { KcDelete(Credentials.SecurityService, BackupUsername(num, email) + ".prev"); }
        catch (Exception error) when (MacKeychain.IsKeychainError(error)) { }
    }

    // ---- unclaimed stash ----------------------------------------------------------------------

    private string StashEntryPath(string entryId)
    {
        if (!StashId.IsMatch(entryId)) throw new CredentialError($"Invalid unclaimed credential id: {PyCompat.Repr(entryId)}");
        return Paths.Join(Dir, $".unclaimed-{entryId}.enc");
    }

    private string ManifestPath => Paths.Join(Dir, ".unclaimed-manifest.json");

    /// <summary>Safety copy of live bytes before they are overwritten; any failure throws (no copy, no overwrite).</summary>
    internal string WriteUnclaimedCredential(string credentials, JsonObject context)
    {
        var stamp = PyCompat.UtcFromUnix(Sys.Time()).ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credentials)))[..12].ToLowerInvariant();
        var entryId = $"{stamp}-{digest}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
        WriteSealed(StashEntryPath(entryId), credentials); // bytes first, row second
        var row = new JsonObject { ["createdAt"] = Models.GetTimestamp() };
        foreach (var (key, value) in context) row[key] = value?.DeepClone();
        MutateStashManifest(entries => entries[entryId] = row);
        return entryId;
    }

    /// <summary>(entries, verdict) with verdict "ok" (absent counts), "unreadable" or "corrupt".</summary>
    internal (JsonObject Entries, string Verdict) ReadStashManifestEx()
    {
        string text;
        try { text = FsUtil.ReadTextWithRetry(ManifestPath); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (new JsonObject(), "ok"); }
        catch (DecodeError) { return (new JsonObject(), "corrupt"); }
        catch (Exception e) when (Errors.IsOs(e)) { return (new JsonObject(), "unreadable"); }
        var data = PyJson.ParseObject(text);
        if (data is null || data.Get("entries") is not JsonObject entries) return (new JsonObject(), "corrupt");
        data.Remove("entries");
        return (entries, "ok");
    }

    private void MutateStashManifest(Action<JsonObject> mutate)
    {
        using var held = new FileLock(Paths.Join(Dir, ".unclaimed-manifest.lock")).Enter();
        var (entries, verdict) = ReadStashManifestEx();
        if (verdict == "unreadable") throw new CredentialReadError("The unclaimed-credential manifest cannot be read");
        if (verdict == "corrupt")
        {
            var aside = Paths.Join(Dir, $".unclaimed-manifest.json.corrupt-{(long)Sys.Time()}");
            try { FsUtil.Replace(ManifestPath, aside); }
            catch (Exception error) when (Errors.IsOs(error))
            {
                throw new CredentialWriteError($"Could not set aside the corrupt manifest: {error.Message}");
            }
        }
        mutate(entries);
        try
        {
            FsUtil.AtomicWriteText(ManifestPath,
                PyJson.Dumps(new JsonObject { ["schemaVersion"] = 1, ["entries"] = entries }, indent: 2), privateDir: true);
        }
        catch (Exception error) when (Errors.IsOs(error))
        {
            throw new CredentialWriteError($"Could not write the unclaimed manifest: {error.Message}");
        }
    }

    /// <summary>Entry files on disk; throws an OS error when the folder cannot be listed.</summary>
    private List<string> UnclaimedFiles()
    {
        Sys.CheckPath(Dir);
        try
        {
            return [.. Directory.EnumerateFileSystemEntries(Dir).Where(path =>
            {
                var name = Path.GetFileName(path);
                return name.StartsWith(".unclaimed-", StringComparison.Ordinal) && name.EndsWith(".enc", StringComparison.Ordinal);
            })];
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>True when any entry file exists; an unknowable answer counts as true.</summary>
    public bool HasUnclaimedFiles()
    {
        try { return UnclaimedFiles().Count > 0; }
        catch (Exception e) when (Errors.IsOs(e)) { return true; }
    }

    internal JsonObject ListUnclaimedCredentials()
    {
        var (entries, _) = ReadStashManifestEx();
        var listing = new JsonObject();
        foreach (var (key, value) in entries)
            if (value is JsonObject row) listing[key] = row.DeepClone();
        List<string> files;
        try { files = UnclaimedFiles(); }
        catch (Exception e) when (Errors.IsOs(e)) { files = []; }
        foreach (var path in files) // entry files lacking a row are still recoverable
        {
            var name = Path.GetFileName(path);
            var entryId = name.Length >= ".unclaimed-".Length + ".enc".Length ? name[".unclaimed-".Length..^".enc".Length] : "";
            listing.SetDefault(entryId, new JsonObject { ["createdAt"] = null });
        }
        return listing;
    }

    internal (string Value, bool Failed) ReadUnclaimedCredential(string entryId) => ReadSealed(StashEntryPath(entryId));

    internal void RemoveUnclaimedCredential(string entryId)
    {
        FsUtil.Unlink(StashEntryPath(entryId));
        MutateStashManifest(entries => entries.Remove(entryId));
    }
}
