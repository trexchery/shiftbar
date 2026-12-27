using System.Collections;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Shiftbar.Mac;

/// A program that was started: whether it has ended, and an end to it. For one of our own only.
internal interface IStarted
{
    bool Exited { get; }
    void Kill();
}

/// The counterpart of the Windows `Handover`: the last thing the old version does, once nothing of it manages accounts any more. The
/// new app takes its place in one step (Updates.cs), is started, and has to give its word; without it, the two change places back and
/// the old one is started again. The word is that the plan of the swap is gone.
internal static class MacHandover
{
    internal static TimeSpan Patience = TimeSpan.FromSeconds(60);
    const string SaidName = "SHIFTBAR_UPDATE_SAID";

    /// Starts the program of an app; null: it could not be.
    internal static Func<string, string[], IStarted?> Start = Spawn;

    static string Program_(string app) => Path.Combine(app, "Contents", "MacOS", "Shiftbar");

    /// The new version's word. Every later version must give it, by taking the plan away, or no older one can be updated to it.
    public static void Up(string app) => Updates.Proven(app);

    /// Why the update before this start did not happen, once; null: there was none.
    public static string? Said()
    {
        var said = Environment.GetEnvironmentVariable(SaidName);
        Environment.SetEnvironmentVariable(SaidName, null);
        return said is { Length: > 0 } ? said : null;
    }

    /// At each start, by the one copy that runs: a swap that was cut short is cleared away, and a new version that started before and
    /// did not come as far as its word goes back. True: the version before is back and was started; this one ends.
    public static bool Undone(string app, string[] args, Action letGo, Action<string> log)
    {
        Updates.Mend(app);
        if (!Updates.Owes(app) || !Updates.PutBack(app)) return false;
        letGo();
        Again(app, args, "The new version did not start, so this one is back.", log);
        return true;
    }

    static void Again(string app, string[] args, string said, Action<string> log)
    {
        log("Update: " + said);
        Environment.SetEnvironmentVariable(SaidName, said);
        if (Start(Program_(app), args) == null) log("Update: Shiftbar could not be started again.");
        Environment.SetEnvironmentVariable(SaidName, null);
    }

    /// `others`: whether another Shiftbar runs for this data folder. False: the old version was started again, and tells why.
    public static bool Go(Staged staged, string[] args, Func<bool> others, Action<string> log)
    {
        var app = staged.Target;
        string said;
        Action? undo = null;
        try
        {
            undo = Updates.Swap(staged);
            if (Word(app, Start(Program_(app), args), others)) return true;
            said = "The new version did not start, so this one is back.";
        }
        catch (UpdateException e) { said = e.Message; }
        catch (Exception e) // whatever it was: the person is not left without Shiftbar
        {
            log(e.ToString());
            said = "The update did not work, so this version is back.";
        }
        try { undo?.Invoke(); }
        catch (Exception e) { log(e.ToString()); }
        Again(app, args, said, log);
        return false;
    }

    static bool Word(string app, IStarted? next, Func<bool> others)
    {
        if (next == null) return false;
        for (var until = DateTime.UtcNow + Patience; DateTime.UtcNow < until;)
        {
            if (Updates.Settled(app)) return true;
            if (next.Exited)
            {
                Thread.Sleep(300);
                // It ended. Does another run? Then the person started that one in the same moment, and it speaks for both.
                if (Updates.Settled(app)) return true;
                if (!others()) return false;
            }
            Thread.Sleep(200);
        }
        if (next.Exited) return others(); // the other one is here to stay
        next.Kill();
        return false;
    }

    // ---- Starting it ----

    /// In a session of its own: launchd ends all that is left in the group of a login item that has ended.
    static IStarted? Spawn(string program, string[] args)
    {
        nint[] argv = [.. args.Prepend(program).Select(Marshal.StringToCoTaskMemUTF8), 0];
        nint[] env = [.. Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(v => Marshal.StringToCoTaskMemUTF8($"{v.Key}={v.Value}")), 0];
        try
        {
            if (posix_spawnattr_init(out var how) != 0) return null;
            try
            {
                posix_spawnattr_setflags(ref how, 0x400); // POSIX_SPAWN_SETSID
                return posix_spawn(out var pid, program, 0, ref how, argv, env) == 0 ? new Child(pid) : null;
            }
            finally { posix_spawnattr_destroy(ref how); }
        }
        finally
        {
            foreach (var p in argv.Concat(env)) Marshal.FreeCoTaskMem(p);
        }
    }

    sealed class Child(int pid) : IStarted
    {
        bool _over;
        public bool Exited => _over |= waitpid(pid, out _, 1) != 0; // WNOHANG; anything but "still there"

        public void Kill()
        {
            if (Exited) return;
            kill(pid, 9);
            _ = waitpid(pid, out _, 0);
            _over = true;
        }
    }

    [DllImport("libc")] static extern int posix_spawnattr_init(out nint attributes);
    [DllImport("libc")] static extern int posix_spawnattr_setflags(ref nint attributes, short flags);
    [DllImport("libc")] static extern int posix_spawnattr_destroy(ref nint attributes);
    [DllImport("libc")] static extern int posix_spawn(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint actions, ref nint attributes, nint[] argv, nint[] envp);
    [DllImport("libc")] static extern int waitpid(int pid, out int status, int options);
    [DllImport("libc")] static extern int kill(int pid, int signal);
}
