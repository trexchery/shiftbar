using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Shiftbar.Mac;

/// Starting at login: the app's own launchd entry. The label stays what it was, so an entry the older
/// app wrote is the same one. `run`: a program and its arguments, for launchctl.
internal sealed partial class LaunchAgent(string home, string program, uint user, Func<string, string[], int> run)
{
    public const string Label = "com.shiftbar.app";

    public string File_ => PlistPath(home, Label);
    public static string PlistPath(string home, string label) => Path.Combine(home, "Library", "LaunchAgents", label + ".plist");
    public bool On => File.Exists(File_);

    static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// Runs `<program> menubar` at login; starts it again only after a crash.
    public static string Plist(string program, string home)
    {
        var logs = Path.Combine(home, "Library", "Logs").Replace('\\', '/');
        var at = program.LastIndexOfAny(['/', '\\']);
        var path = string.Join(':', new[] { at > 0 ? program[..at] : "", home.Replace('\\', '/') + "/.local/bin", "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin" }
            .Where(d => d.Length > 0).Distinct());
        var x = new StringBuilder();
        x.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n<plist version=\"1.0\">\n<dict>\n");
        x.Append("\t<key>Label</key><string>").Append(Label).Append("</string>\n");
        x.Append("\t<key>ProgramArguments</key>\n\t<array>\n\t\t<string>").Append(Esc(program)).Append("</string>\n\t\t<string>menubar</string>\n\t</array>\n");
        x.Append("\t<key>RunAtLoad</key><true/>\n\t<key>KeepAlive</key>\n\t<dict>\n\t\t<key>SuccessfulExit</key><false/>\n\t</dict>\n");
        x.Append("\t<key>ProcessType</key><string>Interactive</string>\n");
        x.Append("\t<key>EnvironmentVariables</key>\n\t<dict>\n\t\t<key>PATH</key><string>").Append(Esc(path)).Append("</string>\n\t</dict>\n");
        x.Append("\t<key>StandardOutPath</key><string>").Append(Esc($"{logs}/{Label}.log")).Append("</string>\n");
        x.Append("\t<key>StandardErrorPath</key><string>").Append(Esc($"{logs}/{Label}.err")).Append("</string>\n");
        return x.Append("</dict>\n</plist>\n").ToString();
    }

    [GeneratedRegex(@"<key>ProgramArguments</key>\s*<array>(.*?)</array>", RegexOptions.Singleline)]
    private static partial Regex Arguments();
    [GeneratedRegex(@"<string>(.*?)</string>", RegexOptions.Singleline)]
    private static partial Regex Strings();

    /// What an entry starts; null: it is not there, or not ours to read.
    public static string[]? Starts(string plist)
    {
        try
        {
            var m = Arguments().Match(System.IO.File.ReadAllText(plist));
            return m.Success ? [.. Strings().Matches(m.Groups[1].Value).Cast<Match>().Select(s => WebUtility.HtmlDecode(s.Groups[1].Value))] : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Write()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
        Directory.CreateDirectory(Path.Combine(home, "Library", "Logs"));
        System.IO.File.WriteAllText(File_, Plist(program, home));
    }

    public void Set(bool on)
    {
        var target = $"gui/{user}/{Label}";
        if (!on)
        {
            // Not booted out: that would end the very process whose menu asked.
            System.IO.File.Delete(File_);
            run("/bin/launchctl", ["disable", target]);
        }
        else
        {
            run("/bin/launchctl", ["enable", target]);
            Write(); // for the next login; starting it now would make a second one
        }
    }

    /// The entry names the program by its path: an app that was moved, or put in place of an older one, is named anew. Not from a
    /// disk image or from where macOS holds a download, for neither is where it will be; nor to a build outside a bundle.
    public void Follow()
    {
        if (!program.Contains(".app/Contents/MacOS/") || program.StartsWith("/Volumes/", StringComparison.Ordinal) || program.Contains("/AppTranslocation/")) return;
        if (Starts(File_) is not { } now || now is [var first, "menubar"] && first == program) return;
        try { System.IO.File.WriteAllText(File_, Plist(program, home)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
