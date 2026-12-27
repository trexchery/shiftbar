// The process seam (Python's subprocess and shutil.which).
using System.Diagnostics;
using System.Text;

namespace Cswap;

internal sealed class ProcessSpec(string fileName, params string[] args)
{
    public string FileName { get; set; } = fileName;
    public List<string> Args { get; } = [.. args];
    /// <summary>Written to the child's standard input (then closed); null: inherit ours.</summary>
    public string? Input { get; set; }
    public double? TimeoutS { get; set; }
    /// <summary>The child's whole environment; null: the World's.</summary>
    public IDictionary<string, string>? Env { get; set; }
    public string? Cwd { get; set; }
    public bool CaptureOutput { get; set; } = true;
    public bool NoWindow { get; set; }
}

internal sealed record ProcessOutcome(int ExitCode, string Stdout, string Stderr);

/// <summary>subprocess.TimeoutExpired.</summary>
internal sealed class ProcessTimeout(string program, double seconds)
    : Exception($"Command '{program}' timed out after {PyCompat.Repr(seconds)} seconds");

internal interface IProcesses
{
    /// <summary>subprocess.run: ProcessTimeout, or IOException when it cannot be started.</summary>
    ProcessOutcome Run(ProcessSpec spec);
    /// <summary>subprocess.Popen. The redirections are exactly those asked for in <paramref name="info"/>.</summary>
    Process Start(ProcessStartInfo info);
    /// <summary>shutil.which over the World's PATH (never the current directory).</summary>
    string? Which(string name);
}

internal sealed class RealProcesses : IProcesses
{
    public static ProcessStartInfo StartInfo(ProcessSpec spec)
    {
        var info = new ProcessStartInfo(spec.FileName) { UseShellExecute = false, CreateNoWindow = spec.NoWindow };
        foreach (var a in spec.Args) info.ArgumentList.Add(a);
        info.Environment.Clear();
        foreach (var (k, v) in spec.Env ?? Sys.World.Env) info.Environment[k] = v;
        info.WorkingDirectory = spec.Cwd ?? Sys.Cwd;
        if (spec.CaptureOutput)
        {
            var utf8 = new UTF8Encoding(false);
            info.RedirectStandardOutput = info.RedirectStandardError = true;
            info.StandardOutputEncoding = info.StandardErrorEncoding = utf8;
        }
        if (spec.Input is not null)
        {
            info.RedirectStandardInput = true;
            info.StandardInputEncoding = new UTF8Encoding(false);
        }
        return info;
    }

    public Process Start(ProcessStartInfo info)
    {
        try { return Process.Start(info) ?? throw new IOException($"Could not start {info.FileName}"); }
        catch (System.ComponentModel.Win32Exception e) { throw new FileNotFoundException(e.Message, info.FileName); }
    }

    public ProcessOutcome Run(ProcessSpec spec)
    {
        using var process = Start(StartInfo(spec));
        var stdout = spec.CaptureOutput ? process.StandardOutput.ReadToEndAsync() : Task.FromResult("");
        var stderr = spec.CaptureOutput ? process.StandardError.ReadToEndAsync() : Task.FromResult("");
        if (spec.Input is not null)
        {
            try { process.StandardInput.Write(spec.Input); process.StandardInput.Close(); }
            catch (IOException) { } // it ended without reading
        }
        var wait = spec.TimeoutS is { } s ? (int)(s * 1000) : Timeout.Infinite;
        if (!process.WaitForExit(wait))
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw new ProcessTimeout(spec.FileName, spec.TimeoutS!.Value);
        }
        process.WaitForExit();
        return new ProcessOutcome(process.ExitCode, Newlines(stdout.Result), Newlines(stderr.Result));
    }

    private static string Newlines(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n');

    public string? Which(string name)
    {
        var windows = OperatingSystem.IsWindows();
        var extensions = windows
            ? (Sys.Env("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [];
        var named = extensions.Any(x => name.EndsWith(x, StringComparison.OrdinalIgnoreCase));
        IEnumerable<string> directories = name.Contains('/') || (windows && name.Contains('\\'))
            ? [""]
            : (Sys.Env("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in directories)
        {
            var stem = directory.Length == 0 ? name : Path.Combine(directory, name);
            if (!windows)
            {
                if (File.Exists(stem) && (File.GetUnixFileMode(stem) &
                        (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
                    return stem;
                continue;
            }
            if (named && File.Exists(stem)) return stem;
            foreach (var x in extensions)
                if (File.Exists(stem + x)) return stem + x.ToLowerInvariant();
        }
        return null;
    }
}
