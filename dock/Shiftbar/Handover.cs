using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Shiftbar;

/// Windows: the last thing the old version does, once its tray is gone (two trays never manage the same accounts): it puts the new
/// one in its place, starts it, and waits for its word. Without it, everything is put back and the old one is started again.
///
/// The old program reads its libraries out of its own .exe, by its path, when they are first needed: once another file has that
/// path it would read rubbish. So every library is loaded before, and nothing goes on beside this.
internal static class Handover
{
    /// How long the new version may take to say that it is up: a virus scanner reads all of it first.
    internal static TimeSpan Patience = TimeSpan.FromSeconds(60);
    const string SaidName = "SHIFTBAR_UPDATE_SAID";

    /// The new version's word. Every later version must say it, by this name, or no older one can be updated to it.
    /// `name`: the mutex of its one instance; `folder`: where it runs from.
    public static void Up(string name, string folder)
    {
        Updates.Proven(folder);
        if (!EventWaitHandle.TryOpenExisting(name + "-up", out var up)) return;
        using (up) up.Set();
    }

    /// Why the update before this start did not happen, once; null: there was none.
    public static string? Said()
    {
        var said = Environment.GetEnvironmentVariable(SaidName);
        Environment.SetEnvironmentVariable(SaidName, null);
        return said is { Length: > 0 } ? said : null;
    }

    /// At each start, before the engine is looked for: a swap that the power cut short is undone, and so is one to a version that
    /// started before and did not come as far as its word. True: the version before is back and was started; this one ends.
    /// `alone`: the lock on the program's files, null while another changes them.
    public static bool Undone(string folder, string name, string[] args, Func<IDisposable?> alone, Action letGo, Action<string> log)
    {
        using var held = alone();
        if (held != null) Updates.Mend(folder); // this one is the old version: it just goes on
        if (!Updates.Owes(folder) || held == null) return false; // the old version is still there, and waits for the word
        LoadAll();
        if (!Updates.PutBack(folder)) return false;
        letGo();
        Again(Path.Combine(folder, AppFiles.Exe), args, "The new version did not start, so this one is back.", log);
        return true;
    }

    static void Again(string exe, string[] args, string said, Action<string> log)
    {
        log("Update: " + said);
        Environment.SetEnvironmentVariable(SaidName, said);
        try { using var again = Run(exe, args); }
        catch (Win32Exception e) { log(e.ToString()); }
    }

    /// `letGo` frees the mutex `name`, which the next one takes. False: the old version was started again, and tells why.
    public static bool Go(Staged staged, string name, string[] args, Action letGo, Action<string> log)
    {
        var exe = Path.Combine(staged.Target, AppFiles.Exe);
        string said;
        var free = false;
        Action? undo = null;
        try
        {
            LoadAll();
            if (!Alone(exe)) throw new UpdateException("Another Shiftbar runs from this folder, so nothing was changed.");
            undo = Updates.Swap(staged, tries: 25);
            letGo();
            free = true;
            if (Start(exe, args, name)) return true;
            said = "The new version did not start, so this one is back.";
        }
        catch (UpdateException e) { said = e.Message; }
        catch (Exception e) // whatever it was: the person is not left without Shiftbar
        {
            log(e.ToString());
            said = "The update did not work, so this version is back.";
        }
        undo?.Invoke();
        if (!free) letGo();
        Again(exe, args, said, log);
        return false;
    }

    static bool Start(string exe, string[] args, string name)
    {
        using var up = new EventWaitHandle(false, EventResetMode.ManualReset, name + "-up");
        up.Reset();
        SafeProcessHandle next;
        try { next = Run(exe, args); }
        catch (Win32Exception) { return false; }
        using (next)
        using (var over = new Over(next))
        {
            for (var until = DateTime.UtcNow + Patience; DateTime.UtcNow < until;)
            {
                if (WaitHandle.WaitAny([up, over], 500) == 0) return true;
                // It ended. Does another hold the name? Then the person started that one in the same moment, and it speaks for both.
                if (over.WaitOne(0) && !up.WaitOne(200) && !Held(name)) return false;
            }
            if (over.WaitOne(0)) return true; // the other one is here to stay
            TerminateProcess(next, 1);
            over.WaitOne(10_000);
            return false;
        }
    }

    static bool Held(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var held)) return false;
        held.Dispose();
        return true;
    }

    /// The helpers of the tray that just went (the names on the tabs) end by themselves in a moment.
    static bool Alone(string exe)
    {
        for (var i = 0; ; i++)
        {
            var others = false;
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
                using (p)
                    try { others |= p.Id != Environment.ProcessId && string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase); }
                    catch (Exception e) when (e is Win32Exception or InvalidOperationException) { } // it just ended, or it is another person's
            if (!others) return true;
            if (i == 20) return false;
            Thread.Sleep(500);
        }
    }

    internal static void LoadAll()
    {
        var seen = new HashSet<string>();
        var next = new Stack<Assembly>(AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic));
        while (next.TryPop(out var a))
            foreach (var name in a.GetReferencedAssemblies())
                if (seen.Add(name.FullName))
                    try { next.Push(Assembly.Load(name)); }
                    catch (Exception e) when (e is IOException or BadImageFormatException) { } // one this system does not have
    }

    /// Not Process.Start: that hands every inheritable handle on (a terminal this one was started in would never see it end).
    /// No console, no elevation: a program that asks for it is refused.
    static SafeProcessHandle Run(string exe, string[] args)
    {
        var start = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = 0x100 }; // its streams: none
        var line = new System.Text.StringBuilder($"\"{exe}\"");
        foreach (var a in args) line.Append(" \"").Append(a).Append('"');
        if (!CreateProcessW(exe, line, 0, 0, false, 0, 0, Path.GetDirectoryName(exe)!, ref start, out var made)) throw new Win32Exception();
        CloseHandle(made.hThread);
        return new(made.hProcess, ownsHandle: true);
    }

    sealed class Over : WaitHandle { public Over(SafeProcessHandle p) => SafeWaitHandle = new(p.DangerousGetHandle(), ownsHandle: false); }

    [StructLayout(LayoutKind.Sequential)]
    struct STARTUPINFO
    {
        public int cb;
        public nint lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public nint hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessW(string app, System.Text.StringBuilder line, nint process, nint thread, bool inherit, uint flags, nint environment, string folder, ref STARTUPINFO start, out PROCESS_INFORMATION made);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern bool TerminateProcess(SafeProcessHandle process, uint code);
}
