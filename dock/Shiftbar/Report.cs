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
    const int LongestLine = 300, TooLong = 2000;
    const string LeftOut = "(left out)";

    /// The end of a log, for a report: at most the last 64 KB of it.
    public static string[] Tail(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            f.Seek(-Math.Min(f.Length, 65536), SeekOrigin.End);
            var lines = new StreamReader(f).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return f.Length > 65536 ? lines[1..] : lines; // the first began somewhere before
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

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
        // Cleaned first, cut after: the end of a key without its beginning would not be known for one.
        var lines = new List<string>();
        foreach (var line in Lines(string.Join('\n', log), names))
            if (line != LeftOut || lines.LastOrDefault() != LeftOut) lines.Add(line);
        if (lines.Count == 0) return text.Append("\nThe log is empty.\n").ToString();
        text.Append("\nLast lines of the log:\n");
        foreach (var line in lines.TakeLast(LogLines))
            text.Append(line.Length > LongestLine ? line[..LongestLine] + "..." : line).Append('\n');
        return text.ToString();
    }

    /// The log's lines: what happened, the exception inside it, and the program's own steps. A message that goes on over more lines
    /// (what another program printed, say) can hold anything: those lines are left out.
    static IEnumerable<string> Lines(string log, IEnumerable<string?> names)
    {
        var known = Names(names);
        foreach (var line in Prepare(log).Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)))
            if (Began().Match(line) is { Success: true } began) yield return began.Value + Clean(line[began.Length..], known);
            else if (Inner().Match(line) is { Success: true } inner) yield return inner.Value + Clean(line[inner.Length..], known);
            else if (StackLine().IsMatch(line)) yield return Clean(line, known);
            else yield return LeftOut;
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

    /// The Mac app is built without the cultures' tables, where .NET's own leaves a text as it is: it asks macOS instead.
    internal static Func<string, NormalizationForm, string> Normalize = (text, form) => text.Normalize(form);

    /// Over-eager on purpose: a line that says too little costs a question, one that says too much is published. So what cannot be
    /// told apart from someone's own words, as a folder with spaces in its name, takes its whole line along.
    public static string Redact(string text, IEnumerable<string?> names)
    {
        var known = Names(names);
        return string.Join('\n', Prepare(text).Split('\n').Select(l => Clean(l, known)));
    }

    /// What spans lines, and the same text written another way: wide and joined letters, `\u00e9`, `%40`.
    static string Prepare(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = Escaped().Replace(text, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());
        for (var n = 0; n < 2 && Percent().IsMatch(text); n++) text = Percent().Replace(text, m => Uri.UnescapeDataString(m.Value).Replace('\n', ' ').Replace('\r', ' '));
        return Engine.Redact(Pem().Replace(Invisible().Replace(Normalize(Whole(text), NormalizationForm.FormKC), ""), "[redacted]"));
    }

    /// Half a character pair, which nothing can compare, becomes the sign for one that is missing.
    static string Whole(string s) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(s));

    static string Clean(string line, Regex? names)
    {
        if (line.Length > TooLong) return LeftOut;
        // Our own stack frames keep their file and line: those are this program's, not the person's.
        if (StackLine().IsMatch(line))
        {
            line = Frame().Replace(line, m => " in " + m.Groups["file"].Value + ":line ");
            return names == null ? line : names.Replace(line, "<name>");
        }
        line = Scheme().Replace(line, "[redacted]");
        line = Token().Replace(line, "[redacted]");
        line = Url().Replace(line, "<url>");
        line = OtherQuotes().Replace(line, m => m.Value is "\u2018" or "\u2019" or "\u201A" or "\u201B" or "\u2039" or "\u203A" ? "'" : "\"");
        line = Email().Replace(line, "<email>");
        line = DoubleQuoted().Replace(line, "\"...\"");
        line = SingleQuoted().Replace(line, "'...'");
        line = BrowserProfile().Replace(line, "$1<name>");
        line = AbsolutePath().Replace(line, "<path>");
        line = ProjectFolder().Replace(line, "<project>");
        line = Id().Replace(line, "<id>");
        line = Address().Replace(line, "<address>");
        line = LocalHost().Replace(line, "<computer>");
        line = Value().Replace(line, "=...");
        if (names != null) line = names.Replace(line, "<name>");
        line = LongToken().Replace(line, "[redacted]");
        // What is left of a path, a file, a computer or an address can have more words before it, and a letter that English does not
        // have is in no message of this program.
        return Leftover().IsMatch(line) || Dotted().Matches(line).Any(m => !Known().IsMatch(m.Value)) ? LeftOut : line;
    }

    /// Every name in one expression, with its parts and without its accents: from five letters on also inside another word.
    static Regex? Names(IEnumerable<string?> names)
    {
        static string Plain(string s) => string.Concat(Normalize(s, NormalizationForm.FormD).Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark));
        var all = names.Select(n => Normalize(Whole(n ?? ""), NormalizationForm.FormKC).Trim()).SelectMany(n => NoLetter().Split(n).Where(p => p.Length > 2).Append(n).Append(NoLetter().Replace(n, "")))
            .SelectMany(n => new[] { n, Plain(n) }).Where(n => n.Length > 1 && !Ours.Contains(n))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(n => n.Length)
            .Select(n => n.Length > 4 ? Regex.Escape(n) : @"(?<![\p{L}\p{N}])" + Regex.Escape(n) + @"(?![\p{L}\p{N}])").ToList();
        return all.Count == 0 ? null : new(string.Join('|', all), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// In every report anyway, whoever has a folder of that name.
    static readonly HashSet<string> Ours = new(["shiftbar", "cswap", "claude", "claude code", "codex", "grok", "agy", "antigravity", "system", "windows", "exception"], StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"\d+(\.\d+)+(-[A-Za-z0-9.]+)?")]
    private static partial Regex VersionNumber();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(-----END [A-Z ]*PRIVATE KEY-----|\z)")]
    private static partial Regex Pem();

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT[\d:.]+(Z|[+\-]\d\d:\d\d)? ")]
    private static partial Regex Began();

    [GeneratedRegex(@"^\s*---> (\(Inner Exception #\d+\) )?")]
    private static partial Regex Inner();

    // The Mac app, built ahead of time, says how far into the method instead of the line.
    [GeneratedRegex(@"^\s+at (System|Microsoft|Shiftbar|Cswap|MS|Interop|Internal)\.[\w.`<>\[\]|+$@,&*]+\([^()\n]*\)( in [^\n]*\.cs:line \d+| \+ 0x[0-9a-f]+)?\s*$|^\s*--- End of [\w ]+---\s*$")]
    private static partial Regex StackLine();

    [GeneratedRegex(@"[\p{Cf}\x00-\x08\x0B-\x1F\x7F]")]
    private static partial Regex Invisible();

    [GeneratedRegex(@"\\u([0-9a-fA-F]{4})")]
    private static partial Regex Escaped();

    [GeneratedRegex(@"(%[0-9a-fA-F]{2})+")]
    private static partial Regex Percent();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NoLetter();

    [GeneratedRegex(@"\b(Basic|Bearer)\s+[^\s""',;]+", RegexOptions.IgnoreCase)]
    private static partial Regex Scheme();

    // By how they begin, however short: a cut one too.
    [GeneratedRegex(@"\b(sk|xai|rt|pk|rk|ya29|glpat|npm|hf|gh[pousr]|github_pat|xox[a-z])[-_.][A-Za-z0-9_\-.]+|\beyJ[A-Za-z0-9_\-.]+|\b1//[A-Za-z0-9_\-]+")]
    private static partial Regex Token();

    [GeneratedRegex(@"\b[a-z][a-z0-9+.\-]*://[^\s""'<>]+", RegexOptions.IgnoreCase)]
    private static partial Regex Url();

    [GeneratedRegex(@"[\u2018-\u201F\u2039\u203A\u00AB\u00BB\u300C-\u300F]")]
    private static partial Regex OtherQuotes();

    [GeneratedRegex(@"[\p{L}\p{N}._%+\-]+@[\p{L}\p{N}._\-]*[\p{L}\p{N}]")]
    private static partial Regex Email();

    [GeneratedRegex(@" in [^\n]*?[\\/](?<file>[\w.]+\.cs):line ")]
    private static partial Regex Frame();

    // From the first quote to the last: what is quoted can hold quotes. One that never closes takes the rest.
    [GeneratedRegex("\"[^\n]*\"|\"[^\n]*$")]
    private static partial Regex DoubleQuoted();

    // An apostrophe inside a word ("can't", "O'Brien") neither opens nor closes.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])'[^\n]*'(?![\p{L}\p{N}])|(?<![\p{L}\p{N}])'[^\n]*$")]
    private static partial Regex SingleQuoted();

    // The one thing the log says of a browser that a person made up.
    [GeneratedRegex(@"(browser: (?:closed \d+ window\(s\) of|closing) ).*")]
    private static partial Regex BrowserProfile();

    // A drive, a share, a home or a folder from the root, and all that follows up to what can end a path: folder names have spaces.
    // Not the CLIs' own commands.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])([A-Za-z]:[\\/]|\\\\|~[\\/]|%\w+%[\\/]|\$\w+[\\/]|/(?!(remote-control|login|logout|stats|usage|status|clear|resume|compact)\b(?![\\/]))(?=\S))[^""<>|*?\n]*?(?=$|[""<>|*?]|: | [-=]> )")]
    private static partial Regex AbsolutePath();

    // How Claude Code names a project's folder: the whole path with dashes.
    [GeneratedRegex(@"\b[A-Za-z]--[\w\-]+|(?<![\w\-])-(Users|home|private|Volumes|mnt)-[\w\-]+")]
    private static partial Regex ProjectFolder();

    [GeneratedRegex(@"(?<=\b(host|hostname|server|computer)\b:? )(?!is\b|was\b|name\b|has\b|did\b|key\b)[\w.\-]+|\b[\p{L}\p{N}\-]+\.(local|lan|home|internal)\b|(?<![\w:.\-])[A-Za-z][\w\-]*(?=:\d{2,5}\b(?!:))", RegexOptions.IgnoreCase)]
    private static partial Regex LocalHost();

    [GeneratedRegex(@"\b(\d{1,3}\.){3}\d{1,3}\b|\b([0-9a-fA-F]{1,4}[:\-]){4,7}[0-9a-fA-F]{1,4}\b|\b[0-9a-fA-F]{1,4}::[0-9a-fA-F:]*[0-9a-fA-F]\b")]
    private static partial Regex Address();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}\b")]
    private static partial Regex Id();

    [GeneratedRegex(@"=(?!>)[^\s=,;)]+")]
    private static partial Regex Value();

    // Letters and digits both, or very long: a key, a token or a hash of something. Or a long number.
    [GeneratedRegex(@"(?<![A-Za-z0-9_\-+=])((?=[A-Za-z_\-+=]*[0-9])(?=[0-9_\-+=]*[A-Za-z])[A-Za-z0-9_\-+=]{16,}|[A-Za-z0-9_\-+=]{40,}|\d{8,}(?!\d))")]
    private static partial Regex LongToken();

    [GeneratedRegex(@"[@\\]|[\p{L}.\-]/|\d/(?!\d)|(?=[^A-Za-z])\p{L}|%[0-9a-fA-F]{2}")]
    private static partial Regex Leftover();

    [GeneratedRegex(@"[\p{L}\p{N}_\-]+(\.[\p{L}\p{N}_\-]+)+")]
    private static partial Regex Dotted();

    [GeneratedRegex(@"^(\d+(\.\d+)+(-[a-z]+\d*)?|(System|Microsoft|Shiftbar|Cswap|MS|Interop|Internal)(\.[\w]+)+|\w+\.cs|(shiftbar|cswap|claude|codex|grok|agy|node|bun|cmd|pwsh|powershell|wt|OpenConsole|conhost|chrome|msedge)\.(exe|cmd|ps1)|(settings|sequence|accounts|credentials|claude|config|auth)\.(json|toml)|e\.g|i\.e|((api|console|platform|docs|status)\.)?(anthropic\.com|claude\.ai|claude\.com|openai\.com|x\.ai|github\.com)|chatgpt\.com)$", RegexOptions.IgnoreCase)]
    private static partial Regex Known();
}
