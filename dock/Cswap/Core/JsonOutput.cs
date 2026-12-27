// json_output.py: the --json contract (schema version 1). Field names are camelCase and additive; keys that
// are empty, false or unknown are omitted where the spec says so. The tray (dock/Shiftbar/Models.cs) reads
// these documents.
//
// A "decision value" (usage_entry) is a JsonObject (the usage), a string (one of the Usage... sentinels) or
// null. Objects passed in are copied, never attached.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Cswap;

internal static class JsonOutput
{
    public const int SchemaVersion = 1;

    public const string UsageNoCredentials = "no credentials";
    public const string UsageTokenExpired = "token expired";
    public const string UsageApiKey = "api key";
    public const string UsageKeychainUnavailable = "keychain unavailable";
    public const string UsageReloginRequired = "re-login needed";
    public const string UsageForeignCredential = "foreign credential";

    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    private static string StatusOf(string sentinel) => sentinel switch
    {
        UsageTokenExpired => "token_expired",
        UsageApiKey => "api_key",
        UsageKeychainUnavailable => "keychain_unavailable",
        UsageReloginRequired => "relogin_required",
        UsageForeignCredential => "foreign_credential",
        _ => "no_credentials",
    };

    /// <summary>The document as printed: indented (2) by default, one line when compact.</summary>
    public static string Dumps(JsonNode? payload, bool compact = false) =>
        compact ? PyJson.Dumps(payload, compact: true) : PyJson.Dumps(payload, indent: 2);

    public static JsonObject ErrorEnvelope(Exception e) => ErrorEnvelope(Errors.PyName(e), e.Message);

    public static JsonObject ErrorEnvelope(string type, string message) => new()
    {
        ["schemaVersion"] = SchemaVersion,
        ["error"] = new JsonObject { ["type"] = type, ["message"] = message },
    };

    public static JsonObject AccountRef(long? number, string? email) => new() { ["number"] = number, ["email"] = email };

    /// <summary>Epoch seconds to YYYY-MM-DDTHH:MM:SSZ (UTC, seconds floored).</summary>
    public static string IsoZ(double ts) =>
        PyCompat.UtcFromUnix(ts).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // ---- usage object ----------------------------------------------------------------------

    private static string Countdown(double reset, double now)
    {
        var minutes = (long)Math.Max(0, Math.Floor((reset - now) / 60));
        var days = minutes / 1440;
        var rest = minutes % 1440;
        var hours = rest / 60;
        var mins = rest % 60;
        if (days != 0) return $"{days}d {hours}h";
        return hours != 0 ? $"{hours}h {mins}m" : $"{mins}m";
    }

    private static string Clock(double reset, double now)
    {
        var at = PyCompat.LocalFromUnix(reset);
        var time = at.ToString("HH:mm", CultureInfo.InvariantCulture);
        return at.Date == PyCompat.LocalFromUnix(now).Date ? time : $"{Months[at.Month - 1]} {at.Day} {time}";
    }

    /// <summary>resetsAt (raw), plus countdown/clock recomputed from it, else the fetch-time strings.</summary>
    public static JsonObject ResetFields(JsonNode? source, double now)
    {
        var result = new JsonObject();
        var resets = source.Get("resets_at");
        if (resets.Truthy()) result["resetsAt"] = resets!.DeepClone();
        if (PollPolicy.ParseResetTs(resets) is { } reset)
        {
            result["countdown"] = Countdown(reset, now);
            result["clock"] = Clock(reset, now);
        }
        else
            foreach (var key in new[] { "countdown", "clock" })
                if (source.Get(key).Str() is { } text) result[key] = text;
        return result;
    }

    private static void PaceFields(JsonObject into, JsonNode? source, double? fetchedAt)
    {
        var pace = Pace.ComputePace(source, fetchedAt);
        if (pace is null) return;
        into["expectedPct"] = PyCompat.Round(pace.Expected, 1);
        into["aheadOfPace"] = pace.Ahead;
        if (Pace.ProjectedExhaustionTs(pace, fetchedAt!.Value) is { } eta) into["projectedExhaustionAt"] = IsoZ(eta);
        if (Pace.WillLastToReset(pace) is { } lasts) into["willLastToReset"] = lasts;
    }

