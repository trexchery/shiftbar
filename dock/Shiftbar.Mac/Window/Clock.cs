using System.Diagnostics;

namespace Shiftbar.Mac;

/// The time, in seconds. A test or a recording sets its own.
internal static class Clock
{
    public static Func<double> Steady = () => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
    /// Since 1970.
    public static Func<double> Wall = () => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
}
