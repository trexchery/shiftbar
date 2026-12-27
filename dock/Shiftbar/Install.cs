using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;

namespace Shiftbar;

/// Where this user's installed Shiftbar is, and what names the tray that runs. Tests give their own.
internal sealed record Places(string Home, string StartMenu, string UninstallKey, string RunOnceKey, string Data, string Removed, string Instance)
{
    public static Places Real
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            const string windows = @"Software\Microsoft\Windows\CurrentVersion\";
            return new(Path.GetDirectoryName(Startup.Installed)!, Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                windows + @"Uninstall\Shiftbar", windows + "RunOnce", DockSettings.Dir, Path.Combine(local, "shiftbar-removed"), Environment.UserName);
        }
    }

    public string Exe => Path.Combine(Home, "shiftbar.exe");
    public string Shortcut => Path.Combine(StartMenu, "Shiftbar.lnk");
    public string Mutex => @"Local\Shiftbar-" + Instance;
    /// Set by an installer or uninstaller: the tray that hears it leaves, as from its Exit.
    public string QuitEvent => @"Local\Shiftbar-quit-" + Instance;
    public string RanHere => Path.Combine(Data, "run-here.txt");

    /// Shiftbar's own folders, whole paths and none of them one that a person's lies in. Windows can answer with nothing for a
    /// folder it does not know: then nothing is put or deleted anywhere.
    public bool Sound(string userProfile)
    {
        bool Own(string path, string name) => Path.IsPathFullyQualified(path) && Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)
            && !(Path.GetFullPath(userProfile).TrimEnd('\\') + "\\").StartsWith(Path.GetFullPath(path) + "\\", StringComparison.OrdinalIgnoreCase);
        return Own(Home, "shiftbar") && Own(Data, "shiftbar") && Own(Removed, "shiftbar-removed") && Path.IsPathFullyQualified(StartMenu);
    }
}

/// What a copy started by a person does before it is a tray.
internal enum Arrival { Run, NotUnpacked, Offer, Update, OpenInstalled }

internal enum Answer { Install, Here, Closed }

/// The few things that are said or asked before there is a panel.
internal interface IInstallUi
{
    Answer Ask(Arrival step, Version? installed, Version version);
    /// The running Shiftbar did not leave: try again?
    bool Retry();
    void Tell(string text);
    void Start(string exe);
}

[SupportedOSPlatform("windows")]
internal static class Install
{
    /// What the download holds, file by file, and all an install copies or an uninstall deletes: never a folder with what is in
    /// it. The program is the last: see `Swap`.
    internal static readonly string[] Items = [@"engine\cswap.exe", @"licenses\dotnet-LICENSE.txt", @"licenses\dotnet-ThirdPartyNotices.txt", "LICENSE.txt",
        "README.md", "tabtag.js", "shiftbar.exe"];
    internal static readonly string[] Folders = ["engine", "licenses"];

    public const string NotUnpackedText = "Shiftbar was started without the rest of its files.\n\n" +
        "Right-click the downloaded zip, choose Extract All, then run shiftbar.exe in the folder that makes.";
    const string Busy = "Shiftbar is being installed or removed already.";