    /// <summary>Internal usage dict to the JSON usage object. Pace fields need fetchedAt (weekly windows only).</summary>
    public static JsonObject UsageToJson(JsonNode? usage, double? fetchedAt = null, double? now = null)
    {
        var at = now ?? Sys.Time();
        var result = new JsonObject();
        if (usage is not JsonObject u) return result;

        JsonObject Window(JsonNode? source, bool weekly, JsonObject into)
        {
            var src = source as JsonObject;
            into["pct"] = src is not null && src.TryGetPropertyValue("pct", out var pct) ? pct?.DeepClone() : JsonValue.Create(0.0);
            foreach (var (k, v) in ResetFields(source, at)) into[k] = v?.DeepClone();
            if (weekly) PaceFields(into, source, fetchedAt);
            return into;
        }

        if (u.Get("five_hour") is JsonObject five) result["fiveHour"] = Window(five, false, new JsonObject());
        if (u.Get("seven_day") is JsonObject seven) result["sevenDay"] = Window(seven, true, new JsonObject());
        if (u.Get("spend") is JsonObject spend && spend.Has("used") && spend.Has("limit") && spend.Has("pct"))
        {
            var entry = new JsonObject
            {
                ["used"] = spend.Get("used")?.DeepClone(),
                ["limit"] = spend.Get("limit")?.DeepClone(),
                ["pct"] = spend.Get("pct")?.DeepClone(),
                ["currency"] = spend.Get("currency").Truthy() ? spend.Get("currency")!.DeepClone() : "USD",
            };
            foreach (var (k, v) in ResetFields(spend, at)) entry[k] = v?.DeepClone();
            result["spend"] = entry;
        }
        if (u.Get("scoped") is JsonArray items)
        {
            var scoped = new JsonArray();
            foreach (var item in items.OfType<JsonObject>())
                scoped.Add((JsonNode)Window(item, true, new JsonObject { ["name"] = item.Get("name")?.DeepClone() }));
            if (scoped.Count > 0) result["scoped"] = scoped;
        }
        return result;
    }

    private static bool Finite(JsonNode? value) => value.Num() is { } n && double.IsFinite(n);

    /// <summary>
    /// Inverse of UsageToJson for import-usage; ValueError (with the field path) on bad input. Keeps only
    /// what was measured; countdown/clock are rebuilt from the reset time.
    /// </summary>
    public static JsonObject UsageFromJson(JsonNode? obj)
    {
        var now = Sys.Time();

        JsonObject Window(JsonNode? source, string path)
        {
            if (source is not JsonObject src) throw new ValueError($"{path} must be an object");
            var pct = src.Get("pct");
            if (!Finite(pct) || pct.Num() < 0) throw new ValueError($"{path}.pct must be a finite non-negative number");
            var result = new JsonObject { ["pct"] = pct.Num()!.Value };
            var reset = src.Get("resetsAt");
            if (reset is not null)
            {
                if (reset.Str() is not { } text) throw new ValueError($"{path}.resetsAt must be an ISO-8601 string");
                if (PollPolicy.ParseResetTs(text) is not { } ts)
                    throw new ValueError($"{path}.resetsAt is not an ISO-8601 time: {PyCompat.Repr(text)}");
                result["resets_at"] = text;
                result["countdown"] = Countdown(ts, now);
                result["clock"] = Clock(ts, now);
            }
            return result;
        }

        if (obj is not JsonObject root) throw new ValueError("usage must be an object");
        var usage = new JsonObject();
        foreach (var (key, name) in new[] { ("fiveHour", "five_hour"), ("sevenDay", "seven_day") })
            if (root.Has(key)) usage[name] = Window(root.Get(key), $"usage.{key}");
        if (root.Has("spend"))
        {
            var src = root.Get("spend");
            var window = Window(src, "usage.spend");
            foreach (var key in new[] { "used", "limit" })
                if (!Finite(src.Get(key))) throw new ValueError($"usage.spend.{key} must be a finite number");
            if (src.Get("currency").Str() is not { } currency) throw new ValueError("usage.spend.currency must be a string");
            var spend = new JsonObject
            {
                ["used"] = src.Get("used")!.DeepClone(), ["limit"] = src.Get("limit")!.DeepClone(), ["currency"] = currency,
            };
            foreach (var (k, v) in window) spend[k] = v?.DeepClone();
            usage["spend"] = spend;
        }
        if (root.Has("scoped"))
        {
            if (root.Get("scoped") is not JsonArray items) throw new ValueError("usage.scoped must be a list");
            var scoped = new JsonArray();
            for (var i = 0; i < items.Count; i++)
            {
                var path = $"usage.scoped[{i}]";
                var window = Window(items[i], path);
                if (items[i].Get("name").Str() is not { Length: > 0 } name)
                    throw new ValueError($"{path}.name must be a non-empty string");
                var entry = new JsonObject { ["name"] = name };
                foreach (var (k, v) in window) entry[k] = v?.DeepClone();
                scoped.Add((JsonNode)entry);
            }
            if (scoped.Count > 0) usage["scoped"] = scoped;
        }
        if (usage.Count == 0) throw new ValueError("usage carries no windows");
        return usage;
    }

