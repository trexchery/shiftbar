// switcher_usage.py: collecting usage, list and status.
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>_build_accounts_info: one tuple per slot, in rotation order.</summary>
internal sealed record AccountInfo(string Number, string Email, string OrgName, string OrgUuid, bool IsActive, string Creds, string Alias);

internal sealed partial class ClaudeAccountSwitcher
{
    private static readonly Dictionary<string, string> SentinelNotes = new()
    {
        [JsonOutput.UsageTokenExpired] = "token expired — refresh deferred this pass; retries automatically",
        [JsonOutput.UsageForeignCredential] = "live credential belongs to another account — a switch repairs it",
        [JsonOutput.UsageApiKey] = "API key (no quota)",
        [JsonOutput.UsageKeychainUnavailable] = "keychain unavailable — locked or in use; try again",
        [JsonOutput.UsageReloginRequired] = "re-login needed — refresh token dead; log in with Claude Code, then run: cswap add",
        [JsonOutput.UsageNoCredentials] = "no credentials",
    };

    private static readonly Dictionary<string, string> ErrorNotes = new()
    {
        ["store-unmirrored"] = "CLAUDE_SECURESTORAGE_CONFIG_DIR is set; the login cannot be refreshed here",
        ["invalid_client"] = "the OAuth client was refused",
        ["consume-busy"] = "another refresh is in flight",
        ["stash-unreadable"] = "the unclaimed-credential stash is unreadable",
    };

    private static string AgeText(double seconds)
    {
        if (seconds < 90) return "just now";
        if (seconds < 5400) return $"{(long)(seconds / 60)}m ago";
        if (seconds < 172800) return $"{(long)(seconds / 3600)}h ago";
        return $"{(long)(seconds / 86400)}d ago";
    }

    private static FetchRecord RecordOf(UsageOutcome outcome) =>
        new(outcome.Usage, outcome.Error, outcome.RetryAfterS, StruckFp: outcome.StruckFp);

    private static string NumberText(JsonNode? number) => number.Str() ?? PyJson.Dumps(number);

    // ---- poll inputs ----------------------------------------------------------------------------

    public void SetPollPolicyInputs(double threshold, IReadOnlyList<string>? models) => PollPinned = (threshold, [.. models ?? []]);
    public void ClearPollPolicyInputs() => PollPinned = null;

