using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiftbar;

/// The Claude Code windows their owner took out of switching, by session id, so the choice outlives a restart of the tray and
/// of the window. A window on the default login moves with it: Claude Code reads that login anew for every request. The one way
/// to stay is the account's own profile (`cswap run`), and an account cannot sit in its profile and be the default login at once.
/// So a kept window is left where it is while its account is the default login; once that moves away, the window is reopened on
/// its account's profile, in the same tab, with the conversation resumed (`Move`).
public sealed partial class KeptWindows
{
    /// `Home`: the profile folder's name of the account it stays on ("2-me_example.com"). Null: it is to go back to the default login.
    public sealed record Entry(string? Home, DateTime SeenUtc);
    public static readonly TimeSpan Remembered = TimeSpan.FromDays(60);

    readonly string _path;
    readonly Dictionary<string, Entry> _entries = [];
    readonly object _gate = new();

    public Action<Exception>? Failed { get; init; }

    public KeptWindows(string path)
    {
        _path = path;
        try { _entries = JsonSerializer.Deserialize(File.ReadAllText(path), Saved.Default.DictionaryStringEntry) ?? []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public static string HomeOf(Account a) => Path.GetFileName(ResumeStopped.NewProfileDir(a));
    public static bool OnDefault(LiveSession s) => ResumeStopped.SameDir(s.ConfigDir, ResumeStopped.DefaultDir);

    public bool Any { get { lock (_gate) return _entries.Count > 0; } }
    public Entry? this[string session] { get { lock (_gate) return _entries.GetValueOrDefault(session); } }

    public void Set(string session, Entry? entry)
    {
        lock (_gate)
        {
            if (entry == null ? !_entries.Remove(session) : _entries.GetValueOrDefault(session) == entry) return;
            if (entry != null) _entries[session] = entry;
            foreach (var old in _entries.Where(e => DateTime.UtcNow - e.Value.SeenUtc > Remembered).Select(e => e.Key).ToList()) _entries.Remove(old);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_entries, Saved.Default.DictionaryStringEntry));
                File.Move(_path + ".tmp", _path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Failed?.Invoke(e); }
        }
    }

    readonly Dictionary<int, string> _shown = []; // per process: the session it had at the last look

    /// The choice is the window's: `/clear` or `/resume` gives the same process another session, and the choice goes along.
    /// `running`: whether a process that shows no session just now is still there (its record may be unreadable for a moment).
    public void Follow(IReadOnlyList<LiveSession> live, Func<int, bool>? running = null)
    {
        lock (_gate)
        {
            foreach (var s in live)
            {
                if (_shown.TryGetValue(s.Pid, out var was) && was != s.SessionId && this[was] is { } entry && this[s.SessionId] == null)
                    Set(s.SessionId, entry with { SeenUtc = DateTime.UtcNow });
                _shown[s.Pid] = s.SessionId;
            }
            foreach (var gone in _shown.Keys.Except(live.Select(s => s.Pid)).Where(p => running?.Invoke(p) != true).ToList()) _shown.Remove(gone);
        }
    }

    /// The account `s` stays on whatever the default login does: the one its owner chose, or its own profile's. Null: it follows.
    public Account? StaysOn(LiveSession s, IReadOnlyList<Account> accounts) =>
        this[s.SessionId] is { } e ? e.Home == null ? null : accounts.FirstOrDefault(a => HomeOf(a) == e.Home)
        : OnDefault(s) ? null : accounts.FirstOrDefault(a => a.Number == s.Account);

    /// Where `s` has to be reopened now for its owner's choice to hold: an account, on its own profile or (when it is the default
    /// login) there. Null: it is where it belongs.
    public Account? Move(LiveSession s, IReadOnlyList<Account> accounts)
    {
        if (this[s.SessionId] is not { } e) return null;
        var active = accounts.FirstOrDefault(a => a.Active);
        if (e.Home == null) return OnDefault(s) ? null : active;
        return OnDefault(s) && active != null && HomeOf(active) != e.Home ? accounts.FirstOrDefault(a => HomeOf(a) == e.Home) : null;
    }