    // ---- account rows ------------------------------------------------------------------------

    /// <summary>(usageStatus, usage) for a decision value.</summary>
    public static (string Status, JsonObject? Usage) UsageFields(object? entry, double? fetchedAt = null, double? now = null) =>
        entry switch
        {
            JsonObject usage => ("ok", UsageToJson(usage, fetchedAt, now)),
            string sentinel => (StatusOf(sentinel), null),
            _ => ("unavailable", null),
        };

    /// <summary>usageFetchedAt / usageAgeSeconds for a reading that is served as usage.</summary>
    public static JsonObject UsageFreshnessFields(double? fetchedAt, double? ageS, double? now = null)
    {
        if (fetchedAt is not { } at) return new JsonObject();
        var age = ageS ?? Math.Max(0.0, (now ?? Sys.Time()) - at);
        return new JsonObject { ["usageFetchedAt"] = IsoZ(at), ["usageAgeSeconds"] = PyCompat.Round(age, 1) };
    }

    /// <summary>Greyed-out older reading (any age), with pace computed at its own fetch time.</summary>
    public static JsonObject LastGoodUsageFields(JsonNode? usage, double? fetchedAt, double? ageS, double? now = null)
    {
        if (usage is not JsonObject || fetchedAt is not { } at) return new JsonObject();
        var age = ageS ?? Math.Max(0.0, (now ?? Sys.Time()) - at);
        return new JsonObject
        {
            ["lastGoodUsage"] = UsageToJson(usage, at, now),
            ["lastGoodFetchedAt"] = IsoZ(at),
            ["lastGoodAgeSeconds"] = PyCompat.Round(age, 1),
        };
    }

    /// <summary>Why an unavailable row has no reading; usageRetryAt only while the backoff is live.</summary>
    public static JsonObject UsageFailureFields(string status, string? lastError, double? backoffUntil, double? now = null)
    {
        var result = new JsonObject();
        if (status != "unavailable" || string.IsNullOrEmpty(lastError)) return result;
        result["usageError"] = lastError;
        if (backoffUntil is { } until && until > (now ?? Sys.Time())) result["usageRetryAt"] = IsoZ(until);
        return result;
    }

    private static void Merge(JsonObject into, JsonObject from)
    {
        foreach (var (k, v) in from) into[k] = v?.DeepClone();
    }

    private static void UsageBlock(JsonObject row, object? entry, double? fetchedAt, double? ageS, JsonNode? lastGood,
        string? lastError, double? backoffUntil, double? now)
    {
        var (status, usage) = UsageFields(entry, fetchedAt, now);
        row["usageStatus"] = status;
        row["usage"] = usage;
        if (usage is not null) Merge(row, UsageFreshnessFields(fetchedAt, ageS, now));
        else
        {
            Merge(row, LastGoodUsageFields(lastGood, fetchedAt, ageS, now));
            Merge(row, UsageFailureFields(status, lastError, backoffUntil, now));
        }
    }

