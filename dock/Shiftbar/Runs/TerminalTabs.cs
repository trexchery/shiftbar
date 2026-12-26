using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Shiftbar.Runs;

/// Brings an agent's window up: its tab in Windows Terminal is found by its title and selected, as a click on it would.
/// Nothing is typed into it or attached to it.
internal static class TerminalTabs
{
    /// False when no tab has that title. Slow (it asks every terminal window): never on the UI thread.
    public static bool Show(AgentWindow w, IProcs procs)
    {
        if (w.Name is { Length: > 0 } name)
        {
            var hits = new List<(nint Window, AutomationElement? Tab, bool Exact)>();
            EnumWindows((h, _) =>
            {
                if (!IsWindowVisible(h) || ClassOf(h) != "CASCADIA_HOSTING_WINDOW_CLASS") return true;
                try
                {
                    var tabs = AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
                    foreach (AutomationElement t in tabs)
                        if (Matches(t.Current.Name, name)) hits.Add((h, t, t.Current.Name.EndsWith(name, StringComparison.OrdinalIgnoreCase)));
                }
                catch (Exception e) when (e is ElementNotAvailableException or COMException or InvalidOperationException) { }
                return true;
            }, 0);
            if (hits.Count > 0)
            {
                var (h, tab, _) = hits.OrderByDescending(x => x.Exact).First();
                try { if (tab!.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p)) ((SelectionItemPattern)p).Select(); }
                catch (Exception e) when (e is ElementNotAvailableException or COMException or InvalidOperationException) { }
                return Raise(h);
            }
        }
        return Raise(Host(w.Pid, procs));
    }

    /// A tab's title is the window's own name, often behind a spinner or a tag, and cut when long.
    internal static bool Matches(string tab, string name)
    {
        if (tab.Contains(name, StringComparison.OrdinalIgnoreCase)) return true;
        var cut = tab.TrimEnd('…', '.', ' ');
        var at = cut.IndexOf(name[..Math.Min(12, name.Length)], StringComparison.OrdinalIgnoreCase);
        return name.Length > 12 && at >= 0 && name.StartsWith(cut[at..], StringComparison.OrdinalIgnoreCase);
    }

    /// The first process above `pid` with a window of its own: the terminal (or editor) it runs in.
    static nint Host(int pid, IProcs procs)
    {
        var all = procs.List();
        for (var n = 0; n < 12 && all.TryGetValue(pid, out var p); n++, pid = p.Parent)
        {
            if (p.Name.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) return 0;
            try { using var q = System.Diagnostics.Process.GetProcessById(pid); if (q.MainWindowHandle != 0) return q.MainWindowHandle; }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
        }
        return 0;
    }

    static bool Raise(nint h)
    {
        if (h == 0) return false;
        if (IsIconic(h)) ShowWindow(h, 9 /* restore */);
        return SetForegroundWindow(h);
    }

    static string ClassOf(nint h) { var b = new char[64]; var n = GetClassNameW(h, b, b.Length); return new string(b, 0, n); }

    delegate bool EnumProc(nint h, nint p);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc f, nint p);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(nint h, char[] into, int max);
    [DllImport("user32.dll")] static extern bool IsIconic(nint h);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint h, int how);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint h);
}