    /// The options a window was started with that `--resume` does not bring back, from its command line: only ones known to be
    /// about how the session runs. Prompts, session choices and anything unknown are left out.
    public static string[] Options(IReadOnlyList<string> commandLine)
    {
        string[] alone = ["--dangerously-skip-permissions", "--allow-dangerously-skip-permissions", "--chrome", "--no-chrome", "--ide", "--verbose",
            "--strict-mcp-config", "--disable-slash-commands", "--bare", "--safe-mode"];
        string[] valued = ["--model", "--permission-mode", "--effort", "--agent", "--settings", "--append-system-prompt", "--fallback-model",
            "--system-prompt", "--system-prompt-file", "--append-system-prompt-file", "--setting-sources", "--agents", "--plugin-dir"];
        string[] several = ["--disallowedTools", "--disallowed-tools", "--allowedTools", "--allowed-tools", "--tools", "--add-dir", "--mcp-config"]; // up to the next option
        var kept = new List<string>();
        for (var i = 1; i < commandLine.Count; i++)
        {
            var a = commandLine[i];
            if (a == "--") break;
            if (alone.Contains(a) || valued.Concat(several).Any(v => a.StartsWith(v + "=", StringComparison.Ordinal))) kept.Add(a);
            else if (valued.Contains(a) && i + 1 < commandLine.Count) kept.AddRange([a, commandLine[++i]]);
            else if (several.Contains(a))
                for (kept.Add(a); i + 1 < commandLine.Count && !commandLine[i + 1].StartsWith('-');) kept.Add(commandLine[++i]);
        }
        return [.. kept];
    }

    /// The pin was clicked: the window stays on the account it runs on now, or follows the default login again.
    public void Toggle(LiveSession s, IReadOnlyList<Account> accounts)
    {
        var now = DateTime.UtcNow;
        if (StaysOn(s, accounts) == null)
        {
            // Asked back before it had left its own profile: it simply stays there.
            if (!OnDefault(s)) Set(s.SessionId, null);
            else if (accounts.FirstOrDefault(a => a.Active) is { } on) Set(s.SessionId, new(HomeOf(on), now));
        }
        else Set(s.SessionId, OnDefault(s) ? null : new(null, now));
    }

    /// What reopening `s` on `to` takes: why it waits, or the line that does it and the name of its tab. `exe`: the engine;
    /// `options`: what the window was started with; `remember`: the limit error the copy carries is no news.
    public static (string? Wait, HandOverPlan? Plan, string? Title) PlanMove(LiveSession s, Account to, IReadOnlyList<Account> accounts, string exe, bool preserveRc,
        Func<int, string[]> options, Action<DateTimeOffset> remember)
    {
        if (s.Status != "idle") return ("waits busy", null, null);
        if (ContinueOn.DirFor(to.Number, accounts) is not { } dir) return ("waits no-account", null, null);
        if (ResumeStopped.TranscriptOf(s.ConfigDir, s.SessionId, s.Cwd) is not { } transcript) return ("waits no-transcript", null, null);
        if (ResumeStopped.RunningWorkflows(Path.GetDirectoryName(transcript)!, s.StartedUtc).Any(r => r.SessionId == s.SessionId)) return ("waits workflow", null, null);
        if (ResumeStopped.HoldsSession(dir, s.SessionId)) return ("waits open-there", null, null);
        if (ResumeStopped.LimitOf(ResumeStopped.Tail(transcript)) is { } l && l.At != default) remember(l.At); // the copy's old error is no news
        var args = Launch.Run(to.Number, preserveRc, RemoteControl.WithRc([.. options(s.Pid), "--resume", s.SessionId], transcript, preserveRc));
        return (null, new(exe, args, s.Cwd, null, dir), RemoteControl.TitleOf(transcript));
    }

    [JsonSerializable(typeof(Dictionary<string, Entry>))]
    partial class Saved : JsonSerializerContext;
}

/// From the watch poll: each window that is not where its owner wants it is reopened, as soon as its turn is done. A window
/// that is working, runs a command or a workflow in the background, asks something, or has text in its box is waited for:
/// nothing is ever cut short. The same on Windows and macOS.
public sealed class KeptPass
{
    readonly Dictionary<string, (int Tries, DateTime NotBefore, string? Why)> _keeping = []; // per session: attempts that typed something, the next look, the last reason for waiting
    bool _busy;
    DateTime _next;

