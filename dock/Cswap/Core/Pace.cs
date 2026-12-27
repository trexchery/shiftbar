// pace.py: is a weekly window being used faster than an even spread across its week? The measurement time,
// not the wall clock, anchors every judgement.
using System.Text.Json.Nodes;

namespace Cswap;

/// <param name="Expected">Percent an even spread would have used by now.</param>
/// <param name="Actual">Percent actually used.</param>
/// <param name="Elapsed">Seconds into the current cycle.</param>
/// <param name="Ahead">At least AheadThresholdPct points over the expected line.</param>
internal sealed record PaceResult(double Expected, double Actual, double Elapsed, double Period, bool Ahead);

internal static class Pace
{
    public const double WeeklyPeriodS = 7 * 86400.0;
    public const double SuppressAfterResetS = 86400.0;
    public const double AheadThresholdPct = 15.0;

    public static PaceResult? ComputePace(JsonNode? window, double? fetchedAt, double period = WeeklyPeriodS,
        double suppress = SuppressAfterResetS, double aheadThreshold = AheadThresholdPct)
    {
        if (window is not JsonObject w || fetchedAt is not { } at || w.Get("pct").Num() is not { } pct || !double.IsFinite(pct))
            return null;
        if (PollPolicy.ParseResetTs(w.Get("resets_at")) is not { } reset) return null;
        var remaining = (reset - at) % period; // tolerates a reset time many cycles out of date
        if (remaining < 0) remaining += period;
        var elapsed = remaining == 0 ? 0.0 : period - remaining;
        if (elapsed < suppress) return null;
        var expected = Math.Min(100.0, 100.0 * elapsed / period);
        return new PaceResult(expected, pct, elapsed, period, pct - expected >= aheadThreshold);
    }

    /// <summary>Epoch at which the window hits 100% at the burn rate so far (null without a measurable rate).</summary>
    public static double? ProjectedExhaustionTs(PaceResult pace, double fetchedAt)
    {
        if (pace.Elapsed <= 0 || pace.Actual <= 0) return null;
        var left = 100.0 - pace.Actual;
        if (left <= 0) return fetchedAt;
        return fetchedAt + left / (pace.Actual / pace.Elapsed);
    }

    /// <summary>True when the current burn rate stays within 100% until the reset.</summary>
    public static bool? WillLastToReset(PaceResult pace)
    {
        if (pace.Actual <= 0) return true;
        if (pace.Elapsed <= 0) return null;
        return pace.Actual * pace.Period / pace.Elapsed <= 100.0;
    }
}
