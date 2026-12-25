namespace Shiftbar;

/// The flyout's Sessions list: pure helpers for what each row says, plus the row itself.
public static class Sessions
{
    /// Rows shown before the rest collapse into "+N more".
    public const int Shown = 5;

    /// The scan's stops laid over the live windows (same process, same session).
    public static List<LiveSession> Merge(IEnumerable<LiveSession> live, IEnumerable<StoppedSession> stops)
    {
        var byKey = stops.GroupBy(s => (s.Pid, s.SessionId)).ToDictionary(g => g.Key, g => g.First());
        return [.. live.Select(l => byKey.TryGetValue((l.Pid, l.SessionId), out var s) ? l with { Stop = s } : l)];
    }

    /// Stopped at a limit first, then the newest.
    public static List<LiveSession> Order(IEnumerable<LiveSession> sessions) =>
        [.. sessions.OrderByDescending(s => s.AtLimit).ThenByDescending(s => s.StartedUtc).ThenBy(s => s.SessionId, StringComparer.Ordinal)];

    public static string State(LiveSession s, DateTimeOffset now) => s switch
    {
        { AtLimit: true } => s.Stop!.Limit?.ResetsAt is { } r && r > now ? $"stopped at limit · resets {Format.When(r, now)}" : "stopped at limit",
        { Stop.Orphan: true } => "terminal closed",
        { Status: "busy" or "shell" } => "running",
        { Status: "idle" } => "idle",
        { Status: "waiting" } => "waiting for you",
        { Status.Length: > 0 } => s.Status,
        _ => "open",
    };

    /// "just now", "12m", "3h", "2d".
    public static string Age(TimeSpan d) =>
        d < TimeSpan.FromMinutes(1) ? "just now" : d < TimeSpan.FromHours(1) ? $"{(int)d.TotalMinutes}m"
        : d < TimeSpan.FromDays(1) ? $"{(int)d.TotalHours}h" : $"{(int)d.TotalDays}d";

    /// The folder as a row shows it: the home folder as "~", and a long path cut to its last two folders ("…\repo\src").
    public static string ShortFolder(string cwd, string? home = null, int max = 28)
    {
        var dir = cwd.TrimEnd('\\', '/');
        if (dir.Length == 0) return cwd;
        var sep = dir.Contains('\\') ? '\\' : '/';
        if (home?.TrimEnd('\\', '/') is { Length: > 0 } h && dir.StartsWith(h, StringComparison.OrdinalIgnoreCase)
            && (dir.Length == h.Length || dir[h.Length] is '\\' or '/'))
            dir = "~" + dir[h.Length..];
        if (dir.Length <= max) return dir;
        var parts = dir.Split('\\', '/');
        if (parts.Length >= 2 && $"…{sep}{parts[^2]}{sep}{parts[^1]}" is { } two && two.Length <= max) return two;
        var leaf = $"…{sep}{parts[^1]}";
        return leaf.Length <= max ? leaf : parts[^1][..(max - 1)] + "…";
    }
}
