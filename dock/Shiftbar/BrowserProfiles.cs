using System.Diagnostics;
using System.Text.Json;

namespace Shiftbar;

/// A Chromium browser Shiftbar knows: it keeps its profiles in `Local State` and takes `--profile-directory`. `WinExe` sits under
/// %LOCALAPPDATA%, %ProgramFiles% or %ProgramFiles(x86)%, `WinUserData` under %LOCALAPPDATA%; on macOS `Name` is the app bundle's
/// name and `MacUserData` sits under Application Support.
public sealed record BrowserKind(string Id, string Name, string WinExe, string WinUserData, string MacUserData, string MacBundle)
{
    /// As a choice says it: "Chrome", "Canary", "Edge", "Brave".
    public string Short => Name.Replace("Google Chrome Canary", "Canary").Replace("Google ", "").Replace("Microsoft ", "").Replace(" Browser", "");

    public string? UserDataDir =>
        OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), WinUserData)
        : OperatingSystem.IsMacOS() ? Path.Combine(StoreSecurity.UserProfile, "Library", "Application Support", MacUserData)
        : null;

    /// The installed chrome.exe/msedge.exe, or the .app bundle on macOS; null when not installed. Chrome and Canary share
    /// the exe name, so callers compare this full path, never the process name.
    public string? ExePath()
    {
        if (OperatingSystem.IsWindows())
            return new[] { "LOCALAPPDATA", "ProgramFiles", "ProgramFiles(x86)" }
                .Select(Environment.GetEnvironmentVariable).Where(r => r is { Length: > 0 })
                .Select(r => Path.Combine(r!, WinExe)).FirstOrDefault(File.Exists);
        if (OperatingSystem.IsMacOS())
            return new[] { "/Applications", Path.Combine(StoreSecurity.UserProfile, "Applications") }
                .Select(r => Path.Combine(r, Name + ".app")).FirstOrDefault(Directory.Exists);
        return null;
    }
}

/// One entry of Local State's profile.info_cache: the folder under User Data, the name shown on the avatar button, and the signed-in email.
public sealed record BrowserProfile(string Dir, string Name, string UserName);

/// The browsers of this computer: those Shiftbar knows that are installed, and the system's default one if it is one of them.
public sealed record BrowserPlace(IReadOnlyList<BrowserKind> Installed, BrowserKind? Default);

/// The browser as its switch stands: those to pick from, the one in use (`Id`, "": none), and what keeps a switch from working ("": nothing).
public sealed record BrowserRow(IReadOnlyList<BrowserKind> Installed, string Id, string Says)
{
    public static readonly BrowserRow None = new([], "", "");
}

/// The browser half of the account switch: Claude in Chrome only connects when the extension is signed in to the same
/// claude.ai account as Claude Code, so users keep one browser profile per Claude account.
public static class BrowserProfiles
{
    public static readonly IReadOnlyList<BrowserKind> Browsers =
    [
        new("chrome", "Google Chrome", @"Google\Chrome\Application\chrome.exe", @"Google\Chrome\User Data", "Google/Chrome", "com.google.Chrome"),
        new("chrome-canary", "Google Chrome Canary", @"Google\Chrome SxS\Application\chrome.exe", @"Google\Chrome SxS\User Data", "Google/Chrome Canary", "com.google.Chrome.canary"),
        new("edge", "Microsoft Edge", @"Microsoft\Edge\Application\msedge.exe", @"Microsoft\Edge\User Data", "Microsoft Edge", "com.microsoft.edgemac"),
        new("brave", "Brave Browser", @"BraveSoftware\Brave-Browser\Application\brave.exe", @"BraveSoftware\Brave-Browser\User Data", "BraveSoftware/Brave-Browser", "com.brave.Browser"),
        new("vivaldi", "Vivaldi", @"Vivaldi\Application\vivaldi.exe", @"Vivaldi\User Data", "Vivaldi", "com.vivaldi.Vivaldi"),
        new("chromium", "Chromium", @"Chromium\Application\chrome.exe", @"Chromium\User Data", "Chromium", "org.chromium.Chromium"),
    ];

