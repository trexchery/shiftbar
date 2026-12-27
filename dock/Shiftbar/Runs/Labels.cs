using System.Text;
using System.Text.RegularExpressions;

namespace Shiftbar.Runs;

/// What a running command is called on its card. In order: the words the agent gave it (CHECK_WHY, ANY_CHECK_WHY), the
/// description Claude Code writes beside each command, a comment on its first line, then the command itself without the
/// set-up around it.
public static partial class Labels
{
    public const int Max = 90;

    /// A command can be anything: what takes a pattern longer than this is shown as it is.
    const int LongestMs = 250;

    /// CHECK_WHY='Unit tests for the import' in the command's own text (PowerShell's `$env:` form too).
    public static string? Why(string command)
    {
        try { return Said(command); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    static string? Said(string command) =>
        WhyRx().Match(command) is { Success: true } m && Tidy(m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["w"].Value) is { Length: > 0 } t ? t : null;

    [GeneratedRegex(@"(?:^|[\s;&({]|\$env:)(?:ANY_)?CHECK_WHY\s*=\s*(?:(?<s>['""])(?<q>.{1,300}?)\k<s>|(?<w>[^\s;&'""]+))", RegexOptions.Singleline, LongestMs)]
    private static partial Regex WhyRx();

    /// The command as the person would type it: set-up statements, folder changes and variables taken off its front.
    public static string Short(string command)
    {
        try { return Named(command); }
        catch (RegexMatchTimeoutException) { return Tidy(command); }
    }

    static string Named(string command)
    {
        // A script typed into the command is not a list of steps: its own first comment names it, else its language.
        var plain = HereRx().Replace(command, m =>
        {
            if (!ScriptRx().IsMatch(m.Groups["cmd"].Value)) return "\n"; // a file being written
            var first = m.Groups["body"].Value.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
            return "\n" + (first.StartsWith('#') && !first.StartsWith("#!") && first.TrimStart('#', ' ').Length > 3 ? first : Language(m.Groups["cmd"].Value) + " script") + "\n";
        });
        plain = Unwrapped(plain);
        var steps = Steps(plain);
        var loops = false;
        string? awaited = null, look = null;
        var waits = command.Contains("sleep", StringComparison.OrdinalIgnoreCase);
        foreach (var raw in steps)
        {
            var s = InsideRx().Replace(raw.Trim(), "");
            if (FunctionRx().Match(s) is { Success: true } f) s = f.Groups["body"].Value.Trim(' ', ';', '}', '\n', '\r');
            if (s.StartsWith('#') && Tidy(s.TrimStart('#', ' ')) is { Length: > 3 } note) return note;
            if (s.Length == 0 || SetupRx().IsMatch(s)) continue;
            var loop = LoopRx().IsMatch(s);
            // What only asks a question says what is waited for, not what is done.
            if ((loop || AskRx().IsMatch(s)) && FileRx().Matches(s) is { Count: > 0 } files) awaited ??= files[^1].Value;
            if (loop) { loops = true; continue; }
            if (AskRx().IsMatch(s)) continue;
            s = QuietRx().Replace(AroundRx().Replace(AssignRx().Replace(s, ""), ""), "");
            if (Unwrapped(s) is var inner && inner != s) return Named(inner);
            // Looking at what something left behind is the work only when nothing else is.
            if (LookRx().IsMatch(s)) { look ??= s; continue; }
            if (InlineRx().IsMatch(s)) return Language(s) + " script";
            if (s.Length > 0) return Tidy(PathRx().Replace(s, "${leaf}"));
        }
        if (loops && waits) return awaited != null ? "Waiting for " + awaited : "Waiting, looking again now and then";
        return look != null ? Tidy(PathRx().Replace(look, "${leaf}")) : Tidy(command);
    }

    /// What a shell was started for: `& 'C:\…\bash.exe' -lc 'npm test'` is `npm test`.
    static string Unwrapped(string command)
    {
        for (var i = 0; i < 3 && ShellRx().Match(command.Trim()) is { Success: true } m && m.Groups["in"].Value.Trim().Length > 0; i++) command = m.Groups["in"].Value;
        return command;
    }

    [GeneratedRegex(@"^(?:&\s*)?(?:'[^']*[\\/]|""[^""]*[\\/]|[^\s'""]*[\\/])?(?:bash|sh|zsh|pwsh|powershell)(?:\.exe)?['""]?\s+(?:-(?!l?c\b|Command\b)\w+\s+(?:(?:Bypass|RemoteSigned|Hidden)\s+)?)*-(?:l?c|Command)\s+(?<s>['""])(?<in>.*)\k<s>\s*$", RegexOptions.IgnoreCase | RegexOptions.Singleline, LongestMs)]
    private static partial Regex ShellRx();
    /// What only limits or quiets a command, around it: timeout 580, nice -n 10, nohup, time.
    [GeneratedRegex(@"^(?:(?:timeout\s+(?:-\S+\s+)*\d+[smh]?|nice(?:\s+-n\s*-?\d+|\s+-\d+)?|nohup|time|command|exec|caffeinate(?:\s+-\w+)*)\s+)+(?=\S)", RegexOptions.None, LongestMs)]
    private static partial Regex AroundRx();
    /// 2>&1, >/dev/null, 2>$null
    [GeneratedRegex(@"\s+(?:[12&]?>{1,2}\s*(?:/dev/null|\$null|NUL)|[12]>&[12])(?=\s|$)", RegexOptions.IgnoreCase, LongestMs)]
    private static partial Regex QuietRx();

    static string Language(string command) => command.TrimStart() switch
    {
        var c when c.StartsWith("node", StringComparison.OrdinalIgnoreCase) || c.StartsWith("bun", StringComparison.OrdinalIgnoreCase) || c.StartsWith("deno", StringComparison.OrdinalIgnoreCase) => "JavaScript",
        var c when c.StartsWith("py", StringComparison.OrdinalIgnoreCase) || c.StartsWith("uv", StringComparison.OrdinalIgnoreCase) => "Python",
        var c when c.StartsWith("ruby", StringComparison.OrdinalIgnoreCase) => "Ruby",
        _ => "Shell",
    };

    /// A here-document: the command it is given to, and what lies between its marks.
    [GeneratedRegex(@"(?<cmd>[^\n;&|]*?)<<-?\s*(?<s>['""]?)(?<mark>\w+)\k<s>[^\n]*\n(?<body>.*?)(?:\n\s*\k<mark>(?=\s|$|[;)&|])|$)", RegexOptions.Singleline, LongestMs)]
    private static partial Regex HereRx();
    [GeneratedRegex(@"^\s*(?:\w+=\S*\s+)*(?:uv\s+run\s+)?(?:python[\d.]*|py|node|bun|deno|ruby|bash|sh|zsh)(?:\.exe)?\b(?!.*>)", RegexOptions.IgnoreCase, LongestMs)]
    private static partial Regex ScriptRx();
    /// python -c "…", node -e "…".
    [GeneratedRegex(@"^(?:uv\s+run\s+)?(?:python[\d.]*|py|node|bun|ruby)(?:\.exe)?\s+(?:-\w+\s+)*-[ce]\s", RegexOptions.IgnoreCase, LongestMs)]
    private static partial Regex InlineRx();
    /// What only goes round the work, or passes the time.
    [GeneratedRegex(@"^(?:(?:for|while|until|if|elif)\s.*|done\b.*|fi|else|sleep\s+\S+|Start-Sleep\b.*|break|continue)$", RegexOptions.IgnoreCase | RegexOptions.Singleline, LongestMs)]
    private static partial Regex LoopRx();
    /// [ -f done.txt ], grep -q "done" run.log: a question, not work.
    [GeneratedRegex(@"^!?\s*(?:\[\[?\s.*\]|test\s+-\w\s.*|(?:grep|rg)\s+(?:-\w+\s+)*-\w*q\w*\s.*)$", RegexOptions.Singleline, LongestMs)]
    private static partial Regex AskRx();
    [GeneratedRegex(@"^(?:grep|rg|tail|head|cat|wc|ls|echo|printf|sed\s+-n|cut|sort|stat)\b(?![^|]*\s-[a-zA-Z]*f\b)", RegexOptions.IgnoreCase, LongestMs)]
    private static partial Regex LookRx();
    /// r() { node x.js "$1"; }
    [GeneratedRegex(@"^(?:function\s+)?[\w-]+\s*\(\)\s*\{(?<body>.*)$", RegexOptions.Singleline, LongestMs)]
    private static partial Regex FunctionRx();
    /// A file's own name, whatever folder it lies in.
    [GeneratedRegex(@"[\w-][\w.-]*\.[A-Za-z]\w{0,7}(?=['""\s\])]|$)", RegexOptions.None, LongestMs)]
    private static partial Regex FileRx();
    [GeneratedRegex(@"^(?:do|then|else)\s+", RegexOptions.IgnoreCase, LongestMs)]
    private static partial Regex InsideRx();
    /// A path of more than two folders: its last part says which file it is.
    [GeneratedRegex(@"(?<=^|\s|['""])(?:[A-Za-z]:|~)?(?:[\\/][^\\/\s'""]+){2,}[\\/](?<leaf>[^\\/\s'""]+)", RegexOptions.None, LongestMs)]
    private static partial Regex PathRx();

    /// The folder a command changes to first, when it does.
    public static string? Folder(string command)
    {
        try
        {
            foreach (var s in Steps(command).Take(4))
                if (CdRx().Match(s.Trim()) is { Success: true } m) return m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["w"].Value;
        }
        catch (RegexMatchTimeoutException) { }
        return null;
    }

    [GeneratedRegex(@"^(?:cd|pushd|Set-Location|Push-Location)\s+(?:-(?:Literal)?Path\s+)?(?:(?<s>['""])(?<q>.+?)\k<s>|(?<w>\S+))\s*$", RegexOptions.IgnoreCase, LongestMs)]
    private static partial Regex CdRx();

    [GeneratedRegex(@"^(?:if\s*\(\$ExecutionContext\b.*|try\s*\{.*\}\s*catch\s*\{[^}]*\}|\[Console\].*|\$\w+(?::\w+)?\s*=.*|(?:export|set|source|shopt|umask|\.)\s.*|cd\s.*|pushd\s.*|(?:Set|Push)-Location\s.*|(?:[A-Za-z_]\w*=(?:'[^']*'|""[^""]*""|(?!['""])\S*)(?:\s+|$))+|true|:|clear)$", RegexOptions.IgnoreCase | RegexOptions.Singleline, LongestMs)]
    private static partial Regex SetupRx();

    /// NAME=value in front of a command.
    [GeneratedRegex(@"^(?:[A-Za-z_]\w*=(?:'[^']*'|""[^""]*""|(?!['""])\S*)\s+)+", RegexOptions.None, LongestMs)]
    private static partial Regex AssignRx();

    /// Splits on new lines, `;`, `&&` and `||` outside quotes and braces.
    static List<string> Steps(string command)
    {
        var parts = new List<string>();
        var cur = new StringBuilder();
        char quote = '\0';
        var depth = 0;
        for (var i = 0; i < command.Length && parts.Count < 40; i++)
        {
            var c = command[i];
            if (quote != '\0') { if (c == quote) quote = '\0'; cur.Append(c); continue; }
            if (c is '\'' or '"' && !cur.ToString().TrimStart().StartsWith('#')) { quote = c; cur.Append(c); continue; }
            if (c is '{' or '(') depth++;
            else if (c is '}' or ')') { depth = Math.Max(0, depth - 1); cur.Append(c); if (depth == 0 && c == '}' && !command.AsSpan(i + 1).TrimStart().StartsWith("catch", StringComparison.OrdinalIgnoreCase) && cur.ToString().TrimStart().StartsWith("try", StringComparison.OrdinalIgnoreCase)) Cut(); continue; }
            var two = c is '&' or '|' && i + 1 < command.Length && command[i + 1] == c;
            if (depth == 0 && (c is '\n' or '\r' or ';' || two)) { Cut(); if (two) i++; continue; }
            cur.Append(c);
        }
        Cut();
        return parts;
        void Cut() { if (cur.ToString().Trim() is { Length: > 0 } s) parts.Add(s); cur.Clear(); }
    }

    /// One line, single spaces, cut with an ellipsis.
    public static string Tidy(string text)
    {
        var s = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return s.Length <= Max ? s : s[..(Max - 1)].TrimEnd() + "…";
    }

    /// Letters and digits only: the same command compares equal however a shell quoted it.
    public static string Bare(string s, int max = int.MaxValue)
    {
        var sb = new StringBuilder(Math.Min(s.Length, 512));
        foreach (var c in s) { if (char.IsLetterOrDigit(c)) sb.Append(c); if (sb.Length >= max) break; }
        return sb.ToString();
    }
}
