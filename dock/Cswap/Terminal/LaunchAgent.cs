// launch_agent.py: the macOS LaunchAgent that starts the menu bar at login. The menu bar itself stays the
// Python app (shiftbar_mac), so `cswap menubar` starts that.
using System.Text;

namespace Cswap;

/// <summary>install(): {"label", "plist", "program", "stdout_log", "stderr_log"}.</summary>
internal sealed record LaunchInstall(string Label, string Plist, List<string> Program, string StdoutLog, string StderrLog);

/// <summary>uninstall(): {"label", "was_loaded", "removed_plist"}.</summary>
internal sealed record LaunchRemoval(string Label, bool WasLoaded, bool RemovedPlist);

/// <summary>status(): installed / loaded, plus the job's own state and pid.</summary>
internal sealed record LaunchStatus(string Label, bool Installed, bool Loaded, string? State, long? Pid, string Plist);

/// <summary>Where this program is (sys.executable); a test replaces it on the World.</summary>
internal sealed class LaunchHost
{
    public Func<string?> ProcessPath = () => Environment.ProcessPath;
}

internal static class LaunchAgent
{
    public const string Label = "com.cswap.menubar";
    private const double BootoutWaitS = 5.0;

    public static string PlistPath(string label = Label, string? home = null) =>
        Paths.Join(home ?? Sys.Home, "Library", "LaunchAgents", $"{label}.plist");

    public static (string Stdout, string Stderr) LogPaths(string label = Label, string? home = null)
    {
        var logs = Paths.Join(home ?? Sys.Home, "Library", "Logs");
        return (Paths.Join(logs, $"{label}.log"), Paths.Join(logs, $"{label}.err"));
    }

    // os.getuid(): the same number as the effective user's for anyone who installs a login item.
    private static uint Uid(uint? uid) => uid ?? Sys.World.EUid() ?? 0;

    public static string DomainTarget(uint? uid = null) => $"gui/{Uid(uid)}";

    public static string ServiceTarget(string label = Label, uint? uid = null) => $"{DomainTarget(uid)}/{label}";

    /// <summary>posixpath.dirname</summary>
    private static string PosixDirname(string path)
    {
        var head = path[..(path.LastIndexOf('/') + 1)];
        return head.Length > 0 && head.Any(c => c != '/') ? head.TrimEnd('/') : head;
    }

    private static string Escape(string text)
    {
        if (text.Any(c => c < ' ' && c is not ('\t' or '\n' or '\r')))
            throw new ValueError("strings can't contain control characters; use bytes instead");
        return text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    /// <summary>The LaunchAgent plist: run "&lt;program&gt; menubar" at login, restart only after a crash.</summary>
    public static byte[] BuildPlist(IReadOnlyList<string>? program = null, string label = Label, string? home = null)
    {
        var argv = program?.ToList() ?? ResolveProgram();
        home ??= Sys.Home;
        var own = PosixDirname(argv[0]);
        string[] folders = [own, Paths.Join(home, ".local", "bin").Replace('\\', '/'), "/opt/homebrew/bin", "/usr/local/bin",
            "/usr/bin", "/bin", "/usr/sbin", "/sbin"];
        var (outLog, errLog) = LogPaths(label, home);
        // plistlib.dumps: XML, keys sorted, tabs
        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\">\n<dict>\n");
        void Key(string indent, string name) => xml.Append($"{indent}<key>{Escape(name)}</key>\n");
        void Text(string indent, string value) => xml.Append($"{indent}<string>{Escape(value)}</string>\n");
        Key("\t", "EnvironmentVariables");
        xml.Append("\t<dict>\n");
        Key("\t\t", "PATH");
        Text("\t\t", string.Join(':', folders.Where(f => f.Length > 0).Distinct()));
        xml.Append("\t</dict>\n");
        Key("\t", "KeepAlive");
        xml.Append("\t<dict>\n");
        Key("\t\t", "SuccessfulExit");
        xml.Append("\t\t<false/>\n\t</dict>\n");
        Key("\t", "Label");
        Text("\t", label);
        Key("\t", "ProcessType");
        Text("\t", "Interactive");
        Key("\t", "ProgramArguments");
        xml.Append("\t<array>\n");
        foreach (var a in argv.Append("menubar")) Text("\t\t", a);
        xml.Append("\t</array>\n");
        Key("\t", "RunAtLoad");
        xml.Append("\t<true/>\n");
        Key("\t", "StandardErrorPath");
        Text("\t", errLog);
        Key("\t", "StandardOutPath");
        Text("\t", outLog);
        xml.Append("</dict>\n</plist>\n");
        return Encoding.UTF8.GetBytes(xml.ToString());
    }

