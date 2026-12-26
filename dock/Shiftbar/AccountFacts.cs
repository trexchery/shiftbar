namespace Shiftbar;

/// One limit of an account as a panel shows it: "5h", "wk" or "mo" (empty: of no known length), how much is used, and the time
/// until it starts anew ("4h"; "ready": unused).
public sealed record Meter(string Kind, double? Pct, string Left);

/// What a panel says of an account, the same on Windows and macOS.
public static class AccountFacts
{
    /// What an account goes by, and the rest of its address a shade back. The whole address, always: two accounts may well share
    /// the part before the @. A nickname stands before it, unless it is that very part.
    public static (string Name, string From) Address(Account a)
    {
        var at = a.Email.IndexOf('@');
        var local = at > 0 ? a.Email[..at] : a.Email;
        return !string.IsNullOrEmpty(a.Alias) && !a.Alias.Equals(local, StringComparison.OrdinalIgnoreCase) ? (a.Alias, "  " + a.Email) : (local, at > 0 ? a.Email[at..] : "");
    }

    /// What is out of the ordinary with it; `Plain`: nothing.
    public static (string Text, bool Plain) Meta(Account a)
    {
        var parts = new List<string>();
        if (a.Disabled) parts.Add("excluded");
        var status = a.UsageStatus switch
        {
            "token_expired" => "token expired",
            "relogin_required" => "login expired",
            "unavailable" => a.LastGoodUsage != null ? "last known" : "no data",
            "api_key" => "API key",
            "no_credentials" => "no login",
            "foreign_credential" => "needs switch",
            _ => null,
        };
        if (status != null) parts.Add(status);
        // Readings older than 5 minutes say so, instead of looking current.
        if ((a.Usage != null ? a.UsageAgeSeconds : a.LastGoodAgeSeconds) is { } age && age >= 300)
            parts.Add(Format.Age(age));
        return (string.Join(" · ", parts), parts.Count == 0);
    }

    public static string Word(string kind) => kind switch { "wk" => "week", "mo" => "month", var k => k };

    /// The meters: 5-hour, then weekly. Windows all named per model group (Antigravity) give the same pair, each the busiest
    /// group's figure for that window; a lone kind or unknown names: the busiest window. No usage yet: two empty placeholders.
    public static List<(string Kind, double? Pct, DateTimeOffset? ResetsAt)> LimitsOf(Account a)
    {
        var u = a.ShownUsage;
        var meters = new List<(string, double?, DateTimeOffset?)>();
        if (u?.FiveHour is { } f) meters.Add(("5h", f.Pct, f.ResetsAt));
        if (u?.SevenDay is { } s) meters.Add(("wk", s.Pct, s.ResetsAt));
        if (meters.Count == 0 && u?.Scoped is { Count: > 0 } named && a.Provider != ProviderSwitch.Claude)
        {
            foreach (var kind in new[] { "5h", "wk", "mo" })
                if (Busiest(named, kind) is { } top) meters.Add((kind, top.Pct, top.ResetsAt));
            if (meters.Count > 2) meters = meters.Take(2).ToList();
            if (meters.Count == 0 && named.MaxBy(w => w.Pct) is { } busiest) meters.Add((KindOf(busiest.Name), busiest.Pct, busiest.ResetsAt));
        }
        if (meters.Count == 0) meters.AddRange([("5h", null, null), ("wk", null, null)]);
        return meters;
    }

    public static List<(string Kind, double? Pct)> MetersOf(Account a) => [.. LimitsOf(a).Select(l => (l.Kind, l.Pct))];

    public static List<Meter> Meters(Account a, DateTimeOffset now)
    {
        var limits = LimitsOf(a);
        var spent = limits.Any(l => l is { Kind: "wk" or "mo", Pct: >= 99.5 }); // no 5 hours are ready while the week is gone
        return [.. limits.Select(m =>
        {
            var left = m.Kind == "5h" && spent ? ""
                : m.Pct >= 99.5 && m.ResetsAt - now is { TotalHours: > 0 and < 10 } back ? $"{(int)back.TotalHours}h {back.Minutes:00}m" : Format.Left(m.ResetsAt, now);
            return new Meter(m.Kind, m.Pct, left.Length > 0 ? left : m is { Kind: "5h", Pct: < 0.5 } && !spent ? "ready" : "");
        })];
    }