    public required KeptWindows Windows { get; init; }
    public required Func<Snapshot?> Snap { get; init; }
    /// Ends the window's claude and starts it again on the account. Results as `ConsoleNudge`'s hand-over.
    public required Func<LiveSession, Account, Snapshot, Task<(string Result, HandOverPlan? Plan, string? Title)>> Move { get; init; }
    /// Opens a new terminal: title, folder, the engine's arguments.
    public required Action<string, string, string[]> Open { get; init; }
    public required Action<string, string, bool> Notify { get; init; }
    public required Action<string> Log { get; init; }
    public required Action<Exception> Failed { get; init; }
    public Func<int?, List<(string Dir, int? Account)>> Folders { get; init; } = ResumeStopped.ConfigDirs;

    /// The pin was clicked: what was held against this window is forgotten, and it is looked at now.
    public void Again(string session)
    {
        _keeping.Remove(session);
        _next = default;
    }

    static bool Running(int pid)
    {
        try { using var p = System.Diagnostics.Process.GetProcessById(pid); return !p.HasExited; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    public async Task TickAsync()
    {
        if (_busy || Snap() is not { } snap || DateTime.UtcNow < _next || !Windows.Any) return;
        (_busy, _next) = (true, DateTime.UtcNow.AddSeconds(5));
        try
        {
            var live = await Task.Run(() => ResumeStopped.LiveSessions(Folders(snap.ActiveAccountNumber)));
            Windows.Follow(live, Running);
            foreach (var s in live)
            {
                if (Windows[s.SessionId] is not { } entry) continue;
                if (entry.Home == null && KeptWindows.OnDefault(s)) { Windows.Set(s.SessionId, null); continue; } // back on the default login
                if (DateTime.UtcNow - entry.SeenUtc > TimeSpan.FromDays(1)) Windows.Set(s.SessionId, entry with { SeenUtc = DateTime.UtcNow });
                if (Windows.Move(s, snap.Accounts) is not { } to) continue;
                var state = _keeping.GetValueOrDefault(s.SessionId);
                if (DateTime.UtcNow < state.NotBefore) continue;
                var (result, plan, title) = await Move(s, to, snap);
                if (result != state.Why) Log($"kept window: {s.SessionId} to #{to.Number}: {result}");
                var folder = Path.GetFileName(s.Cwd.TrimEnd('\\', '/'));
                if (result == "sent")
                {
                    _keeping[s.SessionId] = (0, DateTime.UtcNow.AddSeconds(60), result); // its new claude writes its record in a moment
                    Notify("", entry.Home == null ? $"{folder} follows switches again, now on {to.ShortName}." : $"{folder} stays on {to.ShortName}: reopened there in its own tab.", false);
                }
                else if (result.StartsWith("exited") && plan != null)
                {
                    // Claude Code left but its shell did not take the line: the conversation opens in a new tab instead.
                    _keeping[s.SessionId] = (0, DateTime.UtcNow.AddSeconds(60), result);
                    Open(title ?? $"Claude · {to.ShortName}", s.Cwd, plan.Args);
                    Notify("", $"{folder} was reopened on {to.ShortName} in a new tab.", false);
                }
                else if (result == "refused no-shell" || result.StartsWith("cannot") || result.StartsWith("left") || result.StartsWith("aborted") && state.Tries >= 2)
                {
                    // Not tried again until the pin is clicked: something in that window is not as expected.
                    _keeping[s.SessionId] = (state.Tries, DateTime.MaxValue, result);
                    Notify($"{folder} could not be moved to {to.ShortName}", result == "refused no-shell"
                        ? "That window has no shell to come back to. Close it, then resume the conversation from that account's Terminal button."
                        : result.StartsWith("cannot") ? "Shiftbar cannot type into that window. Close it, then resume the conversation from that account's Terminal button."
                        : "Its input box did not read as expected, so nothing more was typed. Check that window, then click its pin again.", true);
                }
                else _keeping[s.SessionId] = (state.Tries + (result.StartsWith("aborted") ? 1 : 0), DateTime.UtcNow.AddSeconds(result.StartsWith("waits") ? 5 : 15), result);
            }
        }
        catch (Exception e) { Failed(e); }
        finally { _busy = false; }
    }
}
