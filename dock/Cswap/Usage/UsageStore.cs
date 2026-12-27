// usage_store.py: usage readings, their poll plans and backoffs, shared by every surface. One row per slot
// in <cache>/usage.json (schemaVersion 2), bound to (email, organizationUuid). Readers take no lock; every
// write is read-modify-write under a cross-process lock that is never held across network I/O: reserve
// (lease), fetch, record. Sentinel states are never stored.
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Cswap;

/// <summary>What a collector hands out for one account.</summary>
internal sealed record UsageEntry
{
    public string? Sentinel { get; init; }
    public JsonObject? LastGood { get; init; }
    public double? FetchedAt { get; init; }
    public double? AgeS { get; init; }
    public double? LastAttemptAt { get; init; }
    public long ConsecutiveFailures { get; init; }
    public string? LastError { get; init; }
    public double? BackoffUntil { get; init; }
    public double? NextPollAt { get; init; }
    public double? PollIntervalS { get; init; }
    public double? Last429At { get; init; }
    public long AuthDeadStrikes { get; init; }
    public string? StruckFingerprint { get; init; }
    public string? RejectedFingerprint { get; init; }
    public bool TrustExtended { get; init; }
    public double? ClaimUntil { get; init; }
    public double? HeldUntil { get; init; }

    private double? Age(double now) => AgeS ?? (FetchedAt is { } at ? Math.Max(0.0, now - at) : null);

    public bool Fresh(double now, double ttl = UsageStore.ServeTtlS) => Age(now) is { } age && age <= ttl;
    public bool InBackoff(double now) => BackoffUntil is { } until && now < until;
    public bool Held(double now) => HeldUntil is { } until && now < until;
    public bool Claimed(double now) => ClaimUntil is { } until && now < until;

    public bool Recent429(double now)
    {
        var anchor = Last429At;
        if (LastError == "http-429" && BackoffUntil is { } until) anchor = anchor is { } a ? Math.Max(a, until) : until;
        return anchor is { } at && now < at + PollPolicy.Recent429Window;
    }

    /// <summary>Refresh token rejected for good. A strike is bound to the credential generation that was
    /// refused: it lapses when none of the readable stored fingerprints matches.</summary>
    public bool TokenDead(long threshold = UsageStore.AuthDeadStrikes, string? storedFp = null) =>
        Dead(threshold, storedFp is null ? [] : [storedFp]);

    public bool TokenDead(IReadOnlyCollection<string> storedFps) => Dead(UsageStore.AuthDeadStrikes, storedFps);

    private bool Dead(long threshold, IReadOnlyCollection<string> stored) =>
        AuthDeadStrikes >= threshold && (stored.Count == 0 || StruckFingerprint is null || stored.Contains(StruckFingerprint));

    /// <summary>Sentinel (string), else LastGood while young enough to act on (or deliberately extended), else null.</summary>
    public object? DecisionValue()
    {
        if (!string.IsNullOrEmpty(Sentinel)) return Sentinel;
        if (LastGood is not null && (AgeS <= UsageStore.StaleOkS || TrustExtended)) return LastGood;
        return null;
    }
}

/// <summary>Outcome of one fetch: success (usage may be null), failure (error), or sentinel.</summary>
internal sealed record FetchRecord(JsonObject? Usage = null, string? Error = null, double? RetryAfterS = null,
    string? Sentinel = null, string? StruckFp = null, string? RejectedFp = null);

/// <summary>Who a row belongs to (the Python identity tuple).</summary>
internal sealed record Identity(string Email, string OrgUuid);

internal sealed class UsageStore(string cacheDir, Func<double>? clock = null)
{
    public const int SchemaVersion = 2;
    public const double ServeTtlS = PollPolicy.ServeTtlS;
    public const double StaleOkS = 300;
    public const double TrustMaxAgeS = 3600;
    public const double RateLimitTrustMaxAgeS = 7200;
    public const double ClaimTtlS = 90;
    public const long AuthDeadStrikes = 1;
    public static readonly string[] PermanentAuthErrors = ["invalid_grant", "no_refresh_token"];
    private const double HoldMaxAgeS = 3600;

    public string CacheDir { get; } = cacheDir;
    public Func<double> Clock { get; set; } = clock ?? Sys.Time;
    public string FilePath => Paths.Join(CacheDir, "usage.json");

