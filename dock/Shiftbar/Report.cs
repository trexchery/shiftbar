using System.Text;
using System.Text.RegularExpressions;

namespace Shiftbar;

/// What "Report a problem" puts on the clipboard: a short text about this install, with everything that names a person, a
/// computer, an account or a project taken out. Nothing is sent from here. Plain C#: the Mac builds it too.
public static partial class Report
{
    public const string NewIssue = "https://github.com/trexchery/shiftbar/issues/new";
    public const string Title = "Report a problem", Note = "Copied. Nothing was sent.", Go = "Open GitHub", Close = "Close";
    public const int LogLines = 40;
    const int LongestLine = 300;

    /// `clis`: each CLI's title and what `--version` said of it, null where it is not installed. `on`: see `SettingsOn`.
    /// `log`: the log's lines, any number. `names`: what else must not be said (user, computer, accounts, projects).
    public static string Build(string version, string system, IEnumerable<(string Cli, string? Version)> clis, IEnumerable<string> on,
        IEnumerable<string> log, IEnumerable<string?> names)
    {
        var text = new StringBuilder();
        text.Append("Shiftbar ").Append(version).Append('\n').Append(system).Append('\n');
        foreach (var (cli, said) in clis)
            text.Append(cli).Append(": ").Append(said == null ? "not installed" : Number(said)).Append('\n');
        var list = string.Join(", ", on);
        text.Append("On: ").Append(list.Length > 0 ? list : "nothing").Append('\n');
        var tail = log.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(LogLines).ToList();
        if (tail.Count == 0) return text.Append("\nThe log is empty.\n").ToString();
        text.Append("\nLast lines of the log:\n");
        foreach (var line in Redact(string.Join('\n', tail), names).Split('\n'))
            text.Append(line.Length > LongestLine ? line[..LongestLine] + "..." : line).Append('\n');
        return text.ToString();
    }

    /// The version number alone: what a CLI prints around it is not ours to pass on.
    static string Number(string said) => VersionNumber().Match(said) is { Success: true } m ? m.Value : "installed, version unknown";

    /// The names of the settings that are on, as the panel says them.
    public static IReadOnlyList<string> SettingsOn(DockSettings s, bool startsWithComputer, string startName = "Start with Windows") =>
    [
        .. new (bool On, string Name)[]
        {
            (s.AutoSwitch, "Auto-switch near a limit"), (s.CodexLiveSwap, "Move open Codex windows too"),
            (s.ReconnectRemoteControl, "Reconnect Remote Control after a switch"), (s.AutoPrime, "Start each 5-hour limit right away"),
            (s.BrowserFollowsAccount, "Switch the browser too"), (s.AutoProjectAccount, "Give folders their own account"),
            (s.ShowAgents, "Show what every agent runs"), (s.TabTags, "Label terminal tabs"), (s.TakeTurns, "Run heavy tests in turn"),
            (s.QuotaNotifications, "Alert me about limits"), (startsWithComputer, startName),
        }.Where(x => x.On).Select(x => x.Name),
    ];

    /// Over-eager on purpose: a line that says too little costs a question, one that says too much is published.
    public static string Redact(string text, IEnumerable<string?> names)
    {
        text = text.Replace("\r\n", "\n");
        text = Pem().Replace(text, "[redacted]");
        text = Engine.Redact(text);
        text = Url().Replace(text, "<url>");
        text = Email().Replace(text, "<email>");
        // Our own stack frames keep their file and line: those are this program's, not the person's.
        text = Frame().Replace(text, m => " in " + m.Groups["file"].Value + ":line ");
        text = DoubleQuoted().Replace(text, "\"...\"");
        text = SingleQuoted().Replace(text, "'...'");
        text = AbsolutePath().Replace(text, "<path>");
        text = RelativePath().Replace(text, "<path>");
        text = ProjectFolder().Replace(text, "<project>");
        text = LocalHost().Replace(text, "<computer>");
        text = Address().Replace(text, "<address>");
        foreach (var name in names.Select(n => n?.Trim() ?? "").Where(n => n.Length > 1)
                     .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length))
            text = Regex.Replace(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(name) + @"(?![\p{L}\p{N}])", "<name>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Id().Replace(text, "<id>");
        return LongToken().Replace(text, "[redacted]");
    }

    [GeneratedRegex(@"\d+(\.\d+)+(-[A-Za-z0-9.]+)?")]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|\z)")]
    private static partial Regex Pem();

    [GeneratedRegex(@"\b(https?|wss?|file|ssh|git)://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"[\p{L}\p{N}._%+\-]+(@|%40)[\p{L}\p{N}._\-]*[\p{L}\p{N}]")]
    private static partial Regex Email();

    [GeneratedRegex(@" in [^\n]*?[\\/](?<file>[\w.]+\.cs):line ")]
    private static partial Regex Frame();

    [GeneratedRegex("[\"\u201C][^\"\u201C\u201D\n]*[\"\u201D]")]
    private static partial Regex DoubleQuoted();

    // An apostrophe inside a word ("can't", "O'Brien") neither opens nor closes.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])'[^\n]*?'(?![\p{L}\p{N}])")]
    private static partial Regex SingleQuoted();

    // A drive, a share, a home or a system folder, and all that follows up to what can end a path: folder names have spaces.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])([A-Za-z]:[\\/]|\\\\|~[\\/]|%[A-Za-z_]+%[\\/]|/(Users|home|Volumes|private|var|tmp|opt|mnt|usr|srv|etc|root|Applications|Library|[a-z](?=/))/)[^""<>|*?\n]*?(?=$|[""<>|*?]|: | [-=]> )", RegexOptions.Multiline)]
    private static partial Regex AbsolutePath();

    [GeneratedRegex(@"(?<![\p{L}\p{N}<\\/])[\p{L}\p{N}._\-]+(\\[\p{L}\p{N}._\- ]*[\p{L}\p{N}._\-])+|(?<![\p{L}\p{N}<\\/])[\p{L}\p{N}._\-]+(/[\p{L}\p{N}._\-]+){2,}")]
    private static partial Regex RelativePath();

    // How Claude Code names a project's folder: the whole path with dashes.
    [GeneratedRegex(@"\b[A-Za-z]--[\w\-]+|(?<![\w\-])-(Users|home)-[\w\-]+")]
    private static partial Regex ProjectFolder();

    [GeneratedRegex(@"\b[\p{L}\p{N}\-]+\.(local|lan|home|internal)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LocalHost();

    [GeneratedRegex(@"\b(\d{1,3}\.){3}\d{1,3}\b|\b([0-9a-fA-F]{1,4}:){4,7}[0-9a-fA-F]{1,4}\b|\b[0-9a-fA-F]{1,4}::[0-9a-fA-F:]*[0-9a-fA-F]\b")]
    private static partial Regex Address();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\b")]
    private static partial Regex Id();

    // Long, with letters and digits both: a key, a token or a hash of something.
    [GeneratedRegex(@"(?<![A-Za-z0-9_\-+=])(?=[A-Za-z0-9_\-+=]*?[0-9])(?=[A-Za-z0-9_\-+=]*?[A-Za-z])[A-Za-z0-9_\-+=]{24,}")]
    private static partial Regex LongToken();
}
