using System.Diagnostics;

namespace Shiftbar.Mac;

/// The PATH of the person's own terminals: Finder and launchd give a short one, without Homebrew, Claude Code's own folder, or
/// what nvm, bun, volta or an npm folder of one's own add.
internal static class ShellPath
{
    /// The PATH among whatever a shell's start-up files print. fish parts it with spaces.
    public static string Read(string said)
    {
        var line = said.Split('\n').Select(l => l.TrimEnd('\r')).LastOrDefault(l => l.StartsWith("<<") && l.EndsWith(">>")) is { } found ? found[2..^2] : "";
        return line.Contains(':') ? line : line.Replace(" /", ":/");
    }

    /// Asked of the login shell; empty when it does not answer. Takes a moment.
    public static string Ask()
    {
        var shell = Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } s ? s : "/bin/zsh";
        try
        {
            var how = new ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            how.ArgumentList.Add("-lic");
            how.ArgumentList.Add("printf '\\n<<%s>>\\n' \"$PATH\"");
            using var p = Process.Start(how)!;
            p.StandardInput.Close();
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            var said = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(6000)) p.Kill(true);
            return said.Wait(1000) ? Read(said.Result) : "";
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or AggregateException) { return ""; }
    }

    /// The usual folders, then what there is, then what the shell has and they do not.
    public static string Join(string home, string? current, string shell) =>
        string.Join(':', new[] { home + "/.local/bin", "/opt/homebrew/bin", "/usr/local/bin" }
            .Concat((current ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
            .Concat(shell.Split(':').Where(d => d.StartsWith('/'))).Distinct());
}
