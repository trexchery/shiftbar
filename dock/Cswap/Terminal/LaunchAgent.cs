// launch_agent.py: the macOS LaunchAgent that starts the menu bar at login. The menu bar itself stays the
// Python app (shiftbar_mac), so `cswap menubar` starts that.
namespace Cswap;

/// <summary>install(): {"label", "plist", "program", "stdout_log", "stderr_log"}.</summary>
internal sealed record LaunchInstall(string Label, string Plist, List<string> Program, string StdoutLog, string StderrLog);

/// <summary>uninstall(): {"label", "was_loaded", "removed_plist"}.</summary>
internal sealed record LaunchRemoval(string Label, bool WasLoaded, bool RemovedPlist);

/// <summary>status(): installed / loaded, plus the job's own state and pid.</summary>
internal sealed record LaunchStatus(string Label, bool Installed, bool Loaded, string? State, long? Pid, string Plist);

internal static class LaunchAgent
{
    public const string Label = "com.cswap.menubar";

    public static string PlistPath(string label = Label, string? home = null) => throw new NotImplementedException();
    public static (string Stdout, string Stderr) LogPaths(string label = Label, string? home = null) => throw new NotImplementedException();
    public static byte[] BuildPlist(IReadOnlyList<string>? program = null, string label = Label, string? home = null) =>
        throw new NotImplementedException();
    /// <summary>argv launchd should run.</summary>
    public static List<string> ResolveProgram() => throw new NotImplementedException();
    public static LaunchStatus Status(string label = Label, uint? uid = null, string? home = null) => throw new NotImplementedException();
    /// <summary>Write the plist and (re)load it. Safe to repeat.</summary>
    public static LaunchInstall Install(string label = Label, string? home = null, IReadOnlyList<string>? program = null, uint? uid = null) =>
        throw new NotImplementedException();
    public static LaunchRemoval Uninstall(string label = Label, string? home = null, uint? uid = null) => throw new NotImplementedException();
    /// <summary>`cswap menubar` with no flags: shiftbar_mac.main(["menubar"]) in Python.</summary>
    public static void StartMenubar() => throw new NotImplementedException();
}
