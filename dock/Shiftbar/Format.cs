namespace Shiftbar;

public static class Format
{
    /// "in 2h 10m" within a day, "Tue 14:00" beyond.
    public static string When(DateTimeOffset t, DateTimeOffset now)
    {
        var d = t - now;
        if (d <= TimeSpan.Zero) return "now";
        if (d < TimeSpan.FromHours(1)) return $"in {Math.Max(1, (int)d.TotalMinutes)}m";
        if (d < TimeSpan.FromDays(1)) return $"in {(int)d.TotalHours}h {d.Minutes:00}m";
        return t.ToLocalTime().ToString("ddd HH:mm");
    }

    /// The time to `t` in one figure, for a narrow column: "17m", "14h", "3d". Empty once it has come.
    public static string Left(DateTimeOffset? t, DateTimeOffset now) => (t - now) switch
    {
        null => "",
        { } d when d <= TimeSpan.Zero => "",
        { TotalMinutes: < 60 } d => $"{Math.Max(1, (int)d.TotalMinutes)}m",
        { TotalHours: < 24 } d => $"{(int)d.TotalHours}h",
        { } d => $"{(int)Math.Round(d.TotalDays)}d",
    };

    public static string Age(double seconds) =>
        seconds < 3600 ? $"{(int)(seconds / 60)}m ago" : seconds < 86400 ? $"{(int)(seconds / 3600)}h ago" : $"{(int)(seconds / 86400)}d ago";

    /// The single, quiet balloon after a Claude switch.
    public static string SwitchNotice(AccountRef? from, AccountRef? to) =>
        (from == null ? "switched" : $"{from.Email} switched out") + $" · {to?.Email ?? "(none)"} active";

    public static double Peak(Account? a) =>
        a?.ShownUsage is { } u
            ? new[] { u.FiveHour?.Pct ?? 0, u.SevenDay?.Pct ?? 0 }.Concat((u.Scoped ?? []).Select(s => s.Pct)).Max()
            : 0;
}
