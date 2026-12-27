using System.Text.Json;
using Microsoft.Win32;

namespace Shiftbar;

/// Dock-only preferences. Auto-switch thresholds live in the engine's
/// settings.json (`cswap config`) so the CLI and the dock never disagree.
public sealed class DockSettings
{
    public bool AutoSwitch { get; set; }
    public bool AutoSwitchPolicyAccepted { get; set; }

    /// The consent that names every CLI and provider was accepted (an older install accepted the Claude-only text).
    public bool AutoSwitchAnyCliAccepted { get; set; }

    /// CLIs whose login already on this machine was kept as an account the first time Shiftbar saw it (once, so removing the
    /// account later does not bring it back).
    public List<string> AdoptedClis { get; set; } = [];

    /// Open Codex sessions take a switch at their next turn: Codex asks the engine for the active login (`cswap codex
    /// seamless on`, a marked provider block in ~/.codex/config.toml). Off: only new sessions do.
    public bool CodexLiveSwap { get; set; }
    public int RefreshSeconds { get; set; } = 180;
    public bool Pinned { get; set; }
    public bool PinnedOnTop { get; set; } // over every other window
    public int? PinnedX { get; set; }
    public int? PinnedY { get; set; }
    public string? PinnedTo { get; set; } // the screen edges it keeps to: "right bottom"; "": none; null: saved before there were any
    public bool PreserveRemoteControl { get; set; } = true; // keys absent from an older settings.json keep these defaults
    public bool ReconnectRemoteControl { get; set; } = true; // types /remote-control into idle default-login windows a switch dropped it in (RemoteControl)
    public bool AutoProjectAccount { get; set; }
    public bool QuotaNotifications { get; set; }
    public bool CheckForUpdates { get; set; } = true; // asks GitHub for a newer release once a day (Updates.cs)
    public string? UpdateTold { get; set; } // the version a notice was last shown for: one for each
    public bool AutoPrime { get; set; }
    public bool TabTags { get; set; } = true; // each window's short name first on its terminal's tab (TabTags.cs)
    public bool ShowAgents { get; set; } = true; // the flyout's first page: open windows and what they run (Runs/)
    public bool TakeTurns { get; set; } // the CLIs are told to run heavy commands through `cswap check` (turns.py)
    public bool SetUp { get; set; } // the first start was ended (Runs/Setup.cs); it is shown once
    public List<List<string>> RunFeeds { get; set; } = []; // commands reporting more runs, as [program, argument, ...]; see docs/runs.md
    public string? TerminalFolder { get; set; } // where "Open terminal" starts browsing; null: the user folder
    public bool BrowserFollowsAccount { get; set; } // opens the new account's browser profile on a switch (BrowserFollow)
    public string Browser { get; set; } = "chrome"; // a BrowserProfiles.Browsers id; it counts once picked (BrowserProfiles.Chosen)
    /// The person picked `Browser`; until then it is worked out. null: a file from before this was kept (Load decides).
    public bool? BrowserPicked { get; set; }
    public bool CloseOldBrowserWindows { get; set; } = true;
    public bool OpenBrowserMinimized { get; set; } = true; // it is opened for the extension, not to be looked at
    /// Auto-switch covers these CLIs, and work stopped in one with every account out carries on in the next with room,
    /// in this order (`ProviderSwitch.Order`). One left out is never switched or continued in automatically.
    public string ProviderOrder { get; set; } = ProviderSwitch.DefaultOrder;
    Arrangement _arrangement = new();
    /// What was dragged where in the panel.
    public Arrangement Arrangement { get => _arrangement; set => _arrangement = value ?? new(); }
    Dictionary<string, string> _browserProfiles = new(StringComparer.OrdinalIgnoreCase);
    /// Email -> profile dir picked by hand. The setter re-wraps, since JSON load hands over a case-sensitive dictionary.
    public Dictionary<string, string> BrowserProfiles
    {
        get => _browserProfiles;
        set => _browserProfiles = new(value ?? [], StringComparer.OrdinalIgnoreCase);
    }
    // Keys an older settings.json may still hold (Agent*, AskApproval, MoveWorkflows*, AutoLine) are ignored on load and dropped on the next save.

    public const int MinRefreshSeconds = 60;

    /// Variable prefixes, newest first: `SHIFTBAR_<name>`, then the pre-rename `PATCH_GOBLINS_<name>` and `HANDOFF_<name>`.
    internal static readonly string[] EnvPrefixes = { "SHIFTBAR_", "PATCH_GOBLINS_", "HANDOFF_" };

    public static string? Env(string name) =>
        EnvPrefixes.Select(p => Environment.GetEnvironmentVariable(p + name)).FirstOrDefault(v => v is { Length: > 0 });

    /// SHIFTBAR_DATA runs a separate, isolated instance (development, benchmarks).
    public static string Dir => Env("DATA") is { Length: > 0 } d ? d : Path.Combine(
        OperatingSystem.IsMacOS() ? Path.Combine(StoreSecurity.UserProfile, "Library", "Application Support")
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "shiftbar");

