namespace Shiftbar;

/// "Continue on <account>": a window stopped at a limit carries on in a new terminal, in its folder, on an account with
/// room, with the conversation resumed. The stopped window is never closed or killed; its owner closes it.
public static class ContinueOn
{
    /// The account to continue on, as `ResumeStopped.Target` picks for a stop at a limit (most room, not refused). Never the
    /// stopped window's own account, and never one whose folder is the stopped window's own or has a live claude on this
    /// session (`holdsSession`): two windows on one transcript would collide. `dirFor`: where that account resumes (`DirFor`).
    public static int? Target(StoppedSession s, IReadOnlyList<Account> accounts, Func<int, string?> dirFor, Func<string, bool> holdsSession, DateTimeOffset now,
        IReadOnlyDictionary<int, DateTimeOffset>? refusedUntil = null, IReadOnlyDictionary<(int Account, string Scope), DateTimeOffset>? scopedRefused = null)
    {
        bool Apart(Account a) => a.Number != s.Account && dirFor(a.Number) is { } d && !ResumeStopped.SameDir(d, s.ConfigDir) && !holdsSession(d);
        return ResumeStopped.Target(s with { AtLimit = true }, [.. accounts.Where(Apart)], _ => true,
            now: now, refusedUntil: refusedUntil, scopedRefused: scopedRefused);
    }

    /// The account a default-login window carries on with where it is: the login moved off the account that stopped it onto
    /// one with room, so its next message runs there. A second window on the same transcript would only collide with it.
    public static Account? InPlace(StoppedSession s, IReadOnlyList<Account> accounts, double line) =>
        s.ConfigDir == ResumeStopped.DefaultDir && accounts.FirstOrDefault(a => a.Active) is { } on && on.Number != s.Account && Summary.HasRoom(on, line)
            ? on : null;

    /// What is told of a stop, once, and what its button says.
    public sealed record Notice(string Title, string Body, string? Button = null);

    /// `own`: the account whose limit it was; `kept`: its owner keeps the window on that account; `on`: an account a new window can
    /// carry it on; `inPlace`: the default login moved there, the window carries on where it is; `types`: Shiftbar types continue
    /// into that window by itself; `next`: no Claude account has room, this other CLI has (its name).
    public static Notice Tell(StoppedSession s, Account? own, bool kept, Account? on, Account? inPlace, bool types, string? next)
    {
        var folder = Path.GetFileName(s.Cwd.TrimEnd('\\', '/'));
        var title = own != null ? $"{folder} stopped at {own.ShortName}'s limit" : $"{folder} stopped at a usage limit";
        var back = s.Limit?.ResetsAt is { } at ? Format.When(at, DateTimeOffset.Now) : null;
        if (kept) return new(title, back != null ? $"It stays on that account, as you asked, and carries on after the reset {back}." : "It stays on that account, as you asked, and carries on after the reset.");
        if (on != null) return new(title, $"Continue it on {on.ShortName} in a new terminal, conversation resumed. This window stays open until you close it.", $"Continue on {Summary.Name(on, 14)}");
        if (inPlace != null)
            return new(title, types ? $"The default login is now on {inPlace.ShortName}. Shiftbar tells that window to continue once you're away from the keyboard, or type continue there yourself."
                : $"The default login is now on {inPlace.ShortName}: type continue in that window to carry on.");
        if (next != null) return new(title, $"No Claude account has room. Continue it in {next} in a new terminal, from notes of this session (not a resume). This window stays open.", $"Continue in {next}");
        return new(title, back != null ? $"No other account has room yet. It resets {back}." : "No other account has room yet.");
    }

    /// Whether this stop was continued: the session reopened (`resumed`: "session#…" → when) since its limit error. The
    /// continued window keeps the session id, so a later stop of its own is a new one.
    public static bool Continued(StoppedSession s, IReadOnlyDictionary<string, DateTime> resumed) =>
        resumed.Any(m => m.Key.StartsWith(s.SessionId + "#", StringComparison.Ordinal) && m.Value >= (s.Limit?.At.UtcDateTime ?? DateTime.MinValue));

    /// The engine arguments: `run N [--restore-rc] -- --resume <session> "A usage limit was hit. Continue." [--remote-control]`,
    /// the last when the stopped session itself had Remote Control (`RemoteControl.WithRc`).
    public static string[] Args(StoppedSession s, int account, bool restoreRc) =>
        Launch.Run(account, restoreRc, RemoteControl.WithRc(ResumeStopped.ResumeArgs(s with { AtLimit = true }), s.Transcript, restoreRc));

    /// Where `--resume` must find the transcript for `account`: the default login's dir when it is the active one (`cswap
    /// run` then runs plain `claude`), else its profile, or where `cswap run` creates it on the first run. Null: not listed.
    public static string? DirFor(int account, IReadOnlyList<Account> accounts) =>
        accounts.FirstOrDefault(a => a.Number == account) is not { } a ? null
        : a.Active ? ResumeStopped.DefaultDir : ResumeStopped.ProfileDir(a) ?? ResumeStopped.NewProfileDir(a);

    /// Copies the conversation where the new window resumes it, then opens that window. `remember`: the limit error the
    /// copy carries, so the watcher does not take it for a new refusal of the target account.
    public static void Start(Engine engine, StoppedSession s, Account target, string dir, bool restoreRc, Action<DateTimeOffset> remember)
    {
        if (s.Limit is { } l && l.At != default) remember(l.At);
        ResumeStopped.CopyTranscript(s, dir);
        engine.LaunchConsole(RemoteControl.TitleOf(s.Transcript) ?? $"Claude · {target.ShortName} · continued", s.Cwd, Args(s, target.Number, restoreRc));
    }
}
