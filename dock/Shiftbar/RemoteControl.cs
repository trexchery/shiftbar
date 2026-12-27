using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Shiftbar;

/// Remote Control (RC) across default-login switches. While RC is connected Claude Code appends `bridge-session` records
/// (`ownerAccountUuid`: the login it connected as) to the session's transcript; nothing is written when it drops. A switch of
/// the default login drops RC in every running default-login window and Claude Code never reconnects it by itself, while
/// `/remote-control` typed into the window does (a new `bridge-session` record owned by the new login follows within a second).
/// So after a switch a window that had RC on the previous login is sent the bare `/remote-control` at once by `ConsoleNudge` (busy or idle: it takes no turn), behind gates
/// that fail closed. On macOS the same, into a tab of Terminal or iTerm or a tmux pane (Shiftbar.Backend/MacWindows.cs).
public static class RemoteControl
{
    /// A window counts as idle once its transcript is this quiet, and the user as away after this long without input.
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(10), Away = TimeSpan.FromSeconds(30);
    const int ScanBytes = 2 * 1024 * 1024;

    /// Whether the lines hold a `bridge-session` record, and the newest one's owner. `since` (the window's process start): a
    /// newest record followed by a line stamped well before it was written by an earlier run of a resumed session, so it
    /// does not count.
    public static (bool Used, string? Owner) Bridge(IEnumerable<string> lines, DateTime? since = null)
    {
        var (used, owner, stale) = (false, (string?)null, false);
        foreach (var line in lines)
        {
            var bridge = line.Contains("bridge-session", StringComparison.Ordinal);
            if (!bridge && (since == null || !used || stale || !line.Contains("\"timestamp\"", StringComparison.Ordinal))) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                if (Str(doc.RootElement, "type") == "bridge-session") (used, owner, stale) = (true, Str(doc.RootElement, "ownerAccountUuid"), false);
                else if (since != null && Str(doc.RootElement, "timestamp") is { } ts
                    && DateTime.TryParse(ts, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                    && at.ToUniversalTime() < since.Value.AddMinutes(-1)) stale = true;
            }
            catch (JsonException) { } // a line cut by the tail window, or one being written
        }
        return stale ? (false, null) : (used, owner);
    }

    /// `Bridge` of a transcript's last 2 MB; nothing when it cannot be read.
    public static (bool Used, string? Owner) BridgeOf(string transcript, DateTime? since = null)
    {
        try { return Bridge(ResumeStopped.Tail(transcript, ScanBytes), since); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (false, null); }
    }

