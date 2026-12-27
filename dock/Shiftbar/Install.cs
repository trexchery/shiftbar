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
            return new(Path.Combine(local, "Programs", "shiftbar"), Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                windows + @"Uninstall\Shiftbar", windows + "RunOnce", DockSettings.Dir, Path.Combine(local, "shiftbar-removed"), Environment.UserName);
        }
    }

    public string Exe => Path.Combine(Home, "shiftbar.exe");
    public string Shortcut => Path.Combine(StartMenu, "Shiftbar.lnk");
    public string Mutex => @"Local\Shiftbar-" + Instance;
    /// Set by an installer or uninstaller: the tray that hears it leaves, as from its Exit.
    public string QuitEvent => @"Local\Shiftbar-quit-" + Instance;
    public string RanHere => Path.Combine(Data, "run-here.txt");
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
    /// What the download holds, and all an install copies or an uninstall deletes: never the whole folder it came from.
    internal static readonly string[] Items = ["shiftbar.exe", "engine", "licenses", "LICENSE.txt", "README.md", "tabtag.js"];

    public const string NotUnpackedText = "Shiftbar was started without the rest of its files.\n\n" +
        "Right-click the downloaded zip, choose Extract All, then run shiftbar.exe in the folder that makes.";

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
        if (Same(folder, at.Home) || BuildTree(folder, userProfile)) return Arrival.Run;
        if (!Whole(folder)) return Arrival.NotUnpacked;
        if (RanHereBefore(at, folder, version)) return Arrival.Run;
        var there = Installed(at, versionOf);
        return there == null ? Arrival.Offer : there < version ? Arrival.Update : Arrival.OpenInstalled;
    }

    static string Mark(string folder, Version version) => $"{version}|{Path.GetFullPath(folder).TrimEnd('\\')}";

    static bool RanHereBefore(Places at, string folder, Version version)
    {
        try { return File.Exists(at.RanHere) && File.ReadLines(at.RanHere).Contains(Mark(folder, version), StringComparer.OrdinalIgnoreCase); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static void RememberHere(Places at, string folder, Version version)
    {
        try
        {
            Directory.CreateDirectory(at.Data);
            File.AppendAllText(at.RanHere, Mark(folder, version) + "\n");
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
            case Answer.Here: RememberHere(at, folder, version); return false;
        }
        while (!AskToQuit(at, wait ?? TimeSpan.FromSeconds(15)))
            if (!ui.Retry()) return true;
        try { Put(folder, at, version); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or COMException)
        {
            ui.Tell($"Shiftbar could not be installed: {e.Message}\n\nIt runs from where it is.");
            return false;
        }
        ui.Start(at.Exe);
        return true;
    }

    /// Asks the tray that runs, if one does, to leave. False while it is still there.
    public static bool AskToQuit(Places at, TimeSpan wait)
    {
        if (!Runs(at)) return true;
        if (!EventWaitHandle.TryOpenExisting(at.QuitEvent, out var quit)) return false; // an older one, which only its own Exit ends
        using (quit) quit.Set();
        for (var until = Environment.TickCount64 + (long)wait.TotalMilliseconds; Runs(at);)
        {
            if (Environment.TickCount64 > until) return false;
            Thread.Sleep(100);
        }
        return true;
    }

    static bool Runs(Places at)
    {
        if (!Mutex.TryOpenExisting(at.Mutex, out var held)) return false;
        held.Dispose();
        return true;
    }

    /// The files of the download in `from`, each with its place at home.
    internal static List<(string From, string To)> Files(string from, string home)
    {
        var files = new List<(string, string)>();
        foreach (var item in Items)
        {
            var source = Path.Combine(from, item);
            if (File.Exists(source)) files.Add((source, Path.Combine(home, item)));
            else if (Directory.Exists(source))
                foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                    if (!file.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase) && !file.Contains(".old-")) files.Add((file, Path.Combine(home, Path.GetRelativePath(from, file))));
        }
        return files;
    }

    public static void Put(string from, Places at, Version version)
    {
        Swap.Files(Files(from, at.Home));
        Swap.Tidy(at.Home);
        Register(at, version);
    }

    /// A copy at home: adds what is missing of its Start menu entry and its entry among the installed apps, and says nothing.
    public static void Complete(Places at, Version version)
    {
        Swap.Tidy(at.Home);
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(at.UninstallKey);
            if (File.Exists(at.Shortcut) && key?.GetValue("DisplayVersion") as string == version.ToString() && key.GetValue("InstallLocation") as string == at.Home) return;
            Register(at, version);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or COMException) { Program.Log(e); }
    }

    static void Register(Places at, Version version)
    {
        Directory.CreateDirectory(at.StartMenu);
        Link(at.Shortcut, at.Exe);
        var size = Files(at.Home, at.Home).Sum(f => new FileInfo(f.From).Length);
        using var key = Registry.CurrentUser.CreateSubKey(at.UninstallKey);
        key.SetValue("DisplayName", "Shiftbar");
        key.SetValue("DisplayVersion", version.ToString());
        key.SetValue("DisplayIcon", at.Exe + ",0");
        key.SetValue("Publisher", "trexchery");
        key.SetValue("URLInfoAbout", "https://github.com/trexchery/shiftbar");
        key.SetValue("InstallLocation", at.Home);
        key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
        key.SetValue("UninstallString", $"\"{at.Exe}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// A shortcut, through the shell's own interface: it takes any folder name.
    static void Link(string file, string target)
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
