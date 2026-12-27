// switcher_gate.py: the credential-safety machinery of the switcher (spec 4): the identity oracle, the gate
// every spent refresh token goes through, the stash, session-profile adoption, the refresh of the active
// login and FollowLogins.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cswap;

internal static class SwitcherGate
{
    public const long FollowRefreshMs = 20 * 60 * 1000;
    public const double ActiveRefreshTimeoutS = 6.0;

    internal static readonly string[] DemotedReasons = ["persist-failed", "persist-lock-failed", "unpersisted", "store-unreadable"];

    public static JsonObject OauthDict(string? text) => Oauth.ExtractOauthData(text) ?? new JsonObject();

    public static double? ExpiresAt(string? text) => OauthDict(text).Get("expiresAt").Num();

    public static bool HasRefresh(string? text) => OauthDict(text).Get("refreshToken").Truthy();

    public static bool IsComplete(string? text)
    {
        var data = OauthDict(text);
        return data.Get("accessToken").Truthy() && data.Get("refreshToken").Truthy();
    }

    public static bool IsExpired(string? text) =>
        Oauth.IsOauthTokenExpired(ExpiresAt(text) is { } value ? JsonValue.Create(value) : null);

    /// <summary>A login Claude Code emptied after invalid_grant: an OAuth blob with neither token.</summary>
    public static bool IsWiped(string? text) =>
        PyJson.ParseObject(text).Get("claudeAiOauth") is JsonObject block
        && !block.Get("accessToken").Truthy() && !block.Get("refreshToken").Truthy();

    public static string? Fp(string? text) => Oauth.CredentialFingerprint(text);

    public static bool OrgCompatible(string? a, string? b) =>
        !(!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b) && a != b);
}

internal sealed partial class ClaudeAccountSwitcher
{
    // ---- identity oracle and memo -------------------------------------------------------------

    internal void WarnOnce(string key, string message)
    {
        lock (Warned) // usage is collected on several threads
            if (!Warned.Add(key)) return;
        Log.Warning(message);
    }

    private JsonObject RecordOrEmpty(string num) =>
        GetSequenceData().Get("accounts").Get(num) as JsonObject ?? new JsonObject();

    private string VerdictKey(string num, string email, string creds)
    {
        var record = RecordOrEmpty(num);
        return PyJson.Dumps(PyJson.Strings([num, email, record.Get("email").Str() ?? "",
            record.Get("organizationUuid").Str() ?? "", record.Get("uuid").Str() ?? "", SwitcherGate.Fp(creds)]));
    }