    public static UsageEntry WithSentinel(UsageEntry entry, string? sentinel) => entry with { Sentinel = sentinel };

    /// <summary>A stored next-poll far beyond what the planner can produce.</summary>
    public static bool PlanOversleepsInterval(UsageEntry entry, double now)
    {
        if (entry.NextPollAt is not { } next) return false;
        var interval = entry.PollIntervalS is { } p && p != 0 ? p : 600;
        return next > now + Math.Max(interval, 600) * 1.1 + PollPolicy.ResetSlack;
    }

    /// <summary>The one candidate to fetch next: stalest first, never-seen first; null if none is due.</summary>
    public static string? DueCandidate(IEnumerable<string> candidates, IReadOnlyDictionary<string, UsageEntry> entries, double now)
    {
        string? best = null;
        var bestKey = 0.0;
        foreach (var slot in candidates)
        {
            var e = entries.GetValueOrDefault(slot) ?? new UsageEntry();
            if (!string.IsNullOrEmpty(e.Sentinel) || e.TokenDead() || e.InBackoff(now) || e.Held(now)) continue;
            if (e.NextPollAt is { } next && now < next && !PlanOversleepsInterval(e, now)) continue;
            var key = Math.Max(e.FetchedAt ?? 0.0, e.LastAttemptAt ?? 0.0);
            if (best is null || key < bestKey) (best, bestKey) = (slot, key);
        }
        return best;
    }

    /// <summary>Wait after the failures-th consecutive failure (a 429's Retry-After is honoured with a margin).</summary>
    public static double BackoffS(long failures, double? retryAfterS = null, bool rateLimited = false)
    {
        var doubled = 30.0 * Math.Pow(2, Math.Min(Math.Max(failures, 1) - 1, 32));
        var wait = Math.Min(doubled, 600.0);
        if (retryAfterS is not { } r || r < 0) return wait;
        if (r == 0) return rateLimited ? Math.Min(Math.Max(wait, PollPolicy.EdgeBackoff), 600.0) : wait;
        var asked = r > 600 && rateLimited ? r + 900 : r;
        return Math.Max(Math.Min(asked, rateLimited ? 4500 : 3600), wait);
    }

    // ---- row helpers --------------------------------------------------------------------------

    private static double? Number(JsonNode? value) => value.Num() is { } n && double.IsFinite(n) ? n : null;

    /// <summary>int(value), 0 for what it refuses.</summary>
    private static long Whole(JsonNode? value)
    {
        if (value.Bool() is { } b) return b ? 1 : 0;
        if (value.Int() is { } i) return i;
        if (value.Num() is { } n) return double.IsFinite(n) && Math.Abs(n) < 9e18 ? (long)n : 0;
        return value.Str() is { } s && PyCompat.TryInt(s, out var parsed) ? parsed : 0;
    }

    private static JsonObject NewRow(Identity ident) => new()
    {
        ["email"] = ident.Email, ["organizationUuid"] = ident.OrgUuid ?? "", ["fetchedAt"] = null, ["lastGood"] = null,
        ["lastAttemptAt"] = null, ["claimId"] = null, ["claimUntil"] = 0.0, ["consecutiveFailures"] = 0,
        ["lastError"] = null, ["backoffUntil"] = null, ["nextPollAt"] = null, ["pollIntervalS"] = null,
        ["last429At"] = 0.0, ["authDeadStrikes"] = 0, ["struckFingerprint"] = null, ["rejectedFingerprint"] = null,
    };

    private static bool SameIdentity(JsonObject row, Identity ident)
    {
        var org = row.Get("organizationUuid");
        var same = org.Truthy() ? org.Str() == ident.OrgUuid : string.IsNullOrEmpty(ident.OrgUuid);
        return row.Get("email").Str() == ident.Email && same;
    }

    private static UsageEntry Entry(JsonObject row, double now, IReadOnlyList<string> models)
    {
        var fetched = Number(row.Get("fetchedAt"));
        var entry = new UsageEntry
        {
            LastGood = (row.Get("lastGood") as JsonObject)?.Clone(), FetchedAt = fetched,
            AgeS = fetched is { } at ? Math.Max(0.0, now - at) : null,
            LastAttemptAt = Number(row.Get("lastAttemptAt")),
            ConsecutiveFailures = Whole(row.Get("consecutiveFailures")),
            LastError = row.Get("lastError").Str(), BackoffUntil = Number(row.Get("backoffUntil")),
            NextPollAt = Number(row.Get("nextPollAt")), PollIntervalS = Number(row.Get("pollIntervalS")),
            Last429At = Number(row.Get("last429At")), AuthDeadStrikes = Whole(row.Get("authDeadStrikes")),
            StruckFingerprint = row.Get("struckFingerprint").Str(),
            RejectedFingerprint = row.Get("rejectedFingerprint").Str(),
            ClaimUntil = Number(row.Get("claimUntil")), HeldUntil = Number(row.Get("heldUntil")),
        };
        return entry with { TrustExtended = Trusted(entry, now, models) };
    }

