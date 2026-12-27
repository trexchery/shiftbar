// Some tests let a small Python script stand in for ssh and for the CLIs on another computer: any python3 on the PATH will do.
using System.Diagnostics;

namespace Cswap.Tests;

internal static class Python
{
    public static string Exe => Found.Value;

    private static readonly Lazy<string> Found = new(() =>
    {
        var names = OperatingSystem.IsWindows() ? new[] { "python.exe" } : ["python3"];
        foreach (var folder in Guard.OriginalEnv.GetValueOrDefault("PATH", "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in names)
            {
                var path = Path.Combine(folder, name);
                // Windows puts empty stand-ins for its store on the PATH
                if (File.Exists(path) && (new FileInfo(path).Length > 0 || new FileInfo(path).LinkTarget is not null) && Asked(path) is { } exe) return exe;
            }
        throw new InvalidOperationException("These tests need a python3 on the PATH");
    });

    private static string? Asked(string path)
    {
        var info = new ProcessStartInfo(path) { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c");
        info.ArgumentList.Add("import sys, sqlite3; print(sys.executable)");
        using var process = Process.Start(info)!;
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var exe = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return process.ExitCode == 0 && File.Exists(exe) ? exe : null;
    }

    /// <summary>Runs a line of Python; its output.</summary>
    public static string Say(string code, params string[] arguments)
    {
        var info = new ProcessStartInfo(Exe) { RedirectStandardOutput = true };
        foreach (var a in new[] { "-c", code }.Concat(arguments)) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var said = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return said;
    }
}

internal static class Repository
{
    public static string Folder { get; } = Find();

    private static string Find()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (Directory.Exists(Path.Combine(d.FullName, "dock", "Cswap"))) return d.FullName;
        throw new InvalidOperationException("These tests run inside the repository");
    }
}