    public static BrowserKind? Find(string? id) => Browsers.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));

    public static IReadOnlyList<BrowserKind> Installed() => Browsers.Where(b => b.ExePath() is not null).ToList();

    static (long At, BrowserPlace Place)? _here;

    /// As this computer is now; asked again after a few seconds, for a Mac has to start a program to say which is the default.
    public static BrowserPlace Here()
    {
        if (_here is { } was && Environment.TickCount64 - was.At < 5000) return was.Place;
        var installed = Installed();
        var place = new BrowserPlace(installed, SystemDefault(installed));
        _here = (Environment.TickCount64, place);
        return place;
    }

    /// The browser that opens a web link here, if it is one of `installed`; null: another, or it cannot be told.
    static BrowserKind? SystemDefault(IReadOnlyList<BrowserKind> installed)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                const string Https = @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\";
                static string? Value(Microsoft.Win32.RegistryKey root, string key)
                {
                    if (!OperatingSystem.IsWindows()) return null;
                    using var k = root.OpenSubKey(key);
                    return k?.GetValue(key.EndsWith("command", StringComparison.Ordinal) ? "" : "ProgId") as string;
                }
                var id = Value(Microsoft.Win32.Registry.CurrentUser, Https + @"UserChoiceLatest\ProgId") ?? Value(Microsoft.Win32.Registry.CurrentUser, Https + "UserChoice");
                return id is null ? null : OfCommand(Value(Microsoft.Win32.Registry.ClassesRoot, id + @"\shell\open\command"), installed, b => b.ExePath());
            }
            if (!OperatingSystem.IsMacOS()) return null;
            var info = new ProcessStartInfo("/usr/bin/plutil") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in (string[])["-extract", "LSHandlers", "json", "-o", "-", Path.Combine(StoreSecurity.UserProfile, "Library", "Preferences", "com.apple.LaunchServices", "com.apple.launchservices.secure.plist")])
                info.ArgumentList.Add(a);
            using var p = Process.Start(info)!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { p.Kill(); return null; }
            return p.ExitCode == 0 ? OfHandlers(output.Result, installed) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    /// Windows: the one whose program the link's command starts ("C:\...\msedge.exe" --single-argument %1).
    internal static BrowserKind? OfCommand(string? command, IReadOnlyList<BrowserKind> installed, Func<BrowserKind, string?> exeOf)
    {
        if (command is not { Length: > 1 }) return null;
        var end = command[0] == '"' ? command.IndexOf('"', 1) : command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is >= 0 and var at ? at + 4 : -1;
        if (end < 0) return null;
        var exe = command[0] == '"' ? command[1..end] : command[..end];
        return installed.FirstOrDefault(b => string.Equals(exeOf(b), exe, StringComparison.OrdinalIgnoreCase));
    }

    /// macOS: LSHandlers of the Launch Services preferences, as JSON. No entry for https: Safari.
    internal static BrowserKind? OfHandlers(string json, IReadOnlyList<BrowserKind> installed)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var bundle = doc.RootElement.EnumerateArray().Where(h => Str(h, "LSHandlerURLScheme") == "https").Select(h => Str(h, "LSHandlerRoleAll")).FirstOrDefault();
            return installed.FirstOrDefault(b => string.Equals(b.MacBundle, bundle, StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException) { return null; }
    }

    /// The browser a switch opens: the one picked, installed or not; until one is, the default one, else the first installed.
    public static string Chosen(DockSettings settings, Func<BrowserPlace>? place = null)
    {
        if (settings.BrowserPicked == true) return settings.Browser;
        var here = (place ?? Here)();
        return (here.Default is { } d && here.Installed.Contains(d) ? d : here.Installed.FirstOrDefault())?.Id ?? "";
    }

    /// The person picked this one.
    public static void Pick(DockSettings settings, string id) => (settings.Browser, settings.BrowserPicked) = (id, true);

    /// `emails`: the Claude accounts. `Says` is empty while the switch is off.
    public static BrowserRow Row(DockSettings settings, IEnumerable<string> emails, Func<BrowserPlace>? place = null,
        Func<string, IReadOnlyList<BrowserProfile>>? profiles = null)
    {
        var here = (place ?? Here)();
        var id = Chosen(settings, () => here);
        var kind = Find(id);
        var installed = kind is not null && here.Installed.Contains(kind);
        var says = "";
        if (settings.BrowserFollowsAccount && kind is not null && !installed) says = NotHere(kind);
        else if (settings.BrowserFollowsAccount && installed)
        {
            var list = profiles?.Invoke(id) ?? (kind!.UserDataDir is { } dir ? ListProfiles(dir) : []);
            var none = emails.Where(e => e.Contains('@')).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(e => Resolve(e, settings.BrowserProfiles, list) is null).ToList();
            if (none.Count > 0)
                says = $"No {kind!.Short} profile is set for {string.Join(", ", none)}. " + (none.Count == 1
                    ? "Name one after the address, or pick one under the account's Browser tile."
                    : "Name one after each address, or pick one under the account's Browser tile.");
        }
        return new(here.Installed, id, says);
    }

    public static string NotHere(BrowserKind kind) => $"{kind.Name} is not installed here. Pick another browser.";

    /// Missing, locked or garbled Local State: null (the browser rewrites it whole, so a half-written file is rare but possible).
    static JsonElement? Profile(string userDataDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(userDataDir, "Local State")));
            return doc.RootElement.TryGetProperty("profile", out var p) && p.ValueKind == JsonValueKind.Object ? p.Clone() : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static string Str(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    public static IReadOnlyList<BrowserProfile> ListProfiles(string userDataDir) =>
        Profile(userDataDir) is { } p && p.TryGetProperty("info_cache", out var cache) && cache.ValueKind == JsonValueKind.Object
            ? cache.EnumerateObject().Select(e => new BrowserProfile(e.Name, Str(e.Value, "name"), Str(e.Value, "user_name"))).ToList()
            : [];

    /// Profiles with open windows; the browser updates it while running.
    public static IReadOnlySet<string> LastActive(string userDataDir) =>
        (Profile(userDataDir) is { } p && p.TryGetProperty("last_active_profiles", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            : []).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// The user's pick for `email` when that profile still exists, else the one profile named after the email or signed in with it.
    /// Two candidates (or none): null, never a guess.
    public static BrowserProfile? Resolve(string email, IReadOnlyDictionary<string, string>? overrides, IReadOnlyList<BrowserProfile> profiles)
    {
        var pick = overrides?.FirstOrDefault(o => string.Equals(o.Key, email, StringComparison.OrdinalIgnoreCase)).Value;
        if (pick is not null && profiles.FirstOrDefault(p => string.Equals(p.Dir, pick, StringComparison.OrdinalIgnoreCase)) is { } chosen) return chosen;
        var match = profiles.Where(p => string.Equals(p.Name, email, StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(p.UserName, email, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return match.Count == 1 ? match[0] : null;
    }

    public static (IReadOnlyList<BrowserProfile> Profiles, IReadOnlySet<string> LastActive) ReadState(string browserId) =>
        Find(browserId)?.UserDataDir is { } dir ? (ListProfiles(dir), LastActive(dir)) : ([], new HashSet<string>());
}

/// The platform side: Windows (UI Automation), macOS (System Events), and the tests' fake.
public interface IBrowserHost
{
    bool Running();
    /// Minimized: it is opened for the extension, not to be looked at.
    void Launch(string profileDir);
    int MinimizeWindows(string profileName);
    /// Closes every window showing `profileName` on its avatar button; returns how many.
    int CloseWindows(string profileName);
}

public sealed record BrowserHolder(int Pid, DateTime StartedUtc);

/// The old account's profile, held while any default-login session that started before the switch still runs:
/// a running session keeps its browser connection to the account it started with, so it needs that profile open.
/// Never opened again once the user closes it: only a switch opens a profile. Closed (when CloseOldBrowserWindows) once every holder has ended.
public sealed record PendingClose(string Email, string Browser, string ProfileDir, string ProfileName, DateTime SwitchedAtUtc, IReadOnlyList<BrowserHolder> Holders);

/// Opens the new account's profile when the default login changes, keeps the old one open while its sessions run,
/// and later closes the old one's windows.
/// `defaultSessions`: the live sessions on the default login (ConfigDir == ResumeStopped.DefaultDir).
/// Observe and Tick never throw; both lock, so the tray may call Tick off the UI thread.
public sealed class BrowserFollow
{
    static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    readonly Func<DockSettings> _settings;
    readonly Func<string, IBrowserHost?> _hostFor;
    readonly Func<IReadOnlyList<LiveSession>> _defaultSessions;
    readonly Func<DateTime> _utcNow;
    readonly string _pendingPath;
    readonly Action<string> _log;
    readonly Action<string> _tell;
    readonly Func<BrowserPlace>? _place;
    readonly Func<string, (IReadOnlyList<BrowserProfile> Profiles, IReadOnlySet<string> LastActive)> _readState;
    readonly Func<BrowserHolder, bool> _holderAlive;
    readonly object _gate = new();
    readonly HashSet<string> _logged = new(StringComparer.OrdinalIgnoreCase);
    readonly List<PendingClose> _pending;
    string? _last;

    public BrowserFollow(Func<DockSettings> settings, Func<string, IBrowserHost?> hostFor, Func<IReadOnlyList<LiveSession>> defaultSessions,
        Func<DateTime> utcNow, string pendingPath, Action<string> log,
        Func<string, (IReadOnlyList<BrowserProfile> Profiles, IReadOnlySet<string> LastActive)>? readState = null, Func<BrowserHolder, bool>? holderAlive = null,
        Action<string>? tell = null, Func<BrowserPlace>? place = null)
    {
        (_tell, _place) = (tell ?? (_ => { }), place);
        (_settings, _hostFor, _defaultSessions, _utcNow, _pendingPath, _log) = (settings, hostFor, defaultSessions, utcNow, pendingPath, log);
        _readState = readState ?? BrowserProfiles.ReadState;
        _holderAlive = holderAlive ?? ProcessAlive;
        try { _pending = File.Exists(pendingPath) ? Json.Read<List<PendingClose>>(File.ReadAllText(pendingPath)) ?? [] : []; }
        catch (Exception e) { log($"browser: pending closes unreadable, starting empty ({e.Message})"); _pending = []; }
    }

    public IReadOnlyList<PendingClose> Pending { get { lock (_gate) return _pending.ToArray(); } }

    /// The default login's email now; null (unknown) is ignored. The first email seen is the baseline, not a switch.
    /// `switchedAtUtc`: when the login really changed, if known (a switch made outside Shiftbar is seen up to a listing later,
    /// and a session started in between is already on the new profile, so it must not hold the old one open).
    public void Observe(string? activeEmail, DateTime? switchedAtUtc = null)
    {
        if (activeEmail is null) return;
        lock (_gate)
        {
            // The baseline moves on even when the switch fails: a failure that repeats would otherwise be retried on every listing.
            var from = _last;
            _last = activeEmail;
            if (from is null || string.Equals(from, activeEmail, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                if (_pending.RemoveAll(p => string.Equals(p.Email, activeEmail, StringComparison.OrdinalIgnoreCase)) > 0) Save(); // switched back
                Switched(from, activeEmail, switchedAtUtc);
            }
            catch (Exception e) { _log($"browser: switch to {activeEmail} skipped ({e.Message})"); }
        }
    }

    void Switched(string from, string to, DateTime? switchedAtUtc)
    {
        var s = _settings();
        if (!s.BrowserFollowsAccount) return;
        var id = BrowserProfiles.Chosen(s, _place);
        if (_hostFor(id) is not { } host)
        {
            // Said aloud, once: the person turned this on, and nothing would happen.
            var says = BrowserProfiles.Find(id) is { } kind ? BrowserProfiles.NotHere(kind) : "No browser that can follow the account is installed here.";
            if (Once("host:" + id, "browser: " + says)) _tell(says);
            return;
        }
        var (profiles, active) = _readState(id);
        var target = BrowserProfiles.Resolve(to, s.BrowserProfiles, profiles);
        var old = BrowserProfiles.Resolve(from, s.BrowserProfiles, profiles);
        if (old != null && string.Equals(old.Dir, target?.Dir, StringComparison.OrdinalIgnoreCase)) old = null;
        // Out of the way at once, closed later: a session from before the switch may still be using it.
        if (old != null && target != null && s.CloseOldBrowserWindows)
            try { if (host.Running() && Named(profiles, old.Dir) is { } name) host.MinimizeWindows(name); }
            catch (Exception e) { _log($"browser: minimizing {old.Name} failed ({e.Message})"); }

        if (target is null) Once(to, $"browser: no {id} profile matches {to}; name one after the email or pick one in Shiftbar");
        else
            try
            {
                // Already open: leave it alone, never steal focus.
                if (!host.Running() || !active.Contains(target.Dir)) { host.Launch(target.Dir); _log($"browser: opened profile {target.Dir} for {to}"); }
            }
            catch (Exception e) { _log($"browser: launch failed ({e.Message})"); }

        if (old == null) return;
        var now = _utcNow() is var n && switchedAtUtc < n ? switchedAtUtc.Value : n;
        var holders = _defaultSessions().Where(x => x.StartedUtc < now).Select(x => new BrowserHolder(x.Pid, x.StartedUtc)).ToList();
        _pending.RemoveAll(p => string.Equals(p.Email, from, StringComparison.OrdinalIgnoreCase));
        _pending.Add(new PendingClose(from, id, old.Dir, old.Name, now, holders));
        Save();
    }

    /// Drops (closing, if CloseOldBrowserWindows) each held profile whose holders have all ended. The caller rate-limits it (~10 s).
    /// Unknown current account (null): nothing closes, as it may be the one a pending profile belongs to.
    public void Tick(string? activeEmail)
    {
        if (activeEmail is null) return;
        lock (_gate)
        {
            try
            {
                if (_pending.Count == 0) return;
                var s = _settings();
                var now = _utcNow();
                if (!s.BrowserFollowsAccount) { _pending.Clear(); Save(); return; }
                var changed = _pending.RemoveAll(p => now - p.SwitchedAtUtc > MaxAge) > 0;
                foreach (var p in _pending.Where(p => !p.Holders.Any(_holderAlive)).ToList())
                {
                    _pending.Remove(p);
                    changed = true;
                    if (!s.CloseOldBrowserWindows) continue;
                    try { Close(p, activeEmail, s); }
                    catch (Exception e) { _log($"browser: closing {p.ProfileName} failed ({e.Message})"); }
                }
                if (changed) Save();
            }
            catch (Exception e) { _log($"browser: {e.Message}"); }
        }
    }

    /// Asked of the process, not the session records: Claude Code rewrites those on every status change, and a tick that lands
    /// on a rewrite must not read as the session's end. A reused pid starts at another time: ended. Unknown (access denied): alive.
    internal static bool ProcessAlive(BrowserHolder h)
    {
        try { using var p = Process.GetProcessById(h.Pid); return !p.HasExited && Math.Abs((p.StartTime.ToUniversalTime() - h.StartedUtc).TotalSeconds) <= 2; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    void Close(PendingClose p, string activeEmail, DockSettings s)
    {
        var (profiles, _) = _readState(p.Browser);
        if (BrowserProfiles.Resolve(activeEmail, s.BrowserProfiles, profiles) is { } current
            && string.Equals(current.Dir, p.ProfileDir, StringComparison.OrdinalIgnoreCase)) return; // switched back to that profile
        if (Named(profiles, p.ProfileDir) is not { } name)
        {
            _log($"browser: not closing {p.ProfileDir}: its profile name is gone or shared");
            return;
        }
        if (_hostFor(p.Browser) is not { } host || !host.Running()) return;
        _log($"browser: closed {host.CloseWindows(name)} window(s) of {name}");
    }

    /// Windows are found by the avatar button's name: null for one that two profiles share, which could be the wrong one's.
    static string? Named(IReadOnlyList<BrowserProfile> profiles, string dir) =>
        profiles.FirstOrDefault(x => string.Equals(x.Dir, dir, StringComparison.OrdinalIgnoreCase)) is { } profile
        && profiles.Count(x => string.Equals(x.Name, profile.Name, StringComparison.OrdinalIgnoreCase)) == 1 ? profile.Name : null;

    bool Once(string key, string text)
    {
        if (!_logged.Add(key)) return false;
        _log(text);
        return true;
    }

    void Save()
    {
        try { AtomicFile.WriteAllText(_pendingPath, Json.Write(_pending, Json.Indented)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log($"browser: saving pending closes failed ({e.Message})"); }
    }
}
