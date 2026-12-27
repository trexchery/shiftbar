// switcher.py: the account switcher. One partial class over three files, one per Python module:
// Switcher.cs (switcher.py), SwitcherGate.cs (switcher_gate.py), SwitcherUsage.cs (switcher_usage.py).
// The roster reads and the folder mappings are ported; every NotImplementedException is still to do.
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>The dict _perform_switch returns: {"from": ref|null, "to": ref, "warnings": [...]}.</summary>
internal sealed record SwitchResult(JsonObject? From, JsonObject To, List<string> Warnings);

internal sealed partial class ClaudeAccountSwitcher : ICliSwitcher
{
    public const string EmailPattern = @"^[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}\n?\z";
    public const string ReAddHint = "Re-add with: cswap --add-account --slot {n}";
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

    internal string GetNextAccountNumber(JsonObject? data = null) => throw new NotImplementedException();
    internal static string? Prompt(string text)
    {
        try { return Sys.Input(text)?.Trim(); }
        catch (KeyboardInterrupt) { return null; }
    }

    private static string Tag(JsonObject? record) => record.Get("organizationName").Str() is { Length: > 0 } name ? name : "personal";
    internal static JsonObject Ref(string? number, string email) => throw new NotImplementedException();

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

    internal ActiveCredentials ReadActive() => throw new NotImplementedException();
    internal string? ReadCredentials() => throw new NotImplementedException();

    // ---- per-slot material -------------------------------------------------------------------

    internal string ConfigPath(string num, string email) => throw new NotImplementedException();
    internal string ReadAccountCredentials(string num, string email, List<string>? failed = null) => throw new NotImplementedException();
    internal (string Value, bool Unreadable) ReadAccountCredentialsEx(string num, string email) => throw new NotImplementedException();
    /// <summary>Write a backup and make any session profile of the slot re-bootstrap (caller holds the store lock).</summary>
    internal void WriteAccountCredentials(string num, string email, string creds) => throw new NotImplementedException();
    internal string ReadAccountConfig(string num, string email) => throw new NotImplementedException();
    internal void WriteAccountConfig(string num, string email, string text) => throw new NotImplementedException();
    internal void DeleteAccountConfig(string num, string email) => throw new NotImplementedException();
    internal string ReadTargetCredentials(string num, string email) => throw new NotImplementedException();
    internal JsonObject ReadTargetConfig(string num, string email) => throw new NotImplementedException();

    // ---- sessions ---------------------------------------------------------------------------

    internal string SessionDir(string num, string email) => throw new NotImplementedException();
    internal (List<long> Pids, int Unreadable) ScanProfile(string num, string email) => throw new NotImplementedException();
    internal List<long> LiveSessionPids(string num, string email) => throw new NotImplementedException();
    public List<long> LiveSessionPidsFor(string num, string email) => throw new NotImplementedException();
    internal int UnreadableRecords(string num, string email) => throw new NotImplementedException();
    internal void GuardNoSession(string num, string email, string action) => throw new NotImplementedException();
    internal void InvalidateSessionCredentials(string num, string email) => throw new NotImplementedException();
    public void RefuseSessionShell() => throw new NotImplementedException();
    internal void RemoveSlotFiles(string num, JsonObject record) => throw new NotImplementedException();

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
                                  "Use account number instead (e.g., cswap --switch-to 1).");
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

    internal string? ResolveInteractive(string identifier, JsonObject data, string verb, bool interactive = true) =>
        throw new NotImplementedException();
    internal static bool ValidateEmail(string? email) => Regex.IsMatch(email ?? "", EmailPattern);
    internal JsonObject Record(string num) => throw new NotImplementedException();
    public string AccountEmail(string num) => throw new NotImplementedException();
    /// <summary>"api_key" or "oauth" (_account_kind, account_kind_for).</summary>
    public string AccountKind(string num) => throw new NotImplementedException();
    /// <summary>{"email", "organizationUuid", ...} of a slot.</summary>
    public JsonObject AccountIdentity(string num) => throw new NotImplementedException();
    internal bool IsSwitchable(string num, JsonObject record) => throw new NotImplementedException();
    public List<string> SwitchableAccountNumbers() => throw new NotImplementedException();
    public bool IsAccountDisabled(string num) => throw new NotImplementedException();
    public List<string> DisabledAccountNumbers() => throw new NotImplementedException();
    public JsonObject ListUnclaimedCredentials() => throw new NotImplementedException();
    internal void CheckAliasFree(JsonObject data, string alias, string? exclude, Func<string, Exception>? error = null) =>
        throw new NotImplementedException();
    public (string Number, string Alias) SetAlias(string identifier, string alias) => throw new NotImplementedException();
    public string UnsetAlias(string identifier) => throw new NotImplementedException();
    public List<(string Number, string Alias, string Email)> ListAliases() => throw new NotImplementedException();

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

    internal string CaptureLiveCredential() => throw new NotImplementedException();
    internal void VerifyOwnership(string creds, string email, string uuid, string org) => throw new NotImplementedException();
    public void AddAccount(long? slot = null, bool assumeYes = false, string? alias = null) => throw new NotImplementedException();
    public void AddAccountFromToken(string token, string? email = null, long? slot = null, bool assumeYes = false) =>
        throw new NotImplementedException();
    internal void ClearStrike(string num, string email, string org) => throw new NotImplementedException();
    public void RemoveAccount(string identifier, bool assumeYes = false) => throw new NotImplementedException();
    public void SetAccountDisabled(string identifier, bool disabled) => throw new NotImplementedException();

    // ---- switching, moving, purging -----------------------------------------------------------

    public JsonObject? SwitchTo(string identifier, bool jsonOutput = false, bool force = false, bool exclusive = false) =>
        throw new NotImplementedException();
    public JsonObject? Switch(string? strategy = null, bool jsonOutput = false, IReadOnlyList<string>? models = null,
        string? modelSource = null) => throw new NotImplementedException();
    internal SwitchResult PerformSwitch(string target, bool emitOutput = true, bool forceActivate = false,
        bool exclusive = false, object? prefetch = null) => throw new NotImplementedException();
    public (long First, long Second) SwapAccounts(string first, string second) => throw new NotImplementedException();
    public (long Source, long Slot, bool Swapped) MoveAccount(string account, string target) => throw new NotImplementedException();
    public void Purge() => throw new NotImplementedException();
    /// <summary>List the stash, or delete one entry. False when the id is unknown.</summary>
    public bool Unclaimed(string? purgeId = null) => throw new NotImplementedException();
    internal void FirstRunPrompt() => throw new NotImplementedException();
}
