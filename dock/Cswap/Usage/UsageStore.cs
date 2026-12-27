// usage_store.py: usage readings, their poll plans and backoffs, shared by every surface.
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

    public bool Fresh(double now, double ttl = UsageStore.ServeTtlS) => throw new NotImplementedException();
    public bool InBackoff(double now) => throw new NotImplementedException();
    public bool Held(double now) => throw new NotImplementedException();
    public bool Claimed(double now) => throw new NotImplementedException();
    public bool Recent429(double now) => throw new NotImplementedException();
    public bool TokenDead(long threshold = UsageStore.AuthDeadStrikes, string? storedFp = null) => throw new NotImplementedException();
    /// <summary>Sentinel (string), else LastGood while young enough to act on, else null.</summary>
    public object? DecisionValue() => throw new NotImplementedException();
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

    public string CacheDir { get; } = cacheDir;
    public Func<double> Clock { get; set; } = clock ?? Sys.Time;

    public static UsageEntry WithSentinel(UsageEntry entry, string? sentinel) => entry with { Sentinel = sentinel };
    /// <summary>A stored next-poll far beyond what the planner can produce.</summary>
    public static bool PlanOversleepsInterval(UsageEntry entry, double now) => throw new NotImplementedException();
    /// <summary>The one candidate to fetch next: stalest first, never-seen first; null if none is due.</summary>
    public static string? DueCandidate(IEnumerable<string> candidates, IReadOnlyDictionary<string, UsageEntry> entries, double now) =>
        throw new NotImplementedException();
    public static double BackoffS(long failures, double? retryAfterS = null, bool rateLimited = false) => throw new NotImplementedException();

    public Dictionary<string, UsageEntry> Entries(IReadOnlyDictionary<string, Identity> identities, IReadOnlyList<string>? models = null) =>
        throw new NotImplementedException();
    /// <summary>Lease slots unconditionally: slot to claim id.</summary>
    public Dictionary<string, string> Claim(IEnumerable<string> nums, IReadOnlyDictionary<string, Identity> identities) =>
        throw new NotImplementedException();
    public Dictionary<string, string> Reserve(IEnumerable<string> nums, IReadOnlyDictionary<string, Identity> identities,
        bool respectPlans = true, bool repairOverslept = false, bool ttlWins = false) => throw new NotImplementedException();
    /// <summary>Merge fetch outcomes; returns the slots accepted.</summary>
    public HashSet<string> Record(IReadOnlyDictionary<string, FetchRecord> outcomes, IReadOnlyDictionary<string, Identity> identities,
        IReadOnlyDictionary<string, string>? claims = null, IReadOnlyDictionary<string, (double NextPollAt, double Interval)>? plans = null) =>
        throw new NotImplementedException();
    public void SetPollPlan(IReadOnlyDictionary<string, (double NextPollAt, double Interval)> plans,
        IReadOnlyDictionary<string, Identity> identities) => throw new NotImplementedException();
    /// <summary>Forget a quarantine (after login/add/import refreshed the slot).</summary>
    public void ClearDeadToken(IEnumerable<string> nums, IReadOnlyDictionary<string, Identity> identities) => throw new NotImplementedException();
    /// <summary>Take readings measured elsewhere: slot to (usage, age_s); a newer local one is kept.</summary>
    public HashSet<string> Adopt(IReadOnlyDictionary<string, (JsonObject Usage, double AgeS)> readings,
        IReadOnlyDictionary<string, Identity> identities, double? holdS = null) => throw new NotImplementedException();
}
