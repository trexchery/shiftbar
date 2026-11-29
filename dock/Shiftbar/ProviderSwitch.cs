namespace Shiftbar;

/// A CLI's active login against its line: it has room (or no reading says otherwise), it is at the line with another
/// account to ask the engine for, or every account is out.
public enum ProviderState { Room, Ask, Out }

/// Auto-switch beyond Claude: which CLIs it covers, when one of them has room, and where work stopped in one with every
/// account out carries on. Pure: readings come from each engine's `list --json`; the switch itself is the engine's
/// (`cswap <provider> auto`, the rule Claude's `best` strategy has).
public static class ProviderSwitch
{
    public const string DefaultOrder = "claude, codex, grok, agy";
    public const string Claude = "claude";

    /// The saved order as provider ids: known ones only, once each, as written ("Antigravity" and "gemini" mean agy).
    /// Nothing usable: the default order.
    public static List<string> Order(string? saved)
    {
        static List<string> Parse(string? text) => [.. (text ?? "").Split([',', ';', ' ', '>', '→'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant() switch { "antigravity" or "gemini" => "agy", "claude code" => Claude, var x => x })
            .Where(w => w == Claude || ProviderCli.All.Contains(w)).Distinct()];
        return Parse(saved) is { Count: > 0 } order ? order : Parse(DefaultOrder);
    }

    /// The order as the settings box shows and saves it.
    public static string Text(IEnumerable<string> order) => string.Join(", ", order);

    /// Whether the account can take work now: a live reading, not excluded, every window below `line`. Claude's reading is
    /// judged as its engine does (`ResumeStopped.Peak`); another CLI's windows all bind.
    public static bool HasRoom(Account a, double line) =>
        !a.Disabled && a.UsageStatus == "ok" && a.Usage != null && Peak(a) < line;

    public static double Peak(Account a) => a.Provider == Claude ? ResumeStopped.Peak(a) : Format.Peak(a);

    /// Whether this CLI can take work: any of its accounts can (the active one, or one a switch moves to first).
    public static bool HasRoom(Snapshot? snap, double line) => snap?.Accounts.Any(a => CanTake(a, line)) == true;

    /// The account work in this CLI runs on: the active login when it can take work, else the one with the most room (a
    /// switch first; one with every window free before one with a single model group free). Null: none can.
    public static Account? RoomOn(Snapshot? snap, double line) =>
        snap?.Accounts.FirstOrDefault(a => a.Active) is { } on && CanTake(on, line) ? on
            : snap?.Accounts.Where(a => !a.Active && CanTake(a, line)).OrderBy(a => HasRoom(a, line) ? 0 : 1).ThenBy(Peak).FirstOrDefault();

    public const string Agy = "agy";

    /// Antigravity's limits belong to model groups, each its own windows ("Gemini models · 5-hour"): the groups whose every
    /// window is below `line`, as named. Empty for any other CLI, or a reading without groups.
    public static List<string> RoomGroups(Account a, double line)
    {
        if (a.Provider != Agy || a.Usage?.Scoped is not { Count: > 0 } scoped) return [];
        return [.. scoped.Where(w => w.Name is { Length: > 0 }).GroupBy(w => GroupOf(w.Name!)).Where(g => g.All(w => w.Pct < line)).Select(g => g.Key)];
    }

    static string GroupOf(string window) => window.Split(" · ")[0].Trim();

    /// Whether the account can take work: room in every window, or (Antigravity) every window of one model group, whose
    /// models then run it.
    public static bool CanTake(Account a, double line) =>
        HasRoom(a, line) || a is { Provider: Agy, Disabled: false, UsageStatus: "ok", Usage: not null } && RoomGroups(a, line).Count > 0;

    /// The model an Antigravity session is started on: null when every window has room (its own default then), else a model
    /// of the first group with room, from `models` (`agy models`: id and display name). A group's models are those whose
    /// name or id starts with one of its words ("Claude and GPT models": Claude, GPT); a medium one first. Null when none matches.
    public static string? ModelFor(Account a, double line, IReadOnlyList<(string Id, string Name)> models)
    {
        if (a.Provider != Agy || HasRoom(a, line)) return null;
        foreach (var group in RoomGroups(a, line))
        {
            var words = group.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.ToLowerInvariant() is not ("and" or "models" or "model" or "&")).ToList();
            foreach (var w in words)
            {
                var fits = models.Where(m => m.Name.StartsWith(w, StringComparison.OrdinalIgnoreCase) || m.Id.StartsWith(w, StringComparison.OrdinalIgnoreCase)).ToList();
                if (fits.Count > 0) return fits.Select(m => m.Id).FirstOrDefault(id => id.Contains("medium", StringComparison.OrdinalIgnoreCase)) ?? fits[0].Id;
            }
        }
        return null;
    }

    /// `agy models` output: one "id<TAB>name" per model; anything else is skipped.
    public static List<(string Id, string Name)> ParseModels(string text) =>
        [.. text.Split('\n').Select(l => l.TrimEnd('\r').Split('\t')).Where(p => p.Length >= 2 && p[0].Trim().Length > 0 && !p[0].Contains(' ')).Select(p => (p[0].Trim(), p[1].Trim()))];

    /// The arguments that name `model`, or none.
    public static string[] ModelArgs(string? model) => model == null ? [] : ["--model", model];

