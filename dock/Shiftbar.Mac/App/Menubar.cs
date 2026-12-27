using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Shiftbar.Mac;

/// What the menu bar item's title says of the accounts, its own settings, and the lines of the switch history (`menubar.py` before).
/// Nothing here calls macOS.
internal sealed record MenuBarSettings
{
    public bool ShowAccountName { get; set; } = true;
    public string TitlePct { get; set; } = "both"; // off | 5h | 7d | both
    public bool TitleScoped { get; set; }
    public bool AutoSwitchEnabled { get; set; }

    public const string Name = "menubar_settings.json";

    /// Never fails: a bad file, unknown keys and values of the wrong type leave the defaults.
    public static MenuBarSettings Load(string path)
    {
        var s = new MenuBarSettings();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return s;
            bool? Yes(string key) => r.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            s.ShowAccountName = Yes("show_account_name") ?? s.ShowAccountName;
            s.TitleScoped = Yes("title_scoped") ?? s.TitleScoped;
            s.AutoSwitchEnabled = Yes("auto_switch_enabled") ?? s.AutoSwitchEnabled;
            if (r.TryGetProperty("title_pct", out var pct) && pct.ValueKind == JsonValueKind.String) s.TitlePct = pct.GetString()!;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return s;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var bytes = new MemoryStream();
        using (var w = new Utf8JsonWriter(bytes, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteBoolean("show_account_name", ShowAccountName);
            w.WriteString("title_pct", TitlePct);
            w.WriteBoolean("title_scoped", TitleScoped);
            w.WriteBoolean("auto_switch_enabled", AutoSwitchEnabled);
            w.WriteEndObject();
        }
        File.WriteAllBytes(path, bytes.ToArray());
    }
}

internal static partial class Menubar
{
    public const string Icon = "\u21C4", Sep = " \u00B7 ";
    const int Week = 7 * 86400, HistoryLimit = 10;
    public static readonly (string Value, string Label)[] TitleChoices = [("off", "None"), ("5h", "Session (5h)"), ("7d", "Weekly (7d)"), ("both", "Both (5h \u00B7 7d)")];
    public static readonly (int Seconds, string Label)[] Intervals = [(60, "1 minute"), (180, "3 minutes"), (300, "5 minutes")];
    public const string SwitchedNote = "Switch takes effect within ~30s - restart Claude Code to apply immediately.";

    /// A weekly window whose reset has passed shows 0%, with the reset at the next boundary to come.
    public static Window RollForward(Window w, DateTimeOffset now)
    {
        if (w.ResetsAt is not { } reset || reset > now) return w;
        var weeks = (long)Math.Floor((now - reset).TotalSeconds / Week) + 1;
        return w with { Pct = 0, ResetsAt = reset.AddSeconds(weeks * Week), AheadOfPace = false };
    }

    /// (label, window) for 5h, 7d and each limit of one model, the weekly ones rolled forward.
    public static List<(string Label, Window Window)> Windows(Usage usage, DateTimeOffset now)
    {
        List<(string, Window)> all = [];
        if (usage.FiveHour is { } five) all.Add(("5h", five));
        if (usage.SevenDay is { } week) all.Add(("7d", RollForward(week, now)));
        foreach (var s in usage.Scoped ?? []) all.Add((s.Name ?? "limit", RollForward(s, now)));
        return all;
    }

    static string Whole(double pct) => $"{Math.Round(pct).ToString(System.Globalization.CultureInfo.InvariantCulture)}%";

    public static string AccountName(string email, string? alias)
    {
        if (!string.IsNullOrEmpty(alias)) return alias;
        var local = email.Split('@')[0];
        return local.Length > 12 ? local[..12] + "*" : local;
    }

    /// The figures of an account whose limits can be read, else its last reading; none where the engine says why it cannot.
    static Usage? Shown(Account a) =>
        a.UsageStatus is "no_credentials" or "token_expired" or "api_key" or "keychain_unavailable" or "relogin_required" or "foreign_credential" ? null : a.ShownUsage;

    /// The sign alone without an account in use or anything to show; else the sign and the parts that are switched on.
    public static string Title(Snapshot? snap, MenuBarSettings settings, DateTimeOffset now)
    {
        if (snap?.Accounts.FirstOrDefault(a => a.Active) is not { } active) return Icon;
        List<string> parts = [];
        if (settings.ShowAccountName) parts.Add(AccountName(active.Email, active.Alias));
        if (Shown(active) is { } usage)
            foreach (var (label, window) in Windows(usage, now))
            {
                if (label == "5h" && settings.TitlePct is "5h" or "both") parts.Add(Whole(window.Pct));
                else if (label == "7d" && settings.TitlePct is "7d" or "both") parts.Add(Whole(window.Pct));
                else if (label is not ("5h" or "7d") && settings.TitleScoped) parts.Add($"{label} {Whole(window.Pct)}");
            }
        return parts.Count > 0 ? $"{Icon} {string.Join(Sep, parts)}" : Icon;
    }

    /// The same for an account of another CLI, when there is none of Claude Code.
    public static string OtherTitle(PanelAccount account, MenuBarSettings settings)
    {
        List<string> parts = [];
        if (settings.ShowAccountName) parts.Add(AccountName(account.Name, null));
        foreach (var (kind, wanted) in new[] { ("5h", "5h"), ("wk", "7d") })
            if (account.Meters.FirstOrDefault(m => m.Kind == kind)?.Pct is { } pct && (settings.TitlePct == wanted || settings.TitlePct == "both")) parts.Add(Whole(pct));
        return parts.Count > 0 ? $"{Icon} {string.Join(Sep, parts)}" : Icon;
    }

    /// The title as it stands: of Claude Code's account in use; without any, of the first other CLI's.
    public static string TitleOf(BackendStatus? status, MenuBarSettings settings, DateTimeOffset now)
    {
        if (status?.Accounts is not { Accounts.Count: > 0 })
            foreach (var group in status?.Panel ?? [])
                if (group.Accounts.FirstOrDefault(a => a.Active) is { } other) return OtherTitle(other, settings);
        return Title(status?.Accounts, settings, now);
    }

    [GeneratedRegex(@"^(?<ts>.*?) - .*Switched from account (?<a>.+?) to (?<b>.+?)\s*$")]
    private static partial Regex Switched();

    /// The log holds account numbers only; `names` says whose they are now. The newest switches first, as `X → Y   time`.
    public static List<string> History(IReadOnlyList<string> lines, IReadOnlyDictionary<string, string>? names = null)
    {
        List<string> all = [];
        for (var i = lines.Count - 1; i >= 0 && all.Count < HistoryLimit; i--)
        {
            var m = Switched().Match(lines[i]);
            if (!m.Success) continue;
            string Who(string x) => names != null && names.TryGetValue(x, out var name) ? name : x;
            var at = m.Groups["ts"].Value;
            all.Add($"{Who(m.Groups["a"].Value)} \u2192 {Who(m.Groups["b"].Value)}   {(at.Length > 16 ? at[..16] : at)}");
        }
        return all;
    }

    /// The lines of the engine's log, which it may be writing just now.
    public static List<string> Lines(string path)
    {
        List<string> all = [];
        try
        {
            using var file = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);
            while (file.ReadLine() is { } line) all.Add(line);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return all;
    }

    /// The e-mail address `claude` is signed in as, from its own settings; null when it is not.
    public static string? SignedIn(string claudeJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(claudeJson));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("oauthAccount", out var a) && a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty("emailAddress", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
