// session.py: `cswap run` and the profile lifecycle, on top of a ClaudeAccountSwitcher. Windows keeps the
// dormant credential sealed in the backup and the plaintext in a profile only while a terminal uses it.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
        "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR",
    ];
    public const string RunMarkers = ".cswap-runs";
    public static readonly string[] SharedItems = ["settings.json", "keybindings.json", "CLAUDE.md", "skills", "commands", "agents"];
    public static readonly string[] HistoryItems = ["projects", "history.jsonl"];
    public const string Manifest = ".cswap-shared.json";
    public const string McpMarker = ".cswap-mcp-mirror-v1";
    public const string McpStash = ".cswap-mcp-displaced.json";
    private const string LegacyStale = ".cswap-stale-credentials";
    public const int ScanWindow = 2 * 1024 * 1024;
    private const string KeychainPrefix = "Claude Code-credentials-";

    // ---- names ---------------------------------------------------------------------------------

    /// <summary>unicodedata.normalize("NFC", s): .NET's own does nothing under InvariantGlobalization.</summary>
    public static string Nfc(string s)
    {
        if (Ascii.IsValid(s)) return s;
        if (OperatingSystem.IsWindows())
        {
            var buffer = new char[s.Length * 3 + 16];
            var length = NormalizeString(1 /* NormalizationC */, s, s.Length, buffer, buffer.Length);
            return length > 0 ? new string(buffer, 0, length) : s;
        }
        if (!OperatingSystem.IsMacOS()) return s.Normalize(NormalizationForm.FormC);
        var source = CFStringCreateWithCharacters(IntPtr.Zero, s, s.Length);
        var mutable = CFStringCreateMutableCopy(IntPtr.Zero, 0, source);
        try
        {
            CFStringNormalize(mutable, 2 /* kCFStringNormalizationFormC */);
            var characters = new char[CFStringGetLength(mutable)];
            CFStringGetCharacters(mutable, new CFRange { Location = 0, Length = characters.Length }, characters);
            return new string(characters);
        }
        finally
        {
            CFRelease(mutable);
            CFRelease(source);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int NormalizeString(int form, string source, int length, [Out] char[] destination, int capacity);

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    [StructLayout(LayoutKind.Sequential)]
    private struct CFRange
    {
        public nint Location, Length;
    }
    [DllImport(CoreFoundation, CharSet = CharSet.Unicode)] private static extern IntPtr CFStringCreateWithCharacters(IntPtr allocator, string characters, nint length);
    [DllImport(CoreFoundation)] private static extern IntPtr CFStringCreateMutableCopy(IntPtr allocator, nint maxLength, IntPtr source);
    [DllImport(CoreFoundation)] private static extern void CFStringNormalize(IntPtr mutable, nint form);
    [DllImport(CoreFoundation)] private static extern nint CFStringGetLength(IntPtr text);
    [DllImport(CoreFoundation, CharSet = CharSet.Unicode)] private static extern void CFStringGetCharacters(IntPtr text, CFRange range, [Out] char[] buffer);
    [DllImport(CoreFoundation)] private static extern void CFRelease(IntPtr value);

    /// <summary>Folder-safe spelling of an email: anything but ASCII letters, digits and `._-` becomes `_`.</summary>
    public static string SlugifyEmail(string email)
    {
        var result = new StringBuilder();
        foreach (var rune in Nfc(email).EnumerateRunes())
            result.Append(rune.IsAscii && (char.IsAsciiLetterOrDigit((char)rune.Value) || "._-".Contains((char)rune.Value))
                ? (char)rune.Value : '_');
        return result.ToString();
    }

    public static string SessionDirFor(string backupDir, string num, string email) =>
        Paths.Join(backupDir, "sessions", $"{num}-{SlugifyEmail(email)}");

    public static string StaleMarkerFor(string profile) =>
        Paths.Join(Paths.Parent(profile), $".{Paths.Name(profile)}{LegacyStale}");

    /// <summary>Keychain service claude uses for a config dir: hash of the exact string exported as CLAUDE_CONFIG_DIR.</summary>
    public static string KeychainServiceName(string configDir) =>
        KeychainPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Nfc(configDir)))).ToLowerInvariant()[..8];

    /// <summary>os.path.abspath</summary>
    internal static string AbsPath(string path)
    {
        var full = Path.GetFullPath(Paths.FromCwd(path));
        var trimmed = Path.TrimEndingDirectorySeparator(full);
        return trimmed.Length == 0 ? full : trimmed;
    }

    /// <summary>Claude's folder name for a project path.</summary>
    public static string ProjectDirName(string path)
    {
        var result = new StringBuilder();
        foreach (var rune in AbsPath(path).EnumerateRunes())
            result.Append(rune.IsAscii && char.IsAsciiLetterOrDigit((char)rune.Value) ? (char)rune.Value : '-');
        return result.ToString();
    }

    // ---- stale markers and identity -------------------------------------------------------------

    public static bool IsSessionStale(string profile) =>
        Paths.Exists(StaleMarkerFor(profile)) || Paths.Exists(Paths.Join(profile, LegacyStale));

    /// <summary>True when the marker landed (a read-only mount can deny it).</summary>
    public static bool MarkSessionStale(string profile)
    {
        var marker = StaleMarkerFor(profile);
        try
        {
            FsUtil.MakeDirs(Paths.Parent(marker));
            Touch(marker);
            return true;
        }
        catch (Exception e) when (Errors.IsOs(e)) { return false; }
    }

    /// <summary>Path.touch()</summary>
    internal static void Touch(string path)
    {
        Sys.CheckPath(path);
        if (Directory.Exists(path)) Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        else if (File.Exists(path)) File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        else new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite).Dispose();
    }

    public static bool ClearSessionStale(string profile)
    {
        foreach (var marker in new[] { StaleMarkerFor(profile), Paths.Join(profile, LegacyStale) })
        {
            try { FsUtil.Unlink(marker); }
            catch (Exception e) when (Errors.IsOs(e)) { }
        }
        return !IsSessionStale(profile);
    }

    /// <summary>(email, org uuid or "") the profile is logged in as; null when unreadable.</summary>
    public static (string Email, string Org)? ReadSessionIdentity(string profile)
    {
        if (ReadJson(Paths.Join(profile, ".claude.json")).Get("oauthAccount") is not JsonObject account) return null;
        var email = account.Get("emailAddress").Str();
        var org = account.Get("organizationUuid");
        var orgText = org.Truthy() ? org.Str() : "";
        return !string.IsNullOrEmpty(email) && orgText is not null ? (email, orgText) : null;
    }

    /// <summary>An in-session /login re-points the profile. Unreadable is not drift.</summary>
    public static bool SessionIdentityDrifted(string profile, string email, string org)
    {
        if (ReadSessionIdentity(profile) is not { } identity) return false;
        return identity.Email != email || (identity.Org.Length > 0 && org.Length > 0 && identity.Org != org);
    }

    /// <summary>Whether something was said in this profile that is kept nowhere else (a link leads to the person's own .claude).</summary>
    public static bool HasConversations(string profile)
    {
        try
        {
            static bool Own(FileSystemInfo entry) => entry.Exists && entry.LinkTarget is null; // a junction has one too
            return (Own(new DirectoryInfo(Paths.Join(profile, "projects")))
                    && Directory.EnumerateFiles(Paths.Join(profile, "projects"), "*", SearchOption.AllDirectories).Any())
                || Own(new FileInfo(Paths.Join(profile, "history.jsonl")));
        }
        catch (Exception e) when (Errors.IsOs(e)) { return true; }
    }

    /// <summary>Drop the profile's credential (Keychain item, .credentials.json, stale markers); keep history and config.</summary>
    public static void InvalidateProfile(string profile)
    {
        DeleteMacosKeychainEntry(profile);
        try { FsUtil.Unlink(Paths.Join(profile, ".credentials.json")); }
        catch (Exception e) when (Errors.IsOs(e)) { }
        ClearSessionStale(profile);
    }

    // ---- reading a profile's credential ----------------------------------------------------------

    private static List<string> KeychainServices(string configDir)
    {
        var services = new List<string> { KeychainServiceName(configDir) };
        if (IsSymlink(configDir) && new FileInfo(configDir).LinkTarget is { } target && Path.IsPathRooted(target))
            services.Add(KeychainServiceName(target));
        return services;
    }

    /// <summary>(text or null, unreadable). Strict retries once, then throws.</summary>
    private static (string? Text, bool Unreadable) ReadKeychain(IReadOnlyList<string> services, bool strict)
    {
        var account = MacKeychain.AccountName();
        foreach (var service in services)
        {
            string? text = null;
            for (var attempt = 0; attempt < (strict ? 2 : 1); attempt++)
            {
                try
                {
                    text = MacKeychain.GetPassword(service, account);
                    break;
                }
                catch (Exception e) when (MacKeychain.IsKeychainError(e))
                {
                    if (!strict) return (null, true);
                    if (attempt > 0) throw new CredentialReadError("The macOS Keychain is unreadable right now: unlock it and retry.");
                    Sys.Sleep(0.3);
                }
            }
            if (!string.IsNullOrEmpty(text)) return (text, false);
        }
        return (null, false);
    }

    /// <summary>Current credential of a config dir: Keychain first on macOS (claude migrates the seed there), then the file.</summary>
    public static string? ReadConfigDirCredentials(string configDir, bool strictKeychain = false, string? keychainService = null)
    {
        Sys.CheckPath(configDir);
        if (!Directory.Exists(configDir)) return null;
        if (Sys.IsMac)
        {
            var services = !string.IsNullOrEmpty(keychainService) ? [keychainService] : KeychainServices(configDir);
            if (ReadKeychain(services, strictKeychain).Text is { } found) return found;
        }
        try
        {
            var text = FsUtil.ReadText(Paths.Join(configDir, ".credentials.json"));
            return text.Length == 0 ? null : text;
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return null; }
    }

    public static string? ReadSessionCredentials(string profile) => ReadConfigDirCredentials(profile);

    /// <summary>Best effort; claude reads the Keychain before the file, so a stale item would shadow a seed.</summary>
    public static void DeleteMacosKeychainEntry(string profile)
    {
        if (!Sys.IsMac) return;
        try { MacKeychain.DeletePassword(KeychainServiceName(profile), MacKeychain.AccountName()); }
        catch (Exception e) when (MacKeychain.IsKeychainError(e)) { }
    }

    /// <summary>False only when everything is positively empty; an unreadable store leans present.</summary>
    internal static bool MayHaveCredentialMaterial(string profile)
    {
        try
        {
            if (FsUtil.ReadText(Paths.Join(profile, ".credentials.json")).Trim().Length > 0) return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return true; }
        if (!Sys.IsMac) return false;
        var (text, unreadable) = ReadKeychain(KeychainServices(profile), false);
        return !string.IsNullOrEmpty(text) || unreadable;
    }

    // ---- live sessions and run markers -------------------------------------------------------------

    /// <summary>(live claude sessions, unreadable record count) of a profile.</summary>
    public static (List<ClaudeSession> Sessions, int Unreadable) ScanLiveSessions(string profile)
    {
        Sys.CheckPath(profile);
        return Directory.Exists(profile) ? ProcessDetection.ScanSessions(profile) : ([], 0);
    }

    public static bool ProfileIsQuiescent(string profile)
    {
        try
        {
            var (live, unreadable) = ScanLiveSessions(profile);
            return live.Count == 0 && unreadable == 0;
        }
        catch (Exception e) when (Errors.IsOs(e)) { return false; } // not knowing is not "nobody here"
    }

    private static bool MarkerLive(string marker)
    {
        if (!PyCompat.TryInt(Path.GetFileName(marker), out var pid)) return false;
        if (!ProcessDetection.IsPidAlive(pid)) return false;
        string stamp;
        try
        {
            var bytes = FsUtil.ReadBytes(marker);
            if (!Ascii.IsValid(bytes)) return true;
            stamp = Encoding.ASCII.GetString(bytes).Trim();
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return true; }
        if (stamp.Length > 0 && stamp.All(char.IsAsciiDigit)) // a recycled PID has another creation time
        {
            var created = ProcessDetection.ProcessCreated(pid);
            return created is null || (long.TryParse(stamp, out var recorded) && created == recorded);
        }
        return true;
    }

    /// <summary>PIDs of live `cswap run` wrappers on the profile (a headless `claude -p` leaves no record). Dead markers go.</summary>
    public static List<long> LiveRunMarkerPids(string profile, long? ignore = null)
    {
        var directory = Paths.Join(profile, RunMarkers);
        Sys.CheckPath(directory);
        string[] entries;
        try { entries = Directory.GetFileSystemEntries(directory); }
        catch (DirectoryNotFoundException) when (!File.Exists(directory)) { return []; }
        var pids = new List<long>();
        var skip = ignore?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (name == skip) continue;
            if (MarkerLive(entry)) pids.Add(PyCompat.TryInt(name, out var pid) ? pid : 0);
            else
            {
                try
                {
                    if (!Directory.Exists(entry)) File.Delete(entry);
                }
                catch (Exception e) when (Errors.IsOs(e)) { }
            }
        }
        return pids;
    }

    public static bool LiveRunMarkers(string profile, long? ignore = null) => LiveRunMarkerPids(profile, ignore).Count > 0;

    /// <summary>Anything live (claude, an unreadable record, a peer wrapper) that must not lose its credential.</summary>
    internal static bool InUse(string profile) =>
        !ProfileIsQuiescent(profile) || LiveRunMarkers(profile, ignore: Environment.ProcessId);

    // ---- file helpers ------------------------------------------------------------------------------

    /// <summary>Temp file in the same folder (0600), then replace.</summary>
    internal static void AtomicWrite(string path, string text, string prefix = ".tmp-")
    {
        var temp = FsUtil.MakeTemp(Paths.Parent(path), prefix, ".tmp");
        try
        {
            File.WriteAllBytes(temp, Encoding.UTF8.GetBytes(text));
            FsUtil.ReplaceWithRetry(temp, path);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
        FsUtil.Chmod(path, FsUtil.Private);
    }

    /// <summary>The file as JSON; null when it cannot be read or parsed.</summary>
    internal static JsonNode? ReadJson(string path)
    {
        try { return PyJson.Parse(FsUtil.ReadText(path)); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return null; }
    }

    /// <summary>Path.is_symlink(): a link, not a Windows junction.</summary>
    internal static bool IsSymlink(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is null) return false;
            if (!OperatingSystem.IsWindows()) return true;
            var data = new byte[592]; // WIN32_FIND_DATAW; dwReserved0 (offset 36) is the reparse tag
            var handle = FindFirstFileW(path, data);
            if (handle == new IntPtr(-1)) return false;
            FindClose(handle);
            return BitConverter.ToUInt32(data, 36) == 0xA000000C; // IO_REPARSE_TAG_SYMLINK
        }
        catch (Exception e) when (Errors.IsOs(e)) { return false; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstFileW(string name, [Out] byte[] data);
    [DllImport("kernel32.dll")] private static extern bool FindClose(IntPtr handle);

    /// <summary>os.path.lexists</summary>
    internal static bool LExists(string path) => Paths.Exists(path) || new FileInfo(path).LinkTarget is not null;

    // ---- restore Remote Control --------------------------------------------------------------------

    private static byte[] ReadScanWindow(string path)
    {
        Sys.CheckPath(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var size = file.Length;
        if (size <= 2 * ScanWindow)
        {
            using var all = new MemoryStream();
            file.CopyTo(all);
            return all.ToArray();
        }
        var data = new byte[2 * ScanWindow + 1];
        file.ReadExactly(data, 0, ScanWindow);
        data[ScanWindow] = (byte)'\n';
        file.Seek(size - ScanWindow, SeekOrigin.Begin);
        file.ReadExactly(data, ScanWindow + 1, ScanWindow);
        return data;
    }

    private static List<string> Transcripts(string folder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        try
        {
            return [.. Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { AttributesToSkip = 0 })
                .Where(p => p.EndsWith(".jsonl", comparison))];
        }
        catch (Exception e) when (Errors.IsOs(e)) { return []; }
    }

    private static bool IsBridgeLine(ReadOnlySpan<byte> line)
    {
        if (line.IndexOf("bridge-session"u8) < 0) return false;
        if (line.StartsWith("\uFEFF"u8)) line = line[3..];
        try { return PyJson.Parse(new UTF8Encoding(false, true).GetString(line)).Get("type").Str() == "bridge-session"; }
        catch (Exception e) when (e is ValueError or DecoderFallbackException) { return false; }
    }

    /// <summary>Did the newest transcript of this project (else of any) in the profile start a Remote Control bridge?</summary>
    public static bool LastSessionUsedRemoteControl(string configDir, string? cwd = null)
    {
        if (ReadJson(Paths.Join(configDir, "settings.json")).Get("remoteControlAtStartup") is { } atStartup
            && atStartup.GetValueKind() == System.Text.Json.JsonValueKind.True)
            return false; // claude starts it itself
        try
        {
            var projects = Paths.Join(configDir, "projects");
            Sys.CheckPath(projects);
            var files = Transcripts(Paths.Join(projects, ProjectDirName(string.IsNullOrEmpty(cwd) ? Sys.Cwd : cwd)));
            if (files.Count == 0 && Directory.Exists(projects))
                files = [.. Directory.EnumerateDirectories(projects, "*", new EnumerationOptions { AttributesToSkip = 0 }).SelectMany(Transcripts)];
            if (files.Count == 0) return false;
            string? newest = null;
            var time = DateTime.MinValue;
            foreach (var file in files)
            {
                var info = new FileInfo(file);
                if (info.LinkTarget is not null && info.ResolveLinkTarget(true) is FileInfo target) info = target;
                if (!info.Exists) return false; // a folder or a dead link: reading it fails in Python too
                if (newest is null || info.LastWriteTimeUtc > time) (newest, time) = (file, info.LastWriteTimeUtc);
            }
            var rest = new ReadOnlySpan<byte>(ReadScanWindow(newest!));
            while (!rest.IsEmpty)
            {
                var end = rest.IndexOfAny((byte)'\r', (byte)'\n');
                if (IsBridgeLine(end < 0 ? rest : rest[..end])) return true;
                rest = end < 0 ? default : rest[(end + 1)..];
            }
        }
        catch (Exception e) when (Errors.IsOs(e)) { }
        return false;
    }

    public static List<string> WithRestoredRc(IReadOnlyList<string> args, string configDir, bool restore)
    {
        var result = args.ToList();
        if (!restore || result.Any(a => a is "--remote-control" or "--rc"
                || a.StartsWith("--remote-control=", StringComparison.Ordinal) || a.StartsWith("--rc=", StringComparison.Ordinal)))
            return result;
        if (LastSessionUsedRemoteControl(configDir, Sys.Cwd)) result.Add("--remote-control");
        return result;
    }

    // ---- command line -------------------------------------------------------------------------------

    public static RunArgs ParseRunArgs(IReadOnlyList<string> argv)
    {
        var all = argv.ToList();
        var split = all.IndexOf("--");
        var head = split < 0 ? all : all[..split];
        var tail = split < 0 ? [] : all[(split + 1)..];
        var parser = new ArgParser("cswap run", description: "Run claude as a stored account in its own profile.");
        parser.AddPositional("account", nargs: "?", help: "slot number or email (default: the folder's mapped account)");
        parser.AddFlag("--no-share", "do not mirror customizations and MCP servers");
        parser.AddBoolOptional("--share-history", false);
        parser.AddFlag("--require-session", "refuse the active-account fast path");
        parser.AddFlag("--restore-rc", "resume Remote Control if the last session used it");
        parser.AddFlag("--debug");
        var args = parser.Parse(head);
        return new RunArgs(args.Str("account"), args.Bool("no_share"), args.Bool("share_history"), args.Bool("require_session"),
            args.Bool("restore_rc"), args.Bool("debug"), tail);
    }

    /// <summary>Entry for `cswap run` (argv after "run"). Never returns: ends with SystemExit.</summary>
    public static void RunCommand(IReadOnlyList<string> argv, Func<bool, ClaudeAccountSwitcher> switcherFactory) =>
        RunOn(argv, debug => new SessionSwitcher(switcherFactory(debug)));

    internal static void RunOn(IReadOnlyList<string> argv, Func<bool, ISessionSwitcher> switcherFactory)
    {
        var args = ParseRunArgs(argv);
        try
        {
            new SessionManager(switcherFactory(args.Debug)).Run(args.Account, args.Tail, share: !args.NoShare,
                shareHistory: args.ShareHistory, requireSession: args.RequireSession, restoreRc: args.RestoreRc);
        }
        catch (KeyboardInterrupt)
        {
            Sys.PrintErr(Printer.Dimmed("Operation cancelled"));
            throw new SystemExit(130);
        }
        catch (ClaudeSwitchError e)
        {
            Sys.PrintErr($"Error: {e.Message}");
            throw new SystemExit(1);
        }
    }
}