    /// <summary>Old but deliberately so (failing, not yet due, leased or held) and still within a ceiling.</summary>
    private static bool Trusted(UsageEntry e, double now, IReadOnlyList<string> models)
    {
        if (e.LastGood is null || e.AgeS is not { } age || age <= StaleOkS) return false;
        if (!(e.ConsecutiveFailures > 0 || now < e.NextPollAt || e.Claimed(now) || e.Held(now))) return false;
        if (e.LastError != "http-429") return age <= TrustMaxAgeS;
        // A 429 only throttles polling, and usage within a window only grows: the reading is a lower bound
        // until the soonest relevant window resets.
        var limit = e.FetchedAt!.Value + RateLimitTrustMaxAgeS;
        foreach (var (_, window) in PollPolicy.RelevantWindows(e.LastGood, models))
            if (PollPolicy.ParseResetTs(window.Get("resets_at")) is { } reset) limit = Math.Min(limit, reset);
        return now < limit;
    }

    // ---- persistence --------------------------------------------------------------------------

    /// <summary>slot to row; empty for a missing, unreadable or unknown file.</summary>
    private JsonObject Load()
    {
        var rows = new JsonObject();
        JsonNode? data;
        try { data = PyJson.Parse(FsUtil.ReadTextWithRetry(FilePath)); }
        catch (Exception e) when (Errors.IsOs(e) || e is ValueError) { return rows; }
        if (data.Get("schemaVersion").Num() != SchemaVersion || data.Get("accounts") is not JsonObject accounts) return rows;
        foreach (var (slot, row) in accounts.ToList())
            if (row is JsonObject o)
            {
                accounts.Remove(slot);
                rows[slot] = o;
            }
        return rows;
    }

    /// <summary>Locked read-modify-write; the file is rewritten only if the rows changed.</summary>
    private T Locked<T>(Func<JsonObject, T> change)
    {
        FsUtil.MakeDirs(CacheDir);
        using var held = new FileLock(Paths.Join(CacheDir, ".usage.lock")).Enter();
        var rows = Load();
        var before = PyJson.Dumps(rows, sortKeys: true);
        var result = change(rows);
        if (PyJson.Dumps(rows, sortKeys: true) != before)
            Settings.AtomicWriteJson(FilePath, new JsonObject { ["schemaVersion"] = SchemaVersion, ["accounts"] = rows });
        return result;
    }

    private static JsonObject? Matching(JsonObject rows, string slot, Identity ident) =>
        rows.Get(slot) is JsonObject row && SameIdentity(row, ident) ? row : null;

    private static JsonObject Add(JsonObject rows, string slot, Identity ident)
    {
        var row = NewRow(ident);
        rows[slot] = row;
        return row;
    }

    // ---- reads ----------------------------------------------------------------------------------

    /// <summary>Read model per slot; a row that belongs to another identity reads as empty.</summary>
    public Dictionary<string, UsageEntry> Entries(IReadOnlyDictionary<string, Identity> identities, IReadOnlyList<string>? models = null)
    {
        var now = Clock();
        var rows = Load();
        var result = new Dictionary<string, UsageEntry>();
        foreach (var (slot, ident) in identities)
            result[slot] = Matching(rows, slot, ident) is { } row ? Entry(row, now, models ?? []) : new UsageEntry();
        return result;
    }

    // ---- leasing --------------------------------------------------------------------------------

    private static string Stamp(JsonObject row, double now)
    {
        var claim = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        row["lastAttemptAt"] = now;
        row["claimId"] = claim;
        row["claimUntil"] = now + ClaimTtlS;
        return claim;
    }