    internal (double Threshold, IReadOnlyList<string> Models) PollInputs()
    {
        if (PollPinned is { } pinned) return pinned;
        var path = Settings.SettingsPath(BackupDir);
        var file = new FileInfo(path);
        var stamp = file.Exists ? file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) : "none";
        if (PollCache is not { } cache || cache.Stamp != stamp)
        {
            var loaded = Settings.LoadSettings(BackupDir);
            cache = (stamp, (loaded.Threshold, Settings.ParseModelNames(loaded.Model)));
            PollCache = cache;
        }
        return cache.Value;
    }

    // ---- infos ----------------------------------------------------------------------------------

    private static List<string> RotationOrder(JsonObject data)
    {
        if (data.Get("sequence") is JsonArray { Count: > 0 } sequence) return [.. sequence.Select(NumberText)];
        return [.. (data.Get("accounts") as JsonObject ?? [])
            .Select(p => long.Parse(p.Key.Trim(), CultureInfo.InvariantCulture)).Order()
            .Select(n => n.ToString(CultureInfo.InvariantCulture))];
    }

    private static string Field(JsonObject record, string key) => record.Get(key).Str() ?? "";

    internal List<AccountInfo> BuildAccountsInfo(JsonObject? data = null)
    {
        data ??= GetSequenceData() ?? new JsonObject();
        var accounts = data.Get("accounts") as JsonObject ?? new JsonObject();
        var liveSlot = GetCurrentAccount() is { } current ? FindAccountSlot(data, current.Email, current.Org) : null;
        var unreadable = new HashSet<string>();
        var infos = new List<AccountInfo>();
        foreach (var slot in RotationOrder(data))
        {
            if (accounts.Get(slot) is not JsonObject record) continue;
            var email = record.Get("email").Str() ?? throw new ConfigError($"Account-{slot} has no email");
            string creds;
            if (slot == liveSlot)
            {
                var active = ReadActive();
                TlsActive.Value = active;
                creds = active.Value ?? "";
                if (active.KeychainUnavailable || active.Value is null) unreadable.Add(slot);
            }
            else
            {
                var failed = new List<string>();
                creds = ReadAccountCredentials(slot, email, failed) ?? "";
                if (failed.Count > 0) unreadable.Add(slot);
            }
            infos.Add(new AccountInfo(slot, email, Field(record, "organizationName"), Field(record, "organizationUuid"),
                slot == liveSlot, creds, Field(record, "alias")));
        }
        TlsUnreadable.Value = unreadable;
        return infos;
    }

    // ---- collection -----------------------------------------------------------------------------

    /// <summary>fetch: the slots that may be read over the network now; null: every one that is due.</summary>
    public Dictionary<string, UsageEntry> UsageEntriesByAccount(IReadOnlySet<string>? fetch = null, bool scheduled = false) =>
        CollectUsageEntries(BuildAccountsInfo(), fetch, scheduled);

    public Dictionary<string, object?> UsageByAccount() =>
        UsageEntriesByAccount().ToDictionary(p => p.Key, p => p.Value.DecisionValue());

    private Dictionary<string, UsageEntry> CollectUsageEntries(List<AccountInfo> infos, IReadOnlySet<string>? fetch = null,
        bool scheduled = false)
    {
        var store = UsageStore;
        var models = PollInputs().Models;
        var ident = new Dictionary<string, Identity>();
        foreach (var info in infos) ident[info.Number] = new Identity(info.Email, info.OrgUuid);
        var unreadable = TlsUnreadable.Value!;
        var entries = store.Entries(ident, models);
        var now = store.Clock();
        var sentinels = new Dictionary<string, string>();
        var candidates = new List<string>();
        var storedFps = new Dictionary<string, List<string>>();
        foreach (var info in infos)
        {
            var (slot, email, creds) = (info.Number, info.Email, info.Creds);
            var entry = entries[slot];
            var sources = new List<string> { creds };
            if (info.IsActive) sources.Add(ReadAccountCredentials(slot, email) ?? "");
            storedFps[slot] = [.. sources.Where(c => c.Length > 0).Select(c => SwitcherGate.Fp(c)!)];
            if (AccountKind(slot) == "api_key" || Credentials.LooksLikeApiKey(creds))
                sentinels[slot] = JsonOutput.UsageApiKey;
            else if (Oauth.ExtractAccessToken(creds) is null)
                sentinels[slot] = unreadable.Contains(slot) ? JsonOutput.UsageKeychainUnavailable : JsonOutput.UsageNoCredentials;
            else if (entry.AuthDeadStrikes >= UsageStore.AuthDeadStrikes)
            {
                if (entry.TokenDead(storedFps[slot])) sentinels[slot] = JsonOutput.UsageReloginRequired;
                else // the struck lineage is gone from every store: heal
                {
                    store.ClearDeadToken([slot], ident);
                    entries[slot] = store.Entries(new Dictionary<string, Identity> { [slot] = ident[slot] }, models)[slot];
                    candidates.Add(slot);
                }
            }
            else candidates.Add(slot);
        }

        Dictionary<string, string> won;
        if (fetch is null)
            won = store.Reserve(candidates, ident, respectPlans: !ForceUsageRefresh, repairOverslept: scheduled,
                ttlWins: ForceUsageRefresh);
        else
            won = store.Reserve(candidates.Where(fetch.Contains), ident, respectPlans: false, repairOverslept: scheduled);
        var bySlot = new Dictionary<string, AccountInfo>();
        foreach (var info in infos) bySlot[info.Number] = info;
        foreach (var slot in candidates)
        {
            var info = bySlot[slot];
            if (info.IsActive && !won.ContainsKey(slot) && SwitcherGate.IsExpired(info.Creds) && !entries[slot].Held(now))
                sentinels[slot] = JsonOutput.UsageTokenExpired;
        }

        if (won.Count > 0)
        {
            var outcomes = FetchBatch([.. won.Keys], bySlot, entries);
            var threshold = PollInputs().Threshold;
            var plans = new Dictionary<string, (double NextPollAt, double Interval)>();
            foreach (var (slot, record) in outcomes)
            {
                if (record.Usage is not null && record.Error is null && record.Sentinel is null)
                {
                    var e = entries[slot];
                    plans[slot] = PollPolicy.PlanAfterFetch(e.PollIntervalS, e.LastGood, record.Usage, bySlot[slot].IsActive,
                        threshold, models, e.Recent429(now), store.Clock());
                }
                else if (record.Sentinel is not null) sentinels[slot] = record.Sentinel;
            }
            store.Record(outcomes, ident, claims: won, plans: plans);
            var fresh = store.Entries(ident, models);
            foreach (var slot in outcomes.Keys)
                if (!sentinels.ContainsKey(slot) && fresh[slot].AuthDeadStrikes >= UsageStore.AuthDeadStrikes
                    && fresh[slot].TokenDead(storedFps[slot]))
                    sentinels[slot] = JsonOutput.UsageReloginRequired;
            entries = fresh;
        }
        return entries.ToDictionary(p => p.Key, p => UsageStore.WithSentinel(p.Value, sentinels.GetValueOrDefault(p.Key)));
    }

    private Dictionary<string, FetchRecord> FetchBatch(List<string> won, Dictionary<string, AccountInfo> bySlot,
        Dictionary<string, UsageEntry> entries)
    {
        var offsets = new List<double>();
        var total = 0.0;
        foreach (var _ in won)
        {
            offsets.Add(total);
            total = Math.Min(total + PollPolicy.UsageGap(), PollPolicy.UsageSpreadMaxS);
        }
        var parentActive = TlsActive.Value;
        var parentUnreadable = TlsUnreadable.Value!;
        var records = new FetchRecord[won.Count];
        var failures = new ExceptionDispatchInfo?[won.Count];

        void Work(int index)
        {
            try
            {
                TlsActive.Value = parentActive;
                TlsUnreadable.Value = parentUnreadable;
                if (offsets[index] > 0) Sys.Sleep(offsets[index]);
                try { records[index] = FetchAccount(bySlot[won[index]], entries[won[index]]); }
                catch (Exception e) when (!Errors.IsFlow(e)) { records[index] = new FetchRecord(Error: Errors.PyName(e)); } // never throws
            }
            catch (Exception e) { failures[index] = ExceptionDispatchInfo.Capture(e); } // Ctrl-C reaches the caller
        }

        // The threads carry the caller's World with them.
        var threads = Enumerable.Range(0, won.Count).Select(i => new Thread(() => Work(i))).ToList();
        foreach (var thread in threads) thread.Start();
        foreach (var thread in threads) thread.Join();
        var result = new Dictionary<string, FetchRecord>();
        for (var i = 0; i < won.Count; i++)
        {
            failures[i]?.Throw();
            result[won[i]] = records[i];
        }
        return result;
    }

    // ---- one account ----------------------------------------------------------------------------

    private FetchRecord FetchAccount(AccountInfo info, UsageEntry entry) => info.IsActive
        ? FetchActive(info.Number, info.Email, info.OrgUuid, info.Creds)
        : FetchIdle(info.Number, info.Email, info.OrgUuid, info.Creds, entry);

    private FetchRecord FetchActive(string slot, string email, string org, string creds)
    {
        if (Oauth.ExtractAccessToken(creds) is null) return new FetchRecord(Sentinel: JsonOutput.UsageNoCredentials);
        var degraded = TlsActive.Value?.Degraded == true;
        var used = creds;
        if (!SwitcherGate.IsExpired(creds))
        {
            var outcome = Oauth.TryFetchUsageForAccount(slot, email, creds, true);
            if (outcome.Error != "http-401") return FinishActive(outcome, slot, email, org, used, degraded);
        }
        if (degraded) return new FetchRecord(Sentinel: JsonOutput.UsageTokenExpired); // never spend a grant read from a degraded store
        var (refreshed, error, sentinel, struck) = RefreshActive(slot, email, org, creds);
        if (!string.IsNullOrEmpty(sentinel)) return new FetchRecord(Sentinel: sentinel);
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(refreshed))
            return new FetchRecord(Error: string.IsNullOrEmpty(error) ? "refresh-failed" : error, StruckFp: struck);
        return FinishActive(Oauth.TryFetchUsageForAccount(slot, email, refreshed, true), slot, email, org, refreshed, degraded);
    }

    private FetchRecord FinishActive(UsageOutcome outcome, string slot, string email, string org, string used, bool degraded)
    {
        if (outcome.Usage is not null && string.IsNullOrEmpty(outcome.Error))
        {
            if (!degraded) ResyncRotatedBackup(slot, email, org, used);
            if (Recall(slot, email, used) == false) return new FetchRecord(Sentinel: JsonOutput.UsageForeignCredential);
        }
        return RecordOf(outcome);
    }

    private FetchRecord FetchIdle(string slot, string email, string org, string creds, UsageEntry entry)
    {
        var profile = SessionDir(slot, email);
        if (Directory.Exists(profile))
        {
            var live = LiveSessionPids(slot, email).Count > 0 || UnreadableRecords(slot, email) > 0;
            if (!live)
            {
                var adopted = AdoptSessionCredential(slot, email, org);
                if (adopted == true) creds = ReadAccountCredentials(slot, email) is { Length: > 0 } stored ? stored : creds;
                live = adopted is null;
            }
            if (live && FetchReadonly(slot, email, org, profile, entry) is { } record) return record;
        }
        return RecordOf(Oauth.TryFetchUsageForAccount(slot, email, creds, false, refreshVia: ConsumeBackupGrant));
    }

    /// <summary>A live window owns the profile's credential: only read, never refresh. Null = ignore the profile.</summary>
    private FetchRecord? FetchReadonly(string slot, string email, string org, string profile, UsageEntry entry)
    {
        var mine = Session.ReadSessionCredentials(profile);
        if (string.IsNullOrEmpty(mine) || Session.SessionIdentityDrifted(profile, email, org)) return null;
        if (SwitcherGate.IsExpired(mine)) return new FetchRecord(Sentinel: JsonOutput.UsageTokenExpired);
        var fingerprint = Oauth.AccessTokenFingerprint(mine);
        if (!string.IsNullOrEmpty(entry.RejectedFingerprint) && entry.RejectedFingerprint == fingerprint)
            return new FetchRecord(Sentinel: JsonOutput.UsageTokenExpired);
        var outcome = Oauth.TryFetchUsageForAccount(slot, email, mine, true);
        return outcome.Error == "http-401"
            ? new FetchRecord(Sentinel: JsonOutput.UsageTokenExpired, RejectedFp: fingerprint)
            : RecordOf(outcome);
    }

    /// <summary>The quarantine verdict the collectors use; unreadable stores cannot condemn.</summary>
    internal bool SlotTokenDead(string num)
    {
        var data = GetSequenceData() ?? new JsonObject();
        if (data.Get("accounts").Get(num) is not JsonObject record) return false;
        var email = record.Get("email").Str() ?? "";
        var ident = new Dictionary<string, Identity> { [num] = new(email, Field(record, "organizationUuid")) };
        var entry = UsageStore.Entries(ident)[num];
        if (entry.AuthDeadStrikes < UsageStore.AuthDeadStrikes) return false;
        var failed = new List<string>();
        var backup = ReadAccountCredentials(num, email, failed);
        if (failed.Count > 0) return false;
        var sources = new List<string?> { backup };
        if (GetCurrentAccount() is { } current && FindAccountSlot(data, current.Email, current.Org) == num)
        {
            var live = ReadActive();
            if (live.Value is null || live.KeychainUnavailable) return false;
            sources.Add(live.Value);
        }
        return entry.TokenDead([.. sources.Where(c => !string.IsNullOrEmpty(c)).Select(c => SwitcherGate.Fp(c)!)]);
    }

    public JsonObject UsageFetchStamps()
    {
        var data = GetSequenceData() ?? new JsonObject();
        var ident = new Dictionary<string, Identity>();
        foreach (var (slot, value) in data.Get("accounts") as JsonObject ?? [])
            if (value is JsonObject record) ident[slot] = new Identity(Field(record, "email"), Field(record, "organizationUuid"));
        var result = new JsonObject();
        foreach (var (slot, entry) in UsageStore.Entries(ident)) result[slot] = entry.FetchedAt;
        return result;
    }

    public AccountsSnapshot AccountsSnapshot(IReadOnlySet<string>? fetch = null)
    {
        var data = GetSequenceData() ?? new JsonObject();
        var entries = UsageEntriesByAccount(fetch);
        var accounts = new List<AccountSnapshot>();
        string? activeSlot = null;
        foreach (var number in data.Get("sequence") as JsonArray ?? [])
        {
            var slot = NumberText(number);
            if (data.Get("accounts").Get(slot) is not JsonObject record) continue;
            var isActive = GetCurrentAccount() is { } current && FindAccountSlot(data, current.Email, current.Org) == slot;
            if (isActive) activeSlot = slot;
            accounts.Add(new AccountSnapshot(slot, Field(record, "email"), Field(record, "organizationName"),
                Field(record, "organizationUuid"), isActive, AccountKind(slot), IsSwitchable(slot, record),
                entries.GetValueOrDefault(slot) ?? new UsageEntry(), Field(record, "alias"), record.Get("disabled").Truthy()));
        }
        return new AccountsSnapshot(activeSlot, accounts, Sys.Time());
    }

    // ---- list / status --------------------------------------------------------------------------

    private static JsonObject RowFor(AccountInfo info, UsageEntry entry, JsonObject record, double now) =>
        JsonOutput.AccountRow(long.Parse(info.Number, CultureInfo.InvariantCulture), info.Email, info.OrgName, info.OrgUuid,
            info.IsActive, entry.DecisionValue(), usageFetchedAt: entry.FetchedAt, usageAgeS: entry.AgeS,
            lastGoodUsage: entry.LastGood, lastError: entry.LastError, backoffUntil: entry.BackoffUntil, alias: info.Alias,
            disabled: record.Get("disabled").Truthy(), loginExpiresAt: Oauth.LoginExpiresAtIso(info.Creds), now: now);

    private List<string> Diagnostics(List<AccountInfo> infos)
    {
        var warnings = new List<string>();
        var seenFp = new Dictionary<string, string>();
        var seenId = new Dictionary<(string Uuid, string Org), string>();
        foreach (var info in infos)
        {
            if (info.Creds.Length > 0)
            {
                var print = SwitcherGate.Fp(info.Creds)!;
                if (seenFp.TryGetValue(print, out var other))
                    warnings.Add($"Account-{other} and Account-{info.Number} hold the same credential.");
                else seenFp[print] = info.Number;
            }
            var uuid = (GetSequenceData() ?? new JsonObject()).Get("accounts").Get(info.Number).Get("uuid").Str();
            if (string.IsNullOrEmpty(uuid)) continue;
            var key = (uuid, info.OrgUuid);
            if (seenId.TryGetValue(key, out var first))
                warnings.Add($"Account-{first} and Account-{info.Number} record the same account.");
            seenId.TryAdd(key, info.Number);
        }
        return warnings;
    }

    public JsonObject? ListAccounts(bool showTokenStatus = false, bool jsonOutput = false) => ListAccounts(showTokenStatus, jsonOutput, null);

    public JsonObject? ListAccounts(bool showTokenStatus, bool jsonOutput, IReadOnlySet<string>? fetch)
    {
        var data = GetSequenceData();
        if (data?.Get("accounts") is not JsonObject { Count: > 0 } accounts)
        {
            if (jsonOutput) return JsonOutput.ListPayload(null, []);
            Sys.Print("No accounts are managed yet.");
            FirstRunPrompt();
            return null;
        }
        var infos = BuildAccountsInfo(data);
        var entries = UsageEntriesByAccount(fetch);
        var now = Sys.Time();
        var warnings = Diagnostics(infos);
        UsageEntry EntryOf(string slot) => entries.GetValueOrDefault(slot) ?? new UsageEntry();
        JsonObject RecordFor(string slot) => accounts.Get(slot) as JsonObject ?? new JsonObject();
        if (jsonOutput)
        {
            var live = GetCurrentAccount() is { } current ? FindAccountSlot(data, current.Email, current.Org) : null;
            var rows = infos.Select(i => RowFor(i, EntryOf(i.Number), RecordFor(i.Number), now)).ToList();
            List<string> unclaimed;
            try { unclaimed = [.. ListUnclaimedCredentials().Select(p => p.Key)]; }
            catch (Exception e) when (!Errors.IsFlow(e)) { unclaimed = []; }
            return JsonOutput.ListPayload(string.IsNullOrEmpty(live) ? null : long.Parse(live, CultureInfo.InvariantCulture),
                rows, warnings, unclaimed);
        }
        Sys.Print(Printer.Bolded("Accounts:"));
        foreach (var info in infos)
        {
            var record = RecordFor(info.Number);
            var label = info.Alias.Length > 0 ? $"{info.Alias} ({info.Email})" : info.Email;
            var flags = (info.IsActive ? " (active)" : "") + (record.Get("disabled").Truthy() ? " (disabled)" : "");
            var tag = info.OrgName.Length > 0 ? info.OrgName : "personal";
            Sys.Print($"  {info.Number}: {label} [{tag}]{(flags.Length > 0 ? Printer.Accent(flags) : "")}");
            foreach (var line in UsageLines(EntryOf(info.Number), now)) Sys.Print("      " + line);
            if (showTokenStatus && !(Credentials.LooksLikeApiKey(info.Creds) || AccountKind(info.Number) == "api_key"))
                foreach (var line in TokenStatusLines(info.Number, info.Email, info.OrgUuid, info.IsActive, info.Creds))
                    Sys.Print("      " + line);
        }
        foreach (var warning in warnings) Printer.Warning("Warning: " + warning);
        PrintRunningInstances();
        return null;
    }

    private static string Percent(double value, int width = 0) =>
        PyCompat.Round(value).ToString("F0", CultureInfo.InvariantCulture).PadLeft(width);

    private static List<string> UsageLines(UsageEntry entry, double now)
    {
        if (!string.IsNullOrEmpty(entry.Sentinel))
        {
            var lines = new List<string> { Printer.Dimmed(SentinelNotes.GetValueOrDefault(entry.Sentinel, entry.Sentinel)) };
            if (entry.LastGood is not null && entry.Sentinel != JsonOutput.UsageApiKey && Binding(entry.LastGood) is { } pct)
            {
                var age = entry.AgeS is { } a ? $" · {AgeText(a)}" : "";
                lines.Add(Printer.Dimmed($"last seen {Percent(pct)}% used{age}"));
            }
            return lines;
        }
        if (entry.DecisionValue() is not JsonObject usage)
        {
            var note = string.IsNullOrEmpty(entry.LastError) ? "no reading yet"
                : ErrorNotes.GetValueOrDefault(entry.LastError, entry.LastError);
            return [Printer.Dimmed($"usage unavailable ({note})")];
        }
        var rows = new List<(string Label, JsonObject Window, bool Weekly, bool Scoped)>();
        if (usage.Get("spend") is JsonObject spend) rows.Add(("$$", spend, false, false));
        if (usage.Get("five_hour") is JsonObject five) rows.Add(("5h", five, false, false));
        if (usage.Get("seven_day") is JsonObject seven) rows.Add(("7d", seven, true, false));
        foreach (var item in (usage.Get("scoped") as JsonArray ?? []).OfType<JsonObject>())
            rows.Add((item.Get("name") is { } name ? name.Str() ?? PyCompat.Repr(name) : "None", item, true, true));
        var result = new List<string>();
        for (var index = 0; index < rows.Count; index++)
        {
            var (label, window, weekly, scoped) = rows[index];
            var reset = JsonOutput.ResetFields(window, now);
            var used = window.Get("pct").Num() ?? 0;
            var text = $"{label.PadRight(6)}{Percent(used, 5)}%";
            if (reset.Get("clock").Str() is { Length: > 0 } clock)
                text += $"   resets {clock}  in {reset.Get("countdown").Str() ?? "?"}";
            if (weekly && Pace.ComputePace(window, entry.FetchedAt) is { Ahead: true }) text += " (ahead of pace)";
            if (scoped && used >= 100) text += " (!)";
            result.Add($"{(index == rows.Count - 1 ? '└' : '├')} {text}");
        }
        if (entry.AgeS is { } age2 && age2 > UsageStore.ServeTtlS && result.Count > 0) result[^1] += $" · {AgeText(age2)}";
        return result;
    }

    private static double? Binding(JsonNode? usage) => PollPolicy.BindingPct(usage, ["all"]);

    private List<string> TokenStatusLines(string slot, string email, string org, bool active, string creds)
    {
        var lines = new List<string>();
        if (active) lines.Add($"• active profile: {Oauth.BuildTokenStatus(creds) ?? "no oauth login"}");
        else
        {
            var profile = SessionDir(slot, email);
            var mine = Directory.Exists(profile) ? Session.ReadSessionCredentials(profile) : null;
            if (!string.IsNullOrEmpty(mine))
                lines.Add(Session.SessionIdentityDrifted(profile, email, org)
                    ? "• session profile: ignored (different account)"
                    : $"• session profile: {Oauth.BuildTokenStatus(mine) ?? "no oauth login"}");
        }
        lines.Add($"• stored backup: {Oauth.BuildTokenStatus(ReadAccountCredentials(slot, email) ?? "") ?? "none"}");
        return lines;
    }

    private static void PrintRunningInstances()
    {
        List<ClaudeSession> sessions;
        List<IdeInstance> ides;
        try { (sessions, ides) = ProcessDetection.GetRunningInstances(); }
        catch (Exception e) when (!Errors.IsFlow(e)) { return; }
        var groups = new Dictionary<(string Label, string Folder), int>();
        void Count(string label, string folder) => groups[(label, folder)] = groups.GetValueOrDefault((label, folder)) + 1;
        foreach (var item in sessions)
            Count(Printer.EntrypointLabel(item.Entrypoint), item.Cwd.Length > 0 ? Printer.AbbreviatePath(item.Cwd) : "");
        foreach (var ide in ides)
            Count(Printer.IdeShortName(ide.IdeName), string.Join(", ", ide.WorkspaceFolders.Select(Printer.AbbreviatePath)));
        if (groups.Count == 0) return;
        Sys.Print("\n" + Printer.Bolded("Running instances:"));
        foreach (var ((label, folder), count) in groups)
            Sys.Print($"  {label}  {folder}" + (count > 1 ? $"  x{count}" : ""));
    }

    public JsonObject? Status(bool jsonOutput = false)
    {
        var current = GetCurrentAccount();
        var data = GetSequenceData();
        if (current is not { } now)
        {
            if (jsonOutput) return JsonOutput.StatusPayload(null);
            Sys.Print("Status: No active Claude account");
            return null;
        }
        var slot = data is not null ? FindAccountSlot(data, now.Email, now.Org) : null;
        if (slot is null)
        {
            if (jsonOutput) return JsonOutput.StatusPayload(new JsonObject { ["email"] = now.Email, ["managed"] = false });
            Sys.Print($"Status: {now.Email} (not managed)");
            return null;
        }
        var info = BuildAccountsInfo(data).Where(i => i.Number == slot).ToList();
        var entry = CollectUsageEntries(info).GetValueOrDefault(slot) ?? new UsageEntry();
        var first = info[0];
        var total = (data!.Get("accounts") as JsonObject)?.Count ?? 0;
        if (jsonOutput)
        {
            var row = JsonOutput.StatusActive(long.Parse(first.Number, CultureInfo.InvariantCulture), first.Email, first.OrgName,
                first.OrgUuid, entry.DecisionValue(), usageFetchedAt: entry.FetchedAt, usageAgeS: entry.AgeS,
                lastGoodUsage: entry.LastGood, lastError: entry.LastError, backoffUntil: entry.BackoffUntil, alias: first.Alias);
            return JsonOutput.StatusPayload(row, total);
        }
        var tag = first.OrgName.Length > 0 ? first.OrgName : "personal";
        Sys.Print($"Status: Account-{first.Number} ({first.Email} [{tag}])");
        Sys.Print($"  Total managed accounts: {total}");
        foreach (var line in UsageLines(entry, Sys.Time())) Sys.Print("  " + line);
        return null;
    }
}