/// <summary>What session.py uses of the switcher (a test stands in for it).</summary>
internal interface ISessionSwitcher
{
    Platform Platform { get; }
    string BackupDir { get; }
    string LockFile { get; }
    (string Slot, string Email, string Org) ResolveAccount(string identifier);
    string AccountKind(string num);
    (string Email, string Org)? GetCurrentAccount();
    (string? Slot, string? Email) SlotForDirectory(string directory);
    (string Value, bool Unreadable) ReadAccountCredentialsEx(string num, string email);
    string ReadAccountConfig(string num, string email);
    /// <summary>The pure backup write (no session invalidation).</summary>
    void WriteBackup(string num, string email, string credentials);
    RefreshOutcome ConsumeBackupGrant(string num, string email, string credentials);
    bool? AdoptSessionCredential(string num, string email, string org);
    JsonObject? GetSequenceData();
    /// <summary>oauth.extract_oauth_data</summary>
    JsonObject? OauthData(string credentials);
    /// <summary>oauth.credential_fingerprint</summary>
    string? Fingerprint(string credentials);
}

internal sealed class SessionSwitcher(ClaudeAccountSwitcher inner) : ISessionSwitcher
{
    public ClaudeAccountSwitcher Inner => inner;
    public Platform Platform => inner.Platform;
    public string BackupDir => inner.BackupDir;
    public string LockFile => inner.LockFile;
    public (string Slot, string Email, string Org) ResolveAccount(string identifier) => inner.ResolveAccount(identifier);
    public string AccountKind(string num) => inner.AccountKind(num);
    public (string Email, string Org)? GetCurrentAccount() => inner.GetCurrentAccount();
    public (string? Slot, string? Email) SlotForDirectory(string directory) => inner.SlotForDirectory(directory);
    public (string Value, bool Unreadable) ReadAccountCredentialsEx(string num, string email) => inner.ReadAccountCredentialsEx(num, email);
    public string ReadAccountConfig(string num, string email) => inner.ReadAccountConfig(num, email);
    public void WriteBackup(string num, string email, string credentials) => inner.Store.WriteAccountCredentials(num, email, credentials);
    public RefreshOutcome ConsumeBackupGrant(string num, string email, string credentials) => inner.ConsumeBackupGrant(num, email, credentials);
    public bool? AdoptSessionCredential(string num, string email, string org) => inner.AdoptSessionCredential(num, email, org);
    public JsonObject? GetSequenceData() => inner.GetSequenceData();
    public JsonObject? OauthData(string credentials) => Oauth.ExtractOauthData(credentials);
    public string? Fingerprint(string credentials) => Oauth.CredentialFingerprint(credentials);
}