    static string FilePath => Path.Combine(Dir, "settings.json");

    /// `store`: where the accounts are kept.
    public static DockSettings Load(string? path = null, string? store = null)
    {
        if (path == null && Env("DATA") == null) store ??= StoreSecurity.BackupRoot;
        path ??= FilePath;
        if (!File.Exists(path))
        {
            // Never here, or here without a setting ever changed: that one leaves these beside it.
            var here = Path.GetDirectoryName(Path.GetFullPath(path))!;
            // Accounts that are there already were put there by someone who knows Shiftbar or its command line.
            var made = new DockSettings { BrowserPicked = false, SetUp = File.Exists(Path.Combine(here, "last-seen.json")) || File.Exists(Path.Combine(here, "run-times.json")) || store != null && HasAccounts(store) };
            try { made.Save(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return made;
        }
        try
        {
            var said = Read(path);
            var s = Json.Read<DockSettings>(said) ?? new();
            if (!said.Contains($"\"{nameof(SetUp)}\"")) s.SetUp = true; // it was in use before there was a setup
            // An older file has a browser whether or not one was picked: it stays where the switch is on, or where it is not the default it had.
            s.BrowserPicked ??= s.BrowserFollowsAccount || s.Browser != "chrome";
            s.RefreshSeconds = Math.Max(MinRefreshSeconds, s.RefreshSeconds);
            return s;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // It cannot be read, but it is there: the next change would write over it.
            try { File.Copy(path, path + ".bad", overwrite: true); } catch (Exception c) when (c is IOException or UnauthorizedAccessException) { }
            return new() { SetUp = true, BrowserPicked = false };
        }
    }

    static bool HasAccounts(string store) => File.Exists(Path.Combine(store, "sequence.json"))
        || new[] { "codex", "grok", "agy" }.Any(p => File.Exists(Path.Combine(store, "providers", p, "accounts.json")));

    /// A virus scanner or a backup may hold the file for a moment.
    static string Read(string path)
    {
        for (var i = 0; ; i++)
            try { return File.ReadAllText(path); }
            catch (IOException) when (i < 10) { Thread.Sleep(100); }
    }

    public void Save(string? path = null) =>
        AtomicFile.WriteAllText(path ?? FilePath, Json.Write(this, Json.Indented));
}

public static class AtomicFile
{
    /// Write to a sibling temp file, then rename over the target, so a crash
    /// never leaves a half-written file.
    public static void WriteAllText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            using (var w = new StreamWriter(fs))
            {
                w.Write(text);
                w.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
}

public static class Startup
{
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string Name = "shiftbar";
    internal static string Command => $"\"{Environment.ProcessPath}\" --minimized";

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return File.Exists(LoginAgent);
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue(Name) is string;
    }

    /// The entry names the program by its path: after an update into another folder it would start the old one, or nothing. An
    /// installed Shiftbar keeps it, though, when a copy elsewhere is looked at.
    public static void Follow()
    {
        if (!OperatingSystem.IsWindows() || DockSettings.Env("DATA") != null || !File.Exists(Path.Combine(AppContext.BaseDirectory, "engine", "cswap.exe"))) return;
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k?.GetValue(Name) is string was && was != Command && !Keeps(was, Installed)) k.SetValue(Name, Command);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }

    /// Where Shiftbar installs itself for this user (Install.cs).
    internal static string Installed => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "shiftbar", "shiftbar.exe");

    internal static bool Keeps(string command, string installed) =>
        command.StartsWith($"\"{installed}\"", StringComparison.OrdinalIgnoreCase) && File.Exists(installed);

    public static void Set(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) { SetLoginAgent(enabled); return; }
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) k.SetValue(Name, Command);
        else k.DeleteValue(Name, throwOnMissingValue: false);
    }

    static string LoginAgent => Path.Combine(StoreSecurity.UserProfile, "Library", "LaunchAgents", "com.shiftbar.app.plist");

    static void SetLoginAgent(bool enabled)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Launch at login requires macOS");
        if (!enabled) { File.Delete(LoginAgent); return; }
        var executable = DockSettings.Env("APP_EXECUTABLE") ?? Environment.ProcessPath
            ?? throw new InvalidOperationException("Application executable unavailable");
        var xml = new System.Xml.Linq.XElement("plist", new System.Xml.Linq.XAttribute("version", "1.0"),
            new System.Xml.Linq.XElement("dict", new System.Xml.Linq.XElement("key", "Label"), new System.Xml.Linq.XElement("string", "com.shiftbar.app"),
                new System.Xml.Linq.XElement("key", "ProgramArguments"), new System.Xml.Linq.XElement("array", new System.Xml.Linq.XElement("string", executable)),
                new System.Xml.Linq.XElement("key", "RunAtLoad"), new System.Xml.Linq.XElement("true")));
        AtomicFile.WriteAllText(LoginAgent, "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + xml);
        File.SetUnixFileMode(LoginAgent, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}