    /// <summary>Lease slots unconditionally (for callers that decided eligibility elsewhere): slot to claim id.</summary>
    public Dictionary<string, string> Claim(IEnumerable<string> nums, IReadOnlyDictionary<string, Identity> identities)
    {
        var now = Clock();
        return Locked(rows =>
        {
            var won = new Dictionary<string, string>();
            foreach (var slot in nums)
                if (identities.TryGetValue(slot, out var ident))
                    won[slot] = Stamp(Matching(rows, slot, ident) ?? Add(rows, slot, ident), now);
            return won;
        });
    }

    /// <summary>
    /// Atomically pick the slots worth fetching now and lease them. Never eligible: quarantined, backing
    /// off, held or leased. respectPlans: stale AND poll-due. Not respectPlans: poll-due OR stale; with
    /// repairOverslept, due, or stale with no plan or an overslept one. ttlWins (list --refresh): stale alone.
    /// </summary>
    public Dictionary<string, string> Reserve(IEnumerable<string> nums, IReadOnlyDictionary<string, Identity> identities,
        bool respectPlans = true, bool repairOverslept = false, bool ttlWins = false)
    {
        var now = Clock();
        return Locked(rows =>
        {
            var won = new Dictionary<string, string>();
            foreach (var slot in nums)
            {
                if (!identities.TryGetValue(slot, out var ident)) continue;
                var row = Matching(rows, slot, ident);
                if (row is not null && !MayFetch(Entry(row, now, []), now, respectPlans, repairOverslept, ttlWins)) continue;
                won[slot] = Stamp(row ?? Add(rows, slot, ident), now);
            }
            return won;
        });
    }

    private static bool MayFetch(UsageEntry e, double now, bool respectPlans, bool repairOverslept, bool ttlWins)
    {
        if (e.AuthDeadStrikes >= AuthDeadStrikes || e.InBackoff(now) || e.Held(now) || e.Claimed(now)) return false;
        var stale = !e.Fresh(now);
        var overslept = PlanOversleepsInterval(e, now);
        if (respectPlans) return stale && (e.NextPollAt is null || now >= e.NextPollAt || overslept);
        if (ttlWins) return stale;
        var due = now >= e.NextPollAt;
        return repairOverslept ? due || (stale && (e.NextPollAt is null || overslept)) : due || stale;
    }

    // ---- writes ---------------------------------------------------------------------------------

    /// <summary>
    /// Merge fetch outcomes; returns the slots accepted. With claims an outcome applies only while the row
    /// still carries the caller's lease (a late writer is dropped); without, it yields to any live lease.
    /// </summary>
    public HashSet<string> Record(IReadOnlyDictionary<string, FetchRecord> outcomes, IReadOnlyDictionary<string, Identity> identities,
        IReadOnlyDictionary<string, string>? claims = null, IReadOnlyDictionary<string, (double NextPollAt, double Interval)>? plans = null)
    {
        var now = Clock();
        return Locked(rows =>
        {
            var accepted = new HashSet<string>();
            foreach (var (slot, outcome) in outcomes)
            {
                if (!identities.TryGetValue(slot, out var ident)) continue;
                var row = Matching(rows, slot, ident);
                if (claims is not null)
                {
                    if (row is null || claims.GetValueOrDefault(slot) is not { Length: > 0 } claim || row.Get("claimId").Str() != claim)
                        continue;
                }
                else if (row is not null && (Number(row.Get("claimUntil")) ?? 0.0) > now) continue;
                (double NextPollAt, double Interval)? plan = plans is not null && plans.TryGetValue(slot, out var p) ? p : null;
                Apply(row ?? Add(rows, slot, ident), outcome, plan, now);
                accepted.Add(slot);
            }
            return accepted;
        });
    }

    /// <summary>The planner's whole-number constants are ints in Python, and are written as such.</summary>
    private static JsonNode PlannedInterval(double seconds) =>
        seconds is PollPolicy.UrgentInterval or PollPolicy.MinInterval or PollPolicy.ActiveMaxInterval
            or PollPolicy.Post429MinInterval or PollPolicy.ExhaustedInterval or PollPolicy.Post429MaxInterval
            ? JsonValue.Create((long)seconds) : JsonValue.Create(seconds);

