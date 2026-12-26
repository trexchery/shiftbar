using System.Text;
using System.Text.RegularExpressions;

namespace Shiftbar.Runs;

/// What a running command is called on its card. In order: the words the agent gave it (CHECK_WHY, ANY_CHECK_WHY), the
/// description Claude Code writes beside each command, a comment on its first line, then the command itself without the
/// set-up around it.
public static partial class Labels
{
    public const int Max = 90;

    /// CHECK_WHY='Unit tests for the import' in the command's own text (PowerShell's `$env:` form too).
    public static string? Why(string command) =>
        WhyRx().Match(command) is { Success: true } m && Tidy(m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["w"].Value) is { Length: > 0 } t ? t : null;

    [GeneratedRegex(@"(?:^|[\s;&({]|\$env:)(?:ANY_)?CHECK_WHY\s*=\s*(?:(?<s>['""])(?<q>.{1,300}?)\k<s>|(?<w>[^\s;&'""]+))", RegexOptions.Singleline)]
    private static partial Regex WhyRx();

    /// The command as the person would type it: set-up statements, folder changes and variables taken off its front.
    public static string Short(string command)
    {
        var steps = Steps(command);
        foreach (var raw in steps)
        {
            var s = raw.Trim();
            if (s.StartsWith('#') && Tidy(s.TrimStart('#', ' ')) is { Length: > 3 } note) return note;
            if (s.Length == 0 || SetupRx().IsMatch(s)) continue;
            s = AssignRx().Replace(s, "");
            if (s.Length > 0) return Tidy(s);
        }
        return Tidy(command);
    }

    /// The folder a command changes to first, when it does.
    public static string? Folder(string command)
    {
        foreach (var s in Steps(command).Take(4))
            if (CdRx().Match(s.Trim()) is { Success: true } m) return m.Groups["q"].Success ? m.Groups["q"].Value : m.Groups["w"].Value;
        return null;
    }

    [GeneratedRegex(@"^(?:cd|pushd|Set-Location|Push-Location)\s+(?:-(?:Literal)?Path\s+)?(?:(?<s>['""])(?<q>.+?)\k<s>|(?<w>\S+))\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CdRx();

    [GeneratedRegex(@"^(?:try\s*\{.*\}\s*catch\s*\{[^}]*\}|\[Console\].*|\$\w+(?::\w+)?\s*=.*|(?:export|set|source|shopt|umask|\.)\s.*|cd\s.*|pushd\s.*|(?:Set|Push)-Location\s.*|(?:[A-Za-z_]\w*=(?:'[^']*'|""[^""]*""|\S*)\s*)+|true|:|clear)$", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SetupRx();

    /// NAME=value in front of a command.
    [GeneratedRegex(@"^(?:[A-Za-z_]\w*=(?:'[^']*'|""[^""]*""|\S*)\s+)+")]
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
