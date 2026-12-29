using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Shiftbar.Runs;

namespace Shiftbar;

/// Puts each window's short name first in the title of its terminal tab ("c0 ✳ Fix the login page"), so that a tab is found by
/// what the panel calls it. Windows lets one process at a time stand at one console, and a process standing at a console ends
/// when that window is closed: so a small helper does it, never the tray, and is started again when needed.
public sealed class TabTags(string exe) : IDisposable
{
    public const string Verb = "tab-tags";
    /// Held by whoever writes the tags, so that two never do.
    const string Only = @"Local\shiftbar-tabtag-watch";

    readonly object _gate = new();
    Process? _helper;
    string _told = "";
    DateTime _started;

    /// What the helper is told: each window's process and tag, then "|!" for Codex (see `Turns`), or "|" and the chat's name where the
    /// CLI may leave its tab without one.
    internal static string Line(IEnumerable<AgentWindow> windows) =>
        string.Join(' ', windows.Where(w => w is { Pid: > 0, Tag: not null }).DistinctBy(w => w.Pid)
            .Select(w => $"{w.Pid} {w.Tag}" + (w is { Cli: "codex" } ? "|!" : w is { Cli: not "claude", Name: { Length: > 0 } name } ? "|" + Uri.EscapeDataString(name) : "")));

    /// The windows as they are now. Cheap when nothing changed.
    public void Update(IEnumerable<AgentWindow> windows)
    {
        var line = Line(windows);
        lock (_gate)
        {
            var runs = _helper is { HasExited: false };
            if (runs && line == _told || !runs && (line.Length == 0 || DateTime.UtcNow - _started < TimeSpan.FromSeconds(3))) return;
            try
            {
                if (!runs)
                {
                    _helper?.Dispose();
                    _started = DateTime.UtcNow;
                    // Its streams are ours: at someone's console, an unredirected one would write into their window.
                    var si = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                    si.ArgumentList.Add(Verb);
                    si.Environment["DOTNET_GCHeapHardLimit"] = "0x2000000";
                    si.Environment["DOTNET_gcConcurrent"] = "0";
                    _helper = Process.Start(si)!;
                    _helper.OutputDataReceived += (_, _) => { };
                    _helper.ErrorDataReceived += (_, _) => { };
                    _helper.BeginOutputReadLine();
                    _helper.BeginErrorReadLine();
                }
                _helper!.StandardInput.WriteLine(line);
                _helper.StandardInput.Flush();
                _told = line;
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { _told = ""; } // at the next look
        }
    }

    /// Lets the helper go; it takes the tags off first.
    public void Dispose()
    {
        lock (_gate)
        {
            try { _helper?.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
            _helper?.Dispose();
            _helper = null;
            _told = "";
        }
    }

    // ---- The helper ----

    /// The title with the tag first, once, and without those the window had before.
    internal static string Title(string title, string tag, IReadOnlyCollection<string> before)
    {
        var rest = title;
        while (before.Append(tag).FirstOrDefault(t => rest.StartsWith(t + " ", StringComparison.Ordinal)) is { } cut) rest = rest[(cut.Length + 1)..];
        return tag.Length > 0 ? $"{tag} {rest}" : rest;
    }

    /// Codex turns a sign in front of its title while it works, and blinks one while it asks, each time with the whole title anew:
    /// a tag there would only flicker. At rest its title stands still, and has one.
    internal static bool Turns(string title) => title.Length > 0 && (title[0] is >= '\u2800' and <= '\u28FF' || title.StartsWith("[ ", StringComparison.Ordinal));

    /// A title that nobody gave the chat: the one Shiftbar opened the tab with, or the shell's.
    internal static bool Nameless(string title) =>
        title.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || title is "PowerShell" or "Windows PowerShell" or "Command Prompt" || title.StartsWith("PowerShell 7", StringComparison.Ordinal)
        || ProviderCli.All.Any(p => title == ProviderCli.Title(p) || title.StartsWith(ProviderCli.Title(p) + " · ", StringComparison.Ordinal));

    /// `name`: what the chat is called, for a tab that does not say; `named`: the name it was given here before.
    internal static string Named(string title, string name, string? named) => name.Length > 0 && (title == named || Nameless(title)) ? name : title;

    internal static Dictionary<int, string> Read(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var found = new Dictionary<int, string>();
        for (var i = 0; i + 1 < parts.Length; i += 2) if (int.TryParse(parts[i], out var pid) && pid > 0) found[pid] = parts[i + 1];
        return found;
    }

    /// Until its input ends. Claude Code writes its title about once a second while it works, so the tag is put back several times
    /// a second; one look is a fraction of a millisecond.
    /// `held`: another lock, for a test beside the real one.
    public static int Run(TextReader input, string? held = null)
    {
        var windows = new Dictionary<int, string>();
        var over = new ManualResetEventSlim();
        new Thread(() =>
        {
            try { while (input.ReadLine() is { } line) Volatile.Write(ref windows, Read(line)); }
            catch (IOException) { }
            over.Set();
        }) { IsBackground = true }.Start();

        SetConsoleCtrlHandler(0, true); // a Ctrl+C meant for the window is not for us
        FreeConsole();
        using var only = new Mutex(false, held ?? Only);
        var mine = false;
        var had = new Dictionary<int, HashSet<string>>();
        var named = new Dictionary<int, string>();
        for (var last = false; !last;)
        {
            last = over.Wait(mine ? 200 : 2000);
            if (!mine)
            {
                try { mine = only.WaitOne(0); } catch (AbandonedMutexException) { mine = true; }
                if (!mine) continue;
            }
            var now = Volatile.Read(ref windows);
            foreach (var pid in had.Keys.Union(now.Keys).ToList())
            {
                var (tag, name, codex) = Parts(last ? "" : now.GetValueOrDefault(pid, ""));
                var before = had.TryGetValue(pid, out var h) ? h : had[pid] = [];
                Put(pid, tag, name, codex, named.GetValueOrDefault(pid), before);
                if (name.Length > 0) named[pid] = name;
                if (tag.Length == 0) { had.Remove(pid); named.Remove(pid); } else before.Add(tag);
            }
        }
        if (mine) only.ReleaseMutex();
        return 0;
    }

    static readonly char[] Text = new char[1024];

    /// A name's own "!" comes escaped.
    internal static (string Tag, string Name, bool Codex) Parts(string said) =>
        said.IndexOf('|') is not (>= 0 and var at) ? (said, "", false) : said[(at + 1)..] == "!" ? (said[..at], "", true) : (said[..at], Uri.UnescapeDataString(said[(at + 1)..]), false);

    static void Put(int pid, string tag, string name, bool codex, string? named, HashSet<string> before)
    {
        if (!AttachConsole((uint)pid)) return; // gone, or not at a console
        try
        {
            var n = (int)GetConsoleTitleW(Text, (uint)Text.Length);
            if (n is 0 or >= 1024) return;
            var title = new string(Text, 0, n);
            if (title == "claude") return; // what it says while it starts and ends
            if (codex && Turns(title)) return;
            var with = Title(title, "", [.. before, tag]);
            with = Title(Named(with, name, named), tag, []);
            if (with != title && with.Length > 0) SetConsoleTitleW(with);
        }
        finally { FreeConsole(); }
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll")] static extern bool FreeConsole();
    [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(nint handler, bool add);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetConsoleTitleW([Out] char[] title, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool SetConsoleTitleW(string title);
}