    /// <summary>ISO-Z for a stored refreshTokenExpiresAt (epoch ms), or a ready-made string.</summary>
    private static string? LoginExpiry(JsonNode? value)
    {
        if (value.Str() is { } s) return s.Length > 0 ? s : null;
        return Finite(value) && value.Num() > 0 ? IsoZ(value.Num()!.Value / 1000) : null;
    }

    /// <summary>One Claude account in list --json.</summary>
    public static JsonObject AccountRow(long number, string email, string? orgName, string? orgUuid, bool active,
        object? usageEntry, double? usageFetchedAt = null, double? usageAgeS = null, JsonNode? lastGoodUsage = null,
        string? lastError = null, double? backoffUntil = null, string? alias = "", bool disabled = false,
        JsonNode? loginExpiresAt = null, double? now = null)
    {
        var row = new JsonObject
        {
            ["number"] = number, ["email"] = email, ["organizationName"] = orgName ?? "",
            ["organizationUuid"] = orgUuid ?? "", ["isOrganization"] = !string.IsNullOrEmpty(orgUuid), ["active"] = active,
        };
        UsageBlock(row, usageEntry, usageFetchedAt, usageAgeS, lastGoodUsage, lastError, backoffUntil, now);
        if (!string.IsNullOrEmpty(alias)) row["alias"] = alias;
        if (disabled) row["disabled"] = true;
        if (LoginExpiry(loginExpiresAt) is { } expiry) row["loginExpiresAt"] = expiry;
        return row;
    }

    /// <summary>The active object of a managed status --json.</summary>
    public static JsonObject StatusActive(long number, string email, string? orgName, string? orgUuid, object? usageEntry,
        double? usageFetchedAt = null, double? usageAgeS = null, JsonNode? lastGoodUsage = null, string? lastError = null,
        double? backoffUntil = null, string? alias = "", double? now = null)
    {
        var row = new JsonObject
        {
            ["number"] = number, ["email"] = email, ["organizationName"] = orgName ?? "",
            ["organizationUuid"] = orgUuid ?? "", ["isOrganization"] = !string.IsNullOrEmpty(orgUuid), ["managed"] = true,
        };
        UsageBlock(row, usageEntry, usageFetchedAt, usageAgeS, lastGoodUsage, lastError, backoffUntil, now);
        if (!string.IsNullOrEmpty(alias)) row["alias"] = alias;
        return row;
    }

    /// <summary>Root of list --json; the diagnostic lists appear only when non-empty.</summary>
    public static JsonObject ListPayload(long? activeNumber, IEnumerable<JsonObject> accounts,
        IReadOnlyCollection<string>? duplicateWarnings = null, IReadOnlyCollection<string>? unclaimed = null)
    {
        var result = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion, ["activeAccountNumber"] = activeNumber, ["accounts"] = PyJson.Arr(accounts),
        };
        if (duplicateWarnings is { Count: > 0 }) result["duplicateAccountWarnings"] = PyJson.Strings(duplicateWarnings);
        if (unclaimed is { Count: > 0 }) result["unclaimedCredentials"] = PyJson.Strings(unclaimed.Order(CodePointOrder.Instance));
        return result;
    }

    public static JsonObject StatusPayload(JsonObject? active, int? totalManaged = null)
    {
        var result = new JsonObject { ["schemaVersion"] = SchemaVersion, ["active"] = active };
        if (totalManaged is { } total) result["totalManagedAccounts"] = total;
        return result;
    }

    /// <summary>Result of a switch or a no-op; switched means the account changed, not that a write happened.</summary>
    public static JsonObject SwitchPayload(JsonObject? from, JsonObject? to, string strategy, string? reason, string message,
        IEnumerable<string>? warnings = null) => new()
    {
        ["schemaVersion"] = SchemaVersion, ["switched"] = !PyJson.Same(from, to), ["from"] = from?.DeepClone(),
        ["to"] = to?.DeepClone(), ["strategy"] = strategy, ["reason"] = reason, ["message"] = message,
        ["warnings"] = PyJson.Strings(warnings ?? []),
    };
}
