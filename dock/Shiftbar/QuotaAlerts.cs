namespace Shiftbar;

public enum QuotaState { Normal, Near, Exhausted }

/// `State` is what the window just became: Near, Exhausted, or Normal for "reset". `Active`: the default login's account.
public sealed record QuotaAlert(string Who, string Window, QuotaState State, double Pct, bool Active = false)
{
    public string Line => State switch
    {
        QuotaState.Near => $"{Who} · {Window} at {(int)Pct}%",
        QuotaState.Exhausted => $"{Who} · {Window} limit reached",
        _ => $"{Who} · {Window} limit reset",
    };
}

/// Turns successive refresh results into threshold-crossing alerts, one per (account,
/// window). The first reading of a window is a silent baseline. Only live readings
/// count: errors, stale or last-known data and unknown status keep the previous state, and
/// are never read as 0 %.
public sealed class QuotaAlerts
{
    readonly Dictionary<string, QuotaState> _state = [];
    const double Slack = 5;

    public List<QuotaAlert> Observe(IEnumerable<Account> accounts)
    {
        var alerts = new List<QuotaAlert>();
        foreach (var a in accounts)
        {
            if (a.UsageStatus != "ok" || a.Usage is not { } u) continue;
            foreach (var (window, w) in Windows(u))
            {
                var key = $"{a.Provider}|{a.Email}|{a.OrganizationUuid}|{window}";
                var now = w.Pct >= 100 ? QuotaState.Exhausted : w.Pct >= Palette.WarnPct ? QuotaState.Near : QuotaState.Normal;
                _state.TryGetValue(key, out var was);
                // A rolling window can dip a point or two (99 → 100 → 99): that is not a new alert each way. Exhausted ends only
                // when it has fallen more than a few points, and Near only a few points under the warning line.
                if (_state.ContainsKey(key))
                {
                    if (was == QuotaState.Exhausted && now == QuotaState.Near && w.Pct >= 100 - Slack) now = QuotaState.Exhausted;
                    else if (was == QuotaState.Near && now == QuotaState.Normal && w.Pct >= Palette.WarnPct - Slack) now = QuotaState.Near;
                }
                if (_state.ContainsKey(key) && Notable(was, now)) alerts.Add(new(a.Provider == "claude" ? a.ShortName : $"{ProviderCli.Title(a.Provider)} {a.ShortName}", window, now, w.Pct, a.Active));
                _state[key] = now;
            }
        }
        return alerts;
    }

    /// Normal to Near, anything to Exhausted, Exhausted to Normal (reset). Easing back down is silent.
    static bool Notable(QuotaState was, QuotaState now) =>
        was != now && (now == QuotaState.Exhausted || (was, now) is (QuotaState.Normal, QuotaState.Near) or (QuotaState.Exhausted, QuotaState.Normal));

    static IEnumerable<(string, Window)> Windows(Usage u)
    {
        if (u.FiveHour is { } f) yield return ("5-hour", f);
        if (u.SevenDay is { } s) yield return ("weekly", s);
        foreach (var m in u.Scoped ?? []) yield return (m.Name ?? "limit", m);
    }

    /// One balloon for everything a refresh found; null when there is nothing to say.
    public static (string Title, string Text)? Balloon(IReadOnlyList<QuotaAlert> alerts)
    {
        if (alerts.Count == 0) return null;
        var lines = alerts.Take(3).Select(a => a.Line).ToList();
        if (alerts.Count > 3) lines.Add($"+{alerts.Count - 3} more");
        return ("Quota update", string.Join("\n", lines));
    }
}