    /// The limits a CLI's accounts have, the shortest first; two at most. One without a reading has no say.
    public static IReadOnlyList<string> Columns(IEnumerable<Account> accounts)
    {
        var all = accounts.ToList();
        return [.. all.Where(a => a.ShownUsage != null).DefaultIfEmpty(all.First()).SelectMany(a => LimitsOf(a).Select(l => l.Kind)).Distinct()
            .OrderBy(k => Array.IndexOf(["5h", "wk", "mo", ""], k)).Take(2)];
    }

    /// The limit closest to running out: all that counts of an account that rests.
    public static Meter Tightest(IReadOnlyList<Meter> meters) => meters.OrderByDescending(m => m.Pct ?? -1).ThenBy(m => m.Kind == "5h").First();

    /// A limit of one model that no meter shows and that is about to stop work with it: "Opus 88%". Null: none is close.
    public static string? Hidden(Account a) =>
        a.Provider == ProviderSwitch.Claude && !a.Disabled && a.ShownUsage?.Scoped?.MaxBy(w => w.Pct) is { Pct: >= 80, Name: { Length: > 0 } name } w
            ? $"{name.Replace(" models", "").Replace(" weekly", "")} {(w.Pct >= 99.5 ? "used up" : $"{w.Pct:0}%")}" : null;

    /// What an account says besides its figure and address: the whole of it, then ever shorter. Of the one in use "week, resets
    /// in 6d · 5h 12%"; of one at rest when its tightest limit starts anew. What is out of the ordinary comes first, and stays.
    public static IReadOnlyList<string> Under(Account a, IReadOnlyList<Meter> meters)
    {
        var (m, (meta, plain)) = (Tightest(meters), Meta(a));
        if (m.Pct == null || a.Disabled) return plain ? ["no usage yet"] : [.. new[] { meta, meta.Split(" · ")[0] }.Distinct()];
        var hidden = Hidden(a) ?? "";
        if (!a.Active)
            return !plain ? [.. new[] { meta, meta.Split(" · ")[0] }.Distinct()] : hidden.Length > 0 ? [hidden]
                : [.. new[] { Resets(m, named: meters.Any(o => o != m) && m.Kind == "5h"), Resets(m, named: false), m.Left is "ready" ? "" : m.Left }.Where(t => t.Length > 0).Distinct()];
        var other = meters.FirstOrDefault(o => o != m && o.Pct != null);
        string[] parts = [.. new[] { plain ? "" : meta, hidden, Resets(m, named: true), other != null ? $"{Word(other.Kind)} {other.Pct:0}%".TrimStart() : "" }.Where(p => p.Length > 0)];
        return [.. Enumerable.Range(0, parts.Length).Select(cut => string.Join(" · ", parts[..^cut]))];
    }

    /// The most of it that fits; "" when not even the least does.
    public static string Under(Account a, IReadOnlyList<Meter> meters, Func<string, bool> fits) => Under(a, meters).FirstOrDefault(fits) ?? "";

    static string Resets(Meter m, bool named)
    {
        var when = m.Pct >= 99.5 ? m.Left.Length > 0 ? $"back in {m.Left}" : "used up" : m.Left is "" or "ready" ? "" : $"resets in {m.Left}";
        return string.Join(", ", new[] { named ? Word(m.Kind) : "", when }.Where(t => t.Length > 0));
    }

    /// The busiest window of one kind ("5h", "wk") among named group windows; null when none is of that kind.
    public static Window? Busiest(IEnumerable<Window> named, string kind) => named.Where(w => KindOf(w.Name) == kind).MaxBy(w => w.Pct);

    /// The meter's two-letter tag for a window named "Gemini models · 5-hour", "Monthly limit"…
    public static string KindOf(string? name) => name switch
    {
        null => "",
        _ when name.Contains("5-hour", StringComparison.OrdinalIgnoreCase) => "5h",
        _ when name.Contains("weekly", StringComparison.OrdinalIgnoreCase) => "wk",
        _ when name.Contains("monthly", StringComparison.OrdinalIgnoreCase) => "mo",
        _ => "",
    };
}