/// <summary>The process hand-off of macOS (os.execvpe); a test replaces it on the World.</summary>
internal sealed class SessionHost
{
    /// <summary>Replace this process with the program (argv[0] included). Never returns.</summary>
    public Action<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>> Exec = PosixExec.Run;
}

internal static class PosixExec
{
    // struct termios of macOS is 72 bytes; Linux's (60) fits. Saved before .NET first touches the terminal, so the
    // program that replaces us gets it exactly as our own parent gave it to us.
    private static byte[]? _terminal;

#pragma warning disable CA2255 // the terminal must be read before anything in this library runs
    [ModuleInitializer]
    internal static void Remember()
    {
        if (OperatingSystem.IsWindows()) return;
        var saved = new byte[128];
        if (tcgetattr(0, saved) == 0) _terminal = saved;
    }
#pragma warning restore CA2255

    public static void Run(string program, IReadOnlyList<string> argv, IReadOnlyDictionary<string, string> env)
    {
        if (OperatingSystem.IsWindows()) throw new IOException($"Cannot replace this process with '{program}' on Windows");
        Sys.Out.Flush();
        Sys.Err.Flush();
        if (_terminal is not null) tcsetattr(0, 1 /* TCSADRAIN */, _terminal);
        static IntPtr[] Block(IEnumerable<string> strings) => [.. strings.Select(Marshal.StringToCoTaskMemUTF8), IntPtr.Zero];
        execve(Encoding.UTF8.GetBytes(program + "\0"), Block(argv), Block(env.Select(p => $"{p.Key}={p.Value}")));
        throw new IOException($"Cannot run '{program}' (errno {Marshal.GetLastPInvokeError()})");
    }