    private static void Apply(JsonObject row, FetchRecord outcome, (double NextPollAt, double Interval)? plan, double now)
    {
        row["claimId"] = null;
        row["claimUntil"] = 0.0;
        if (outcome.Sentinel is not null)
        {
            if (!string.IsNullOrEmpty(outcome.RejectedFp)) row["rejectedFingerprint"] = outcome.RejectedFp;
            return;
        }
        if (outcome.Error is { } error) // stale-on-error: lastGood and fetchedAt stay
        {
            var failures = Whole(row.Get("consecutiveFailures")) + 1;
            var limited = error == "http-429";
            row["lastAttemptAt"] = now;
            row["consecutiveFailures"] = failures;
            row["lastError"] = error;
            row["backoffUntil"] = now + BackoffS(failures, outcome.RetryAfterS, limited);
            if (limited) row["last429At"] = now;
            if (PermanentAuthErrors.Contains(error))
            {
                row["authDeadStrikes"] = Whole(row.Get("authDeadStrikes")) + 1;
                row["struckFingerprint"] = outcome.StruckFp;
            }
            return;
        }
        row["lastAttemptAt"] = now;
        row["fetchedAt"] = now;
        row["lastGood"] = outcome.Usage?.Clone();
        row["consecutiveFailures"] = 0;
        row["lastError"] = null;
        row["backoffUntil"] = null;
        row["rejectedFingerprint"] = null;
        row["authDeadStrikes"] = 0;
        if (plan is var (next, interval))
        {
            row["nextPollAt"] = next;
            row["pollIntervalS"] = PlannedInterval(interval);
        }
    }

    /// <summary>Write (next_poll_at, interval) plans directly (rows that do not exist are left alone).</summary>
    public void SetPollPlan(IReadOnlyDictionary<string, (double NextPollAt, double Interval)> plans,
        IReadOnlyDictionary<string, Identity> identities) => Locked(rows =>
    {
        foreach (var (slot, (next, interval)) in plans)
            if (identities.TryGetValue(slot, out var ident) && Matching(rows, slot, ident) is { } row)
            {
                row["nextPollAt"] = next;
                row["pollIntervalS"] = interval;
            }
        return true;
    });

    /// <summary>Forget a quarantine (after login/add/import refreshed the slot).</summary>
    public void ClearDeadToken(IEnumerable<string> nums, IReadOnlyDictionary<string, Identity> identities) => Locked(rows =>
    {
        foreach (var slot in nums)
            if (identities.TryGetValue(slot, out var ident) && Matching(rows, slot, ident) is { } row)
            {
                row["authDeadStrikes"] = 0;
                row["struckFingerprint"] = null;
                row["consecutiveFailures"] = 0;
                row["lastError"] = null;
                row["backoffUntil"] = null;
                row["claimId"] = null;
                row["claimUntil"] = 0.0;
            }
        return true;
    });

    /// <summary>
    /// Take readings measured elsewhere: slot to (usage, age_s); a newer local one is kept. holdS: null
    /// leaves any hold alone, 0 lifts it, above 0 holds fetching until the soonest of now + holdS, the
    /// stored reading's age ceiling and its earliest window reset.
    /// </summary>
    public HashSet<string> Adopt(IReadOnlyDictionary<string, (JsonObject Usage, double AgeS)> readings,
        IReadOnlyDictionary<string, Identity> identities, double? holdS = null)
    {
        var now = Clock();
        return Locked(rows =>
        {
            var replaced = new HashSet<string>();
            foreach (var (slot, (usage, age)) in readings)
            {
                if (!identities.TryGetValue(slot, out var ident)) continue;
                var row = Matching(rows, slot, ident) ?? Add(rows, slot, ident);
                var fetched = now - Math.Max(0.0, age);
                if (Number(row.Get("fetchedAt")) is not { } stored || fetched > stored)
                {
                    row["lastGood"] = usage.Clone();
                    row["fetchedAt"] = fetched;
                    replaced.Add(slot);
                }
                if (holdS is { } hold) SetHold(row, hold, now);
            }
            return replaced;
        });
    }

    private static void SetHold(JsonObject row, double holdS, double now)
    {
        var until = holdS > 0 ? now + holdS : 0.0;
        if (holdS > 0)
        {
            if (Number(row.Get("fetchedAt")) is { } stored) until = Math.Min(until, stored + HoldMaxAgeS);
            foreach (var (_, window) in PollPolicy.RelevantWindows(row.Get("lastGood"), ["all"]))
                if (PollPolicy.ParseResetTs(window.Get("resets_at")) is { } reset) until = Math.Min(until, reset);
        }
        if (until > now) row["heldUntil"] = until;
        else row.Remove("heldUntil");
    }
}
