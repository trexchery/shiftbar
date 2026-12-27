// poll_policy.py: when to poll next, how to read a usage dict's windows, and the pacer between requests.
using System.Text.Json.Nodes;

namespace Cswap;

internal static class PollPolicy
{
    // Plan constants (seconds unless noted).
    public const double ServeTtlS = 180; // a reading younger than this is served without a fetch
    public const double MinInterval = 180;
    public const double UrgentInterval = 60;
    public const double ActiveMaxInterval = 300;
    public const double CandidateDefaultInterval = 300;
    public const double CandidateMaxInterval = 600;
    public const double ExhaustedInterval = 600;
    public const double ExhaustedIntervalS = ExhaustedInterval;
    public const double MovementDeltaPct = 1.0;
    public const double JitterFrac = 0.1;
    public const double Post429MinInterval = 360;
    public const double Recent429Window = 3600;
    public const double Post429BackoffMult = 1.5;
    public const double Post429MaxInterval = 1800;
    public const double EdgeBackoff = 300; // probe floor when the endpoint answers 429 with Retry-After 0
    public const double EscalationMarginPct = 15;
    public const double ResetSlack = 60;
    public const double UsageSpreadMaxS = 30;

    /// <summary>ISO-8601 reset time (Z accepted; naive means local) to epoch seconds, null on garbage.</summary>
    public static double? ParseResetTs(JsonNode? value) => value.Str() is { } s ? ParseResetTs(s) : null;
    public static double? ParseResetTs(string? value) => value is null ? null : PyCompat.FromIsoFormat(value.Trim())?.Timestamp;

    /// <summary>(label, window) for 5h, 7d and the scoped windows named in models ("all" = every one).</summary>
    public static List<(string Label, JsonObject Window)> RelevantWindows(JsonNode? usage, IEnumerable<string>? models = null)
    {
        var found = new List<(string, JsonNode?)>();
        if (usage is not JsonObject u) return [];
        var wanted = (models ?? []).Select(PyCompat.CaseFold).ToHashSet();
        found.Add(("5h", u.Get("five_hour")));
        found.Add(("7d", u.Get("seven_day")));
        if (u.Get("scoped") is JsonArray scoped)
            foreach (var item in scoped.OfType<JsonObject>())
            {
                var name = item.Has("name") ? PyStr(item.Get("name")) : "";
                if (wanted.Contains("all") || wanted.Contains(PyCompat.CaseFold(name)))
                    found.Add((PyStr(item.Get("name")), item));
            }
        var result = new List<(string, JsonObject)>();
        foreach (var (label, w) in found)
            if (w is JsonObject window && window.Get("pct").Num() is not null)
                result.Add((label, window));
        return result;
    }

    private static string PyStr(JsonNode? node) => node.Str() ?? PyCompat.Repr(node);

    /// <summary>Highest utilisation over the relevant windows (null when there are none).</summary>
    public static double? BindingPct(JsonNode? usage, IEnumerable<string>? models = null)
    {
        var windows = RelevantWindows(usage, models);
        return windows.Count == 0 ? null : windows.Max(w => w.Window.Get("pct").Num()!.Value);
    }

    /// <summary>100 minus the binding utilisation; null when unknown.</summary>
    public static double? AccountHeadroom(JsonNode? usage, IEnumerable<string>? models = null) =>
        BindingPct(usage, models) is { } pct ? 100.0 - pct : null;

    /// <summary>Epoch when the last of the windows at >= 100% resets.</summary>
    public static double? LimitingResetTs(JsonNode? usage, IEnumerable<string>? models = null) =>
        RelevantWindows(usage, models).Where(w => w.Window.Get("pct").Num() >= 100)
            .Select(w => ParseResetTs(w.Window.Get("resets_at"))).Where(r => r is not null).Max();

    /// <summary>Soonest reset after now among the relevant windows.</summary>
    public static double? EarliestFutureResetTs(JsonNode? usage, IEnumerable<string>? models, double now) =>
        RelevantWindows(usage, models).Select(w => ParseResetTs(w.Window.Get("resets_at")))
            .Where(r => r is not null && r > now).Min();

    /// <summary>(next_poll_at, interval) for an account that was just fetched successfully.</summary>
    public static (double NextPollAt, double Interval) PlanAfterFetch(double? prevInterval, JsonNode? prevUsage,
        JsonNode? newUsage, bool isActive, double threshold, IReadOnlyCollection<string> models, bool recent429,
        double now, Func<double>? rng = null)
    {
        rng ??= Sys.World.Random.NextDouble;
        var fallback = isActive ? MinInterval : CandidateDefaultInterval;
        var ceiling = isActive ? ActiveMaxInterval : CandidateMaxInterval;
        var start = prevInterval is { } p && p != 0 ? p : fallback;
        var oldPct = BindingPct(prevUsage, models);
        var newPct = BindingPct(newUsage, models);

        var moving = false;
        double interval;
        if (oldPct is null || newPct is null) interval = fallback;
        else if (Math.Abs(newPct.Value - oldPct.Value) >= MovementDeltaPct)
        {
            moving = true;
            interval = Math.Max(MinInterval, start / 2);
        }
        else interval = Math.Min(ceiling, Math.Max(MinInterval, 1.5 * start));

        if (isActive && moving && !recent429 && newPct >= threshold - EscalationMarginPct) interval = UrgentInterval;
        if (recent429)
            interval = Math.Min(Post429MaxInterval, Math.Max(interval, Math.Max(Post429BackoffMult * start, Post429MinInterval)));
        var exhausted = newPct is >= 100;
        if (exhausted) interval = Math.Max(interval, ExhaustedInterval);

        var next = now + interval * (1 + JitterFrac * (2 * rng() - 1));
        double? cap;
        if (exhausted)
        {
            var reset = LimitingResetTs(newUsage, models);
            cap = reset is { } r && r > now ? r : null;
        }
        else cap = EarliestFutureResetTs(newUsage, models, now);
        if (cap is { } c) next = Math.Min(next, c + ResetSlack);
        return (next, interval);
    }

    /// <summary>A random pause before a request (0 when gaps are disabled).</summary>
    public static double UsageGap() => Sys.World.UsageGapS is [var low, var high] ? Sys.Uniform(low, high) : 0.0;

    /// <summary>
    /// Invoke right before each request of a sequential pass: the first call returns at once, later ones
    /// sleep a random gap, the pass's total capped at UsageSpreadMaxS.
    /// </summary>
    public static Action Pacer()
    {
        var calls = 0;
        var slept = 0.0;
        return () =>
        {
            if (++calls == 1) return;
            var gap = Math.Min(UsageGap(), UsageSpreadMaxS - slept);
            if (gap > 0)
            {
                slept += gap;
                Sys.Sleep(gap);
            }
        };
    }
}