    /// Whether the newest `bridge-session` record written past byte `mark` (the transcript's length when the reconnect was
    /// queued) is owned by `uuid`: an older record of that login is no proof of a reconnect.
    public static bool ConnectedSince(string transcript, long mark, string uuid)
    {
        try
        {
            using var f = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(mark, f.Length - ScanBytes);
            if (start >= f.Length) return false;
            f.Seek(start, SeekOrigin.Begin);
            var buf = new byte[f.Length - start];
            f.ReadExactly(buf);
            return Bridge(Encoding.UTF8.GetString(buf).Split('\n')).Owner == uuid;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// Whether a switch from `was` to `now` (account uuids) dropped this window's RC: its newest connection was the previous
    /// login's. An RC left over from an older login is not this switch's to restore, and an unknown previous login is no proof.
    public static bool Dropped((bool Used, string? Owner) bridge, string? was, string now) =>
        bridge is { Used: true, Owner: { } owner } && owner == was && owner != now;

    /// The default login's account uuid (`oauthAccount.accountUuid` of the default profile's global config, the file the
    /// engine's `get_default_global_config_path` names). Only that one field is read; null when unreadable.
    public static string? LoginUuid(string? path = null)
    {
        try
        {
            path ??= DefaultConfigPath();
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("oauthAccount", out var o)
                && o.ValueKind == JsonValueKind.Object && Str(o, "accountUuid") is { Length: > 0 } uuid ? uuid : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// Claude Code's choice: a non-empty legacy `~/.claude/.config.json`, else `~/.claude.json`.
    static string DefaultConfigPath()
    {
        var legacy = Path.Combine(ResumeStopped.DefaultDir, ".config.json");
        return File.Exists(legacy) && new FileInfo(legacy).Length > 0 ? legacy : Path.Combine(StoreSecurity.UserProfile, ".claude.json");
    }

    /// Why a window must not be typed into now, or null when it may: its record says idle (or "busy"/"shell" with the
    /// transcript at a finished reply: a window running workflows or a background command keeps that status until they
    /// settle, and its prompt still takes `/remote-control`), its transcript has been quiet for `Quiet`, its last message is
    /// a finished reply, and (unless the user asked, `manual`) nobody has touched the keyboard or mouse for `Away`.
    /// `sinceInput` null: unknown, which is not away.
    public static string? Gate(DateTime nowUtc, DateTime lastWriteUtc, bool endsTurn, string? status, TimeSpan? sinceInput, bool manual)
    {
        if (status is not ("idle" or "busy" or "shell") || status != "idle" && !endsTurn) return "busy";
        if (nowUtc - lastWriteUtc < Quiet) return "recent-activity";
        if (!endsTurn) return "mid-turn";
        if (!manual && !(sinceInput >= Away)) return "user-active";
        return null;
    }

    /// `Gate` for a live default-login window, read from disk now: its session record (same pid and session, the same
    /// process), its transcript, and the user's last input.
    /// `anyTurn` (the `/remote-control` nudge): no wait for an idle window, a quiet transcript or an absent user: only a live
    /// session whose record is not at a permission prompt (or unreadable) is ready.
    public static string? Ready(string configDir, int pid, string sessionId, bool manual, bool anyTurn = false, Func<TimeSpan?>? sinceInput = null)
    {
        try
        {
            foreach (var rec in Directory.GetFiles(Path.Combine(configDir, "sessions"), "*.json"))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(rec));
                var r = doc.RootElement;
                if (!r.TryGetProperty("pid", out var p) || !p.TryGetInt32(out var id) || id != pid || Str(r, "sessionId") != sessionId) continue;
                if (!ResumeStopped.IsLiveClaude(pid, Str(r, "procStart"), kill: true)) return "not-live";
                if (anyTurn) return Str(r, "status") is "idle" or "busy" or "shell" ? null : "busy";
                if (Str(r, "cwd") is not { } cwd || ResumeStopped.TranscriptOf(configDir, sessionId, cwd) is not { } t) return "no-transcript";
                // The transcript's own write time, not the session folder's: a running workflow writes there all the time.
                // A turn that ended at a usage-limit error is as settled as a finished reply: the prompt is waiting either way.
                var tail = ResumeStopped.Tail(t).ToList();
                return Gate(DateTime.UtcNow, File.GetLastWriteTimeUtc(t), ResumeStopped.EndsTurn(tail) || ResumeStopped.EndsAtLimit(tail), Str(r, "status"), (sinceInput ?? SinceInput)(), manual);
            }
            return "no-session";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { return "unreadable"; }
    }

    /// `claudeArgs` plus `--remote-control` when `on`, the transcript shows RC was connected, and the args do not ask already.
    /// The stopped session's own transcript decides, whatever `remoteControlAtStartup` says: the engine's `--restore-rc` looks
    /// only at the profile the new window runs in. No title goes with it: Remote Control is always the bare command.
    public static string[] WithRc(string[] claudeArgs, string transcript, bool on) =>
        !on || claudeArgs.Any(a => a is "--remote-control" or "--rc" || a.StartsWith("--remote-control=") || a.StartsWith("--rc="))
            || !BridgeOf(transcript).Used ? claudeArgs
            : [.. claudeArgs, "--remote-control"];

    /// The name a session goes by: its `/rename` title, else the fresh title Shiftbar made at the last switch
    /// (`SessionTitles`), else the title Claude Code gave it. Names the terminal tab of a resumed or continued window
    /// (never the Remote Control line). Null when there is none, or it holds
    /// characters that could not be typed and read back reliably (see `Typeable`). `titles`: the store (tests).
    public static string? TitleOf(string transcript, SessionTitles? titles = null)
    {
        var (customs, ai) = Titles(transcript);
        titles ??= SessionTitles.Load();
        var sid = Path.GetFileNameWithoutExtension(transcript);
        return Typeable(titles.Renamed(sid, customs, ai)) ?? SessionTitles.Short(Typeable(titles.Current(sid)) ?? Typeable(ai));
    }

    /// The transcript's `custom-title` values, oldest first, and its newest `ai-title`.
    internal static (List<string> Customs, string? Ai) Titles(string transcript)
    {
        var (customs, ai) = (new List<string>(), (string?)null);
        try
        {
            foreach (var line in ResumeStopped.Tail(transcript, ScanBytes))
            {
                var isCustom = line.Contains("\"custom-title\"", StringComparison.Ordinal);
                if (!isCustom && !line.Contains("\"ai-title\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    if (isCustom && Str(doc.RootElement, "type") == "custom-title" && Str(doc.RootElement, "customTitle") is { } c) customs.Add(c);
                    else if (Str(doc.RootElement, "type") == "ai-title") ai = Str(doc.RootElement, "aiTitle") ?? ai;
                }
                catch (JsonException) { } // a line cut by the tail window, or one being written
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return (customs, ai);
    }

    /// `title` with runs of whitespace made one space and cut to 60 characters at a word, or null when empty or when it
    /// holds a character outside printable Latin (control characters, emoji, CJK): those are typed as key events with no
    /// key and drawn two cells wide, so the prompt could not be read back to check what was typed. A `"` becomes `'`: the
    /// title also rides in a console's command line, where Windows Terminal re-joins tokens that must never hold a `"`.
    internal static string? Typeable(string? title)
    {
        if (title == null) return null;
        var t = string.Join(' ', title.Replace('"', '\'').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (t.Length == 0 || t.Any(c => c < ' ' || c is > '~' and < ' ' || c > 'ɏ' && "–—‘’“”…·".IndexOf(c) < 0)) return null;
        if (t.Length > 60) t = t[..60] is var cut && cut.LastIndexOf(' ') is > 20 and var sp ? cut[..sp] : cut;
        return t;
    }

    /// How long since the last keyboard or mouse input in this session; null when it cannot be read.
    public static TimeSpan? SinceInput()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime)) : null;
    }

    static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cbSize, dwTime; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
}

/// The reconnects owed after switches, one per window: queued at a switch, typed when the gates allow, confirmed by a new
/// `bridge-session` record owned by the new login. Unconfirmed after `ConfirmWait` it is tried once more after `RetryWait`,
/// then given up (the tray offers a button). Pure: the clock and every observation are passed in.
public sealed class RcReconnect
{
    /// `FirstWait`: how long after a switch is noticed the first `/remote-control` waits. Typed sooner (0 s, then 2 s: sent
    /// 8-10 s after the switch in the log of 2026-11-30), Claude Code answers with its "signed-in account changed ... Remote
    /// Control isn't connected" dialog, which asks for ~10 s for the old connection to turn off first. `DismissWait`: the wait
    /// after Shiftbar pressed that dialog's Continue. `Settle`: how long a switch holds back the carry-on line.
    public static readonly TimeSpan FirstWait = TimeSpan.FromSeconds(15), DismissWait = TimeSpan.FromSeconds(15), Settle = TimeSpan.FromSeconds(15), ConfirmWait = TimeSpan.FromSeconds(60),
        RetryWait = TimeSpan.FromMinutes(2), Backoff = TimeSpan.FromSeconds(10), Patience = TimeSpan.FromMinutes(30);
    /// Times `/remote-control` may be typed for one switch: the first try and its one retry.
    public const int MaxTries = 2;

    public enum Step { Wait, Nudge, Done, GiveUp, Drop }

    /// `mark`: the transcript's length when first queued; only a record past it confirms.
    public sealed class Entry(string sessionId, int pid, string transcript, string cwd, string newUuid, int switchId, long mark = 0)
    {
        public long Mark { get; } = mark;
        public string SessionId { get; } = sessionId;
        public int Pid { get; } = pid;
        public string Transcript { get; } = transcript;
        public string Cwd { get; } = cwd;
        public string NewUuid { get; } = newUuid;
        public int Switch { get; } = switchId;
        public bool Sent { get; internal set; }
        public int Tries { get; internal set; }
        /// Times Claude Code's "isn't connected" dialog was dismissed for this window; the third one counts as a try.
        public int Dismissals { get; internal set; }
        /// The gate's last reason for not typing yet, so the log shows each change once.
        public string? Why { get; set; }
        public string? Said { get; set; }
        public DateTime NotBefore { get; internal set; }
        public DateTime SentAt { get; internal set; }
        public DateTime GiveUpAt { get; internal set; }
        public string Folder => Path.GetFileName(Cwd.TrimEnd('\\', '/'));
    }

    readonly Dictionary<string, Entry> _live = [];
    readonly HashSet<string> _queued = []; // "session#switch": never queued twice for one switch
    readonly Dictionary<string, long> _lapsed = []; // given up on, so still without RC: owed again at the next switch

    public IReadOnlyCollection<Entry> Entries => _live.Values;
    /// The windows a new switch owes a reconnect whatever their newest record says (still owed, or given up on), with their marks.
    public Dictionary<string, long> Owed()
    {
        var owed = new Dictionary<string, long>(_lapsed);
        foreach (var e in _live.Values) owed[e.SessionId] = e.Mark;
        return owed;
    }
    /// Whether `e` is still the reconnect owed to its window (a later switch replaces it).
    public bool Owes(Entry e) => _live.TryGetValue(e.SessionId, out var cur) && cur == e;

    void Forget(Entry e) { if (Owes(e)) _live.Remove(e.SessionId); }

    /// Owes `e` a reconnect, replacing one owed for an earlier switch. False when this switch already queued it.
    public bool Queue(Entry e, DateTime now)
    {
        if (!_queued.Add($"{e.SessionId}#{e.Switch}")) return false;
        e.NotBefore = now + FirstWait;
        e.GiveUpAt = now + Patience;
        _live[e.SessionId] = e;
        _lapsed.Remove(e.SessionId);
        return true;
    }

    /// A reconnect the user asked for and the helper already typed: only its confirmation is waited for, no retry.
    public void Track(Entry e, DateTime now)
    {
        (e.Sent, e.SentAt, e.Tries) = (true, now, MaxTries);
        _live[e.SessionId] = e;
    }

    /// What to do with `e` now. `alive`: its window still runs; `confirmed`: its newest RC connection is the new login's.
    /// Done, GiveUp and Drop forget it.
    public Step Next(Entry e, DateTime now, bool alive, bool confirmed)
    {
        var step = !alive ? Step.Drop
            : confirmed ? Step.Done
            : e.Sent ? (now - e.SentAt < ConfirmWait ? Step.Wait : e.Tries >= MaxTries ? Step.GiveUp : Retry(e, now))
            : e.Tries >= MaxTries || now >= e.GiveUpAt ? Step.GiveUp
            : now >= e.NotBefore ? Step.Nudge : Step.Wait;
        if (step is Step.Done or Step.GiveUp or Step.Drop) Forget(e);
        if (step == Step.GiveUp) _lapsed[e.SessionId] = e.Mark;
        return step;
    }

    static Step Retry(Entry e, DateTime now)
    {
        (e.Sent, e.NotBefore, e.GiveUpAt) = (false, now + RetryWait, now + RetryWait + Patience);
        return Step.Wait;
    }

    /// The tray's own gate said not yet: look again after `Backoff`.
    public void Later(Entry e, DateTime now) => e.NotBefore = now + Backoff;

    /// The helper's answer (`ConsoleNudge` result line). "sent": typed and entered, so its confirmation is waited for.
    /// "aborted": typed and removed again, a try spent. "left": something other than our text sits in the box, nothing
    /// more is typed (GiveUp). "dismissed": Claude Code's "isn't connected" dialog was closed with Continue, nothing else
    /// done, no try spent (a third time it is): typed again after `DismissWait`. Anything else typed nothing: tried again
    /// after `Backoff`.
    public Step Report(Entry e, string result, DateTime now)
    {
        switch (result.Split(' ', 2)[0])
        {
            case "dismissed":
                if (++e.Dismissals >= 3) e.Tries++;
                e.NotBefore = now + DismissWait;
                return Step.Wait;
            case "sent":
                (e.Sent, e.SentAt) = (true, now);
                e.Tries++;
                return Step.Wait;
            case "aborted":
                e.Tries++;
                e.NotBefore = now + Backoff;
                return Step.Wait;
            case "cannot": // the window cannot be typed into at all (macOS, another terminal): said once, not tried again for this switch
                Forget(e);
                return Step.GiveUp;
            case "left":
                Forget(e); // not lapsed: something sits in that box, nothing is typed there again
                return Step.GiveUp;
            default:
                e.NotBefore = now + Backoff;
                return Step.Wait;
        }
    }
}

/// Notices switches of the default login, queues the windows that lost Remote Control and drives the queue: the same on
/// Windows and macOS, which differ in how a window is waited for and typed into.
public sealed class RcPass
{
    public RcReconnect Queue { get; } = new();
    /// The default login as last observed.
    public int? Seen { get; private set; }
    string? _uuid; // its account uuid read at the same time
    int _switch;
    bool _busy;
    DateTime _next; // the queue is looked at every few seconds, not on every watch poll

    public required Func<bool> Reconnect { get; init; }
    /// A window that is reopened on its own account, connected again there.
    public required Func<LiveSession, bool> Kept { get; init; }
    /// Why `/remote-control` cannot be typed into the window yet, or null when it can.
    public required Func<RcReconnect.Entry, string?> Waits { get; init; }
    /// Types it (`manual`: the person asked) and answers as `ConsoleNudge` does.
    public required Func<RcReconnect.Entry, bool, Task<string>> Nudge { get; init; }
    /// Given up on (`left`: something sits in its box, so nothing more is typed there).
    public required Action<RcReconnect.Entry, bool> Dropped { get; init; }
    public required Action<string> Log { get; init; }
    public required Action<Exception> Failed { get; init; }
    /// The windows just found to owe a reconnect, and the account switched to.
    public Action<IReadOnlyList<RcReconnect.Entry>, int>? Queued { get; init; }
    public Func<string> Folder { get; init; } = () => ResumeStopped.DefaultDir;
    public Func<string?> Uuid { get; init; } = () => RemoteControl.LoginUuid();

    /// Every listing and every switch: a change of the default login (manual, automatic, at a limit, or from outside) queues
    /// reconnects for the windows it dropped.
    public void Observe(int? active)
    {
        if (active == null || active == Seen && _uuid != null) return;
        var uuid = Uuid(); // read with the account number it goes with, at each change
        if (uuid == null && Seen != null && Seen != active) return; // unreadable now (being rewritten): the change is seen again next time
        if (Seen is { } was && was != active && uuid != null && Reconnect())
            _ = QueueAsync(_uuid, uuid, ++_switch, active.Value);
        (Seen, _uuid) = (active, uuid);
    }

    async Task QueueAsync(string? was, string now, int switchId, int account)
    {
        try
        {
            var owed = Queue.Owed(); // still owed from an earlier switch: owed on this one's login now, past the same mark
            var dir = Folder();
            var found = await Task.Run(() =>
            {
                var list = new List<RcReconnect.Entry>();
                foreach (var s in ResumeStopped.LiveSessions([(dir, null)]))
                {
                    if (Kept(s)) continue;
                    if (ResumeStopped.TranscriptOf(s.ConfigDir, s.SessionId, s.Cwd) is not { } t) continue;
                    if (!owed.TryGetValue(s.SessionId, out var mark))
                    {
                        try { mark = new FileInfo(t).Length; } // taken before the read: a record appended meanwhile is past it
                        catch (IOException) { continue; }
                        if (!RemoteControl.Dropped(RemoteControl.BridgeOf(t, s.StartedUtc), was, now)) continue;
                    }
                    list.Add(new(s.SessionId, s.Pid, t, s.Cwd, now, switchId, mark));
                }
                return list;
            });
            var queued = found.Count(e => Queue.Queue(e, DateTime.UtcNow));
            Queued?.Invoke(found, account);
            if (queued > 0) Log($"remote control: {queued} window(s) to reconnect after switch {switchId}");
        }
        catch (Exception e) { Failed(e); }
    }

    /// From the watch poll: each owed window is confirmed, waited on, typed into or given up on.
    public async Task TickAsync()
    {
        if (_busy || Queue.Entries.Count == 0 || DateTime.UtcNow < _next) return;
        (_busy, _next) = (true, DateTime.UtcNow.AddSeconds(5));
        try
        {
            foreach (var e in Queue.Entries.ToList())
            {
                if (!Queue.Owes(e)) continue; // replaced by a later switch while an earlier one was being typed
                var dir = Folder();
                var (alive, confirmed) = await Task.Run(() => (ResumeStopped.LiveSessions([(dir, null)]).Any(s => s.Pid == e.Pid && s.SessionId == e.SessionId),
                    RemoteControl.ConnectedSince(e.Transcript, e.Mark, e.NewUuid)));
                switch (Queue.Next(e, DateTime.UtcNow, alive, confirmed))
                {
                    case RcReconnect.Step.Done:
                        Log($"remote control: {e.SessionId} reconnected");
                        break;
                    case RcReconnect.Step.GiveUp:
                        Dropped(e, false);
                        break;
                    case RcReconnect.Step.Nudge when !Reconnect():
                        Queue.Later(e, DateTime.UtcNow);
                        break;
                    case RcReconnect.Step.Nudge:
                        if (await Task.Run(() => Waits(e)) is { } why)
                        {
                            if (e.Why != why) Log($"remote control: {e.SessionId} waiting ({why})");
                            e.Why = why;
                            Queue.Later(e, DateTime.UtcNow);
                            break;
                        }
                        var result = await Nudge(e, false);
                        if (e.Said != result) Log($"remote control: {e.SessionId} {e.Said = result}"); // tried again and again: told once
                        if (Queue.Report(e, result, DateTime.UtcNow) == RcReconnect.Step.GiveUp) Dropped(e, result.StartsWith("left"));
                        break;
                }
            }
        }
        catch (Exception e) { Failed(e); }
        finally { _busy = false; }
    }

    /// The person asked for this window's reconnect: typed without waiting for them to be away. Null: typed (or connected
    /// already, `connected`); else the reason it could not be.
    public async Task<(string? Why, bool Connected)> AskedAsync(RcReconnect.Entry e)
    {
        if (await Task.Run(() => RemoteControl.ConnectedSince(e.Transcript, e.Mark, e.NewUuid))) return (null, true);
        var result = await Nudge(e, true);
        Log($"remote control: {e.SessionId} {result} (asked)");
        if (result.StartsWith("dismissed")) // Claude Code asked for ~10 s before the next /remote-control
        {
            await Task.Delay(RcReconnect.DismissWait);
            result = await Nudge(e, true);
            Log($"remote control: {e.SessionId} {result} (asked, again)");
        }
        if (result.StartsWith("sent ") || result == "sent") { Queue.Track(e, DateTime.UtcNow); return (null, false); }
        return (result.Split(' ').ElementAtOrDefault(1) ?? "error", false);
    }
}