    /// <summary>argv launchd should run. Symlink names are kept (not resolved) so upgrades keep working.</summary>
    public static List<string> ResolveProgram()
    {
        var first = Sys.World.Argv0;
        if (!string.IsNullOrEmpty(Path.GetDirectoryName(first)) && Path.GetFileName(first) == "cswap" && Paths.Exists(Paths.FromCwd(first)))
            return [Session.AbsPath(first)];
        if (Sys.World.Processes.Which("cswap") is { } found) return [Session.AbsPath(found)];
        var own = Sys.World.Local<LaunchHost>().ProcessPath() ?? "cswap";
        // run as `dotnet cswap.dll`: launchd needs both words
        return Path.GetFileNameWithoutExtension(own) == "dotnet" && first.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? [own, Session.AbsPath(first)] : [own];
    }

    private static void RequireMacos()
    {
        if (!Sys.IsMac) throw new ClaudeSwitchError("The menu bar service is only available on macOS.");
    }

    private static ProcessOutcome Launchctl(params string[] args)
    {
        const string missing = "launchctl not found; is this macOS?";
        // the full path: a bare name would be looked for in the current directory before PATH
        var tool = Sys.World.Processes.Which("launchctl") ?? throw new ClaudeSwitchError(missing);
        try { return Sys.World.Processes.Run(new ProcessSpec(tool, args)); }
        catch (FileNotFoundException) { throw new ClaudeSwitchError(missing); }
    }

    private static string Detail(ProcessOutcome result) =>
        result.Stderr.Trim() is { Length: > 0 } error ? error : result.Stdout.Trim() is { Length: > 0 } text ? text : "no detail";

    public static bool IsLoaded(string label = Label, uint? uid = null)
    {
        RequireMacos();
        return Launchctl("print", ServiceTarget(label, uid)).ExitCode == 0;
    }

    public static LaunchStatus Status(string label = Label, uint? uid = null, string? home = null)
    {
        RequireMacos();
        var plist = PlistPath(label, home);
        var result = Launchctl("print", ServiceTarget(label, uid));
        var loaded = result.ExitCode == 0;
        string? state = null;
        long? pid = null;
        if (loaded)
            foreach (var line in result.Stdout.Split('\n'))
            {
                // the job's own lines are indented once; nested blocks are not its state
                if (!line.StartsWith('\t') || line.StartsWith("\t\t", StringComparison.Ordinal)) continue;
                var parts = line.Trim().Split(" = ", 2);
                var (key, value) = (parts[0], parts.Length > 1 ? parts[1] : "");
                if (key == "state" && value.Length > 0) state = value.Trim();
                else if (key == "pid" && value.Trim() is { Length: > 0 } digits && digits.All(char.IsAsciiDigit)
                         && long.TryParse(digits, out var number)) pid = number;
            }
        return new LaunchStatus(label, Paths.Exists(plist), loaded, state, pid, plist);
    }

    /// <summary>Write the plist and (re)load it. Safe to repeat, e.g. after an upgrade.</summary>
    public static LaunchInstall Install(string label = Label, string? home = null, IReadOnlyList<string>? program = null, uint? uid = null)
    {
        RequireMacos();
        var argv = program?.ToList() ?? ResolveProgram();
        var plist = PlistPath(label, home);
        var (outLog, errLog) = LogPaths(label, home);
        FsUtil.MakeDirs(Paths.Parent(plist));
        FsUtil.MakeDirs(Paths.Parent(outLog));
        var bytes = BuildPlist(argv, label, home);
        Sys.CheckPath(plist);
        File.WriteAllBytes(plist, bytes);
        var target = ServiceTarget(label, uid);
        var timedOut = false;
        if (IsLoaded(label, uid))
        {
            Launchctl("bootout", target);
            var deadline = Sys.Monotonic() + BootoutWaitS;
            while (IsLoaded(label, uid))
            {
                if (Sys.Monotonic() >= deadline)
                {
                    timedOut = true;
                    break;
                }
                Sys.Sleep(0.1);
            }
        }
        var result = Launchctl("bootstrap", DomainTarget(uid), plist);
        if (result.ExitCode != 0)
        {
            var note = timedOut ? " (the previous instance was still shutting down)" : "";
            throw new ClaudeSwitchError($"launchctl bootstrap failed (exit {result.ExitCode}): {Detail(result)}{note}");
        }
        return new LaunchInstall(label, plist, [.. argv, "menubar"], outLog, errLog);
    }

