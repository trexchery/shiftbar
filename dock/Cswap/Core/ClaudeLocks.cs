// claude_locks.py: Claude Code's own advisory locks (npm proper-lockfile: the lock is a directory).
// Claude may remove or recreate them at any time; their existence never proves a live Claude Code.
using System.Runtime.InteropServices;
using System.Text;

namespace Cswap;

internal static class ClaudeLocks
{
    public const double CredentialsStalenessS = 60.0; // never steal from a live Claude
    public const double ConfigStalenessS = 10.0;

    private static string LegacyLockDir(string configHome) =>
        Paths.Join(Paths.Parent(configHome), Paths.Name(configHome) + ".lock");

    public static string CredentialsLockDir() => LegacyLockDir(Paths.GetClaudeConfigHome());
    public static string OauthRefreshLockDir() => Paths.Join(Paths.GetClaudeConfigHome(), ".oauth_refresh.lock");
    public static string ConfigLockDir() => Paths.GetGlobalConfigPath() + ".lock";

    /// <summary>`with proper_lockfile(dir)`: dispose to release.</summary>
    public static IDisposable ProperLockfile(string lockDir, double? timeout = null, double staleness = 10.0)
    {
        lockDir = Paths.Normalize(lockDir);
        Acquire(lockDir, timeout, staleness);
        return new Held(lockDir);
    }

    /// <summary>Claude's two credential locks in its order (refresh lock, then legacy sibling).</summary>
    public static IDisposable ClaudeCredentialsLock(double? timeout = null, string? configHome = null)
    {
        var home = configHome is not null ? Paths.Normalize(configHome) : Paths.GetClaudeConfigHome();
        var refresh = ProperLockfile(Paths.Join(home, ".oauth_refresh.lock"), timeout, CredentialsStalenessS);
        try
        {
            var legacy = ProperLockfile(LegacyLockDir(home), timeout, CredentialsStalenessS);
            return new Both(legacy, refresh);
        }
        catch
        {
            refresh.Dispose();
            throw;
        }
    }

    public static IDisposable ClaudeConfigLock(double? timeout = null) =>
        ProperLockfile(ConfigLockDir(), timeout, ConfigStalenessS);

    private static void Acquire(string lockDir, double? timeout, double staleness)
    {
        var deadline = Sys.Monotonic() + (timeout ?? Sys.World.ClaudeLockTimeoutS);
        Sys.CheckPath(lockDir);
        FsUtil.MakeDirs(Paths.Parent(lockDir));
        while (true)
        {
            if (TryMakeDirectory(lockDir)) return;
            if (Sys.Monotonic() >= deadline)
                throw new ClaudeCodeLockTimeout(
                    $"Timed out waiting for {lockDir}: Claude Code appears to be refreshing credentials. Retry shortly.");
            var age = 0.0;
            try
            {
                if (!Paths.Exists(lockDir)) continue; // vanished: retry at once
                var written = Directory.Exists(lockDir) ? Directory.GetLastWriteTimeUtc(lockDir) : File.GetLastWriteTimeUtc(lockDir);
                age = Sys.Time() - (written - DateTime.UnixEpoch).TotalSeconds;
            }
            catch (Exception e) when (Errors.IsOs(e)) { }
            if (age > staleness)
            {
                try { Directory.Delete(lockDir, false); } // dead holder
                catch (DirectoryNotFoundException) { }
                catch (Exception e) when (Errors.IsOs(e)) { Sys.Sleep(0.05); }
                continue;
            }
            Sys.Sleep(Sys.Uniform(0.25, 0.5));
        }
    }

    /// <summary>os.mkdir: false when it is already there (or access is refused, as while it is being removed).</summary>
    private static bool TryMakeDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            if (CreateDirectoryW(path, IntPtr.Zero)) return true;
            var error = Marshal.GetLastPInvokeError();
            if (error is 183 or 5) return false;
            throw new IOException($"Cannot create '{path}' (error {error})", unchecked((int)0x80070000) | error);
        }
        if (mkdir(Encoding.UTF8.GetBytes(path + "\0"), 0x1ff) == 0) return true;
        var errno = Marshal.GetLastPInvokeError();
        if (errno is 17 or 13 or 1) return false; // EEXIST, EACCES, EPERM
        throw new IOException($"Cannot create '{path}' (errno {errno})");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);
    [DllImport("libc", SetLastError = true)] private static extern int mkdir(byte[] path, int mode);

    /// <summary>A held lock directory: touched while held (Claude touches its own every 5 s).</summary>
    private sealed class Held : IDisposable
    {
        private readonly string _directory;
        private readonly ManualResetEventSlim _stop = new();
        private readonly Thread _toucher;
        private bool _released;

        public Held(string directory)
        {
            _directory = directory;
            var interval = TimeSpan.FromSeconds(Sys.World.ClaudeLockTouchS);
            _toucher = new Thread(() =>
            {
                while (!_stop.Wait(interval))
                {
                    try
                    {
                        if (!Directory.Exists(_directory)) return;
                        Directory.SetLastWriteTimeUtc(_directory, DateTime.UtcNow);
                    }
                    catch (DirectoryNotFoundException) { return; }
                    catch (Exception e) when (Errors.IsOs(e)) { }
                }
            }) { IsBackground = true };
            _toucher.Start();
        }

        public void Dispose()
        {
            if (_released) return;
            _released = true;
            _stop.Set();
            _toucher.Join(1000);
            try
            {
                if (!Directory.Exists(_directory)) Log.Warning($"Lock {_directory} vanished while held");
                else Directory.Delete(_directory, false);
            }
            catch (Exception e) when (Errors.IsOs(e)) { Log.Warning($"Could not release lock {_directory}: {e.Message}"); }
        }
    }

    private sealed class Both(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }
}
