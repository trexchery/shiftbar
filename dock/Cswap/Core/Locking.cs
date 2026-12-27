// locking.py: a cross-process advisory file lock (not re-entrant). Both engines take the same primitive on
// the same file, so they exclude each other: on Windows LockFile on byte 0 (msvcrt.locking), elsewhere
// flock(LOCK_EX) (fcntl.flock). The file is never deleted.
using System.Runtime.InteropServices;
using System.Text;

namespace Cswap;

internal sealed class FileLock(string lockPath, double timeout = 10.0) : IDisposable
{
    private const double PollS = 0.1;
    private FileStream? _file; // Windows
    private int _fd = -1; // elsewhere: .NET's own FileStream would take a flock of its own

    public string LockPath { get; } = lockPath;
    public double Timeout { get; } = timeout;

    public bool Acquire(double? timeout = null)
    {
        if (_file is not null || _fd >= 0) return true;
        var wait = timeout ?? Timeout;
        Sys.CheckPath(LockPath);
        FsUtil.MakeDirs(Paths.Parent(LockPath));
        var windows = OperatingSystem.IsWindows();
        FileStream? file = null;
        var fd = -1;
        if (windows)
            file = FsUtil.WithRetry(() => new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite, 1));
        else
            fd = OpenUnix(LockPath);
        var deadline = Sys.Monotonic() + wait;
        while (true)
        {
            if (windows ? TryLockWindows(file!) : flock(fd, LockEx | LockNb) == 0)
            {
                _file = file;
                _fd = fd;
                return true;
            }
            if (Sys.Monotonic() >= deadline)
            {
                file?.Dispose();
                if (fd >= 0) close(fd);
                return false;
            }
            Sys.Sleep(PollS);
        }
    }

    private static bool TryLockWindows(FileStream file)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { file.Lock(0, 1); return true; }
        catch (Exception e) when (Errors.IsOs(e)) { return false; }
    }

    public void Release()
    {
        var file = _file;
        _file = null;
        if (file is not null)
        {
            if (OperatingSystem.IsWindows())
            {
                try { file.Unlock(0, 1); }
                catch (Exception e) when (Errors.IsOs(e)) { }
            }
            file.Dispose();
        }
        if (_fd >= 0)
        {
            flock(_fd, LockUn);
            close(_fd);
            _fd = -1;
        }
    }

    /// <summary>`with FileLock(...)`: takes it or throws LockError; dispose to release.</summary>
    public FileLock Enter()
    {
        if (!Acquire())
            throw new LockError($"Could not acquire {LockPath} within {PyCompat.G(Timeout)}s; another instance may be running");
        return this;
    }

    public void Dispose() => Release();

    private const int LockEx = 2, LockNb = 4, LockUn = 8, ReadWrite = 2;

    private static int OpenUnix(string path)
    {
        if (!File.Exists(path))
        {
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.ReadWrite };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FsUtil.Private;
                new FileStream(path, options).Dispose();
            }
            catch (IOException) when (File.Exists(path)) { }
        }
        var closeOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
        var fd = open(Encoding.UTF8.GetBytes(path + "\0"), ReadWrite | closeOnExec);
        if (fd < 0) throw new IOException($"Cannot open lock file '{path}' (errno {Marshal.GetLastPInvokeError()})");
        return fd;
    }

    [DllImport("libc", SetLastError = true)] private static extern int open(byte[] path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int flock(int fd, int operation);
}