    static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// A build's output or a checkout: it is someone's work, and never installs itself.
    internal static bool BuildTree(string folder, string userProfile)
    {
        var parts = Path.GetFullPath(folder).Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i + 1 < parts.Length; i++)
            if (parts[i].Equals("bin", StringComparison.OrdinalIgnoreCase) && (parts[i + 1].Equals("Debug", StringComparison.OrdinalIgnoreCase) || parts[i + 1].Equals("Release", StringComparison.OrdinalIgnoreCase)))
                return true;
        for (var at = new DirectoryInfo(Path.GetFullPath(folder)); at?.Parent != null && !Same(at.FullName, userProfile); at = at.Parent) // a home that is itself a repository is not one
            if (Directory.Exists(Path.Combine(at.FullName, ".git")) || File.Exists(Path.Combine(at.FullName, ".git"))) return true;
        return false;
    }

    static bool Whole(string folder) => File.Exists(Path.Combine(folder, "engine", "cswap.exe"));

    internal static Version? Installed(Places at, Func<string, Version?> versionOf) =>
        File.Exists(at.Exe) && Whole(at.Home) ? versionOf(at.Exe) : null;

    internal static Version? FileVersion(string exe) =>
        Version.TryParse(System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileVersion, out var read) ? Short(read) : null;

    internal static Version Short(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    internal static Arrival Decide(string folder, Version version, Places at, string userProfile, Func<string, Version?> versionOf)
    {
        if (!at.Sound(userProfile) || Same(folder, at.Home) || BuildTree(folder, userProfile)) return Arrival.Run;
        if (!Whole(folder)) return Arrival.NotUnpacked;
        if (RanHereBefore(at, folder)) return Arrival.Run;
        var there = Installed(at, versionOf);
        return there == null ? Arrival.Offer : there < version ? Arrival.Update : Arrival.OpenInstalled;
    }

    // The folder alone: who keeps a copy there puts the next version there too, and has answered.
    static string Mark(string folder) => Path.GetFullPath(folder).TrimEnd('\\');

    static bool RanHereBefore(Places at, string folder)
    {
        try { return File.Exists(at.RanHere) && File.ReadLines(at.RanHere).Contains(Mark(folder), StringComparer.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static void RememberHere(Places at, string folder)
    {
        try
        {
            Directory.CreateDirectory(at.Data);
            File.AppendAllText(at.RanHere, Mark(folder) + "\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // asked again next time, no more
    }

    /// A person started the copy in `folder`. True: that is all this process does.
    public static bool Arrive(string folder, Version version, Places at, string userProfile, IInstallUi ui, Func<string, Version?>? versionOf = null, TimeSpan? wait = null)
    {
        versionOf ??= FileVersion;
        var step = Decide(folder, version, at, userProfile, versionOf);
        switch (step)
        {
            case Arrival.Run: return false;
            case Arrival.NotUnpacked: ui.Tell(NotUnpackedText); return true;
            case Arrival.OpenInstalled: ui.Start(at.Exe); return true;
        }
        switch (ui.Ask(step, Installed(at, versionOf), version))
        {
            case Answer.Closed: return true;
            case Answer.Here: RememberHere(at, folder); return false;
        }
        using (var alone = Alone(at, wait ?? TimeSpan.FromSeconds(15)))
        {
            if (alone == null) { ui.Tell(Busy); return true; }
            step = Decide(folder, version, at, userProfile, versionOf); // while the question stood there, another copy may have done it
            if (step is Arrival.Offer or Arrival.Update)
            {
                while (!AskToQuit(at, wait ?? TimeSpan.FromSeconds(15)))
                    if (!ui.Retry()) return true;
                try { Put(folder, at, version); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (step == Arrival.Offer)
                    {
                        ui.Tell($"Shiftbar could not be installed: {e.Message}\n\nIt runs from where it is.");
                        return false;
                    }
                    ui.Tell($"Shiftbar could not be updated: {e.Message}\n\nThe version you had is still there.");
                }
            }
        }
        ui.Start(at.Exe);
        return true;
    }

    /// `shiftbar.exe --install --quiet`: puts this version in place whatever is there, asks nothing and says what went wrong.
    /// Shiftbar is started only if it ran before.
    public static int Quietly(string folder, Version version, Places at, string userProfile, Action<string> say, Action<string> start, TimeSpan? wait = null)
    {
        var home = at.Sound(userProfile) && Same(folder, at.Home);
        if (!at.Sound(userProfile) || !Whole(folder) || !home && BuildTree(folder, userProfile)) { say("This is not an unpacked download of Shiftbar."); return 1; }
        using (var alone = Alone(at, wait ?? TimeSpan.FromSeconds(15)))
        {
            if (alone == null) { say(Busy); return 1; }
            if (home) { Enter(at, version); return 0; }
            var ran = Runs(at);
            if (!AskToQuit(at, wait ?? TimeSpan.FromSeconds(15))) { say("Shiftbar is still running. Exit it first."); return 1; }
            var failed = false;
            try { Put(folder, at, version); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { say(e.Message); failed = true; }
            if (!ran || !File.Exists(at.Exe)) return failed ? 1 : 0;
            alone.Dispose();
            start(at.Exe);
            return failed ? 1 : 0;
        }
    }

    /// Held by whoever changes the program's files: two installers, or one and an uninstaller, never do it at once. Null: another has it.
    internal static IDisposable? Alone(Places at, TimeSpan wait)
    {
        Mutex files;
        try { files = new Mutex(false, at.Mutex + "-files"); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return null; } // held as administrator
        try { if (files.WaitOne(wait)) return new Held(files); }
        catch (AbandonedMutexException) { return new Held(files); } // whoever had it is gone
        files.Dispose();
        return null;
    }

    sealed class Held(Mutex mutex) : IDisposable
    {
        Mutex? _mutex = mutex;
        public void Dispose()
        {
            _mutex?.ReleaseMutex();
            _mutex?.Dispose();
            _mutex = null;
        }
    }

    /// Asks the tray that runs, if one does, to leave. False while it is still there.
    public static bool AskToQuit(Places at, TimeSpan wait)
    {
        if (!Runs(at)) return true;
        try
        {
            if (!EventWaitHandle.TryOpenExisting(at.QuitEvent, out var quit)) return false; // an older one, which only its own Exit ends
            using (quit) quit.Set();
        }
        catch (UnauthorizedAccessException) { return false; } // started as administrator: the same
        for (var until = Environment.TickCount64 + (long)wait.TotalMilliseconds; Runs(at);)
        {
            if (Environment.TickCount64 > until) return false;
            Thread.Sleep(100);
        }
        return true;
    }

    static bool Runs(Places at)
    {
        try
        {
            if (!Mutex.TryOpenExisting(at.Mutex, out var held)) return false;
            held.Dispose();
        }
        catch (UnauthorizedAccessException) { } // one started as administrator runs too
        return true;
    }

    /// The files at home, by their whole paths; not those in a folder there that is a link to somewhere else.
    internal static List<string> Own(Places at) =>
        [.. Items.Where(i => Path.GetDirectoryName(i) is not { Length: > 0 } sub || !Link(Path.Combine(at.Home, sub))).Select(i => Path.Combine(at.Home, i))];

    internal static bool Link(string folder) => Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0;

    public static void Put(string from, Places at, Version version)
    {
        if (Folders.FirstOrDefault(f => Link(Path.Combine(at.Home, f))) is { } link) throw new IOException($"{Path.Combine(at.Home, link)} is a link to another folder.");
        Swap.Files([.. Items.Where(i => File.Exists(Path.Combine(from, i))).Select(i => (Path.Combine(from, i), Path.Combine(at.Home, i)))]);
        Swap.Tidy(Own(at));
        Enter(at, version);
    }

    /// A copy at home: sweeps up after the last update, and adds its Start menu entry and its entry among the installed apps where
    /// there are none. It says nothing.
    public static void Complete(Places at, Version version, string userProfile)
    {
        if (!at.Sound(userProfile)) return;
        using var alone = Alone(at, TimeSpan.Zero);
        if (alone == null) return; // it is being replaced this moment
        Swap.Tidy(Own(at));
        Enter(at, version, first: false);
    }

    /// Tells Windows. A shortcut that is there already, or that the person took away, is theirs: a start changes nothing about it.
    static void Enter(Places at, Version version, bool first = true)
    {
        try
        {
            using (var was = Registry.CurrentUser.OpenSubKey(at.UninstallKey))
            {
                var known = was?.GetValue("InstallLocation") as string == at.Home;
                if (!first && known && was!.GetValue("DisplayVersion") as string == version.ToString() && was.GetValue("QuietUninstallString") != null) return;
                if (first || !known && !File.Exists(at.Shortcut))
                {
                    Directory.CreateDirectory(at.StartMenu);
                    MakeLink(at.Shortcut, at.Exe);
                }
            }
            var size = Own(at).Where(File.Exists).Sum(f => new FileInfo(f).Length);
            using var key = Registry.CurrentUser.CreateSubKey(at.UninstallKey);
            key.SetValue("DisplayName", "Shiftbar");
            key.SetValue("DisplayVersion", version.ToString());
            key.SetValue("DisplayIcon", at.Exe + ",0");
            key.SetValue("Publisher", "trexchery");
            key.SetValue("URLInfoAbout", "https://github.com/trexchery/shiftbar");
            key.SetValue("InstallLocation", at.Home);
            key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
            key.SetValue("UninstallString", $"\"{at.Exe}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{at.Exe}\" --uninstall --quiet");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        }
        // The program is in place and works without: the next start tries again.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or COMException) { Program.Log(e); }
    }

    /// A shortcut, through the shell's own interface: it takes any folder name.
    static void MakeLink(string file, string target)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(target);
        link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
        link.SetDescription("Shiftbar");
        link.SetIconLocation(target, 0);
        ((IPersistFile)link).Save(file, true);
        Marshal.ReleaseComObject(link);
    }

    /// Where the shortcut points (tests).
    internal static string Target(string file)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(file, 0);
        var path = new StringBuilder(520);
        link.GetPath(path, path.Capacity, 0, 4);
        Marshal.ReleaseComObject(link);
        return path.ToString();
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, nint data, uint flags);
        void GetIDList(out nint list);
        void SetIDList(nint list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