    /// The CLI's own arguments to reopen a stopped session, told to carry on.
    public static string[] ResumeArgs(string provider, string sessionId) => provider switch
    {
        "codex" => ["resume", sessionId, ContinuePrompt],
        "grok" => ["--resume", sessionId, ContinuePrompt],
        "agy" => ["--conversation", sessionId, "--prompt-interactive", ContinuePrompt],
        _ => throw new ArgumentException(provider),
    };

    public const string ContinuePrompt = "You stopped at a usage limit; it has been lifted. Continue where you left off.";

    /// Acted on by itself only when it stopped after the tray started (minus `grace`): stops already there at startup are
    /// offered, never replayed at once.
    public static bool Automatic(DateTimeOffset stoppedAt, DateTimeOffset trayStarted, TimeSpan grace) => stoppedAt >= trayStarted - grace;

    /// What to do about a stop seen again: one automatic act per stop spell. A stop newer than the last act but within `spell`
    /// of it is that act's own failure (a reopened session that stopped at once), never a new stop to act on again.
    public enum StopAct { Act, Skip, Failed }

    public static readonly TimeSpan Spell = TimeSpan.FromMinutes(30);

    public static StopAct Judge(DateTime? lastActed, DateTimeOffset stoppedAt, TimeSpan spell) =>
        lastActed is not { } last ? StopAct.Act
        : stoppedAt.UtcDateTime <= last ? StopAct.Skip
        : stoppedAt.UtcDateTime - last < spell ? StopAct.Failed
        : StopAct.Act;

    /// When Shiftbar last acted on this CLI's session, from the moves record: any key that names it, whatever its suffix.
    public static DateTime? LastActed(IReadOnlyDictionary<string, DateTime> moves, string provider, string sessionId)
    {
        var prefix = $"{provider}:{sessionId}";
        var times = moves.Where(m => m.Key == prefix || m.Key.StartsWith(prefix + "#", StringComparison.Ordinal)).Select(m => m.Value).ToList();
        return times.Count == 0 ? null : times.Max();
    }

    /// A brake on windows opened by themselves: at most `max` in `window`, whatever the cause.
    public static bool UnderBudget(IEnumerable<DateTime> launches, DateTime now, int max = 3, TimeSpan? window = null) =>
        launches.Count(t => now - t < (window ?? TimeSpan.FromHours(1))) < max;

    /// What an auto-switch pass does for one CLI. Unknown usage never counts as out.
    public static ProviderState Check(Snapshot snap, double line, double hysteresis)
    {
        if (snap.Accounts.FirstOrDefault(a => a.Active) is not { UsageStatus: "ok", Usage: not null } on || Peak(on) < line) return ProviderState.Room;
        // No other account has full room: an Antigravity login with one model group free still takes work on that group's models.
        return snap.Accounts.Any(a => !a.Active && HasRoom(a, line - hysteresis)) ? ProviderState.Ask
            : CanTake(on, line) ? ProviderState.Room : ProviderState.Out;
    }

    /// When the first account has room again: per account the last reset among its windows at `line`, the soonest of those.
    public static DateTimeOffset? NextReset(IReadOnlyList<Account> accounts, double line, DateTimeOffset now) =>
        accounts.Where(a => !a.Disabled && a.UsageStatus == "ok" && a.Usage != null)
            .Select(a => new[] { a.Usage!.FiveHour, a.Usage.SevenDay }.Concat(a.Usage.Scoped ?? []).Where(w => w != null && w.Pct >= line).Select(w => w!.ResetsAt).ToList())
            .Where(rs => rs.Count > 0 && rs.All(r => r > now))
            .Select(rs => rs.Max())
            .Min();

    /// Where work stopped in `from` carries on: the next CLI after it in `order` (wrapping round) that has room. Null:
    /// `from` is left out of the order, or none has room.
    public static string? Fallback(string from, IReadOnlyList<string> order, Func<string, bool> hasRoom)
    {
        var at = order.ToList().IndexOf(from);
        if (at < 0) return null;
        return Enumerable.Range(1, order.Count - 1).Select(i => order[(at + i) % order.Count]).FirstOrDefault(hasRoom);
    }

    /// What the new session is told. No double quote: the console launch passes it as one argument.
    public static string Prompt(string notesPath) => $"Read the hand-off notes in {notesPath} and continue the interrupted task.";

    /// The CLI's own arguments for an interactive session that starts with `prompt`.
    public static string[] CliArgs(string provider, string prompt) => provider == "agy" ? ["--prompt-interactive", prompt] : [prompt];

    /// The target CLI's arguments for carried-over work: its own resume of the transplanted session, else a new session
    /// that starts by reading the notes (Antigravity, whose notes carry the whole conversation, or a failed transplant).
    public static string[] CarryArgs(string target, Transplant t) => t.Resumes ? t.Args! : CliArgs(target, Prompt(t.Path));

    /// "drill-desk continues in Codex, with the whole Grok conversation."
    public static string CarryNotice(string folder, string source, string target, Transplant t) =>
        $"{folder} continues in {ProviderCli.Title(target)}, " + (t.Resumes || t.Mode == "file"
            ? $"with the whole {ProviderCli.Title(source)} conversation."
            : $"from notes of the {ProviderCli.Title(source)} session.");

    /// "Codex: a@x.com switched out · b@x.com active".
    public static string Notice(string provider, AccountRef? from, AccountRef? to) => $"{ProviderCli.Title(provider)}: {Format.SwitchNotice(from, to)}";
}
