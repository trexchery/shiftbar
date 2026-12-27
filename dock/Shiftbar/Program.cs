using System.Drawing;
using System.Windows.Forms;
namespace Shiftbar;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        // The Remote Control helper (ConsoleNudge): its own short-lived process, never a tray, so before the mutex.
        if (args is ["rc-nudge", ..]) { Environment.ExitCode = ConsoleNudge.Run(args[1..]); return; }
        if (args is [TabTags.Verb, .. var held]) { Environment.ExitCode = TabTags.Run(Console.In, held.FirstOrDefault()); return; }
        // `--uninstall`, also from Windows' list of installed apps. Not for an isolated instance: it would undo the person's own.
        if (args is ["--uninstall"] or ["--uninstall", "--quiet"] or ["--install", "--quiet"] && OperatingSystem.IsWindows() && DockSettings.Env("DATA") is not { Length: > 0 })
        {
            if (args.Length == 2)
            {
                Environment.ExitCode = InstallDialogs.Quietly(args[0] == "--install", Places.Real, Install.Short(typeof(Program).Assembly.GetName().Version!), StoreSecurity.UserProfile);
                return;
            }
            ApplicationConfiguration.Initialize();
            InstallDialogs.Remove(Places.Real, StoreSecurity.UserProfile);
            return;
        }
        // Otherwise only `--minimized` starts the tray. Anything else is a caller of a retired verb (an older build's `guard` hook or
        // `agents-mcp` server in a still-running claude): refuse it, exit 2 so a hook blocks the tool call, and never start a tray under it.
        if (args.Any(a => a != "--minimized"))
        {
            Console.Error.WriteLine($"shiftbar: '{args.First(a => a != "--minimized")}' is not supported by this version.");
            Environment.ExitCode = 2;
            return;
        }
        var isolated = DockSettings.Env("DATA") is { Length: > 0 } ? "-" + DirKey(DockSettings.Dir) : "";
        // Started by a person from a download: install, or run it from there (Install.cs). Development runs never ask.
        var ownCopy = OperatingSystem.IsWindows() && isolated.Length == 0 && DockSettings.Env("ENGINE") == null;
        var version = Install.Short(typeof(Program).Assembly.GetName().Version!);
        if (ownCopy && args.Length == 0)
        {
            ApplicationConfiguration.Initialize();
            if (Install.Arrive(AppContext.BaseDirectory, version, Places.Real, StoreSecurity.UserProfile, new InstallDialogs())) return;
        }
        var own = @"Local\Shiftbar-" + Environment.UserName + isolated;
        using var mutex = new Mutex(true, own, out var first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Shiftbar-show-" + Environment.UserName + isolated);
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, Places.Real.QuitEvent + isolated);
        if (!first)
        {
            if (!args.Contains("--minimized")) show.Set(); // it runs already, its icon perhaps hidden: it opens its panel
            return;
        }

        if (!MigrateFromOldNames()) return;
        // The old exe may still be installed (a pinned icon, a Start menu entry): its tray finds its mutex held and quits.
        using var legacy = isolated.Length == 0 ? new Mutex(true, @"Local\PatchGoblins-" + Environment.UserName, out _) : null;
        var folder = Path.GetDirectoryName(Environment.ProcessPath)!;
        // For another Shiftbar that starts in this one's place.
        void LetGo()
        {
            foreach (var m in new[] { mutex, legacy })
                if (m != null)
                {
                    try { m.ReleaseMutex(); } catch (ApplicationException) { }
                    m.Dispose();
                }
            show.Dispose();
        }
        if (Handover.Undone(folder, own, args, () => Install.Alone(Places.Real, TimeSpan.Zero), LetGo, Log)) return;

        // A bug in a UI handler must never take the tray down silently.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Report(e.Exception, fatal: false);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Report(e.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };

        // The flyout is WPF: a mistake while it draws goes to the log and that one picture is lost, never the tray with it. The
        // same one again and again, as with every frame, is written once.
        string? told = null;
        System.Windows.Threading.Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            if (told != (told = e.Exception.ToString())) Log(e.Exception);
        };

        ApplicationConfiguration.Initialize();
        // Keep the tray flyout and animations snappy under heavy PC load (Windows does not propagate AboveNormal to children).
        try { System.Diagnostics.Process.GetCurrentProcess().PriorityClass = System.Diagnostics.ProcessPriorityClass.AboveNormal; } catch { }
        Engine engine;
        try { engine = Engine.Locate(); }
        catch (EngineException)
        {
            if (MessageBox.Show("Part of Shiftbar is missing. Download it again and extract the whole folder.\n\nOpen the download page?",
                    "Shiftbar", MessageBoxButtons.YesNo, MessageBoxIcon.Error) == DialogResult.Yes)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://" + Runs.Setup.Site + "/releases/latest") { UseShellExecute = true })?.Dispose();
            return;
        }
        if (System.Diagnostics.FileVersionInfo.GetVersionInfo(engine.Exe).ProductName == "Shiftbar") // the native one is in place
            _ = Task.Run(() => Engine.RemoveOldRuntime(Path.GetDirectoryName(engine.Exe)!));
        else if (DockSettings.Env("ENGINE") == null)
            MessageBox.Show("Part of the older Shiftbar is still in this folder: a window opened as one account kept it in use while the new version was put in its place.\n\n" +
                            "Close those windows, exit Shiftbar and extract the new version again.", "Shiftbar", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Startup.Follow();
        var tray = new TrayApp(engine, minimized: args.Contains("--minimized"));
        var asked = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => tray.ShowFromOutside(), null, Timeout.Infinite, executeOnlyOnce: false);
        var left = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => tray.QuitFromOutside(), null, Timeout.Infinite, executeOnlyOnce: true);
        tray.OnceUp(() =>
        {
            Handover.Up(own, folder);
            // Then only: what an update replaced, and how Windows lists this version. After the old version has gone, which holds this lock.
            var settle = new Thread(() =>
            {
                using var alone = Install.Alone(Places.Real, TimeSpan.FromSeconds(30));
                if (alone == null) return;
                Thread.Sleep(1000);
                Updates.Tidy(folder, DockSettings.Dir);
                if (ownCopy && Install.Same(folder, Places.Real.Home)) Install.Complete(Places.Real, version, StoreSecurity.UserProfile);
            }) { IsBackground = true };
            settle.SetApartmentState(ApartmentState.STA); // the shell makes the shortcut
            settle.Start();
        });
        Application.Run(tray);
        left.Unregister(null);
        asked.Unregister(null);
        if (tray.Next is not { } next) return;
        using (tray.Files) Handover.Go(next, own, args, LetGo, Log);
    }

    /// The pre-rename installs, newest first so the live install's data wins over an old leftover: folder and Run value,
    /// the old tray's mutex name, and the name its message uses. Engine data (~/.claude-swap-backup) never moved.
    internal static readonly (string Name, string Mutex, string Title)[] OldNames =
    {
        ("patch-goblins", "PatchGoblins", "Patch Goblins"), ("handoff", "Handoff", "handoff"),
        ("autodock", "Autodock", "autodock"), ("clautoswap", "Clautoswap", "clautoswap"),
    };

    // One-time carry-over from the pre-rename names: settings folder and autostart entry.
    // False when an old tray is still running: two trays must never manage the same accounts.
    static bool MigrateFromOldNames()
    {
        if (DockSettings.Env("DATA") is { Length: > 0 }) return true; // isolated instance
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var (name, mutex, title) in OldNames)
        {
            var old = Path.Combine(local, name);
            if (!HasData(old) && Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Startup.RunKey)?.GetValue(name) is not string) continue;
            if (OldTrayRunning(name, mutex, title) is { } running)
            {
                MessageBox.Show(running + " Then start Shiftbar again: it carries over your settings.", "Shiftbar", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            MoveData(old, DockSettings.Dir);
            try
            {
                using var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(Startup.RunKey, writable: true);
                if (run != null) SwapRunValue(run, name, Startup.Name, Startup.Command);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { Log(e); }
        }
        return true;
    }

    /// What still runs of the old install, said for the user, or null: its tray holds its mutex; (Patch Goblins) another
    /// patch-goblins.exe of this session is an old agents terminal's `agents-mcp`, or a tray that is closing.
    static string? OldTrayRunning(string name, string mutex, string title)
    {
        if (Mutex.TryOpenExisting($@"Local\{mutex}-" + Environment.UserName, out var held))
        {
            held.Dispose();
            return $"The old {title} tray is still running. Quit it (tray icon, Exit).";
        }
        if (name != "patch-goblins") return null; // the older names are generic words: their mutex alone decides
        var session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        var running = System.Diagnostics.Process.GetProcessesByName(name);
        try
        {
            return running.Any(p => p.SessionId == session)
                ? $"A Claude Code session that an old {title} agents terminal opened still runs {name}.exe (or the old tray is still closing). End that session."
                : null;
        }
        finally { foreach (var p in running) p.Dispose(); }
    }

    /// What stays in the old folder: Patch Goblins' retired agents and their git worktrees, which git knows by that path.
    const string LeftBehind = "agents";

    /// Whether an old data folder holds anything still to carry over.
    internal static bool HasData(string old)
    {
        try { return Directory.Exists(old) && Directory.EnumerateFileSystemEntries(old).Any(e => Path.GetFileName(e) != LeftBehind); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    /// Moves an old data folder's entries into `dest`, one by one: one locked entry (a folder a still-running process works
    /// in) stays behind and the rest move. Entries `dest` already has (only a log from an earlier start, say) win; the
    /// clashing old ones stay behind, as does `agents`.
    internal static void MoveData(string old, string dest)
    {
        try
        {
            if (!Directory.Exists(old)) return;
            Directory.CreateDirectory(dest);
            foreach (var entry in Directory.EnumerateFileSystemEntries(old).ToList())
            {
                var target = Path.Combine(dest, Path.GetFileName(entry));
                if (Path.GetFileName(entry) == LeftBehind || File.Exists(target) || Directory.Exists(target)) continue;
                try { if (Directory.Exists(entry)) Directory.Move(entry, target); else File.Move(entry, target); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(e); } // one locked entry stays; the rest move
            }
            if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log(e); }
    }

    /// Autostart follows the rename: the old value goes, and the new one is added only when the old one was set.
    internal static void SwapRunValue(Microsoft.Win32.RegistryKey run, string oldName, string newName, string command)
    {
        if (run.GetValue(oldName) is not string) return;
        run.DeleteValue(oldName, throwOnMissingValue: false);
        if (run.GetValue(newName) is not string) run.SetValue(newName, command);
    }

    /// A short stable key for an isolated instance's data folder (its mutex suffix): 6 hex digits of the path's SHA-256.
    internal static string DirKey(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\', '/');
        if (OperatingSystem.IsWindows()) full = full.ToLowerInvariant();
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full)))[..6].ToLowerInvariant();
    }

    static string LogPath => Path.Combine(DockSettings.Dir, "shiftbar.log");

    static void Report(Exception? e, bool fatal)
    {
        Log(e);
        MessageBox.Show($"Shiftbar hit an unexpected error{(fatal ? " and has to close" : "")}.\n\n" +
                        $"{Engine.Redact(e?.Message ?? "unknown")}\n\nDetails: {LogPath}",
            "Shiftbar", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    /// The end of the log, for a report: at most the last 64 KB of it.
    internal static string[] LogTail()
    {
        try
        {
            using var f = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            f.Seek(-Math.Min(f.Length, 65536), SeekOrigin.End);
            var lines = new StreamReader(f).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            return f.Length > 65536 ? lines[1..] : lines; // the first began somewhere before
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    /// Local only, redacted, capped at ~1 MB.
    internal static void Log(Exception? e) => Log(e?.ToString() ?? "unknown");

    internal static void Log(string text)
    {
        try
        {
            Directory.CreateDirectory(DockSettings.Dir);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1_000_000) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:O} {Engine.Redact(text)}\n\n");
        }
        catch { }
    }
}
