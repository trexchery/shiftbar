// switcher.py: the account switcher: the account roster, the live login and everything that moves between
// them. One partial class over three files, one per Python module: Switcher.cs (switcher.py),
// SwitcherGate.cs (switcher_gate.py), SwitcherUsage.cs (switcher_usage.py).
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>The dict _perform_switch returns: {"from": ref|null, "to": ref, "warnings": [...]}.</summary>
internal sealed record SwitchResult(JsonObject? From, JsonObject To, List<string> Warnings);

/// <summary>_prefetch_owner's answer: who the live bytes belong to, asked before any lock was taken.</summary>
internal sealed record Prefetch(JsonObject Resolved, string Live);

/// <summary>The hidden-input prompt (getpass), replaceable in a test (Sys.World.Local&lt;SecretPrompt&gt;()).</summary>
internal sealed class SecretPrompt
{
    public Func<string, string?> Ask = SecretInput.Read;
}

internal sealed partial class ClaudeAccountSwitcher : ICliSwitcher
{
    public const string EmailPattern = @"^[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}\n?\z";
    public const string ReAddHint = "Re-add with: cswap add --slot {n}";
    public const long FollowRefreshMs = SwitcherGate.FollowRefreshMs;

    public string Home { get; }
    public Platform Platform { get; set; }
    public string BackupDir { get; }
    public string SequenceFile { get; }
    public string ConfigsDir { get; }
    public string CredentialsDir { get; }
    public string LockFile { get; }
    internal UsageStore UsageStore { get; }
    internal CredentialStore Store { get; }
    internal MappingStore Mappings { get; }
    public bool ForceUsageRefresh { get; set; }

    // Gate and usage state (switcher.py's constructor). _tls is per thread: the active credential read and
    // the slots read as unreadable.
    internal ThreadLocal<ActiveCredentials?> TlsActive { get; } = new();
    internal ThreadLocal<HashSet<string>> TlsUnreadable { get; } = new(() => []);
    internal Dictionary<string, bool> Verdicts { get; } = new();
    internal HashSet<string> Warned { get; } = [];
    internal (double Threshold, IReadOnlyList<string> Models)? PollPinned { get; set; }
    internal (string Stamp, (double Threshold, IReadOnlyList<string> Models) Value)? PollCache { get; set; }

    public ClaudeAccountSwitcher(bool debug = false)
    {
        Home = Sys.Home;
        Platform = Sys.Platform;
        BackupDir = Paths.GetBackupRoot();
        SequenceFile = Paths.Join(BackupDir, "sequence.json");
        ConfigsDir = Paths.Join(BackupDir, "configs");
        CredentialsDir = Paths.Join(BackupDir, "credentials");
        LockFile = Paths.Join(BackupDir, ".lock");
        LoggingSetup(debug);
        UsageStore = new UsageStore(Paths.Join(BackupDir, "cache"));
        Store = new CredentialStore(this);
        Mappings = new MappingStore(BackupDir);
    }

    private void LoggingSetup(bool debug) => Log.SetupLogging(BackupDir, debug);

    // ---- files, roster, locks ---------------------------------------------------------------

    internal FileLock Lock() => new(LockFile);

    internal void SetupDirectories()
    {
        foreach (var directory in new[] { BackupDir, ConfigsDir, CredentialsDir })
        {
            FsUtil.MakeDirs(directory);
            FsUtil.Chmod(directory, FsUtil.PrivateDir);
        }
    }

    internal void InitSequenceFile()
    {
        if (!Paths.Exists(SequenceFile))
            WriteJson(SequenceFile, new JsonObject
            {
                ["activeAccountNumber"] = null, ["lastUpdated"] = Models.GetTimestamp(),
                ["sequence"] = new JsonArray(), ["accounts"] = new JsonObject(),
            });
    }

    /// <summary>Atomic, validated JSON write (the rename is the commit point of every multi-step operation).</summary>
    internal void WriteJson(string path, JsonNode data)
    {
        if (Paths.Normalize(path) == SequenceFile && data is JsonObject o) o["lastUpdated"] = Models.GetTimestamp();
        var text = PyJson.Dumps(data, indent: 2);
        if (!PyJson.TryParse(text, out _)) throw new ConfigError("Generated invalid JSON");
        FsUtil.AtomicWriteText(path, text, prefix: ".write-");
    }

    internal void WriteRoster(JsonObject data)
    {
        var accounts = data.Get("accounts") as JsonObject ?? new JsonObject();
        data["sequence"] = PyJson.Numbers(accounts.Select(p => long.Parse(p.Key.Trim(), System.Globalization.CultureInfo.InvariantCulture)).Order());
        WriteJson(SequenceFile, data);
    }