    [DllImport("libc", SetLastError = true)] private static extern int execve(byte[] path, IntPtr[] argv, IntPtr[] envp);
    [DllImport("libc")] private static extern int tcgetattr(int fd, byte[] termios);
    [DllImport("libc")] private static extern int tcsetattr(int fd, int actions, byte[] termios);
}

/// <summary>`cswap run` and the profile lifecycle, on top of a ClaudeAccountSwitcher.</summary>
internal sealed class SessionManager
{
    private readonly ISessionSwitcher _sw;
    internal ClaudeAccountSwitcher Switcher => ((SessionSwitcher)_sw).Inner;

    public SessionManager(ClaudeAccountSwitcher switcher) : this(new SessionSwitcher(switcher)) { }
    internal SessionManager(ISessionSwitcher switcher) => _sw = switcher;

    private bool Windows => _sw.Platform == Platform.Windows;

    private static string Label(string num, string email) => $"Account-{num} ({email})";

    // ---- launching -------------------------------------------------------------------------------

    private static string RequireClaude() =>
        Sys.World.Processes.Which("claude")
        ?? throw new SessionError("'claude' was not found on PATH. Install Claude Code first.");

    private static Dictionary<string, string> Environ() =>
        new(Sys.World.Env, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Plain claude on the default login with the environment untouched.</summary>
    public void ExecDefault(IReadOnlyList<string> claudeArgs, bool restoreRc = false)
    {
        var claude = RequireClaude();
        Launch(claude, Session.WithRestoredRc(claudeArgs, Paths.GetClaudeConfigHome(), restoreRc), Environ());
    }

    private void Launch(string claude, List<string> args, Dictionary<string, string> env, Action? onExit = null)
    {
        if (!Windows)
        {
            Sys.World.Local<SessionHost>().Exec(claude, [claude, .. args], env); // no lock may be held here
            return;
        }
        // Windows: there is no exec that keeps the console, so stay resident and mirror the exit code.
        var info = new System.Diagnostics.ProcessStartInfo(claude) { UseShellExecute = false, WorkingDirectory = Sys.Cwd };
        if (OperatingSystem.IsWindows()) info.Arguments = CommandLine(args);
        else foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment.Clear();
        foreach (var (k, v) in env) info.Environment[k] = v;
        Sys.Out.Flush();
        Sys.Err.Flush();
        var world = Sys.World;
        var pressed = false;
        // Ctrl+C reaches claude too (the console is shared): we stay and wait for it, however often it is pressed.
        ConsoleCancelEventHandler stay = (_, e) =>
        {
            if (e.SpecialKey != ConsoleSpecialKey.ControlC) return;
            e.Cancel = true;
            pressed = true;
        };
        Console.CancelKeyPress += stay;
        int code;
        try
        {
            using var child = world.Processes.Start(info);
            child.WaitForExit();
            code = child.ExitCode;
        }
        finally { Console.CancelKeyPress -= stay; }
        var interrupted = pressed || world.Interrupt.IsCancellationRequested || code == unchecked((int)0xC000013A);
        if (world.Interrupt.IsCancellationRequested) world.Interrupt = new CancellationTokenSource(); // the seal still runs
        if (onExit is not null)
        {
            try { onExit(); }
            catch (KeyboardInterrupt) { } // the next list sweep seals
        }
        throw new SystemExit(interrupted ? 130 : code);
    }

    /// <summary>subprocess.list2cmdline: the command line Python's Popen hands to claude (or claude.cmd).</summary>
    internal static string CommandLine(IEnumerable<string> args)
    {
        var result = new StringBuilder();
        foreach (var arg in args)
        {
            if (result.Length > 0) result.Append(' ');
            var quote = arg.Length == 0 || arg.Contains(' ') || arg.Contains('\t');
            var slashes = 0;
            if (quote) result.Append('"');
            foreach (var c in arg)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2).Append("\\\"");
                else result.Append('\\', slashes).Append(c);
                slashes = 0;
            }
            result.Append('\\', quote ? slashes * 2 : slashes);
            if (quote) result.Append('"');
        }
        return result.ToString();
    }

    private string? MappedIdentifier()
    {
        var (slot, email) = _sw.SlotForDirectory(Sys.Cwd);
        if (slot is not null) return slot;
        if (!string.IsNullOrEmpty(email)) Printer.Warning($"Mapped account {email} no longer exists - launching the default account.");
        else Sys.Print(Printer.Dimmed($"No account mapped for {Sys.Cwd} - launching the default account."));
        return null;
    }

    public void Run(string? identifier, IReadOnlyList<string> claudeArgs, bool share = true, bool shareHistory = false,
        bool requireSession = false, bool restoreRc = false)
    {
        if (Sys.World.EUid() == 0) throw new SessionError("Refusing to run as root.");
        var claude = RequireClaude();
        if (shareHistory && Windows)
            throw new SessionError("--share-history is not supported on Windows yet (copies would fork the history).");
        if (identifier is null)
        {
            identifier = MappedIdentifier();
            if (identifier is null)
            {
                ExecDefault(claudeArgs, restoreRc);
                return;
            }
        }
        var (num, email, org) = _sw.ResolveAccount(identifier);
        if (_sw.AccountKind(num) == "api_key")
            throw new SessionError($"{Label(num, email)} is an API-key account; session mode is OAuth-only. " +
                                   $"Use `cswap switch {num}` instead.");
        if (Windows) SealIdleProfiles();
        var env = Environ();
        if (env.TryGetValue("CLAUDE_CONFIG_DIR", out var preset) && preset.Length > 0)
            Printer.Warning("CLAUDE_CONFIG_DIR is already set; overriding it for this session.");
        else if (_sw.GetCurrentAccount() is { } current && current.Email == email && current.Org == org)
        {
            if (requireSession)
                throw new SessionError($"{Label(num, email)} is the active default login, so a session would run " +
                                       "on the same credential. Switch the default login first.");
            Sys.Print(Printer.Dimmed($"{Label(num, email)} is already the active default login - launching claude directly."));
            Launch(claude, Session.WithRestoredRc(claudeArgs, Paths.GetClaudeConfigHome(), restoreRc), env);
            return;
        }
        var dropped = Session.AuthOverrideEnvVars.Where(n => env.TryGetValue(n, out var v) && v.Length > 0).ToList();
        foreach (var name in Session.AuthOverrideEnvVars) env.Remove(name);
        if (dropped.Count > 0)
            Printer.Warning($"Ignoring {string.Join(", ", dropped)} for this session - session mode uses the account's own login.");

        var profile = Session.SessionDirFor(_sw.BackupDir, num, email);
        if (Windows) RegisterRun(profile);
        try
        {
            profile = SetupSession(identifier, share, shareHistory).Profile;
            var credentials = Paths.Join(profile, ".credentials.json");
            if (Windows && !Paths.Exists(credentials))
            {
                profile = SetupSession(identifier, share, shareHistory).Profile; // a backup write invalidated it
                if (!Paths.Exists(Paths.Join(profile, ".credentials.json")))
                    throw new SessionError($"{Label(num, email)} lost its login while starting. Retry.");
            }
            Sys.CheckInterrupt();
        }
        catch
        {
            // the seal must still be able to wait for the store lock after a Ctrl+C
            if (Sys.World.Interrupt.IsCancellationRequested) Sys.World.Interrupt = new CancellationTokenSource();
            if (Windows) SealAfterExit(profile, num, email, org);
            throw;
        }
        Sys.Print($"{Printer.Accent("Launching")} {Printer.Muted($"{Label(num, email)} [session mode]")}");
        env["CLAUDE_CONFIG_DIR"] = profile;
        var sealedProfile = profile;
        Launch(claude, Session.WithRestoredRc(claudeArgs, profile, restoreRc), env,
            Windows ? () => SealAfterExit(sealedProfile, num, email, org) : null);
    }

    // ---- profile lifecycle ------------------------------------------------------------------------

    /// <summary>Make sure the account's profile exists and holds a verified login.</summary>
    public (string Profile, string Num, string Email) SetupSession(string identifier, bool share, bool shareHistory = false)
    {
        var (num, email, org) = _sw.ResolveAccount(identifier);
        if (_sw.AccountKind(num) == "api_key")
            throw new SessionError($"{Label(num, email)} is an API-key account; session mode is OAuth-only.");
        var profile = Session.SessionDirFor(_sw.BackupDir, num, email);
        var label = Label(num, email);
        var stale = Session.IsSessionStale(profile) && !Session.InUse(profile);
        if (!stale && IsSessionValid(profile, email, org))
        {
            SyncSharing(profile, share, shareHistory);
            return (profile, num, email);
        }
        RefreshBeforeLock(num, email, profile);
        using (new FileLock(_sw.LockFile, 30).Enter()) // the bootstrap includes a probe subprocess
        {
            if (Session.IsSessionStale(profile) && !Session.InUse(profile)) Session.InvalidateProfile(profile);
            if (IsSessionValid(profile, email, org))
            {
                if (BehindBackup(profile, num, email) && !Session.InUse(profile))
                    Seed(profile, num, email); // a peer seeded from a pre-rotation backup
                SyncSharing(profile, share, shareHistory);
                return (profile, num, email);
            }
            if (Session.InUse(profile))
                throw new SessionError($"{label} is in use by a running Claude Code session and could not be verified. " +
                                       "Retry after that session exits.");
            Seed(profile, num, email);
            SyncSharing(profile, share, shareHistory);
            var verdict = SessionVerdict(profile, email, org);
            if (verdict == "valid") return (profile, num, email);
            if (verdict == "invalid")
            {
                if (!Session.InUse(profile))
                {
                    Session.InvalidateProfile(profile);
                    if (!Session.HasConversations(profile)) RemoveTree(profile); // they are kept nowhere else
                }
                throw new SessionError($"{label} failed validation. Log in with that account and re-add it: " +
                                       $"cswap add --slot {num}");
            }
            throw new SessionError($"{label} could not be verified. The profile is left in place - check that claude is on PATH.");
        }
    }

    // ---- validity probe ---------------------------------------------------------------------------

    /// <summary>valid | invalid | unknown | unreachable, from `claude auth status --json` run inside the profile.</summary>
    internal static string SessionValidity(string profile, string email, string org)
    {
        Sys.CheckPath(profile);
        if (!Directory.Exists(profile)) return "invalid";
        // never a bare name: it would be looked for in the current directory before PATH
        if (Sys.World.Processes.Which("claude") is not { } claude) return "unreachable";
        var env = Environ();
        foreach (var name in Session.AuthOverrideEnvVars) env.Remove(name);
        env["CLAUDE_CONFIG_DIR"] = profile;
        ProcessOutcome result;
        try { result = Sys.World.Processes.Run(new ProcessSpec(claude, "auth", "status", "--json") { Env = env, Input = "", TimeoutS = 10 }); }
        catch (ProcessTimeout) { return "unknown"; }
        catch (Exception e) when (Errors.IsOs(e)) { return "unreachable"; }
        // Ctrl+C reached the probe too: stop here, or its failure would read as "invalid" and remove the profile
        if (result.ExitCode == unchecked((int)0xC000013A)) throw new KeyboardInterrupt();
        Sys.CheckInterrupt();
        // signed out, it says so and ends with 1; any other failure says nothing about the login
        if (!PyJson.TryParse(result.Stdout, out var node) || node is not JsonObject status) return "unknown";
        if (result.ExitCode != 0 && status.Get("loggedIn") is null) return "unknown";
        var orgId = status.Get("orgId");
        var ok = status.Get("loggedIn") is { } logged && logged.GetValueKind() == System.Text.Json.JsonValueKind.True
                 && status.Get("authMethod").Str() == "claude.ai" && status.Get("email").Str() == email
                 && !(orgId.Truthy() && org.Length > 0 && orgId.Str() != org);
        return ok ? "valid" : "invalid";
    }

    /// <summary>The probe's verdict with "unknown" settled by local artifacts (credential material present, no drift).</summary>
    internal static string SessionVerdict(string profile, string email, string org)
    {
        var verdict = SessionValidity(profile, email, org);
        return verdict == "unknown" && Session.MayHaveCredentialMaterial(profile) && !Session.SessionIdentityDrifted(profile, email, org)
            ? "valid" : verdict;
    }

    private static bool IsSessionValid(string profile, string email, string org) => SessionVerdict(profile, email, org) == "valid";

    /// <summary>One rotation of the backup credential so the seed is fresh. Network: never under the store lock.</summary>
    internal void RefreshBeforeLock(string num, string email, string profile)
    {
        var (creds, _) = _sw.ReadAccountCredentialsEx(num, email);
        if (string.IsNullOrEmpty(creds)) return; // the seed step reports it
        if (_sw.OauthData(creds) is { } data && !data.Get("refreshToken").Truthy())
            return; // setup-token accounts have nothing to rotate
        if (Session.InUse(profile)) return;
        var outcome = _sw.ConsumeBackupGrant(num, email, creds);
        if (string.IsNullOrEmpty(outcome.Error)) return;
        var label = $"Account-{num}";
        if (!string.IsNullOrEmpty(outcome.Credentials)) // rotated, but not persisted: seeding now would use a spent grant
        {
            if (outcome.Stashed)
                throw new SessionError($"{label}'s refreshed login could not be stored but was stashed. Retry: the next run adopts it.");
            throw new SessionError($"{label}'s refreshed login was neither stored nor stashed. Fix the storage failure first; " +
                                   $"re-adding is the remedy if the slot strikes (cswap add --slot {num}).");
        }
        Printer.Warning($"Could not refresh the token for {label}; continuing with the stored credentials.");
    }

    /// <summary>The profile sits on another credential generation than the backup (unreadable counts as same).</summary>
    private bool BehindBackup(string profile, string num, string email)
    {
        var mine = Session.ReadSessionCredentials(profile);
        var (backup, unreadable) = _sw.ReadAccountCredentialsEx(num, email);
        if (string.IsNullOrEmpty(mine) || string.IsNullOrEmpty(backup) || unreadable) return false;
        return _sw.Fingerprint(mine) != _sw.Fingerprint(backup);
    }

    /// <summary>Write the backup credential (byte for byte) and the oauthAccount into the profile. Caller holds the lock.</summary>
    private void Seed(string profile, string num, string email)
    {
        var label = Label(num, email);
        Session.DeleteMacosKeychainEntry(profile); // claude reads the Keychain first; a stale item would shadow the seed
        var (creds, unreadable) = _sw.ReadAccountCredentialsEx(num, email);
        if (string.IsNullOrEmpty(creds))
        {
            if (unreadable)
                throw new SessionError($"The stored login for {label} is unreadable right now. Retry from a GUI terminal; " +
                                       "do not re-add it.");
            throw new SessionError($"{label} has no stored credentials. Re-add with: cswap add --slot {num}");
        }
        var config = PyJson.TryParse(_sw.ReadAccountConfig(num, email), out var parsed) ? parsed as JsonObject : null;
        if (config.Get("oauthAccount") is not JsonObject account)
            throw new SessionError($"{label} has no stored config backup. Re-add with: cswap add --slot {num}");
        FsUtil.MakeDirs(profile);
        if (!Sys.IsWindows) FsUtil.Chmod(profile, FsUtil.PrivateDir);
        Session.AtomicWrite(Paths.Join(profile, ".credentials.json"), creds);
        var configPath = Paths.Join(profile, ".claude.json");
        var own = Session.ReadJson(configPath) as JsonObject ?? new JsonObject();
        own["oauthAccount"] = account.DeepClone();
        own["hasCompletedOnboarding"] = true; // with `theme`, what stops claude from showing onboarding
        if (!own.ContainsKey("theme"))
            own["theme"] = config.Get("theme") is { } theme && theme.Truthy() ? theme.DeepClone() : "dark";
        Settings.AtomicWriteJson(configPath, own);
    }

    // ---- sharing (mirror of ~/.claude into a profile) ----------------------------------------------

    private static HashSet<string> ReadManifest(string profile)
    {
        var known = Session.SharedItems.Concat(Session.HistoryItems).ToHashSet();
        return Session.ReadJson(Paths.Join(profile, Session.Manifest)).Get("items") is JsonArray items
            ? [.. items.Select(i => i.Str()).Where(i => i is not null && known.Contains(i)).Cast<string>()]
            : [];
    }

    private static void WriteManifest(string profile, HashSet<string> items, string mode)
    {
        var path = Paths.Join(profile, Session.Manifest);
        if (items.Count == 0)
        {
            FsUtil.Unlink(path);
            return;
        }
        var text = PyJson.Dumps(new JsonObject
        {
            ["items"] = PyJson.Strings(items.Order(StringComparer.Ordinal)), ["mode"] = mode,
        }, indent: 2) + "\n";
        try
        {
            if (FsUtil.ReadText(path) == text) return;
        }
        catch (Exception e) when (Errors.IsOs(e)) { }
        Session.AtomicWrite(path, text, ".cswap-shared-");
    }

    private static void Remove(string path)
    {
        Sys.CheckPath(path);
        if (Session.IsSymlink(path) || File.Exists(path))
        {
            if (Directory.Exists(path)) Directory.Delete(path); // a link to a folder
            else File.Delete(path);
        }
        else if (Directory.Exists(path)) RemoveTree(path);
    }

    /// <summary>shutil.rmtree(ignore_errors=True): links are removed, never followed.</summary>
    private static void RemoveTree(string path)
    {
        Sys.CheckPath(path);
        try
        {
            if (new DirectoryInfo(path).LinkTarget is null)
                foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0 }))
                {
                    if (entry is DirectoryInfo) RemoveTree(entry.FullName);
                    else
                    {
                        try { entry.Delete(); }
                        catch (Exception e) when (Errors.IsOs(e)) { }
                    }
                }
            Directory.Delete(path);
        }
        catch (Exception e) when (Errors.IsOs(e)) { }
    }

    /// <summary>shutil.copy2: content, mode and times.</summary>
    private static void Copy2(string source, string destination)
    {
        Sys.CheckPath(destination);
        File.Copy(source, destination, overwrite: true);
        try { File.SetLastWriteTimeUtc(destination, Followed(source).LastWriteTimeUtc); }
        catch (Exception e) when (Errors.IsOs(e)) { }
    }

    /// <summary>shutil.copytree: links are followed; one failure does not stop the rest.</summary>
    private static void CopyTree(string source, string destination)
    {
        Sys.CheckPath(destination);
        Directory.CreateDirectory(destination);
        Exception? failed = null;
        foreach (var entry in Directory.GetFileSystemEntries(source))
        {
            var target = Paths.Join(destination, Path.GetFileName(entry));
            try
            {
                if (Directory.Exists(entry)) CopyTree(entry, target);
                else Copy2(entry, target);
            }
            catch (Exception e) when (Errors.IsOs(e)) { failed = e; }
        }
        if (failed is not null) throw new IOException(failed.Message);
    }

    private static FileInfo Followed(string path)
    {
        var info = new FileInfo(path);
        return info.LinkTarget is not null && info.ResolveLinkTarget(true) is FileInfo target ? target : info;
    }

    /// <summary>str.splitlines()</summary>
    private static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\n' or '\r' or '\v' or '\f' or '\x1c' or '\x1d' or '\x1e' or '\u0085' or '\u2028' or '\u2029')) continue;
            lines.Add(text[start..i]);
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            start = i + 1;
        }
        if (start < text.Length) lines.Add(text[start..]);
        return lines;
    }

    private static void MergeTree(string folder, string relative, string destination)
    {
        foreach (var entry in Directory.GetFileSystemEntries(folder))
        {
            var name = Path.Combine(relative, Path.GetFileName(entry));
            var target = Paths.Join(destination, name);
            if (Directory.Exists(entry))
            {
                MakePrivateDirs(target);
                if (!Session.IsSymlink(entry)) MergeTree(entry, name, destination);
            }
            else if (!Paths.Exists(target))
            {
                MakePrivateDirs(Paths.Parent(target));
                Copy2(entry, target);
                FsUtil.Chmod(target, FsUtil.Private);
            }
            else if (!Directory.Exists(target) && !Holds(target, entry))
            {
                // Both changed: the profile's goes in the place of what it only adds to (a conversation), else beside it.
                var whole = Holds(entry, target);
                for (var n = 1; !whole && Paths.Exists(target) && !Same(target, entry); n++)
                    target = Paths.Join(destination, Path.Combine(relative,
                        $"{Path.GetFileNameWithoutExtension(entry)}.other{(n == 1 ? "" : n)}{Path.GetExtension(entry)}"));
                Copy2(entry, target);
                FsUtil.Chmod(target, FsUtil.Private);
            }
        }
    }

    private static bool Same(string file, string other) =>
        File.Exists(file) && Followed(file).Length == Followed(other).Length && Holds(file, other);

    /// <summary>Whether a file begins with, or is, everything the other one holds.</summary>
    private static bool Holds(string file, string other)
    {
        using var a = new BufferedStream(File.OpenRead(Followed(file).FullName), 1 << 16);
        using var b = new BufferedStream(File.OpenRead(Followed(other).FullName), 1 << 16);
        if (a.Length < b.Length) return false;
        for (int x; (x = b.ReadByte()) >= 0;)
            if (a.ReadByte() != x) return false;
        return true;
    }

    private static void MakePrivateDirs(string path)
    {
        Sys.CheckPath(path);
        if (OperatingSystem.IsWindows() || Directory.Exists(path)) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, FsUtil.PrivateDir);
    }

    /// <summary>Fold a profile's own history into the shared source: first writer wins, history.jsonl by unique lines.</summary>
    internal static void MergeHistory(string destination, string source)
    {
        if (Directory.Exists(destination)) MergeTree(destination, "", source);
        else if (File.Exists(destination))
        {
            var have = SplitLines(FsUtil.ReadText(source)).ToHashSet(StringComparer.Ordinal);
            var added = SplitLines(FsUtil.ReadText(destination)).Where(line => line.Length > 0 && !have.Contains(line)).ToList();
            if (added.Count == 0) return;
            var text = string.Concat(added.Select(line => line + "\n"));
            if (OperatingSystem.IsWindows()) text = text.Replace("\n", "\r\n");
            Sys.CheckPath(source);
            File.AppendAllText(source, text, new UTF8Encoding(false));
        }
    }

    /// <summary>Run mutate(config) on the profile's .claude.json under claude's own lock. Fails open.</summary>
    private static bool EditConfig(string profile, Func<JsonObject, bool> mutate)
    {
        var config = Paths.Join(profile, ".claude.json");
        try
        {
            if (Session.IsSymlink(config) || !File.Exists(config)) return false;
            using (ClaudeLocks.ProperLockfile(config + ".lock"))
            {
                if (PyJson.Parse(FsUtil.ReadText(config)) is not JsonObject data || !mutate(data)) return false;
                Settings.AtomicWriteJson(config, data);
                return true;
            }
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError or LockError) { return false; }
    }

    private static JsonObject? SourceMcp()
    {
        if (Session.ReadJson(Paths.GetDefaultGlobalConfigPath()) is not JsonObject data) return null;
        return data.TryGetPropertyValue("mcpServers", out var servers) ? servers as JsonObject : new JsonObject();
    }

    /// <summary>Pure mirror of the default profile's user-scope MCP servers; --no-share removes it only once adopted.</summary>
    private static void SyncMcp(string profile, bool share)
    {
        var marker = Paths.Join(profile, Session.McpMarker);
        var source = share ? SourceMcp() : new JsonObject();
        if (source is null || (!share && !Paths.Exists(marker))) return;
        if (Session.ReadJson(Paths.Join(profile, ".claude.json")) is not JsonObject current) return;
        var present = current.Get("mcpServers");
        if (PyJson.Same(present.Truthy() ? present : new JsonObject(), source))
        {
            if (share && !Paths.Exists(marker)) Session.Touch(marker);
            return;
        }

        bool Mutate(JsonObject data)
        {
            if (share && !Paths.Exists(marker) && data.Get("mcpServers") is JsonObject servers)
            {
                var displaced = new JsonObject();
                foreach (var (name, value) in servers)
                    if (!PyJson.Same(source.Get(name), value)) displaced[name] = value?.DeepClone();
                var stash = Paths.Join(profile, Session.McpStash);
                if (displaced.Count > 0)
                {
                    if (Session.LExists(stash))
                    {
                        var saved = Session.ReadJson(stash);
                        if (!(File.Exists(stash) && !Session.IsSymlink(stash) && saved.Get("mcpServers") is JsonObject))
                            throw new IOException("invalid MCP stash"); // an invalid squatter blocks the reset
                    }
                    else
                    {
                        Session.AtomicWrite(stash, PyJson.Dumps(new JsonObject { ["schemaVersion"] = 1, ["mcpServers"] = displaced },
                            indent: 2) + "\n");
                        Sys.Print(Printer.Dimmed($"Saved this profile's own MCP servers to {Session.McpStash}"));
                    }
                }
            }
            if (source.Count > 0) data["mcpServers"] = source.DeepClone();
            else data.Remove("mcpServers");
            return true;
        }

        if (EditConfig(profile, Mutate) && share) Session.Touch(marker);
    }

    private static bool Trusts(JsonNode? config, string folder, bool windows)
    {
        string Key(string path)
        {
            path = path.Replace('\\', '/');
            return windows ? path.ToLowerInvariant() : path;
        }

        var target = Key(folder);
        return config.Get("projects") is JsonObject projects && projects.Any(p =>
            p.Value is JsonObject entry && entry.Get("hasTrustDialogAccepted") is { } accepted
            && accepted.GetValueKind() == System.Text.Json.JsonValueKind.True
            && (target == Key(p.Key) || target.StartsWith(Key(p.Key).TrimEnd('/') + "/", StringComparison.Ordinal)));
    }

    /// <summary>If the default profile or a sibling trusts this folder (or an ancestor), the session profile will too.</summary>
    private static void CarryTrust(string profile, string siblings, bool windows)
    {
        var folder = Session.AbsPath(Sys.Cwd);
        if (Trusts(Session.ReadJson(Paths.Join(profile, ".claude.json")), folder, windows)) return;
        var sources = new List<string> { Paths.GetDefaultGlobalConfigPath() };
        if (Directory.Exists(siblings))
            sources.AddRange(Directory.GetDirectories(siblings).Select(Paths.Normalize).Where(d => d != profile)
                .Select(d => Paths.Join(d, ".claude.json")));
        foreach (var config in sources)
        {
            if (Session.IsSymlink(config) || !File.Exists(config) || !Trusts(Session.ReadJson(config), folder, windows)) continue;
            EditConfig(profile, data =>
            {
                if (data.SetDefault("projects", new JsonObject()) is not JsonObject projects) return false;
                if (projects.SetDefault(folder.Replace('\\', '/'), new JsonObject()) is not JsonObject entry) return false;
                entry["hasTrustDialogAccepted"] = true;
                return true;
            });
            return;
        }
    }

    /// <summary>Mirror customizations (and optionally history) from ~/.claude; idempotent, never touches user-owned entries.</summary>
    private void SyncSharing(string profile, bool share, bool shareHistory)
    {
        var windows = Windows;
        shareHistory = shareHistory && !windows;
        var defaultHome = Paths.GetDefaultClaudeConfigHome();
        var mode = windows ? "copy" : "symlink";
        var managed = ReadManifest(profile);
        foreach (var name in Session.SharedItems.Concat(Session.HistoryItems))
        {
            var history = Session.HistoryItems.Contains(name);
            string destination = Paths.Join(profile, name), source = Paths.Join(defaultHome, name);
            try
            {
                if (!(history ? shareHistory : share))
                {
                    if (managed.Contains(name))
                    {
                        if (Session.IsSymlink(destination) || !history) Remove(destination);
                        managed.Remove(name);
                    }
                    continue;
                }
                if (history && !Session.LExists(source)) // something must exist to link to
                {
                    if (name.EndsWith(".jsonl", StringComparison.Ordinal))
                    {
                        Session.Touch(source);
                        FsUtil.Chmod(source, FsUtil.Private);
                    }
                    else MakePrivateDirs(source);
                }
                if (!Session.LExists(source))
                {
                    if (managed.Contains(name))
                    {
                        Remove(destination);
                        managed.Remove(name);
                    }
                    continue;
                }
                if (SyncItem(profile, name, destination, source, managed.Contains(name), mode, history)) managed.Add(name);
                else managed.Remove(name);
            }
            catch (Exception e) when (Errors.IsOs(e)) // never abort a launch over sharing
            {
                Log.Debug($"sharing {name} skipped: {e.Message}");
            }
        }
        try { WriteManifest(profile, managed, mode); }
        catch (Exception e) when (Errors.IsOs(e)) { Log.Debug($"sharing manifest not written: {e.Message}"); }
        SyncMcp(profile, share);
        if (share) CarryTrust(profile, Paths.Parent(profile), windows);
    }

    /// <summary>Bring one entry in line; true when cswap manages it afterwards.</summary>
    private static bool SyncItem(string profile, string name, string destination, string source, bool managed, string mode, bool history)
    {
        Sys.CheckPath(destination);
        if (mode == "symlink")
        {
            var target = Session.IsSymlink(source) ? Paths.RealPath(source) : source; // never link to a link
            if (Session.IsSymlink(destination))
            {
                if (new FileInfo(destination).LinkTarget != target)
                {
                    Remove(destination);
                    File.CreateSymbolicLink(destination, target);
                }
                return true;
            }
            if (Session.LExists(destination))
            {
                if (!(history && Session.ProfileIsQuiescent(profile)))
                {
                    Sys.Print(Printer.Dimmed(history
                        ? $"Not sharing {name} this time: a session is using the profile."
                        : $"Not sharing {name}: the session profile already has its own copy."));
                    return false;
                }
                MergeHistory(destination, source);
                Remove(destination);
            }
            if (Directory.Exists(source)) Directory.CreateSymbolicLink(destination, target);
            else File.CreateSymbolicLink(destination, target);
            return true;
        }
        if (Session.IsSymlink(destination)) Remove(destination); // a link left by a profile that lived on POSIX
        else if (Session.LExists(destination) && !managed)
        {
            Sys.Print(Printer.Dimmed($"Not sharing {name}: the session profile already has its own copy."));
            return false;
        }
        if (Directory.Exists(source))
        {
            Remove(destination);
            CopyTree(source, destination);
        }
        else
        {
            var from = Followed(source);
            var to = Followed(destination);
            var same = from.Exists && to.Exists && from.Length == to.Length && from.LastWriteTimeUtc == to.LastWriteTimeUtc;
            if (!same) Copy2(source, destination);
        }
        return true;
    }

    // ---- Windows sealing ---------------------------------------------------------------------------

    /// <summary>Mark this wrapper as using the profile, before setup, so a peer's exit seal cannot take the login.</summary>
    private void RegisterRun(string profile)
    {
        using var held = new FileLock(_sw.LockFile, 30).Enter();
        var markers = Paths.Join(profile, Session.RunMarkers);
        FsUtil.MakeDirs(markers);
        var stamp = ProcessDetection.ProcessCreated(Environment.ProcessId);
        File.WriteAllText(Paths.Join(markers, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            stamp?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", Encoding.ASCII);
    }

    private void SealAfterExit(string profile, string num, string email, string org)
    {
        try
        {
            FsUtil.Unlink(Paths.Join(profile, Session.RunMarkers,
                Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (Exception e) when (Errors.IsOs(e)) { }
        SealProfile(profile, num, email, org);
    }

    internal void SealProfile(string profile, string num, string email, string org)
    {
        try { Seal(profile, num, email, org); }
        catch (Exception e) when (!Errors.IsFlow(e)) // sealing is best effort
        {
            Log.Debug($"seal of {profile} skipped: {Errors.PyName(e)}");
        }
    }

    /// <summary>Delete the profile's plaintext once nothing uses it and the backup holds the same (or newer) login.</summary>
    private void Seal(string profile, string num, string email, string org)
    {
        if (!Paths.Exists(Paths.Join(profile, ".credentials.json"))) return;
        if (_sw.AdoptSessionCredential(num, email, org) is null) return; // a live claude, an unreadable record or identity
        using var held = new FileLock(_sw.LockFile, 30).Enter();
        if (Session.InUse(profile)) return;
        var mine = Session.ReadSessionCredentials(profile);
        var (backup, unreadable) = _sw.ReadAccountCredentialsEx(num, email);
        if (string.IsNullOrEmpty(mine) || string.IsNullOrEmpty(backup) || unreadable) return;
        if (_sw.Fingerprint(mine) != _sw.Fingerprint(backup)) return;
        if (!PyJson.Same(PyJson.Parse(mine), PyJson.Parse(backup))) // siblings (MCP/plugin OAuth, access token) moved on
        {
            if (Session.ReadSessionIdentity(profile) is null || Session.SessionIdentityDrifted(profile, email, org)) return;
            _sw.WriteBackup(num, email, mine); // the pure write: no invalidation
        }
        Session.InvalidateProfile(profile);
    }

    /// <summary>Windows: seal every profile nobody uses (a closed window never ran its exit hook). Silent.</summary>
    public void SealIdleProfiles()
    {
        if (!Windows) return;
        try
        {
            if (_sw.GetSequenceData().Get("accounts") is not JsonObject accounts) return;
            foreach (var (num, value) in accounts.ToList())
            {
                var record = (JsonObject)value!;
                var email = record["email"]!.GetValue<string>();
                var profile = Session.SessionDirFor(_sw.BackupDir, num, email);
                if (Paths.Exists(Paths.Join(profile, ".credentials.json")))
                    SealProfile(profile, num, email, record.Get("organizationUuid").Str() ?? "");
            }
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { Log.Debug($"seal sweep skipped: {Errors.PyName(e)}"); }
    }
}