    internal void Remember(string num, string email, string creds, bool ours)
    {
        try
        {
            var key = VerdictKey(num, email, creds);
            lock (Verdicts) Verdicts[key] = ours;
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { } // the memo is an optimisation
    }

    internal bool? Recall(string num, string email, string creds)
    {
        try
        {
            var key = VerdictKey(num, email, creds);
            lock (Verdicts) return Verdicts.TryGetValue(key, out var ours) ? ours : null;
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { return null; }
    }

    /// <summary>Whose token is this? One profile call; every failure is null (advisory).</summary>
    internal static JsonObject? ProbeIdentity(string creds) =>
        Oauth.ExtractAccessToken(creds) is { Length: > 0 } token ? Oauth.FetchOauthProfile(token) : null;

    /// <summary>True: same account. False: provably another one. Null: unverifiable.</summary>
    internal static bool? OracleMatches(JsonObject record, JsonObject resolved)
    {
        var uuid = record.Get("uuid").Str() ?? "";
        var email = record.Get("email").Str() ?? "";
        var org = record.Get("organizationUuid").Str() ?? "";
        var (rUuid, rEmail, rOrg) = (resolved.Get("uuid").Str(), resolved.Get("email").Str(), resolved.Get("organizationUuid").Str());
        if (uuid.Length > 0) return uuid == rUuid && SwitcherGate.OrgCompatible(org, rOrg);
        if (string.IsNullOrEmpty(rEmail) || rOrg is null) return null;
        return rEmail == email && rOrg == org;
    }

    // ---- stash --------------------------------------------------------------------------------

    internal string Stash(string creds, string reason, string? num = null, JsonObject? extra = null)
    {
        var context = new JsonObject { ["reason"] = reason, ["configSlot"] = num, ["fingerprint"] = SwitcherGate.Fp(creds) };
        foreach (var (key, value) in extra ?? []) context[key] = value?.DeepClone();
        return Store.WriteUnclaimedCredential(creds, context);
    }

    internal bool StashQuietly(string creds, string reason, string? num, JsonObject? extra = null)
    {
        try
        {
            Stash(creds, reason, num, extra);
            return true;
        }
        catch (Exception e) when (!Errors.IsFlow(e))
        {
            Log.Error($"Could not stash the refreshed login of slot {num} ({reason}): {Errors.PyName(e)}");
            return false;
        }
    }

    /// <summary>str(row.get("configSlot")).</summary>
    private static string PyStr(JsonNode? node) =>
        node is null ? "None" : node.Str() ?? (node.Int() is { } n ? n.ToString(CultureInfo.InvariantCulture) : PyCompat.Repr(node));

    /// <summary>Adopt a stashed successor of the stored grant (call under the store lock).</summary>
    private string AdoptStash(string num, string email, string stored)
    {
        var (entries, verdict) = Store.ReadStashManifestEx();
        if (verdict == "unreadable" || (verdict == "corrupt" && Store.HasUnclaimedFiles()))
            throw new CredentialReadError("The unclaimed-credential stash cannot be read");
        for (var round = 0; round < 8; round++) // a successor can itself have been stashed
        {
            var (current, moved) = (SwitcherGate.Fp(stored), false);
            foreach (var entryId in entries.Select(p => p.Key).ToList())
            {
                if (entries.Get(entryId) is not JsonObject row || PyStr(row.Get("configSlot")) != num) continue;
                if (row.Get("consumedFp").Str() == current)
                {
                    var (value, unreadable) = Store.ReadUnclaimedCredential(entryId);
                    if (unreadable) throw new CredentialReadError("A stashed credential cannot be read");
                    if (value.Length > 0)
                    {
                        WriteAccountCredentials(num, email, value);
                        (stored, moved) = (value, true);
                    }
                }
                else if (row.Get("reason").Str() != "consume-gate-cas-conflict") continue;
                RetireStash(entryId);
                entries.Remove(entryId);
                if (moved) break;
            }
            if (!moved) break;
        }
        return stored;
    }

    private void RetireStash(string entryId)
    {
        try { Store.RemoveUnclaimedCredential(entryId); }
        catch (Exception e) when (!Errors.IsFlow(e)) { Log.Warning($"Could not retire stash entry {entryId}: {Errors.PyName(e)}"); }
    }

    // ---- the consume gate ---------------------------------------------------------------------

    public void PersistBackupCredentials(string num, string email, string creds)
    {
        using var held = Lock().Enter();
        WriteAccountCredentials(num, email, creds);
    }

    /// <summary>Fill an EMPTY uuid, only while the slot still has the expected identity.</summary>
    public bool BackfillAccountUuid(string num, string uuid, string? expectedEmail = null, string? expectedOrg = null)
    {
        using var held = Lock().Enter();
        var data = GetSequenceData() ?? new JsonObject();
        if (data.Get("accounts").Get(num) is not JsonObject record || record.Count == 0 || record.Get("uuid").Truthy()
            || string.IsNullOrEmpty(uuid)) return false;
        if (expectedEmail is not null && record.Get("email").Str() != expectedEmail) return false;
        if (expectedOrg is not null && (record.Get("organizationUuid").Str() ?? "") != expectedOrg) return false;
        record["uuid"] = uuid;
        WriteJson(SequenceFile, data);
        return true;
    }

    private FileLock ConsumeLock(string num) => new(Paths.Join(CredentialsDir, $".consume-{num}.lock"));

    /// <summary>The one serialized way an INACTIVE slot's refresh token is spent. Never throws; no store lock held.</summary>
    public RefreshOutcome ConsumeBackupGrant(string num, string email, string snapshot)
    {
        if (Sys.HasEnv("CLAUDE_SECURESTORAGE_CONFIG_DIR")) return new RefreshOutcome(null, "store-unmirrored");
        using var gate = ConsumeLock(num);
        bool held;
        try { held = gate.Acquire(); }
        catch (Exception e) when (Errors.IsOs(e)) { held = false; }
        if (!held) return new RefreshOutcome(null, "consume-busy");
        return ConsumeHeld(num, email, snapshot);
    }

    private RefreshOutcome ConsumeHeld(string num, string email, string snapshot)
    {
        string stored;
        string? consumedFp;
        try
        {
            using var held = Lock().Enter();
            var (value, unreadable) = ReadAccountCredentialsEx(num, email);
            if (unreadable || value.Length == 0) return new RefreshOutcome(null, "transient");
            stored = AdoptStash(num, email, value);
            var profile = SessionDir(num, email);
            var mine = Directory.Exists(profile) ? Session.ReadSessionCredentials(profile) : null;
            if (!string.IsNullOrEmpty(mine) && SwitcherGate.IsComplete(mine) && SwitcherGate.Fp(mine) != SwitcherGate.Fp(stored)
                && (SwitcherGate.ExpiresAt(mine) ?? 0) > (SwitcherGate.ExpiresAt(stored) ?? 0)
                && !Session.IsSessionStale(profile) && Session.ProfileIsQuiescent(profile)
                && !Session.LiveRunMarkers(profile)
                && SlotIdentity(num) is var (slotEmail, slotOrg)
                && !Session.SessionIdentityDrifted(profile, slotEmail, slotOrg))
            {
                Store.WriteAccountCredentials(num, email, mine); // both copies now match
                stored = mine;
            }
            consumedFp = SwitcherGate.Fp(stored);
        }
        catch (CredentialReadError) { return new RefreshOutcome(null, "stash-unreadable"); }
        catch (Exception e) when (!Errors.IsFlow(e)) // nothing has been spent yet
        {
            Log.Warning($"consume gate for slot {num} deferred: {Errors.PyName(e)}");
            return new RefreshOutcome(null, "transient");
        }
        var access = Oauth.ExtractAccessToken(stored);
        if (access != Oauth.ExtractAccessToken(snapshot) && !string.IsNullOrEmpty(access) && !SwitcherGate.IsExpired(stored))
            return new RefreshOutcome(stored, null, ConsumedFp: consumedFp); // the world already moved
        using var shield = Sys.Shield(); // from here on the old login is spent
        var outcome = Oauth.TryRefreshOauthCredentials(stored); // outside every lock
        if (!string.IsNullOrEmpty(outcome.Error) || string.IsNullOrEmpty(outcome.Credentials))
            return new RefreshOutcome(null, string.IsNullOrEmpty(outcome.Error) ? "transient" : outcome.Error, ConsumedFp: consumedFp);
        return PersistSuccessor(num, email, outcome, consumedFp);
    }

    private (string Email, string Org) SlotIdentity(string num)
    {
        var record = RecordOrEmpty(num);
        return (record.Get("email").Str() ?? "", record.Get("organizationUuid").Str() ?? "");
    }

    private RefreshOutcome PersistSuccessor(string num, string email, RefreshOutcome outcome, string? consumedFp)
    {
        var fresh = outcome.Credentials!;
        var result = fresh;
        string? reason = null;
        var stashed = false;
        bool Keep(string why) => StashQuietly(fresh, $"consume-gate-{why}", num, new JsonObject { ["consumedFp"] = consumedFp });
        try
        {
            using var held = Lock().Enter();
            var (current, unreadable) = ReadAccountCredentialsEx(num, email);
            if (unreadable) reason = "store-unreadable";
            else if (current.Length == 0) reason = "slot-removed";
            else if (SwitcherGate.Fp(current) != consumedFp) (reason, result) = ("cas-conflict", current); // a newer lineage got there first
            else
            {
                WriteAccountCredentials(num, email, fresh);
                Remember(num, email, fresh, true);
            }
            if (reason is not null) stashed = Keep(reason);
        }
        catch (LockError)
        {
            reason = "persist-lock-failed";
            stashed = Keep(reason);
        }
        catch (Exception e) when (!Errors.IsFlow(e))
        {
            reason = "persist-failed";
            stashed = Keep(reason);
        }
        if (reason is null) return new RefreshOutcome(fresh, null, outcome.TokenAccount, consumedFp);
        if (!stashed) reason = "unpersisted";
        if (SwitcherGate.DemotedReasons.Contains(reason))
            return new RefreshOutcome(fresh, "transient", outcome.TokenAccount, consumedFp, stashed);
        return new RefreshOutcome(result, null, outcome.TokenAccount, consumedFp, stashed);
    }

    // ---- session-profile adoption -------------------------------------------------------------

    /// <summary>True: the profile's newer generation now sits in the backup. False: not ahead. Null: undecidable.</summary>
    internal bool? AdoptSessionCredential(string num, string email, string org, bool live = false)
    {
        var profile = SessionDir(num, email);
        if (!Directory.Exists(profile)) return false;
        using var held = Lock().Enter();
        var mine = Session.ReadSessionCredentials(profile);
        if (string.IsNullOrEmpty(mine) || Oauth.ExtractOauthData(mine) is not { Count: > 0 }) return false;
        var (backup, unreadable) = ReadAccountCredentialsEx(num, email);
        if (unreadable) return null;
        if (SwitcherGate.Fp(mine) == SwitcherGate.Fp(backup)
            || (SwitcherGate.ExpiresAt(mine) ?? 0) <= (SwitcherGate.ExpiresAt(backup) ?? 0)) return false;
        if (Session.IsSessionStale(profile) || Session.SessionIdentityDrifted(profile, email, org)) return false;
        if (!live && (!Session.ProfileIsQuiescent(profile) || Session.LiveRunMarkers(profile))) return null;
        if (Session.ReadSessionIdentity(profile) is null) return null;
        Store.WriteAccountCredentials(num, email, mine); // pure write: both copies match now
        return true;
    }

    // ---- rotated-backup resync ----------------------------------------------------------------

    /// <summary>The live login rotated: when it is provably this account's, copy it into the backup. Best effort.</summary>
    internal void ResyncRotatedBackup(string num, string email, string org, string live)
    {
        try
        {
            if (!SwitcherGate.IsComplete(live) || SwitcherGate.IsExpired(live)) return;
            var (backup, unreadable) = ReadAccountCredentialsEx(num, email);
            if (unreadable || (backup.Length > 0 && SwitcherGate.Fp(backup) == SwitcherGate.Fp(live))) return;
            var record = RecordOrEmpty(num);
            var verdict = Recall(num, email, live);
            if (verdict is null)
            {
                var resolved = ProbeIdentity(live);
                var match = resolved is { Count: > 0 } ? OracleMatches(record, resolved) : null;
                if (match is null) return;
                verdict = match;
                Remember(num, email, live, match.Value);
                if (match.Value && !record.Get("uuid").Truthy())
                    BackfillAccountUuid(num, resolved!.Get("uuid").Str() ?? "", email, org);
            }
            if (verdict == false)
            {
                WarnOnce($"{num}\n{email}\nforeign-live", $"The live credential is not Account-{num}'s; its backup was left alone.");
                return;
            }
            using var held = Lock().Enter();
            using var claude = ClaudeLocks.ClaudeCredentialsLock();
            if (GetCurrentAccount() is not { } current || current.Email != email || current.Org != org) return;
            var now = Store.ReadCredentials() ?? "";
            if (SwitcherGate.Fp(now) != SwitcherGate.Fp(live) || !SwitcherGate.IsComplete(now)) return;
            WriteAccountCredentials(num, email, now);
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { Log.Debug($"resync of slot {num} skipped: {Errors.PyName(e)}"); }
    }

    // ---- refresh of the active login ----------------------------------------------------------

    private static readonly (string?, string?, string?, string?) Defer = (null, null, JsonOutput.UsageTokenExpired, null);

    /// <summary>
    /// Recover the active login whose access token expired: (credential to use, error, usage sentinel,
    /// fingerprint of the grant the server rejected). Never throws; every doubt defers.
    /// </summary>
    internal (string? Used, string? Error, string? Sentinel, string? StruckFp) RefreshActive(string num, string email, string org,
        string seen)
    {
        if (Sys.HasEnv("CLAUDE_SECURESTORAGE_CONFIG_DIR")) return (null, "store-unmirrored", null, null);
        try { return RefreshActiveLocked(num, email, org, seen); }
        catch (LockError) { return Defer; }
        catch (Exception e) when (!Errors.IsFlow(e))
        {
            Log.Warning($"active refresh of slot {num} deferred: {Errors.PyName(e)}");
            return Defer;
        }
    }

    private (string?, string?, string?, string?) RefreshActiveLocked(string num, string email, string org, string seen)
    {
        using var gate = ConsumeLock(num);
        if (!gate.Acquire(0)) return (null, "consume-busy", null, null);
        using var held = Lock().Enter();
        using var claude = ClaudeLocks.ClaudeCredentialsLock();
        return RefreshActiveUnderLocks(num, email, org, seen);
    }

    private (string?, string?, string?, string?) RefreshActiveUnderLocks(string num, string email, string org, string seen)
    {
        var active = Store.ReadActiveCredentials();
        if (active.Degraded || active.Value is null) return Defer;
        var live = active.Value;
        if (GetCurrentAccount() is not { } current || current.Email != email || current.Org != org) return Defer;
        var (slotEmail, slotOrg) = SlotIdentity(num);
        if (slotEmail != email || slotOrg != org) return Defer;
        var (backup, unreadable) = ReadAccountCredentialsEx(num, email);
        if (unreadable) return Defer;
        bool Attributable(string text) =>
            text.Length > 0 && (SwitcherGate.Fp(text) == SwitcherGate.Fp(backup) || Recall(num, email, text) == true);
        var foreign = (((string?)null), ((string?)null), (string?)JsonOutput.UsageForeignCredential, (string?)null);
        if (live.Length > 0 && SwitcherGate.IsComplete(live) && !SwitcherGate.IsExpired(live)) // a live Claude already rotated: consume nothing
        {
            if (Recall(num, email, live) == false) return foreign;
            if (Attributable(live) && SwitcherGate.Fp(live) != SwitcherGate.Fp(backup)) WriteAccountCredentials(num, email, live);
            return (live, null, null, null);
        }
        if (live.Length > 0 && Recall(num, email, live) == false) return foreign;

        string source;
        var fromLive = false;
        if (live.Length == 0) source = backup;
        else if (Attributable(live))
        {
            fromLive = SwitcherGate.HasRefresh(live);
            source = fromLive ? live : backup;
        }
        else if (live == seen) // unchanged since the collector looked, yet not the backup's lineage
        {
            var (liveExp, backupExp) = (SwitcherGate.ExpiresAt(live) ?? 0, SwitcherGate.ExpiresAt(backup) ?? 0);
            if (backupExp > liveExp) source = backup;
            else if (liveExp > backupExp && Recall(num, email, live) == true) (source, fromLive) = (live, true);
            else
            {
                WarnOnce($"{num}\n{email}\nunattributable", $"Account-{num}: the live login is not attributable; refresh deferred.");
                return Defer;
            }
        }
        else return Defer; // another actor is mutating the login
        if (source.Length == 0 || !SwitcherGate.HasRefresh(source)) return Defer;

        if (SwitcherGate.IsComplete(source) && !SwitcherGate.IsExpired(source)) // a previous refresh persisted it; only the live write failed
            return WriteLive(num, email, source, spent: null);
        using var shield = Sys.Shield(); // from here on the old login is spent
        var outcome = Oauth.TryRefreshOauthCredentials(source, SwitcherGate.ActiveRefreshTimeoutS);
        if (!string.IsNullOrEmpty(outcome.Error) || string.IsNullOrEmpty(outcome.Credentials))
        {
            if (outcome.Error is not null && Oauth.PermanentRefreshErrors.Contains(outcome.Error))
            {
                var again = fromLive ? Store.ReadCredentials() ?? "" : ReadAccountCredentialsEx(num, email).Value;
                if (again != source) return (null, "refresh-failed", null, null);
                return (null, outcome.Error, null, SwitcherGate.Fp(source));
            }
            var kind = outcome.Error is not null && Oauth.DeterministicRefreshErrors.Contains(outcome.Error) ? outcome.Error : "refresh-failed";
            return (null, kind, null, null);
        }
        Remember(num, email, outcome.Credentials, true);
        return WriteLive(num, email, outcome.Credentials, spent: source);
    }

    /// <summary>spent: the login this one replaces, when the backup still holds it.</summary>
    private (string?, string?, string?, string?) WriteLive(string num, string email, string creds, string? spent)
    {
        if (spent is not null)
            try { WriteAccountCredentials(num, email, creds); }
            catch (Exception e) when (!Errors.IsFlow(e)) // keep it aside, and still give it to the running Claude below
            {
                Log.Warning($"backup write after refresh failed for slot {num}: {Errors.PyName(e)}");
                StashQuietly(creds, "active-refresh-persist-failed", num, new JsonObject { ["consumedFp"] = SwitcherGate.Fp(spent) });
            }
        try
        {
            using var config = ClaudeLocks.ClaudeConfigLock();
            Store.WriteCredentials(creds);
        }
        catch (Exception e) when (!Errors.IsFlow(e)) // the backup keeps the successor
        {
            Log.Warning($"live write after refresh failed for slot {num}: {Errors.PyName(e)}");
            return Defer;
        }
        return (creds, null, null, null);
    }

    // ---- follow_logins ------------------------------------------------------------------------

    public bool FollowsLogins() => Platform != Platform.MacOS;

    /// <summary>Keep the default login and a live `cswap run` window on the same account identical.</summary>
    public JsonObject FollowLogins()
    {
        if (!FollowsLogins()) return FollowStatus("alone");
        try { return FollowLoginsOnce(); }
        catch (LockError) { return FollowStatus("busy"); }
    }

    private static JsonObject FollowStatus(string status) => new() { ["status"] = status };

    private (string Slot, string Email, string Org)? LiveSlot(JsonObject data)
    {
        if (GetCurrentAccount() is not { } current) return null;
        return FindAccountSlot(data, current.Email, current.Org) is { } slot ? (slot, current.Email, current.Org) : null;
    }

    private JsonObject FollowLoginsOnce()
    {
        string slot, email, profile, newest;
        using (Lock().Enter())
        {
            var data = GetSequenceData() ?? new JsonObject();
            if (LiveSlot(data) is not { } found) return FollowStatus("alone");
            (slot, email, var org) = found;
            profile = SessionDir(slot, email);
            if (!Directory.Exists(profile) || LiveSessionPids(slot, email).Count == 0
                || Session.SessionIdentityDrifted(profile, email, org)) return FollowStatus("alone");
            var backup = ReadAccountCredentialsEx(slot, email).Value;
            var wasStale = Session.IsSessionStale(profile);
            if (FollowSync(profile, fresh: SwitcherGate.IsComplete(backup) ? backup : null) is not { } best) return FollowStatus("alone");
            newest = best;
            if (wasStale) Session.ClearSessionStale(profile);
            if (SwitcherGate.Fp(newest) != SwitcherGate.Fp(backup)
                && (SwitcherGate.ExpiresAt(newest) ?? 0) > (SwitcherGate.ExpiresAt(backup) ?? 0))
                Store.WriteAccountCredentials(slot, email, newest); // profile and default already match it
            var expiry = SwitcherGate.ExpiresAt(newest);
            if (expiry is null || expiry - Oauth.NowMs() > FollowRefreshMs) return FollowStatus("synced");
        }
        var outcome = ConsumeBackupGrant(slot, email, newest); // one refresher for both windows, no lock held
        if (!string.IsNullOrEmpty(outcome.Error) || string.IsNullOrEmpty(outcome.Credentials))
            return new JsonObject { ["status"] = "refresh-failed", ["error"] = string.IsNullOrEmpty(outcome.Error) ? "empty" : outcome.Error };
        using (Lock().Enter())
        {
            if (LiveSlot(GetSequenceData() ?? new JsonObject()) is not { } found || found.Slot != slot)
                return FollowStatus("alone"); // a switch landed: the new generation stays in that backup
            Session.MarkSessionStale(profile); // stays if the write below times out; the next tick heals it
            FollowSync(profile, fresh: outcome.Credentials, freshOnly: true);
            Session.ClearSessionStale(profile);
        }
        return FollowStatus("refreshed");
    }

    /// <summary>
    /// Make the default login and the profile's login carry the newest generation (their claudeAiOauth only).
    /// fresh is a candidate from elsewhere (the backup, a refresh result); freshOnly writes just that.
    /// Returns the winning credential text, or null when nothing usable exists.
    /// </summary>
    private string? FollowSync(string sessionDir, string? fresh = null, bool freshOnly = false)
    {
        var defaultHome = Paths.GetDefaultClaudeConfigHome();
        string[] copies = [Paths.Join(defaultHome, ".credentials.json"), Paths.Join(sessionDir, ".credentials.json")];
        using var first = ClaudeLocks.ClaudeCredentialsLock(timeout: 3.0, configHome: defaultHome);
        using var second = ClaudeLocks.ClaudeCredentialsLock(timeout: 3.0, configHome: sessionDir);
        var loaded = new List<(string Path, string Text, JsonObject Data)>();
        foreach (var path in copies)
        {
            string text;
            try { text = FsUtil.ReadText(path); }
            catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { continue; }
            if (PyJson.ParseObject(text) is { } data && data.Get("claudeAiOauth") is JsonObject) loaded.Add((path, text, data));
        }
        var candidates = freshOnly ? [fresh] : loaded.Select(item => (string?)item.Text).Append(fresh).ToList();
        string? best = null;
        double bestExpiry = 0;
        foreach (var text in candidates)
        {
            if (string.IsNullOrEmpty(text) || !SwitcherGate.HasRefresh(text)) continue;
            var expiry = SwitcherGate.ExpiresAt(text) ?? 0;
            if (best is null || expiry > bestExpiry) (best, bestExpiry) = (text, expiry);
        }
        if (best is null) return null;
        var block = SwitcherGate.OauthDict(best);
        foreach (var (path, text, data) in loaded)
        {
            var mine = SwitcherGate.OauthDict(text);
            if (PyJson.Same(mine, block) || (SwitcherGate.HasRefresh(text) && (SwitcherGate.ExpiresAt(text) ?? 0) >= bestExpiry))
                continue;
            data["claudeAiOauth"] = block.DeepClone();
            FsUtil.AtomicWriteText(path, PyJson.Dumps(data));
        }
        return best;
    }
}
