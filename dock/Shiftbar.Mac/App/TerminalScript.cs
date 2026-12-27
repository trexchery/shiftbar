using System.Text;

namespace Shiftbar.Mac;

/// A command for the person's Terminal: a private script that deletes itself once the shell reads it.
internal static class TerminalScript
{
    /// One word for a shell, whatever is in it.
    public static string Quote(string s) =>
        s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || "@%+=:,./-_".Contains(c)) ? s : "'" + s.Replace("'", "'\"'\"'") + "'";

    /// `env`: what the launcher is told, never a credential. `cwd`: where it starts.
    public static string Text(IReadOnlyList<string> argv, string? cwd, IEnumerable<(string Name, string Value)> env)
    {
        var lines = new StringBuilder("#!/bin/bash\nset -e\nrm -- \"$0\"\n");
        if (cwd != null) lines.Append("cd -- ").Append(Quote(cwd)).Append('\n');
        foreach (var (name, value) in env) lines.Append("export ").Append(name).Append('=').Append(Quote(value)).Append('\n');
        return lines.Append("exec ").Append(string.Join(' ', argv.Select(Quote))).Append('\n').ToString();
    }

    /// The script in `data`/terminal, which only this user may read.
    public static string Write(string data, string text)
    {
        var folder = Path.Combine(data, "terminal");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"session-{Guid.NewGuid():N}.command");
        var how = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            how.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }
        using (var file = new StreamWriter(path, new UTF8Encoding(false), how)) file.Write(text);
        return path;
    }
}