    /// <summary>Unload and delete; every partial state ends as 'gone' without error.</summary>
    public static LaunchRemoval Uninstall(string label = Label, string? home = null, uint? uid = null)
    {
        RequireMacos();
        var wasLoaded = IsLoaded(label, uid);
        if (wasLoaded)
        {
            var result = Launchctl("bootout", ServiceTarget(label, uid));
            if (result.ExitCode != 0 && IsLoaded(label, uid))
                throw new ClaudeSwitchError($"launchctl bootout failed (exit {result.ExitCode}): {Detail(result)}");
        }
        var plist = PlistPath(label, home);
        var removed = Paths.Exists(plist);
        FsUtil.Unlink(plist);
        return new LaunchRemoval(label, wasLoaded, removed);
    }

    /// <summary>The Python menu bar app: beside this program inside Shiftbar.app, else `shiftbar` on PATH.</summary>
    private static string? MenubarProgram()
    {
        if (Sys.World.Local<LaunchHost>().ProcessPath() is { } own && Path.GetDirectoryName(own) is { Length: > 0 } folder)
        {
            // Contents/MacOS/cswap or Contents/Resources/engine/cswap, beside Contents/MacOS/Shiftbar
            foreach (var candidate in new[] { Path.Combine(folder, "Shiftbar"), Path.GetFullPath(Path.Combine(folder, "..", "..", "MacOS", "Shiftbar")) })
            {
                Sys.CheckPath(candidate);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return Sys.World.Processes.Which("shiftbar");
    }

    /// <summary>`cswap menubar` with no flags: shiftbar_mac.main(["menubar"]) in Python.</summary>
    public static void StartMenubar()
    {
        var program = MenubarProgram()
            ?? throw new ClaudeSwitchError("The menu bar app was not found: install Shiftbar, or put 'shiftbar' on PATH.");
        // the same process becomes the app, so launchd's job stays the one it started
        Sys.World.Local<SessionHost>().Exec(program, [program, "menubar"], Sys.World.Env);
    }

    /// <summary>
    /// menubar.framework_build_warning: a framework build of Python draws no status item on macOS 26 and later.
    /// Asks the Python that `shiftbar` runs on; null when that cannot be told.
    /// </summary>
    public static string? FrameworkBuildWarning()
    {
        if (!Sys.IsMac) return null;
        try
        {
            if (Sys.World.Processes.Which("sw_vers") is not { } version) return null;
            var mac = Sys.World.Processes.Run(new ProcessSpec(version, "-productVersion") { TimeoutS = 5 }).Stdout.Trim();
            if (!PyCompat.TryInt(mac.Split('.')[0], out var major) || major < 26) return null;
            if (MenubarProgram() is not { } program) return null;
            Sys.CheckPath(program);
            using var file = new StreamReader(program);
            var first = file.ReadLine() ?? "";
            if (!first.StartsWith("#!", StringComparison.Ordinal) || !first.Contains("python", StringComparison.Ordinal)) return null;
            var framework = Sys.World.Processes.Run(new ProcessSpec(first[2..].Trim(), "-c",
                "import sys; print(getattr(sys, '_framework', '') or '')") { TimeoutS = 10 }).Stdout.Trim();
            return framework.Length == 0 ? null
                : "This Python is a framework build, which shows no menu bar icon on macOS 26 or later. " +
                  "Run the menu bar with a non-framework Python (for example a uv- or Homebrew-managed one).";
        }
        catch (Exception e) when (e is ProcessTimeout || Errors.IsOs(e)) { return null; }
    }
}