    /// <summary>The roster; null when absent. A present-but-unreadable roster is an error, never an empty one.</summary>
    internal JsonObject? GetSequenceData()
    {
        var name = Paths.Name(SequenceFile);
        string text;
        try { text = FsUtil.ReadTextWithRetry(SequenceFile); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { throw new ConfigError($"Cannot read {name}: {e.Message}"); }
        JsonNode? node;
        try { node = PyJson.Parse(text); }
        catch (JsonError) { throw new ConfigError($"{name} is not valid JSON; fix or restore it (it is never treated as empty)"); }
        if (node is not JsonObject data || (data.Has("accounts") && data.Get("accounts") is not JsonObject))
            throw new ConfigError($"{name} does not hold a roster object");
        data.SetDefault("accounts", new JsonObject());
        data.SetDefault("sequence", new JsonArray());
        data.SetDefault("activeAccountNumber", null);
        return data;
    }

    internal JsonObject RequireRoster() => GetSequenceData() ?? throw new ConfigError("No accounts are managed yet");

    internal static string? FindAccountSlot(JsonObject data, string? email, string? org)
    {
        foreach (var (slot, value) in data.Get("accounts") as JsonObject ?? [])
            if (value is JsonObject record && record.Get("email").Str() == email && (record.Get("organizationUuid").Str() ?? "") == (org ?? ""))
                return slot;
        return null;
    }

    internal string GetNextAccountNumber(JsonObject? data = null)
    {
        data ??= GetSequenceData() ?? new JsonObject();
        var highest = SlotNumbers(data).DefaultIfEmpty(0).Max();
        return (highest + 1).ToString(CultureInfo.InvariantCulture);
    }

    private static IEnumerable<long> SlotNumbers(JsonObject data) =>
        (data.Get("accounts") as JsonObject ?? []).Select(p => ParseSlot(p.Key));

    private static long ParseSlot(string text) =>
        PyCompat.TryInt(text, out var n) ? n : throw new ValueError($"invalid literal for int() with base 10: {PyCompat.Repr(text)}");
    internal static string? Prompt(string text)
    {
        try { return Sys.Input(text)?.Trim(); }
        catch (KeyboardInterrupt) { return null; }
    }

    private static string Tag(JsonObject? record) => record.Get("organizationName").Str() is { Length: > 0 } name ? name : "personal";
    internal static JsonObject Ref(string? number, string email) =>
        JsonOutput.AccountRef(number is null ? null : ParseSlot(number), email);

    // ---- live login --------------------------------------------------------------------------

    internal string GetClaudeConfigPath() => Paths.GetGlobalConfigPath();

    internal JsonObject? ReadConfigJson(string? path = null, bool strict = false)
    {
        path ??= GetClaudeConfigPath();
        string text;
        try { text = FsUtil.ReadTextWithRetry(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
        {
            if (strict) throw new ConfigError($"Cannot read {Paths.Name(path)}: {e.Message}");
            return null;
        }
        if (PyJson.ParseObject(text) is { } data) return data;
        if (strict) throw new ConfigError($"{Paths.Name(path)} is not a JSON object");
        return null;
    }

    internal JsonObject? LiveAccount() =>
        ReadConfigJson().Get("oauthAccount") is JsonObject account && account.Get("emailAddress").Truthy() ? account : null;

    internal (string Email, string Org)? GetCurrentAccount() =>
        LiveAccount() is { } account
            ? (account.Get("emailAddress").Str() ?? "", account.Get("organizationUuid").Str() ?? "") : null;

    public bool HasLiveLogin() => LiveAccount() is not null;

    public string? CurrentAccountNumber()
    {
        if (GetCurrentAccount() is not { } current) return null;
        return GetSequenceData() is { } data ? FindAccountSlot(data, current.Email, current.Org) : null;
    }

    internal ActiveCredentials ReadActive() => Store.ReadActiveCredentials();
    internal string? ReadCredentials() => Store.ReadCredentials();

    // ---- per-slot material -------------------------------------------------------------------

    internal string ConfigPath(string num, string email) => Paths.Join(ConfigsDir, $".claude-config-{num}-{email}.json");

    internal string ReadAccountCredentials(string num, string email, List<string>? failed = null) =>
        Store.ReadAccountCredentials(num, email, failed);

    internal (string Value, bool Unreadable) ReadAccountCredentialsEx(string num, string email) =>
        Store.ReadAccountCredentialsEx(num, email);

    /// <summary>Write a backup and make any session profile of the slot re-bootstrap (caller holds the store lock).</summary>
    internal void WriteAccountCredentials(string num, string email, string creds)
    {
        Store.WriteAccountCredentials(num, email, creds);
        InvalidateSessionCredentials(num, email);
    }

    internal string ReadAccountConfig(string num, string email)
    {
        try { return FsUtil.ReadText(ConfigPath(num, email)); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return ""; }
    }

    internal void WriteAccountConfig(string num, string email, string text) =>
        FsUtil.AtomicWriteText(ConfigPath(num, email), text, privateDir: true);

    internal void DeleteAccountConfig(string num, string email)
    {
        try { FsUtil.Unlink(ConfigPath(num, email)); }
        catch (Exception e) when (Errors.IsOs(e)) { }
    }

    internal string ReadTargetCredentials(string num, string email)
    {
        var (value, unreadable) = ReadAccountCredentialsEx(num, email);
        if (value.Length > 0) return value;
        if (unreadable)
            throw new SwitchError($"Account-{num}'s backup is in the macOS Keychain but it is unreadable right now " +
                                  "(locked or no GUI session). Retry from a GUI terminal; do not re-add.");
        throw new SwitchError($"Account-{num} has no stored credentials. " + ReAddHint.Replace("{n}", num));
    }

    internal JsonObject ReadTargetConfig(string num, string email)
    {
        var text = ReadAccountConfig(num, email);
        if (text.Length == 0)
            throw new SwitchError($"Account-{num} has no stored config backup. " + ReAddHint.Replace("{n}", num));
        JsonNode? config;
        try { config = PyJson.Parse(text); }
        catch (JsonError e) { throw new SwitchError($"Invalid backup config: {e.Message}"); }
        if (config is not JsonObject found || found.Get("oauthAccount") is not JsonObject)
            throw new SwitchError("Invalid oauthAccount in backup");
        return found;
    }

    // ---- sessions ---------------------------------------------------------------------------

    internal string SessionDir(string num, string email) => Session.SessionDirFor(BackupDir, num, email);

    internal (List<long> Pids, int Unreadable) ScanProfile(string num, string email)
    {
        var profile = SessionDir(num, email);
        try
        {
            var (live, unreadable) = Session.ScanLiveSessions(profile);
            return ([.. live.Select(s => s.Pid), .. Session.LiveRunMarkerPids(profile)], unreadable);
        }
        catch (Exception e) when (Errors.IsOs(e)) { return ([], 1); } // not knowing is not "nobody here"
    }

    internal List<long> LiveSessionPids(string num, string email) => [.. ScanProfile(num, email).Pids.Distinct()];
    public List<long> LiveSessionPidsFor(string num, string email) => LiveSessionPids(num, email);
    internal int UnreadableRecords(string num, string email) => ScanProfile(num, email).Unreadable;

    internal void GuardNoSession(string num, string email, string action)
    {
        var (pids, unreadable) = (LiveSessionPids(num, email), UnreadableRecords(num, email));
        if (pids.Count > 0)
            throw new SessionError($"Cannot {action} Account-{num} ({email}): a session-mode Claude is running on it " +
                                   $"(PID {PidList(pids)}). Exit it first.");
        if (unreadable > 0)
            throw new SessionError($"Cannot {action} Account-{num} ({email}): {unreadable} session record(s) could not be " +
                                   "read, so a running session cannot be ruled out.");
    }

    private static string PidList(IEnumerable<long> pids) => string.Join(", ", pids.Select(p => p.ToString(CultureInfo.InvariantCulture)));

    internal void InvalidateSessionCredentials(string num, string email)
    {
        var profile = SessionDir(num, email);
        if (!Directory.Exists(profile)) return;
        bool inUse;
        try { inUse = LiveSessionPids(num, email).Count > 0 || UnreadableRecords(num, email) > 0; }
        catch (Exception e) when (!Errors.IsFlow(e)) { inUse = true; }
        if (inUse) Session.MarkSessionStale(profile); // it re-bootstraps once it exits
        else Session.InvalidateProfile(profile);
    }

    public void RefuseSessionShell()
    {
        var raw = Sys.Env("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(raw)) return;
        var sessions = Paths.NormCase(Paths.RealPath(Paths.Join(BackupDir, "sessions")));
        var here = Paths.NormCase(Paths.RealPath(raw));
        if (here == sessions || here.StartsWith(sessions + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new SwitchError("This shell runs inside a `cswap run` session (CLAUDE_CONFIG_DIR points at a session " +
                                  "profile). Unset CLAUDE_CONFIG_DIR and run the command again.");
    }

    /// <summary>The one chokepoint that deletes a slot's material; refuses under a live session.</summary>
    internal void RemoveSlotFiles(string num, JsonObject record)
    {
        var email = record.Get("email").Str() ?? "";
        GuardNoSession(num, email, "remove");
        Store.DeleteAccountCredentials(num, email);
        DeleteAccountConfig(num, email);
        var profile = SessionDir(num, email);
        if (Session.HasConversations(profile))
        {
            Session.InvalidateProfile(profile); // they are nowhere else; `purge` deletes them
            return;
        }
        Session.DeleteMacosKeychainEntry(profile);
        RemoveTree(profile, ignoreErrors: true);
        Session.ClearSessionStale(profile);
    }

    /// <summary>
    /// shutil.rmtree: a link or junction inside is removed itself, never followed (a profile links into the
    /// person's own .claude). With ignoreErrors it goes on past what it cannot remove.
    /// </summary>
    private static void RemoveTree(string path, bool ignoreErrors)
    {
        Sys.CheckPath(path);
        void Try(Action action)
        {
            try { action(); }
            catch (Exception e) when (ignoreErrors && Errors.IsOs(e)) { }
        }
        var root = new DirectoryInfo(path);
        if (root.LinkTarget is not null)
        {
            if (!ignoreErrors) throw new IOException("Cannot call rmtree on a symbolic link");
            return;
        }
        FileSystemInfo[] entries = [];
        Try(() => entries = root.GetFileSystemInfos());
        foreach (var entry in entries)
        {
            var linked = entry.LinkTarget is not null;
            if (entry is DirectoryInfo directory && !linked) RemoveTree(directory.FullName, ignoreErrors);
            else if (entry is DirectoryInfo link) Try(() => link.Delete()); // the junction or link itself
            else Try(() => FsUtil.Unlink(entry.FullName));
        }
        Try(() => Directory.Delete(path, false));
    }

    // ---- identifiers, aliases, accessors -----------------------------------------------------

    internal static string? AliasSlot(JsonObject data, string alias)
    {
        var wanted = alias.Trim().ToLowerInvariant();
        foreach (var (slot, record) in data.Get("accounts") as JsonObject ?? [])
            if ((record.Get("alias").Str() ?? "").ToLowerInvariant() == wanted) return slot;
        return null;
    }

    internal string ResolveAccountIdentifier(string identifier, JsonObject? data = null)
    {
        data ??= RequireRoster();
        var accounts = data.Get("accounts") as JsonObject ?? new JsonObject();
        var ident = identifier.Trim();
        if (PyCompat.IsDigit(ident))
        {
            var slot = long.TryParse(ident, out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : ident;
            if (!accounts.ContainsKey(slot)) throw new AccountNotFoundError($"Account-{slot} does not exist");
            return slot;
        }
        if (AliasSlot(data, ident) is { } aliased) return aliased;
        var matches = accounts.Where(p => p.Value.Get("email").Str() == ident).Select(p => p.Key).ToList();
        if (matches.Count > 1)
        {
            var listing = string.Join(", ", matches.Select(s => $"{s} [{Tag(accounts.Get(s) as JsonObject)}]"));
            throw new ConfigError($"Email '{ident}' is ambiguous — matches accounts: {listing}. " +
                                  "Use account number instead (e.g., cswap switch 1).");
        }
        if (matches.Count == 0) throw new AccountNotFoundError($"No account found with identifier: {identifier}");
        return matches[0];
    }

    public (string Slot, string Email, string Org) ResolveAccount(string identifier)
    {
        var data = RequireRoster();
        var slot = ResolveAccountIdentifier(identifier, data);
        var record = data.Get("accounts").Get(slot);
        return (slot, record.Get("email").Str() ?? "", record.Get("organizationUuid").Str() ?? "");
    }

    internal string? ResolveInteractive(string identifier, JsonObject data, string verb, bool interactive = true)
    {
        var ident = identifier.Trim();
        if (!PyCompat.IsDigit(ident) && AliasSlot(data, ident) is null && !ValidateEmail(ident))
            throw new ValidationError($"Invalid account identifier: {identifier}");
        try { return ResolveAccountIdentifier(ident, data); }
        catch (ConfigError)
        {
            var accounts = data.Get("accounts") as JsonObject ?? [];
            var matches = accounts.Where(p => p.Value.Get("email").Str() == ident).Select(p => p.Key).ToList();
            if (!interactive || matches.Count < 2) throw;
            foreach (var slot in matches) Sys.Print($"  {slot}: {ident} [{Tag(accounts.Get(slot) as JsonObject)}]");
            var answer = Prompt($"Enter account number to {verb}: ");
            if (answer is not null && matches.Contains(answer)) return answer;
            Sys.Print("Cancelled");
            return null;
        }
    }

    internal static bool ValidateEmail(string? email) => Regex.IsMatch(email ?? "", EmailPattern);

    internal JsonObject Record(string num) =>
        GetSequenceData().Get("accounts").Get(num) as JsonObject ?? throw new AccountNotFoundError($"Account-{num} does not exist");

    public string AccountEmail(string num)
    {
        try { return Record(num).Get("email").Str() ?? ""; }
        catch (AccountNotFoundError) { return ""; }
    }

    /// <summary>"api_key" or "oauth" (_account_kind, account_kind_for).</summary>
    public string AccountKind(string num) => RecordOrEmpty(num).Get("kind").Str() == "api_key" ? "api_key" : "oauth";

    /// <summary>{"email", "organizationUuid", ...} of a slot.</summary>
    public JsonObject AccountIdentity(string num)
    {
        var record = Record(num);
        return new JsonObject
        {
            ["email"] = record.Get("email")?.DeepClone(), ["organizationUuid"] = record.Get("organizationUuid").Str() ?? "",
            ["uuid"] = record.Get("uuid").Str() ?? "",
        };
    }

    internal bool IsSwitchable(string num, JsonObject record)
    {
        var email = record.Get("email").Str() ?? "";
        var (value, unreadable) = ReadAccountCredentialsEx(num, email);
        return (value.Length > 0 || unreadable) && ReadAccountConfig(num, email).Length > 0;
    }

    public List<string> SwitchableAccountNumbers()
    {
        var data = GetSequenceData() ?? new JsonObject();
        var accounts = data.Get("accounts") as JsonObject ?? [];
        return [.. Sequence(data).Where(n => accounts.Get(n) is JsonObject record && !record.Get("disabled").Truthy() && IsSwitchable(n, record))];
    }

    /// <summary>[str(n) for n in data["sequence"]]</summary>
    private static List<string> Sequence(JsonObject data) =>
        [.. (data.Get("sequence") as JsonArray ?? []).Select(PyStr)];

    public bool IsAccountDisabled(string num) => Record(num).Get("disabled").Truthy();

    public List<string> DisabledAccountNumbers() =>
        [.. (GetSequenceData().Get("accounts") as JsonObject ?? []).Where(p => p.Value.Get("disabled").Truthy()).Select(p => p.Key)];

    public JsonObject ListUnclaimedCredentials() => Store.ListUnclaimedCredentials();

    internal void CheckAliasFree(JsonObject data, string alias, string? exclude, Func<string, Exception>? error = null)
    {
        var owner = AliasSlot(data, alias);
        if (owner is not null && owner != exclude)
        {
            var message = $"Alias '{alias}' is already used by account {owner}";
            throw error?.Invoke(message) ?? new ConfigError(message);
        }
    }

    public (string Number, string Alias) SetAlias(string identifier, string alias)
    {
        RefuseSessionShell();
        alias = Normalized(alias);
        using var held = Lock().Enter();
        var data = RequireRoster();
        var slot = ResolveAccountIdentifier(identifier, data);
        CheckAliasFree(data, alias, slot);
        data.Get("accounts").Get(slot)!.AsObject()["alias"] = alias;
        WriteRoster(data);
        return (slot, alias);
    }

    private static string Normalized(string alias)
    {
        try { return Models.NormalizeAlias(alias); }
        catch (ValueError e) { throw new ValidationError(e.Message); }
    }

    public string UnsetAlias(string identifier)
    {
        RefuseSessionShell();
        using var held = Lock().Enter();
        var data = RequireRoster();
        var slot = ResolveAccountIdentifier(identifier, data);
        var record = data.Get("accounts").Get(slot)!.AsObject();
        var had = record.Get("alias") is not null;
        record.Remove("alias");
        if (had) WriteRoster(data);
        return slot;
    }

    public List<(string Number, string Alias, string Email)> ListAliases()
    {
        var accounts = GetSequenceData().Get("accounts") as JsonObject ?? [];
        return [.. accounts.OrderBy(p => ParseSlot(p.Key)).Where(p => p.Value.Get("alias").Truthy())
            .Select(p => (p.Key, p.Value.Get("alias").Str() ?? "", p.Value.Get("email").Str() ?? ""))];
    }

    // ---- directory mappings -------------------------------------------------------------------

    public (string? Slot, string? Email) SlotForDirectory(string directory)
    {
        if (Mappings.Resolve(directory) is not { } hit) return (null, null);
        var email = hit.Entry.Get("email").Str();
        var slot = FindAccountSlot(GetSequenceData() ?? new JsonObject(), email, hit.Entry.Get("organizationUuid").Str() ?? "");
        return (slot, email);
    }

    public void MapDirectory(string path, string identifier)
    {
        var (slot, email, org) = ResolveAccount(identifier);
        if (!Paths.Exists(Paths.FromCwd(Paths.ExpandUser(path))))
            Printer.Warning($"Warning: {path} does not exist (mapping it anyway).");
        var previous = Mappings.Get(path);
        Mappings.Set(path, email, org);
        var was = previous is not null ? $" (was {previous.Get("email").Str()})" : "";
        Sys.Print($"{Printer.Accent("Mapped")} {path} → Account-{slot} ({email}){was}");
    }

    public bool UnmapDirectory(string path)
    {
        var removed = Mappings.Remove(path);
        Sys.Print(removed ? $"Unmapped {path}" : $"No mapping for {path}");
        return removed;
    }

    public void ListMappings()
    {
        var entries = Mappings.Load();
        var data = GetSequenceData() ?? new JsonObject();
        if (entries.Count == 0)
        {
            Sys.Print(Printer.Dimmed("No directory mappings"));
            return;
        }
        Sys.Print(Printer.Bolded("Directory mappings:"));
        foreach (var (path, entry) in entries.OrderBy(p => p.Key, CodePointOrder.Instance))
        {
            var email = entry.Get("email").Str();
            var slot = FindAccountSlot(data, email, entry.Get("organizationUuid").Str() ?? "");
            var target = !string.IsNullOrEmpty(slot)
                ? $"{slot}: {email} [{Tag(data.Get("accounts").Get(slot) as JsonObject)}]" : "(account removed)";
            Sys.Print($"  {path} → {target}");
        }
    }

    // ---- add / add-token / remove / enable ----------------------------------------------------

    /// <summary>The credential of the login `add` registers (spec 3.1.a).</summary>
    internal string CaptureLiveCredential()
    {
        if (Sys.HasEnv("CLAUDE_SECURESTORAGE_CONFIG_DIR"))
        {
            var where = Sys.Env("CLAUDE_SECURESTORAGE_CONFIG_DIR");
            if (!string.IsNullOrEmpty(where))
                return Session.ReadConfigDirCredentials(where, strictKeychain: true,
                    keychainService: Credentials.KeychainServiceForConfigDir(where)) ?? "";
            return Session.ReadConfigDirCredentials(Paths.GetDefaultClaudeConfigHome(), strictKeychain: true,
                keychainService: Credentials.ClaudeCodeKeychainService) ?? "";
        }
        var raw = Sys.Env("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(raw) || Paths.RealPath(raw) == Paths.RealPath(Paths.GetDefaultClaudeConfigHome()))
        {
            var active = Store.ReadActiveCredentials();
            if (active.Degraded)
                throw new CredentialReadError("The macOS Keychain is unreadable right now, so the login cannot be read " +
                                              "reliably (a file fallback may hold a spent generation). Retry from a GUI terminal.");
            return active.Value ?? throw new CredentialReadError("Failed to read credentials for current account");
        }
        return Session.ReadConfigDirCredentials(raw, strictKeychain: true)
            ?? ReadConfigJson(Paths.GetGlobalConfigPath()).Get("primaryApiKey").Str()
            ?? throw new CredentialReadError("Failed to read credentials for current account");
    }

    /// <summary>Ask the profile endpoint whose token this is (no lock held). Disagreement refuses; doubt only notices.</summary>
    internal void VerifyOwnership(string creds, string email, string uuid, string org)
    {
        var token = Oauth.ExtractAccessToken(creds);
        var resolved = string.IsNullOrEmpty(token) || SwitcherGate.IsExpired(creds) ? null : Oauth.FetchOauthProfile(token);
        if (resolved is null)
        {
            Printer.Warning($"Notice: could not verify that the stored credential belongs to {email}. Registering anyway.");
            return;
        }
        string? problem = null;
        var (rUuid, rEmail, rOrg) = (resolved.Get("uuid").Str(), resolved.Get("email").Str(), resolved.Get("organizationUuid").Str());
        if (uuid.Length > 0)
        {
            if (rUuid != uuid) problem = "a different account";
        }
        else if (!string.IsNullOrEmpty(rEmail) && rEmail.ToLowerInvariant() != email.ToLowerInvariant()) problem = rEmail;
        if (problem is null && rOrg is not null && rOrg != org) problem = "a different organization";
        if (problem is not null)
            throw new ConfigError($"The stored credential does not belong to {email} (it resolves to {problem}). " +
                                  $"Log in as {email} in Claude Code, then run cswap add again.");
    }

    /// <summary>Register the CURRENT default login.</summary>
    public void AddAccount(long? slot = null, bool assumeYes = false, string? alias = null)
    {
        RefuseSessionShell();
        SetupDirectories();
        InitSequenceFile();
        if (alias is not null) alias = Normalized(alias);
        var account = LiveAccount() ?? throw new ConfigError("No active Claude account found. Please log in first.");
        var email = account.Get("emailAddress").Str() ?? "";
        var uuid = account.Get("accountUuid").Str() ?? "";
        var org = account.Get("organizationUuid").Str() ?? "";
        var orgName = account.Get("organizationName").Str() ?? "";
        if (slot < 1) throw new ConfigError("Slot number must be >= 1");
        var creds = CaptureLiveCredential();
        if (Credentials.LooksLikeApiKey(creds))
            throw new ValidationError("The live login is a raw API key; register it with: cswap add-token <key>");
        if (string.IsNullOrWhiteSpace(creds)) throw new CredentialReadError("No credentials found for current account");
        VerifyOwnership(creds, email, uuid, org);
        string configText;
        try { configText = FsUtil.ReadText(GetClaudeConfigPath()); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ConfigError("Claude config file not found");
        }
        catch (UnauthorizedAccessException) { throw new ConfigError("Permission denied reading Claude config"); }

        using var held = Lock().Enter();
        var data = RequireRoster();
        if (GetCurrentAccount() is not { } current || current.Email != email || current.Org != org)
            throw new ConfigError($"The active account changed while {email} was being verified; nothing was saved. Retry.");
        try
        {
            if (SwitcherGate.Fp(CaptureLiveCredential()) != SwitcherGate.Fp(creds))
                throw new ConfigError($"The credential for {email} rotated while it was being verified; nothing was saved. Retry.");
        }
        catch (Exception e) when (e is CredentialReadError || Errors.IsOs(e)) { } // an unreadable re-read proceeds
        var record = new JsonObject
        {
            ["email"] = email, ["uuid"] = uuid, ["organizationUuid"] = org, ["organizationName"] = orgName,
            ["added"] = Models.GetTimestamp(),
        };
        InstallAccount(data, record, creds, configText, slot, alias, assumeYes, setActive: true,
            refreshNote: "Updated credentials for");
    }

    public void AddAccountFromToken(string token, string? email = null, long? slot = null, bool assumeYes = false)
    {
        RefuseSessionShell();
        SetupDirectories();
        InitSequenceFile();
        if (token == "-") token = Sys.In.ReadLine() ?? "";
        else if (token.Length == 0) token = Sys.World.Local<SecretPrompt>().Ask("Token: ") ?? throw new KeyboardInterrupt();
        token = token.Trim();
        if (token.Length == 0) throw new ValidationError("Token cannot be empty");
        var isKey = Credentials.LooksLikeApiKey(token);
        if (email is not null && !ValidateEmail(email)) throw new ValidationError($"Invalid email format: {email}");
        if (slot < 1) throw new ConfigError("Slot number must be >= 1");

        using var held = Lock().Enter();
        var data = RequireRoster();
        var number = slot is { } chosen ? chosen.ToString(CultureInfo.InvariantCulture) : GetNextAccountNumber(data);
        if (string.IsNullOrEmpty(email)) email = isKey ? $"api-key-{number}@token.local" : $"setup-token-{number}@token.local";
        var existing = FindAccountSlot(data, email, "");
        if (existing is not null && (data.Get("accounts").Get(existing).Get("kind").Str() == "api_key") != isKey)
        {
            var other = !isKey ? "an API-key" : "an OAuth";
            var kind = isKey ? "API-key" : "OAuth";
            throw new ValidationError($"'{email}' already exists as {other} account (slot {existing}); cannot add it " +
                                      $"as an {kind} account. Pass a distinct --email.");
        }
        var creds = isKey ? token : PyJson.Dumps(new JsonObject
        {
            ["claudeAiOauth"] = new JsonObject { ["accessToken"] = token, ["scopes"] = PyJson.Strings(["user:inference"]) },
        });
        var configText = PyJson.Dumps(new JsonObject
        {
            ["oauthAccount"] = new JsonObject
            {
                ["emailAddress"] = email, ["accountUuid"] = "", ["organizationUuid"] = null, ["organizationName"] = null,
            },
        });
        var record = new JsonObject
        {
            ["email"] = email, ["uuid"] = "", ["organizationUuid"] = "", ["organizationName"] = "", ["added"] = Models.GetTimestamp(),
        };
        if (isKey) record["kind"] = "api_key";
        var word = isKey ? "API key" : "token";
        InstallAccount(data, record, creds, configText, slot, alias: null, assumeYes, setActive: false,
            refreshNote: $"Updated {word} for", addedNote: $" (from {word})");
    }

    /// <summary>Place an account in the roster (caller holds the store lock): refresh in place, migrate or overwrite.</summary>
    private void InstallAccount(JsonObject data, JsonObject record, string creds, string configText, long? slot, string? alias,
        bool assumeYes, bool setActive, string refreshNote, string addedNote = "")
    {
        var accounts = data.Get("accounts")!.AsObject();
        var email = record.Get("email").Str() ?? "";
        var org = record.Get("organizationUuid").Str() ?? "";
        var same = FindAccountSlot(data, email, org);
        var asked = slot?.ToString(CultureInfo.InvariantCulture);
        if (same is not null && (asked is null || asked == same))
        {
            if (alias is not null) CheckAliasFree(data, alias, same, m => new ValidationError(m));
            var existing = accounts[same]!.AsObject();
            WriteAccountCredentials(same, email, creds);
            WriteAccountConfig(same, email, configText);
            ClearStrike(same, email, org);
            foreach (var key in new[] { "uuid", "organizationName" })
                if (record.Get(key).Truthy() && !existing.Get(key).Truthy()) existing[key] = record.Get(key)!.DeepClone();
            if (!string.IsNullOrEmpty(alias)) existing["alias"] = alias;
            if (setActive) data["activeAccountNumber"] = ParseSlot(same);
            WriteRoster(data);
            Sys.Print($"{Printer.Accent(refreshNote)} Account {same} ({email} [{Tag(existing)}]).");
            return;
        }
        var target = asked ?? GetNextAccountNumber(data);
        var displaced = target != same ? accounts.Get(target) as JsonObject : null;
        var carried = same is not null ? accounts.Get(same).Get("alias").Str() : null;
        if (alias is not null) CheckAliasFree(data, alias, same, m => new ValidationError(m));
        if (same is not null) GuardNoSession(same, email, "migrate");
        if (displaced is not null)
        {
            var theirs = displaced.Get("email").Str() ?? "";
            GuardNoSession(target, theirs, "overwrite");
            Printer.Warning($"Slot {target} already occupied");
            Sys.Print($"  {target}: {theirs} [{Tag(displaced)}]");
            if (!assumeYes && !IsYes(Prompt($"Overwrite slot {target}? [y/N] ")))
            {
                Sys.Print("Cancelled");
                return;
            }
            RemoveSlotFiles(target, displaced);
            accounts.Remove(target);
            WriteRoster(data);
            Mappings.PruneAccount(theirs, displaced.Get("organizationUuid").Str() ?? "");
        }
        if (same is not null)
        {
            MoveProfile(SessionDir(same, email), SessionDir(target, email)); // its conversations go along, as in `move`
            Session.InvalidateProfile(SessionDir(target, email));
            RemoveSlotFiles(same, accounts[same]!.AsObject());
            accounts.Remove(same);
            WriteRoster(data);
        }
        WriteAccountCredentials(target, email, creds);
        WriteAccountConfig(target, email, configText);
        ClearStrike(target, email, org);
        var finalAlias = !string.IsNullOrEmpty(alias) ? alias : carried;
        if (!string.IsNullOrEmpty(finalAlias)) record["alias"] = finalAlias;
        accounts[target] = record;
        if (setActive) data["activeAccountNumber"] = ParseSlot(target);
        WriteRoster(data);
        if (same is not null) Sys.Print($"Moved from slot {same} → {target}");
        Sys.Print($"{Printer.Accent("Added")} Account {target}: {email} [{Tag(record)}]{addedNote}");
    }

    private static bool IsYes(string? answer) => (answer ?? "").ToLowerInvariant() is "y" or "yes";

    internal void ClearStrike(string num, string email, string org)
    {
        try { UsageStore.ClearDeadToken([num], new Dictionary<string, Identity> { [num] = new(email, org) }); }
        catch (Exception e) when (!Errors.IsFlow(e)) { } // heals on the next fingerprint mismatch
    }

    public void RemoveAccount(string identifier, bool assumeYes = false)
    {
        RefuseSessionShell();
        var data = RequireRoster();
        if (ResolveInteractive(identifier, data, "remove") is not { } num) return;
        var record = data.Get("accounts").Get(num);
        var email = record.Get("email").Str() ?? "";
        var org = record.Get("organizationUuid").Str() ?? "";
        GuardNoSession(num, email, "remove");
        if (PyStr(data.Get("activeAccountNumber")) == num)
            Printer.Warning($"Warning: Account-{num} is the recorded active account; its live login stays logged in.");
        if (!assumeYes && (Prompt($"Are you sure you want to permanently remove Account-{num} ({email})? [y/N] ") ?? "")
                .ToLowerInvariant() != "y")
        {
            Sys.Print("Cancelled");
            return;
        }
        using (Lock().Enter())
        {
            data = RequireRoster();
            var accounts = data.Get("accounts")!.AsObject();
            if (accounts.Get(num) is not JsonObject found) throw new AccountNotFoundError($"Account-{num} does not exist");
            RemoveSlotFiles(num, found);
            accounts.Remove(num);
            WriteRoster(data);
        }
        Sys.Print($"{Printer.Accent("Removed")} Account-{num} ({email})");
        var pruned = Mappings.PruneAccount(email, org);
        if (pruned > 0) Sys.Print($"Removed {pruned} directory mapping(s) for this account");
    }

    public void SetAccountDisabled(string identifier, bool disabled)
    {
        JsonObject data;
        string num, label, word = disabled ? "disabled" : "enabled";
        using (Lock().Enter())
        {
            data = RequireRoster();
            num = ResolveAccountIdentifier(identifier, data);
            var record = data.Get("accounts").Get(num)!.AsObject();
            label = $"Account-{num} ({record.Get("email").Str()})";
            if (record.Get("disabled").Truthy() == disabled)
            {
                Sys.Print($"{label} is already {word}.");
                return;
            }
            if (disabled) record["disabled"] = true;
            else record.Remove("disabled");
            WriteRoster(data);
        }
        Sys.Print($"{Printer.Accent(char.ToUpperInvariant(word[0]) + word[1..])} {label}.");
        if (!disabled)
        {
            Sys.Print("It is back in the rotation.");
            return;
        }
        if (PyStr(data.Get("activeAccountNumber")) == num) Sys.Print(Printer.Dimmed("It stays live until you switch away."));
        if (data.Get("accounts")!.AsObject().All(p => p.Value.Get("disabled").Truthy()))
            Printer.Warning("Warning: no account remains in rotation. Re-enable one with: cswap enable <num|email>");
    }

    // ---- switching: shared pieces ---------------------------------------------------------------

    private static string Compose(string targetCreds, string? liveCreds) =>
        Credentials.MergeSharedCredentialFields(targetCreds, Credentials.SharedCredentialFields(liveCreds));

    /// <summary>(text, "ok" | "absent" | "torn") of the live global config.</summary>
    private static (string? Text, string State) SnapshotConfig(string path)
    {
        string text;
        try { text = FsUtil.ReadTextWithRetry(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return (null, "absent"); }
        catch (DecodeError) { return (null, "torn"); }
        catch (Exception e) when (Errors.IsOs(e)) { throw new ConfigError($"Cannot read {Paths.Name(path)}: {e.Message}"); }
        return (text, PyJson.ParseObject(text) is not null ? "ok" : "torn");
    }

    private static string SalvageCopy(string path)
    {
        var stem = $"{Paths.Name(path)}.unreadable-{(long)Sys.Time()}";
        SwitchError Failed(Exception e) =>
            new($"{path} could not be parsed and the salvage copy failed ({e.Message}); aborting rather than destroying it");
        for (var n = 0; ; n++)
        {
            var copy = Paths.Join(Paths.Parent(path), n == 0 ? stem : $"{stem}.{n}");
            Sys.CheckPath(copy);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FsUtil.Private;
            FileStream file;
            try { file = new FileStream(copy, options); }
            catch (IOException) when (Paths.Exists(copy)) { continue; }
            catch (Exception e) when (Errors.IsOs(e)) { throw Failed(e); }
            try
            {
                using (file) file.Write(FsUtil.ReadBytes(path));
            }
            catch (Exception e) when (Errors.IsOs(e))
            {
                File.Delete(copy);
                throw Failed(e);
            }
            return copy;
        }
    }

    /// <summary>
    /// Pre-approve every move between the roster's logins in Claude Code's approvedAccountMoves.
    ///
    /// Claude Code 2.1.34x ties a running session to the login it started on. When the signed-in login changes and
    /// that pair ("login:uuid:org>login:uuid:org") is not approved, every API call of the session, its background
    /// agents included, fails with "This session belongs to another account" until the user answers a prompt in
    /// that window. Approving all pairs keeps running sessions working through a switch. Only adds keys.
    /// </summary>
    private static void ApproveAccountMoves(JsonObject config, JsonObject? accounts)
    {
        var logins = (accounts ?? []).Select(p => p.Value).OfType<JsonObject>()
            .Where(a => a.Get("uuid").Truthy() && a.Get("organizationUuid").Truthy())
            .Select(a => $"login:{PyStr(a.Get("uuid"))}:{PyStr(a.Get("organizationUuid"))}")
            .Distinct().Order(CodePointOrder.Instance).ToList();
        if (logins.Count < 2) return;
        if (config.Get("approvedAccountMoves") is not JsonObject moves) config["approvedAccountMoves"] = moves = new JsonObject();
        foreach (var a in logins)
            foreach (var b in logins)
                if (a != b) moves.SetDefault($"{a}>{b}", JsonValue.Create(true));
    }

    private static void WriteLiveConfig(string path, string? text, string state, JsonObject targetConfig, Action<string> say,
        JsonObject? accounts)
    {
        JsonObject config;
        if (state == "ok")
        {
            config = PyJson.ParseObject(text)!;
            config["oauthAccount"] = targetConfig.Get("oauthAccount")?.DeepClone();
        }
        else
        {
            if (state == "torn")
            {
                var copy = SalvageCopy(path);
                say($"Warning: {Paths.Name(path)} could not be parsed — a copy was kept at {Paths.Name(copy)}");
            }
            config = targetConfig.DeepClone().AsObject();
        }
        ApproveAccountMoves(config, accounts);
        FsUtil.AtomicWriteText(path, PyJson.Dumps(config, indent: 2));
    }

    private void RestoreLive(string? creds, string path, string? text, string state)
    {
        if (!string.IsNullOrEmpty(creds)) Store.WriteCredentials(creds);
        else Store.ClearOauthCredential();
        if (state == "ok") FsUtil.AtomicWriteText(path, text!);
        else if (state == "absent") FsUtil.Unlink(path);
    }

    private JsonObject? AlreadyActive(string num, JsonObject record, string strategy, bool jsonOutput)
    {
        var email = record.Get("email").Str() ?? "";
        var message = $"Already on Account-{num} ({email})";
        if (jsonOutput)
        {
            var reference = Ref(num, email);
            return JsonOutput.SwitchPayload(reference, reference, strategy, "already-active", message);
        }
        Sys.Print($"{Printer.Accent("Already on")} Account-{num} ({email})");
        Sys.Print(Printer.Dimmed("To rewrite the live login from the stored backup (e.g. after cswap import), run: " +
                                 $"cswap switch {num} --force"));
        return null;
    }

    /// <summary>(resolved identity, live bytes) of a live credential that differs from its slot's backup, else null.</summary>
    private Prefetch? PrefetchOwner(JsonObject data)
    {
        if (GetCurrentAccount() is not { } current || FindAccountSlot(data, current.Email, current.Org) is not { } slot) return null;
        var email = data.Get("accounts").Get(slot).Get("email").Str() ?? "";
        var live = ReadCredentials() ?? "";
        var backup = ReadAccountCredentials(slot, email);
        if (live.Length == 0 || live == backup || SwitcherGate.Fp(live) == SwitcherGate.Fp(backup)
            || string.IsNullOrEmpty(Oauth.ExtractAccessToken(live))) return null;
        return ProbeIdentity(live) is { Count: > 0 } resolved ? new Prefetch(resolved, live) : null;
    }

    /// <summary>For a target that already holds the live login: nothing to do, or a prefetch (maybe null) for a full switch.</summary>
    private (bool Noop, Prefetch? Prefetch) SelfSwitchCheck(JsonObject data, string num)
    {
        var email = data.Get("accounts").Get(num).Get("email").Str() ?? "";
        var live = ReadCredentials() ?? "";
        var backup = ReadAccountCredentials(num, email);
        if (live.Length == 0 || live == backup || SwitcherGate.Fp(live) == SwitcherGate.Fp(backup)) return (true, null);
        var prefetch = PrefetchOwner(data);
        return (prefetch is null, prefetch); // unresolved: never activate a possibly older backup over it
    }

    // ---- switching: entry points ----------------------------------------------------------------

    public JsonObject? SwitchTo(string identifier, bool jsonOutput = false, bool force = false, bool exclusive = false)
    {
        RefuseSessionShell();
        var data = RequireRoster();
        if (ResolveInteractive(identifier, data, "switch to", interactive: !jsonOutput) is not { } num) return null;
        var record = data.Get("accounts").Get(num)!.AsObject();
        Prefetch? prefetch = null;
        if (!force && GetCurrentAccount() is { } current && FindAccountSlot(data, current.Email, current.Org) == num)
        {
            var (noop, found) = SelfSwitchCheck(data, num);
            if (noop) return AlreadyActive(num, record, "direct", jsonOutput);
            prefetch = found;
        }
        var result = PerformSwitch(num, emitOutput: !jsonOutput, forceActivate: force, exclusive: exclusive, prefetch: prefetch);
        return Payload(result, "direct", jsonOutput, force);
    }

    private static JsonObject? Payload(SwitchResult result, string strategy, bool jsonOutput, bool forced = false,
        IEnumerable<string>? extra = null)
    {
        if (!jsonOutput) return null;
        var to = result.To;
        var label = $"Account-{PyStr(to.Get("number"))} ({to.Get("email").Str()})";
        var (reason, message) = !PyJson.Same(result.From, to) ? ("switched", $"Switched to {label}")
            : forced ? ("activated", $"Activated {label} from stored backup") : ("already-active", $"Already on {label}");
        return JsonOutput.SwitchPayload(result.From, to, strategy, reason, message, [.. extra ?? [], .. result.Warnings]);
    }

    private static JsonObject? Noop(bool jsonOutput, string strategy, JsonObject reference, string reason, string message,
        List<string> warnings, string hint = "")
    {
        if (jsonOutput) return JsonOutput.SwitchPayload(reference, reference, strategy, reason, message, warnings);
        Sys.Print(message);
        if (hint.Length > 0) Sys.Print(Printer.Dimmed(hint));
        return null;
    }

    /// <summary>Bare rotation (strategy null), "best" or "next-available".</summary>
    public JsonObject? Switch(string? strategy = null, bool jsonOutput = false, IReadOnlyList<string>? models = null,
        string? modelSource = null)
    {
        RefuseSessionShell();
        if (strategy is not (null or "best" or "next-available")) throw new ValidationError($"Unknown strategy: {strategy}");
        var data = RequireRoster();
        var label = string.IsNullOrEmpty(strategy) ? "rotation" : strategy;
        models ??= [];
        if (strategy is not null && models.Count == 0)
        {
            models = Settings.ParseModelNames(Settings.LoadSettings(BackupDir).Model);
            if (string.IsNullOrEmpty(modelSource)) modelSource = "autoswitch.model";
        }
        if (strategy is null) models = [];
        var warnings = new List<string>();
        void Note(string text, string? human = null)
        {
            if (jsonOutput) warnings.Add(text);
            else Sys.Print(string.IsNullOrEmpty(human) ? text : human);
        }

        if (models.Count > 0 && !jsonOutput)
            Sys.Print(Printer.Dimmed($"Using configured model limits: {string.Join(", ", models)} " +
                                     $"(from {(string.IsNullOrEmpty(modelSource) ? "--model" : modelSource)})"));
        var accounts = data.Get("accounts")!.AsObject();
        var sequence = Sequence(data);
        JsonObject Entry(string slot) => accounts.Get(slot) as JsonObject ?? throw new KeyNotFoundException(PyCompat.Repr(slot));
        if (GetCurrentAccount() is not { } current) return SwitchFresh(data, label, jsonOutput, Note, warnings);
        if (FindAccountSlot(data, current.Email, current.Org) is not { } live)
        {
            if (jsonOutput)
            {
                var unmanaged = Ref(null, current.Email);
                return JsonOutput.SwitchPayload(unmanaged, unmanaged, label, "unmanaged-account",
                    "Active account is not managed; run cswap add", warnings);
            }
            Printer.Warning($"Notice: Active account '{current.Email}' was not managed.");
            AddAccount();
            Sys.Print("Run the switch again to move to another account.");
            return null;
        }
        var liveRef = Ref(live, current.Email);
        if (sequence.Count < 2)
            return Noop(jsonOutput, label, liveRef, "only-one-account",
                "Only one account is managed. Add more accounts to switch between.", warnings);
        var entries = strategy is not null ? UsageEntriesByAccount() : [];
        var headroom = new Dictionary<string, double?>();
        foreach (var s in sequence) headroom[s] = Headroom(entries.GetValueOrDefault(s), models);
        var usable = sequence.Where(s => s != live && !Entry(s).Get("disabled").Truthy() && IsSwitchable(s, Entry(s))).ToList();

        string? target = null;
        if (strategy == "best" && usable.Count > 0)
        {
            if (models.Count > 0)
            {
                var values = entries.Values.Select(e => e.DecisionValue()).ToList();
                if (values.All(v => v is JsonObject))
                {
                    var names = values.Cast<JsonObject>()
                        .SelectMany(v => (v.Get("scoped") as JsonArray ?? []).OfType<JsonObject>())
                        .Select(w => PyCompat.CaseFold(PyStr(w.Get("name")))).ToHashSet();
                    var bad = models.Where(m => m != "all" && !names.Contains(PyCompat.CaseFold(m))).ToList();
                    if (bad.Count > 0) Note($"model(s) {string.Join(", ", bad)} match no account's usage windows (typo?)");
                }
            }
            JsonObject? Stay(string reason, string message) => Noop(jsonOutput, label, liveRef, reason, message, warnings);
            if (headroom[live] is null)
                return Stay("usage-unavailable", $"Current account usage is unavailable — staying on Account-{live}.");
            var known = usable.Where(s => headroom[s] is not null).Distinct().ToDictionary(s => s, s => headroom[s]!.Value);
            if (known.Count == 0)
                return Stay("usage-unavailable", $"No other account has usage data to compare — staying on Account-{live}.");
            string? best = null;
            foreach (var s in usable)
                if (known.TryGetValue(s, out var room) && room > (best is not null ? known[best] : headroom[live]!.Value))
                    best = s;
            if (best is null)
            {
                if (known.Count < usable.Count)
                    return Stay("usage-unavailable", "No account with known usage has more remaining quota; some usage is " +
                                                     $"unavailable — staying on Account-{live}.");
                if (headroom[live] <= 0)
                    return Stay("candidates-exhausted", $"All accounts are at their usage limits — staying on Account-{live}.");
                return Stay("already-best", $"Already on the account with the most remaining quota (Account-{live}).");
            }
            target = best;
        }
        else
        {
            var anchor = strategy == "next-available" ? live : PyStr(data.Get("activeAccountNumber"));
            var start = sequence.IndexOf(anchor);
            var count = sequence.Count - (start >= 0 ? 1 : 0);
            var exhausted = 0;
            for (var k = 0; k < count; k++)
            {
                var s = sequence[(start + 1 + k) % sequence.Count];
                if (Entry(s).Get("disabled").Truthy())
                    Note($"Skipped Account-{s} (disabled)", $"Skipping Account-{s} (disabled)");
                else if (!IsSwitchable(s, Entry(s)))
                {
                    var text = $"Account-{s} (no stored credentials/config, re-add with cswap add --slot {s})";
                    Note($"Skipped {text}", $"Skipping {text}");
                }
                else if (strategy == "next-available" && headroom[s] is { } room && room <= 0)
                {
                    exhausted++;
                    var binding = BindingWindows(entries.GetValueOrDefault(s), models);
                    Note($"Skipped Account-{s} (at {binding} limit)", $"Skipping Account-{s} (at {binding} limit)");
                }
                else
                {
                    target = s;
                    break;
                }
            }
            if (target is null)
            {
                if (exhausted > 0)
                    return Noop(jsonOutput, label, liveRef, "candidates-exhausted",
                        $"All other accounts are at their usage limits — staying on Account-{live}.", warnings);
                return Noop(jsonOutput, label, liveRef, "no-valid-target",
                    "No other accounts have valid stored credentials/config.", warnings,
                    "Re-add a slot with: cswap add --slot <number>");
            }
        }
        Prefetch? prefetch = null;
        if (target == live)
        {
            var (noop, found) = SelfSwitchCheck(data, live);
            if (noop)
                return Noop(jsonOutput, label, liveRef, "already-active", $"Already on Account-{live} ({current.Email})", warnings);
            prefetch = found;
        }
        var result = PerformSwitch(target, emitOutput: !jsonOutput, prefetch: prefetch);
        return Payload(result, label, jsonOutput, extra: warnings);
    }

    private static double? Headroom(UsageEntry? entry, IReadOnlyList<string> models) =>
        entry?.DecisionValue() is JsonObject usage ? PollPolicy.AccountHeadroom(usage, models) : null;

    private static string BindingWindows(UsageEntry? entry, IReadOnlyList<string> models)
    {
        var usage = entry?.DecisionValue() as JsonNode;
        var full = PollPolicy.RelevantWindows(usage, models).Where(w => w.Window.Get("pct").Num() >= 100).Select(w => w.Label).ToList();
        return full.Any(l => l is not ("5h" or "7d")) ? string.Join("/", full) : "5h/7d";
    }

    /// <summary>No live login (fresh machine, after import): activate the recorded slot, walking past unusable ones.</summary>
    private JsonObject? SwitchFresh(JsonObject data, string label, bool jsonOutput, Action<string, string?> note,
        List<string> warnings)
    {
        var accounts = data.Get("accounts")!.AsObject();
        var sequence = Sequence(data);
        var start = Math.Max(sequence.IndexOf(PyStr(data.Get("activeAccountNumber"))), 0);
        var disabledOnly = false;
        foreach (var s in sequence.Skip(start).Concat(sequence.Take(start)))
        {
            var record = accounts.Get(s) as JsonObject ?? throw new KeyNotFoundException(PyCompat.Repr(s));
            if (record.Get("disabled").Truthy())
            {
                disabledOnly = true;
                note($"Skipped Account-{s} (disabled)", $"Skipping Account-{s} (disabled)");
            }
            else if (!IsSwitchable(s, record))
            {
                var text = $"Account-{s} (no stored credentials/config, re-add with cswap add --slot {s})";
                note($"Skipped {text}", $"Skipping {text}");
            }
            else
            {
                var result = PerformSwitch(s, emitOutput: !jsonOutput);
                return Payload(result, label, jsonOutput, extra: warnings);
            }
        }
        if (disabledOnly) throw new ConfigError("No accounts remain in rotation. Re-enable one with: cswap enable <num|email>");
        throw new ConfigError("No managed accounts have valid stored credentials/config. " +
                              "Re-add a slot with: cswap add --slot <number>");
    }

    // ---- the switch itself ----------------------------------------------------------------------

    /// <summary>Activate target.</summary>
    internal SwitchResult PerformSwitch(string target, bool emitOutput = true, bool forceActivate = false,
        bool exclusive = false, Prefetch? prefetch = null)
    {
        RefuseSessionShell();
        var warnings = new List<string>();
        void Say(string text)
        {
            Log.Warning(text);
            if (emitOutput) Printer.Warning(text);
            else warnings.Add(text);
        }

        var data = RequireRoster();
        var record = data.Get("accounts").Get(target) as JsonObject ?? throw new KeyNotFoundException(PyCompat.Repr(target));
        // ---- phase A: no locks, network allowed
        PrepareTargetSession(target, record, exclusive, Say);
        if (prefetch is null && !forceActivate) prefetch = PrefetchOwner(data);
        // ---- phase B: store lock, Claude Code's credential locks, config lock
        JsonObject? fromRef;
        using (Lock().Enter())
        using (ClaudeLocks.ClaudeCredentialsLock())
        using (ClaudeLocks.ClaudeConfigLock())
        {
            data = RequireRoster();
            if (data.Get("accounts").Get(target) is not JsonObject)
                throw new AccountNotFoundError($"Account-{target} does not exist");
            var current = GetCurrentAccount();
            var live = current is { } c ? FindAccountSlot(data, c.Email, c.Org) : null;
            if (forceActivate || live is null)
            {
                fromRef = current is { } now ? Ref(forceActivate ? live : null, now.Email) : null;
                ActivateDirect(data, target, Say, forceActivate, emitOutput);
            }
            else
            {
                fromRef = Ref(live, current!.Value.Email);
                SwitchNormal(data, target, live, prefetch, Say);
            }
        }
        var toRef = Ref(target, record.Get("email").Str() ?? "");
        var changed = !PyJson.Same(fromRef, toRef);
        if (changed)
            Log.Info($"Switched from account {(fromRef?.Get("number") is { } n ? PyStr(n) : "none")} to {target}");
        PullPlanToFloor(target, record);
        if (emitOutput)
        {
            if (changed) Sys.Print($"{Printer.Accent("Switched to")} Account-{target} ({record.Get("email").Str()})");
            try { ListAccounts(); }
            catch (Exception e) when (!Errors.IsFlow(e)) // never fails the switch
            {
                Sys.Print(Printer.Dimmed("(usage display unavailable — run `cswap list` to retry)"));
            }
            var keychain = Platform == Platform.MacOS && Store.LastActiveCredentialsBackend == "keychain";
            Sys.Print("\n" + (keychain
                ? "Restart Claude Code to apply immediately — otherwise the session can take up to ~30 seconds to pick up the new account."
                : "New account is active on your next message — no restart needed.") + "\n");
        }
        return new SwitchResult(fromRef, toRef, warnings);
    }

    private void PullPlanToFloor(string target, JsonObject record)
    {
        try
        {
            var ident = new Dictionary<string, Identity>
            {
                [target] = new(record.Get("email").Str() ?? "", record.Get("organizationUuid").Str() ?? ""),
            };
            var entry = UsageStore.Entries(ident)[target];
            var floor = UsageStore.Clock() + PollPolicy.MinInterval;
            if (entry.FetchedAt is not null && (entry.NextPollAt is null || entry.NextPollAt > floor))
                UsageStore.SetPollPlan(new Dictionary<string, (double, double)> { [target] = (floor, PollPolicy.MinInterval) }, ident);
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { }
    }

    /// <summary>Phase A: a session profile that holds the target's newer login must not be lost or stranded.</summary>
    private void PrepareTargetSession(string target, JsonObject record, bool exclusive, Action<string> say)
    {
        var email = record.Get("email").Str() ?? "";
        var org = record.Get("organizationUuid").Str() ?? "";
        var (pids, unreadable) = (LiveSessionPids(target, email), UnreadableRecords(target, email));
        var live = pids.Count > 0 || unreadable > 0;
        var adopted = AdoptSessionCredential(target, email, org, live: FollowsLogins());
        var label = $"Account-{target} ({email})";
        if (live)
        {
            if (adopted is null)
                throw new SwitchError($"{label}: its session profile's credential has rotated past the stored backup and " +
                                      "cannot be adopted while the session runs; the backup is a consumed generation. " +
                                      "Exit that session and retry.");
            var where = pids.Count > 0 ? $"PID {PidList(pids)}" : "unreadable session records";
            if (exclusive)
                throw new SwitchError($"{label} is in use by a session profile ({where}); not switching the default " +
                                      "login onto a second copy of its credential.");
            say($"Warning: {label} is also running in a session profile ({where}); two live copies of one login " +
                "can strand one of them.");
        }
        else if (adopted is null)
            throw new SwitchError($"{label}: its session profile may hold a newer login but its identity file is unreadable " +
                                  "or a claude just started. Retry in a moment.");
    }

    /// <summary>Write the target's stored login over whatever is live (no backup of it, only a safety stash).</summary>
    private void ActivateDirect(JsonObject data, string target, Action<string> say, bool force, bool emitOutput)
    {
        var email = data.Get("accounts").Get(target).Get("email").Str() ?? "";
        var targetCreds = ReadTargetCredentials(target, email);
        var targetConfig = ReadTargetConfig(target, email);
        var liveCreds = ReadActive().Value ?? throw new CredentialReadError("Cannot snapshot live credentials before activation");
        var path = GetClaudeConfigPath();
        var (text, state) = SnapshotConfig(path);
        if (liveCreds.Length > 0 && liveCreds != targetCreds)
        {
            try
            {
                Stash(liveCreds, "displaced-live-login", null,
                    new JsonObject { ["liveOauthAccount"] = LiveAccount().Get("emailAddress")?.DeepClone() });
            }
            catch (Exception e) when (!Errors.IsFlow(e))
            {
                if (!force)
                    throw new SwitchError("Could not preserve the live credential before activation " +
                                          $"({Errors.PyName(e)}); nothing was changed.");
                say("Warning: could not stash the live credential before the forced activation.");
            }
        }
        var previousActive = data.Get("activeAccountNumber")?.DeepClone();
        var written = false;
        using var shield = Sys.Shield(); // all of it or nothing
        try
        {
            Store.WriteCredentials(Compose(targetCreds, liveCreds));
            written = true;
            WriteLiveConfig(path, text, state, targetConfig, say, data.Get("accounts") as JsonObject);
            data["activeAccountNumber"] = ParseSlot(target);
            WriteRoster(data);
        }
        catch
        {
            if (written)
            {
                try { RestoreLive(liveCreds.Length > 0 ? liveCreds : null, path, text, state); }
                catch (Exception undo) when (!Errors.IsFlow(undo))
                {
                    Log.Error($"rollback after failed activation also failed: {Errors.PyName(undo)}");
                }
            }
            data["activeAccountNumber"] = previousActive;
            throw;
        }
        if (emitOutput) Sys.Print($"{Printer.Accent("Activated")} Account-{target} ({email})");
    }

    // ---- classification of the departing live login ---------------------------------------------

    private string ClassifyLive(string slot, JsonObject accounts, string live, string backup, JsonObject? resolved)
    {
        var record = accounts.Get(slot);
        if (live == backup) return "own-bytes";
        if (backup.Length > 0 && SwitcherGate.Fp(live) == SwitcherGate.Fp(backup)) return "own-family";
        if (SwitcherGate.IsWiped(live)) return "wiped";
        if (Credentials.LooksLikeApiKey(live) && record.Get("kind").Str() != "api_key") return "alien";
        if (resolved is null) return Recall(slot, record.Get("email").Str() ?? "", live) == false ? "known-foreign" : "unresolved";
        var (rUuid, rEmail, rOrg) = (resolved.Get("uuid").Str(), resolved.Get("email").Str(), resolved.Get("organizationUuid").Str());
        static string Org(JsonNode? r) => r.Get("organizationUuid").Str() ?? "";
        var owner = accounts.FirstOrDefault(p => p.Value.Get("uuid").Truthy() && p.Value.Get("uuid").Str() == rUuid
            && SwitcherGate.OrgCompatible(Org(p.Value), rOrg)).Key;
        if (owner is null && !string.IsNullOrEmpty(rEmail))
            owner = accounts.FirstOrDefault(p => p.Value.Get("email").Str() == rEmail && Org(p.Value) == (rOrg ?? "")
                && !(p.Value.Get("uuid").Truthy() && !string.IsNullOrEmpty(rUuid) && p.Value.Get("uuid").Str() != rUuid)).Key;
        if (owner == slot) return "own-rotated";
        if (owner is not null)
        {
            var theirs = accounts.Get(owner);
            if (theirs.Get("uuid").Truthy() && theirs.Get("uuid").Str() == rUuid)
            {
                var other = ReadAccountCredentials(owner, theirs.Get("email").Str() ?? "");
                return other.Length > 0 && SwitcherGate.Fp(other) == SwitcherGate.Fp(live) ? "foreign-synced" : "foreign";
            }
            return "alien";
        }
        return !string.IsNullOrEmpty(rEmail) && rOrg is not null ? "alien" : "unresolved";
    }

    private void BackUpOutgoing(string kind, string slot, JsonObject record, string live, string configText, JsonObject? resolved,
        Action<string> say)
    {
        var email = record.Get("email").Str() ?? "";
        var label = $"Account-{slot}";
        switch (kind)
        {
            case "own-family" or "own-rotated" or "unresolved":
                WriteAccountCredentials(slot, email, live);
                WriteAccountConfig(slot, email, configText);
                if (kind == "own-rotated") Remember(slot, email, live, true);
                break;
            case "own-bytes" or "wiped":
                WriteAccountConfig(slot, email, configText);
                if (kind == "wiped")
                    say("Warning: The live credential's tokens were wiped (Claude Code reacted to a rejected refresh); " +
                        $"{label}'s stored backup was kept. Log in again and run: cswap add --slot {slot}");
                break;
            case "foreign-synced":
                say($"Warning: The live login belongs to another managed account that already stores it; {label}'s backup was left alone.");
                break;
            default: // foreign, alien, known-foreign: keep a safety copy, never write it into the slot
                try
                {
                    Stash(live, kind, slot, new JsonObject
                    {
                        ["liveOauthAccount"] = LiveAccount().Get("emailAddress")?.DeepClone(),
                        ["resolvedIdentity"] = resolved is null ? null : new JsonObject
                        {
                            ["email"] = resolved.Get("email")?.DeepClone(),
                            ["organizationUuid"] = resolved.Get("organizationUuid")?.DeepClone(),
                        },
                    });
                }
                catch (Exception e) when (!Errors.IsFlow(e))
                {
                    throw new SwitchError($"Could not preserve the live credential ({kind}); nothing was changed: {Errors.PyName(e)}");
                }
                if (resolved is not null) Remember(slot, email, live, false);
                say($"Warning: The live login is not {label}'s ({kind}); it was kept in the unclaimed stash and {label}'s " +
                    "backup was left alone. To keep it, log in as that account and run: cswap add [--slot N]");
                break;
        }
    }

    private void SwitchNormal(JsonObject data, string target, string liveSlot, Prefetch? prefetch, Action<string> say)
    {
        var accounts = data.Get("accounts")!.AsObject();
        var record = accounts.Get(target);
        var liveRecord = accounts.Get(liveSlot)!.AsObject();
        var email = record.Get("email").Str() ?? "";
        var liveEmail = liveRecord.Get("email").Str() ?? "";
        var liveCreds = ReadActive().Value ?? throw new CredentialReadError("Failed to read current credentials");
        if (string.IsNullOrWhiteSpace(liveCreds))
            throw new CredentialReadError("Current account credential is empty (Keychain unreadable?); " +
                                          "refusing to overwrite its backup");
        var path = GetClaudeConfigPath();
        var (text, state) = SnapshotConfig(path);
        if (text is null && state == "absent") throw new ConfigError("Claude config file not found");
        var targetCreds = ReadTargetCredentials(target, email);
        var targetConfig = ReadTargetConfig(target, email);
        var backup = ReadAccountCredentials(liveSlot, liveEmail);
        var resolved = prefetch is not null && prefetch.Live == liveCreds ? prefetch.Resolved : null;
        var kind = ClassifyLive(liveSlot, accounts, liveCreds, backup, resolved);
        BackUpOutgoing(kind, liveSlot, liveRecord, liveCreds, text ?? "", resolved, say);

        var previousActive = data.Get("activeAccountNumber")?.DeepClone();
        var done = false;
        using var shield = Sys.Shield(); // all of it or nothing
        try
        {
            Store.WriteCredentials(Compose(targetCreds, liveCreds));
            done = true;
            WriteLiveConfig(path, text, state, targetConfig, say, accounts);
            data["activeAccountNumber"] = ParseSlot(target);
            if (kind == "own-rotated" && resolved is not null && !liveRecord.Get("uuid").Truthy() && resolved.Get("uuid").Truthy())
                liveRecord["uuid"] = resolved.Get("uuid")!.DeepClone();
            WriteRoster(data);
        }
        catch (Exception failure)
        {
            if (!done) throw;
            try
            {
                data["activeAccountNumber"] = previousActive;
                RestoreLive(liveCreds, path, text, state);
            }
            catch (Exception undo) when (!Errors.IsFlow(undo))
            {
                throw new SwitchError($"Switch failed and rollback also failed: {failure.Message}. Manual recovery may be needed.");
            }
            if (Errors.IsFlow(failure)) throw;
            throw new SwitchError($"Switch failed and was rolled back: {failure.Message}");
        }
    }

    // ---- swap / move ----------------------------------------------------------------------------

    private void PutMaterial(string slot, string email, string creds, string config)
    {
        if (creds.Length > 0) Store.WriteAccountCredentials(slot, email, creds);
        else Store.DeleteAccountCredentialsStrict(slot, email);
        if (config.Length > 0) WriteAccountConfig(slot, email, config);
        else DeleteAccountConfig(slot, email);
    }

    private (string Creds, string Config) ReadMaterial(string slot, string email)
    {
        var (value, unreadable) = ReadAccountCredentialsEx(slot, email);
        if (unreadable)
            throw new ConfigError($"Account-{slot}'s stored credential could not be read (keychain unavailable?); " +
                                  "nothing was changed. Retry once it is readable again.");
        return (value, ReadAccountConfig(slot, email));
    }

    private static void MoveProfile(string from, string to)
    {
        try
        {
            if (Paths.Exists(from) && !Paths.Exists(to)) FsUtil.Replace(from, to);
        }
        catch (Exception e) when (Errors.IsOs(e)) { Log.Warning($"session profile move failed (only history is lost): {Errors.PyName(e)}"); }
    }

    private void ExchangeProfiles(string a, string ea, string b, string eb)
    {
        var (pa, pb) = (SessionDir(a, ea), SessionDir(b, eb));
        var parked = pa + ".swap-tmp";
        try
        {
            if (Paths.Exists(pa)) FsUtil.Replace(pa, parked);
            MoveProfile(pb, SessionDir(a, eb));
            if (Paths.Exists(parked)) MoveProfile(parked, SessionDir(b, ea));
        }
        catch (Exception e) when (Errors.IsOs(e)) { Log.Warning($"session profile exchange failed: {Errors.PyName(e)}"); }
    }

    private void SwapLocked(JsonObject data, string a, string b)
    {
        var accounts = data.Get("accounts")!.AsObject();
        var (ra, rb) = (accounts.Get(a)!.AsObject(), accounts.Get(b)!.AsObject());
        var (ea, eb) = (ra.Get("email").Str() ?? "", rb.Get("email").Str() ?? "");
        GuardNoSession(a, ea, "swap");
        GuardNoSession(b, eb, "swap");
        var (materialA, materialB) = (ReadMaterial(a, ea), ReadMaterial(b, eb));
        var previousActive = data.Get("activeAccountNumber")?.DeepClone();
        try
        {
            PutMaterial(a, eb, materialB.Creds, materialB.Config); // slot a now holds account B
            PutMaterial(b, ea, materialA.Creds, materialA.Config);
            ExchangeProfiles(a, ea, b, eb);
            var (first, second) = (ra.DeepClone(), rb.DeepClone());
            accounts[a] = second;
            accounts[b] = first;
            if (PyStr(previousActive) == a) data["activeAccountNumber"] = ParseSlot(b);
            else if (PyStr(previousActive) == b) data["activeAccountNumber"] = ParseSlot(a);
            WriteRoster(data); // commit
        }
        catch
        {
            data["activeAccountNumber"] = previousActive?.DeepClone();
            try
            {
                PutMaterial(a, ea, materialA.Creds, materialA.Config);
                PutMaterial(b, eb, materialB.Creds, materialB.Config);
                if (ea != eb)
                    foreach (var (slot, email) in new[] { (a, eb), (b, ea) })
                    {
                        Store.DeleteAccountCredentials(slot, email);
                        DeleteAccountConfig(slot, email);
                    }
            }
            catch (Exception undo) when (!Errors.IsFlow(undo)) { Log.Error($"swap rollback incomplete: {Errors.PyName(undo)}"); }
            throw;
        }
        foreach (var (slot, email, other) in new[] { (a, ea, eb), (b, eb, ea) }) // after the commit: best effort
        {
            try
            {
                if (email != other)
                {
                    Store.DeleteAccountCredentials(slot, email);
                    DeleteAccountConfig(slot, email);
                }
                Store.DeletePreviousBackup(slot, other);
            }
            catch (Exception e) when (!Errors.IsFlow(e)) { Log.Warning($"swap cleanup skipped: {Errors.PyName(e)}"); }
        }
    }

    public (long First, long Second) SwapAccounts(string first, string second)
    {
        RefuseSessionShell();
        string a, b;
        using (Lock().Enter())
        {
            var data = RequireRoster();
            a = ResolveAccountIdentifier(first, data);
            b = ResolveAccountIdentifier(second, data);
            if (a == b) throw new ValidationError("Cannot swap an account with itself");
            SwapLocked(data, a, b);
        }
        var (x, y) = (ParseSlot(a), ParseSlot(b));
        Sys.Print($"{Printer.Accent("Swapped")} Account {first} and Account {second}:");
        foreach (var n in new[] { Math.Min(x, y), Math.Max(x, y) })
            Sys.Print($"  {n}: {AccountEmail(n.ToString(CultureInfo.InvariantCulture))}");
        return (x, y);
    }

    public (long Source, long Slot, bool Swapped) MoveAccount(string account, string target)
    {
        RefuseSessionShell();
        var text = target.Trim();
        var number = PyCompat.IsDigit(text) ? ParseSlot(text) : 0;
        if (number < 1)
            throw new ValidationError($"Target slot must be a positive slot number, got: '{target}' " +
                                      "(use `swap` to trade two accounts by identifier)");
        var slot = number.ToString(CultureInfo.InvariantCulture);
        string source;
        bool swapped;
        using (Lock().Enter())
        {
            var data = RequireRoster();
            source = ResolveAccountIdentifier(account, data);
            var limit = Math.Max(99, SlotNumbers(data).DefaultIfEmpty(0).Max());
            if (number > limit)
                throw new ValidationError($"Target slot {slot} is out of range (1-{limit}): pick a smaller number");
            if (source == slot)
            {
                Sys.Print($"Already in slot {slot}: {data.Get("accounts").Get(slot).Get("email").Str()}");
                return (ParseSlot(source), number, false);
            }
            swapped = data.Get("accounts").Get(slot) is not null;
            if (swapped) SwapLocked(data, source, slot);
            else Relocate(data, source, slot);
        }
        var email = AccountEmail(slot);
        if (swapped)
        {
            Sys.Print($"{Printer.Accent("Swapped")} Account {source} and Account {slot}:");
            var from = ParseSlot(source);
            foreach (var n in new[] { Math.Min(from, number), Math.Max(from, number) })
                Sys.Print($"  {n}: {AccountEmail(n.ToString(CultureInfo.InvariantCulture))}");
        }
        else Sys.Print($"{Printer.Accent("Moved")} {email} to slot {slot}");
        return (ParseSlot(source), number, swapped);
    }

    private void Relocate(JsonObject data, string source, string slot)
    {
        var accounts = data.Get("accounts")!.AsObject();
        var record = accounts.Get(source)!.AsObject();
        var email = record.Get("email").Str() ?? "";
        GuardNoSession(source, email, "move");
        var (creds, config) = ReadMaterial(source, email);
        var previousActive = data.Get("activeAccountNumber")?.DeepClone();
        var movedProfile = false;
        try
        {
            PutMaterial(slot, email, creds, config);
            var (from, to) = (SessionDir(source, email), SessionDir(slot, email));
            if (Paths.Exists(from) && !Paths.Exists(to))
            {
                MoveProfile(from, to);
                movedProfile = Paths.Exists(to);
            }
            accounts.Remove(source);
            accounts[slot] = record;
            if (PyStr(previousActive) == source) data["activeAccountNumber"] = ParseSlot(slot);
            WriteRoster(data); // commit
        }
        catch
        {
            accounts.Remove(slot);
            if (!accounts.ContainsKey(source)) accounts[source] = record;
            data["activeAccountNumber"] = previousActive?.DeepClone();
            Store.DeleteAccountCredentials(slot, email);
            DeleteAccountConfig(slot, email);
            if (movedProfile) MoveProfile(SessionDir(slot, email), SessionDir(source, email));
            throw;
        }
        try
        {
            Store.DeleteAccountCredentials(source, email);
            DeleteAccountConfig(source, email);
            Store.DeletePreviousBackup(slot, email);
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { Log.Warning($"move cleanup skipped: {Errors.PyName(e)}"); }
    }

    // ---- purge, unclaimed, first run ------------------------------------------------------------

    public void Purge()
    {
        RefuseSessionShell();
        var sessions = Paths.Join(BackupDir, "sessions");
        var profiles = Directory.Exists(sessions)
            ? Directory.GetDirectories(sessions).Select(Paths.Normalize).OrderBy(Paths.NormCase, CodePointOrder.Instance).ToList()
            : [];
        var live = new List<long>();
        var unreadable = 0;
        foreach (var profile in profiles)
        {
            var found = new List<long>();
            var bad = 1;
            try
            {
                var (running, broken) = Session.ScanLiveSessions(profile);
                found.AddRange(running.Select(s => s.Pid));
                bad = broken;
            }
            catch (Exception e) when (Errors.IsOs(e)) { }
            live.AddRange(found);
            live.AddRange(Session.LiveRunMarkerPids(profile));
            unreadable += bad;
        }
        if (live.Count > 0)
            throw new SessionError($"Live session-mode Claude instance(s) found: PID {PidList(live)}. " +
                                   "Exit them first, then retry cswap purge.");
        if (unreadable > 0)
            throw new SessionError($"{unreadable} session record(s) could not be read, so a live instance cannot be ruled " +
                                   "out. Exit every session-mode Claude, then retry cswap purge.");
        // A window of another CLI opened as one account runs in a home of its own here, with the only copy of a login it may just have renewed.
        var open = new[] { Codex.StoreDir(), Grok.StoreDir(), Antigravity.StoreDir() }
            .SelectMany(store => ProviderFiles.Entries(Paths.Join(store, "homes")).Where(home => ProviderFiles.PidFileAlive(Paths.Join(home, ".pid"))).Select(home => $"{Paths.Name(store)} {Paths.Name(home)}"))
            .ToList();
        if (open.Count > 0)
            throw new SessionError($"Open as one account: {string.Join(", ", open)}. Close those windows first, then retry cswap purge.");
        var accounts = GetSequenceData().Get("accounts") as JsonObject ?? [];
        Sys.Print($"This removes {BackupDir}:");
        Sys.Print($"  {accounts.Count} stored account(s), their credentials, config copies, {profiles.Count} session profile(s), " +
                  "mappings, settings and the usage cache.");
        Sys.Print(Printer.Dimmed("Note: This does NOT affect your current Claude Code login."));
        if ((Prompt("Are you sure you want to purge all data? [y/N] ") ?? "").ToLowerInvariant() != "y")
        {
            Sys.Print("Cancelled");
            return;
        }
        foreach (var (num, record) in accounts) Store.DeleteAccountCredentials(num, record.Get("email").Str() ?? "");
        foreach (var profile in profiles) Session.DeleteMacosKeychainEntry(profile); // the service name derives from the path
        if (Sys.IsMac) PurgeProviderLogins();
        if (Paths.Exists(BackupDir)) RemoveTree(BackupDir, ignoreErrors: false);
        Sys.Print("Removed:");
        Sys.Print($"  {BackupDir}");
        Sys.Print("Purge complete.");
    }

    /// <summary>The other CLIs' logins lie in the Keychain too, and only a file in the store says under which names.</summary>
    private void PurgeProviderLogins()
    {
        foreach (var file in Directory.EnumerateFiles(BackupDir, "*.enc", SearchOption.AllDirectories).ToList())
            try { ProviderCredentials.Delete(file); }
            catch (Exception e) when (!Errors.IsFlow(e)) { Printer.Warning($"{Paths.Name(file)}: {e.Message}"); }
    }

    /// <summary>List the stash, or delete one entry. False when the id is unknown.</summary>
    public bool Unclaimed(string? purgeId = null)
    {
        var listing = ListUnclaimedCredentials();
        if (purgeId is not null)
        {
            if (!listing.ContainsKey(purgeId))
            {
                Sys.PrintErr($"Error: no unclaimed entry {purgeId}");
                return false;
            }
            Store.RemoveUnclaimedCredential(purgeId);
            Sys.Print($"Purged {purgeId}");
            return true;
        }
        if (listing.Count == 0) Sys.Print(Printer.Dimmed("No unclaimed credential entries"));
        foreach (var (entryId, meta) in listing.OrderBy(p => p.Key, CodePointOrder.Instance))
        {
            var slot = meta.Get("configSlot");
            var reason = meta.Get("reason");
            Sys.Print($"{entryId}  slot {(slot.Truthy() ? PyStr(slot) : "?")}  " +
                      $"{(reason.Truthy() ? PyStr(reason) : "orphaned (no manifest row)")}");
        }
        return true;
    }

    internal void FirstRunPrompt()
    {
        if (GetCurrentAccount() is not { } current) return;
        var answer = Prompt($"No managed accounts found. Add current account ({current.Email}) to managed list? [Y/n] ");
        if (answer is not null && answer.ToLowerInvariant() is not ("n" or "no")) AddAccount();
    }
}

/// <summary>getpass.getpass: a line typed without being shown, read from the console or terminal itself.</summary>
internal static class SecretInput
{
    public static string? Read(string prompt)
    {
        if (!Sys.StdinTty)
        {
            Sys.Err.Write(prompt);
            Sys.Err.Flush();
            return Sys.In.ReadLine() ?? ""; // nothing typed: "Token cannot be empty"
        }
        if (OperatingSystem.IsWindows()) return ReadConsole(prompt);
        var buffer = new byte[8192];
        if (readpassphrase(prompt, buffer, (nuint)buffer.Length, 0) == IntPtr.Zero) return null;
        return Encoding.UTF8.GetString(buffer, 0, Math.Max(Array.IndexOf(buffer, (byte)0), 0));
    }

    private static string ReadConsole(string prompt)
    {
        Sys.Out.Flush();
        foreach (var c in prompt) _putwch(c);
        var typed = new StringBuilder();
        while (true)
        {
            var c = (char)_getwch();
            if (c is '\r' or '\n') break;
            if (c == '\u0003') throw new KeyboardInterrupt();
            if (c == '\b') typed.Length = Math.Max(typed.Length - 1, 0);
            else typed.Append(c);
        }
        _putwch('\r');
        _putwch('\n');
        return typed.ToString();
    }

    [System.Runtime.InteropServices.DllImport("ucrtbase")] private static extern ushort _getwch();
    [System.Runtime.InteropServices.DllImport("ucrtbase")] private static extern ushort _putwch(ushort c);
    [System.Runtime.InteropServices.DllImport("libc", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern IntPtr readpassphrase(string prompt, byte[] buffer, nuint size, int flags);
}
