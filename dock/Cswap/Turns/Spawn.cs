// What Python's subprocess did for turns.py and link.py that System.Diagnostics.Process cannot: a child in a
// session of its own (start_new_session, macOS and Linux) and one that starts suspended, inside a job
// object (Windows), so nothing it starts is ever outside it.
using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cswap;

/// <summary>A started child. ExitCode is as Python's returncode: -n when signal n ended it.</summary>
internal sealed class Child : IDisposable
{
    public required int Id { get; init; }
    public Stream? Stdin { get; init; }
    public Stream? Stdout { get; init; }
    public Stream? Stderr { get; init; }
    public required Task<int> Exited { get; init; }
    /// <summary>Ends this one process (not what it started).</summary>
    public required Action Kill { get; init; }
    public Action? Release { get; init; }
    public bool HasExited => Exited.IsCompleted;

    public void Dispose()
    {
        foreach (var stream in new[] { Stdin, Stdout, Stderr })
        {
            try { stream?.Dispose(); }
            catch (IOException) { } // what was still to be written to a child that is gone
        }
        Release?.Invoke();
    }

    public static Child Of(Process process)
    {
        var exited = Task.Factory.StartNew(() => { process.WaitForExit(); return process.ExitCode; },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        return new Child
        {
            Id = process.Id,
            Stdin = process.StartInfo.RedirectStandardInput ? process.StandardInput.BaseStream : null,
            Stdout = process.StartInfo.RedirectStandardOutput ? process.StandardOutput.BaseStream : null,
            Stderr = process.StartInfo.RedirectStandardError ? process.StandardError.BaseStream : null,
            Exited = exited,
            Kill = () =>
            {
                try { process.Kill(); }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            },
        };
    }
}

internal static class Spawn
{
    // ---- macOS and Linux -----------------------------------------------------------------------

    public const int SigTerm = 15, SigKill = 9;
    private const int SigPipe = 13, SigXfsz = 25;

    // FIOCLEX, not fcntl: its third argument would travel where Apple silicon does not look for it
    private static nuint CloseOnExec => OperatingSystem.IsMacOS() ? 0x20006601u : 0x5451u;
    [DllImport("libc")] private static extern int ioctl(int fd, nuint request);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_init(IntPtr actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_destroy(IntPtr actions);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_adddup2(IntPtr actions, int from, int to);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addclose(IntPtr actions, int fd);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addopen(IntPtr actions, int fd, byte[] path, int flags, int mode);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addchdir_np(IntPtr actions, byte[] path);
    [DllImport("libc")] private static extern int posix_spawn_file_actions_addinherit_np(IntPtr actions, int fd);
    [DllImport("libc")] private static extern int posix_spawnattr_init(IntPtr attr);
    [DllImport("libc")] private static extern int posix_spawnattr_destroy(IntPtr attr);
    [DllImport("libc")] private static extern int posix_spawnattr_setflags(IntPtr attr, short flags);
    [DllImport("libc")] private static extern int posix_spawnattr_setsigdefault(IntPtr attr, IntPtr set);
    [DllImport("libc")] private static extern int posix_spawnattr_setsigmask(IntPtr attr, IntPtr set);
    [DllImport("libc")] private static extern int sigemptyset(IntPtr set);
    [DllImport("libc")] private static extern int sigaddset(IntPtr set, int signal);
    [DllImport("libc")] private static extern int posix_spawnp(out int pid, byte[] file, IntPtr actions, IntPtr attr, IntPtr[] argv, IntPtr[] envp);
    [DllImport("libc", SetLastError = true)] private static extern int pipe(int[] fds);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int waitpid(int pid, out int status, int options);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte[] data, nint count);

    private static byte[] C(string text) => Encoding.UTF8.GetBytes(text + "\0");

    public static void Signal(int pid, int signal) => Native.kill(pid, signal);
    /// <summary>Whether anyone is left in the process group.</summary>
    public static bool GroupLives(int group) => Native.kill(-group, 0) == 0;
    public static void SignalGroup(int group, int signal) => Native.kill(-group, signal);

    private static int[] Pipe()
    {
        var fds = new int[2];
        if (pipe(fds) != 0) throw new IOException($"pipe failed (errno {Marshal.GetLastPInvokeError()})");
        foreach (var fd in fds) ioctl(fd, CloseOnExec); // another child started meanwhile must not hold them open
        return fds;
    }

    private static FileStream Own(int fd, FileAccess access) => new(new SafeFileHandle(fd, ownsHandle: true), access, 1);

    /// <summary>
    /// subprocess.Popen(..., start_new_session=True) with close_fds: stdin, stdout and stderr are ours, a pipe
    /// (pipeIn, pipeOut, pipeErr), or /dev/null (quiet, for output).
    /// </summary>
    public static Child Posix(IReadOnlyList<string> command, IReadOnlyDictionary<string, string> env, string cwd,
        bool pipeIn = false, bool pipeOut = false, bool pipeErr = false, bool quiet = false)
    {
        var mac = OperatingSystem.IsMacOS();
        var actions = Marshal.AllocHGlobal(1024);
        var attr = Marshal.AllocHGlobal(1024);
        var defaults = Marshal.AllocHGlobal(256);
        var none = Marshal.AllocHGlobal(256);
        var argv = new IntPtr[command.Count + 1];
        var envp = new IntPtr[env.Count + 1];
        int[]? input = null, output = null, errors = null;
        try
        {
            if (pipeIn) input = Pipe();
            if (pipeOut) output = Pipe();
            if (pipeErr) errors = Pipe();
            posix_spawn_file_actions_init(actions);
            posix_spawnattr_init(attr);
            int[]?[] pipes = [input, output, errors];
            for (var n = 0; n < 3; n++)
            {
                if (pipes[n] is { } p) posix_spawn_file_actions_adddup2(actions, n == 0 ? p[0] : p[1], n);
                else if (quiet && n > 0) posix_spawn_file_actions_addopen(actions, n, C("/dev/null"), 1, 0);
                else if (mac) posix_spawn_file_actions_addinherit_np(actions, n);
            }
            if (!mac) // macOS closes everything else by the flag below
                foreach (var p in pipes)
                    if (p is not null)
                    {
                        if (p[0] > 2) posix_spawn_file_actions_addclose(actions, p[0]);
                        if (p[1] > 2) posix_spawn_file_actions_addclose(actions, p[1]);
                    }
            posix_spawn_file_actions_addchdir_np(actions, C(cwd));
            sigemptyset(defaults);
            sigaddset(defaults, SigPipe); // .NET ignores it, and a child would inherit that
            sigaddset(defaults, SigXfsz);
            sigemptyset(none);
            posix_spawnattr_setsigdefault(attr, defaults);
            posix_spawnattr_setsigmask(attr, none);
            // SETSIGDEF 4, SETSIGMASK 8; SETSID is 0x400 on macOS (and CLOEXEC_DEFAULT 0x4000), 0x80 in glibc
            posix_spawnattr_setflags(attr, (short)(4 | 8 | (mac ? 0x400 | 0x4000 : 0x80)));
            for (var i = 0; i < command.Count; i++) argv[i] = Marshal.StringToCoTaskMemUTF8(command[i]);
            var at = 0;
            foreach (var (k, v) in env) envp[at++] = Marshal.StringToCoTaskMemUTF8(k + "=" + v);
            var error = posix_spawnp(out var pid, C(command[0]), actions, attr, argv, envp);
            if (error != 0)
            {
                foreach (var p in pipes)
                    if (p is not null) { close(p[0]); close(p[1]); }
                throw new FileNotFoundException($"cannot start {command[0]} (errno {error})", command[0]);
            }
            if (input is not null) close(input[0]);
            if (output is not null) close(output[1]);
            if (errors is not null) close(errors[1]);
            var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            new Thread(() =>
            {
                int got, status;
                do got = waitpid(pid, out status, 0);
                while (got == -1 && Marshal.GetLastPInvokeError() == 4); // EINTR
                exited.TrySetResult(got != pid ? 255 : (status & 0x7f) == 0 ? (status >> 8) & 0xff : -(status & 0x7f));
            }) { IsBackground = true }.Start();
            return new Child
            {
                Id = pid,
                Stdin = input is null ? null : Own(input[1], FileAccess.Write),
                Stdout = output is null ? null : Own(output[0], FileAccess.Read),
                Stderr = errors is null ? null : Own(errors[0], FileAccess.Read),
                Exited = exited.Task,
                Kill = () => { if (!exited.Task.IsCompleted) Native.kill(pid, SigKill); },
            };
        }
        finally
        {
            posix_spawn_file_actions_destroy(actions);
            posix_spawnattr_destroy(attr);
            foreach (var p in argv) Marshal.FreeCoTaskMem(p);
            foreach (var p in envp) Marshal.FreeCoTaskMem(p);
            Marshal.FreeHGlobal(actions);
            Marshal.FreeHGlobal(attr);
            Marshal.FreeHGlobal(defaults);
            Marshal.FreeHGlobal(none);
        }
    }

    public static void Write(int fd, byte[] data) => write(fd, data, data.Length);

    // ---- Windows -------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        public int Inherit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Cb;
        public IntPtr Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved3, StdInput, StdOutput, StdError, AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SecurityAttributes attributes, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetHandleInformation(IntPtr handle, int mask, int flags);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, nint attribute, IntPtr[] value, nint size, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inherit, uint flags, IntPtr environment, string? cwd, ref StartupInfoEx startup, out ProcessInformation information);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern int ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, int code);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out int code);

    /// <summary>list2cmdline: one argument as the C runtime reads it back.</summary>
    public static void Quote(StringBuilder line, string argument)
    {
        if (line.Length > 0) line.Append(' ');
        var quoted = argument.Length == 0 || argument.Contains(' ') || argument.Contains('\t');
        if (quoted) line.Append('"');
        var slashes = 0;
        foreach (var c in argument)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') line.Append('\\', slashes * 2 + 1);
            else line.Append('\\', slashes);
            slashes = 0;
            line.Append(c);
        }
        line.Append('\\', quoted ? slashes * 2 : slashes);
        if (quoted) line.Append('"');
    }

    /// <summary>
    /// A child with no window, at low priority, with three pipes of its own, held until <paramref name="bind"/>
    /// has put it in its job.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static Child Suspended(IReadOnlyList<string> command, IReadOnlyDictionary<string, string> env, string cwd,
        Func<IntPtr, IDisposable?> bind)
    {
        var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
        var theirs = new IntPtr[3];
        var ours = new IntPtr[3];
        var list = IntPtr.Zero;
        var block = IntPtr.Zero;
        var done = false;
        try
        {
            for (var n = 0; n < 3; n++)
            {
                if (!CreatePipe(out var read, out var write, ref security, 0)) throw new IOException("CreatePipe failed");
                (theirs[n], ours[n]) = n == 0 ? (read, write) : (write, read);
                SetHandleInformation(ours[n], 1, 0);
            }
            nint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            list = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size) ||
                !UpdateProcThreadAttribute(list, 0, 0x00020002, theirs, IntPtr.Size * 3, IntPtr.Zero, IntPtr.Zero))
                throw new IOException("the process attributes could not be set");
            var startup = new StartupInfoEx
            {
                Cb = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100, // STARTF_USESTDHANDLES
                StdInput = theirs[0], StdOutput = theirs[1], StdError = theirs[2], AttributeList = list,
            };
            var line = new StringBuilder();
            foreach (var argument in command) Quote(line, argument);
            var variables = new StringBuilder();
            foreach (var (k, v) in env.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)) variables.Append(k).Append('=').Append(v).Append('\0');
            variables.Append('\0');
            var chars = variables.ToString().ToCharArray();
            block = Marshal.AllocHGlobal(chars.Length * 2);
            Marshal.Copy(chars, 0, block, chars.Length);
            // CREATE_SUSPENDED, BELOW_NORMAL_PRIORITY_CLASS, CREATE_UNICODE_ENVIRONMENT, EXTENDED_STARTUPINFO_PRESENT, CREATE_NO_WINDOW
            const uint flags = 0x4 | 0x4000 | 0x400 | 0x00080000 | 0x08000000;
            if (!CreateProcessW(null, line, IntPtr.Zero, IntPtr.Zero, true, flags, block, cwd, ref startup, out var made))
                throw new FileNotFoundException($"cannot start {command[0]} (error {Marshal.GetLastPInvokeError()})", command[0]);
            var job = bind(made.Process);
            ResumeThread(made.Thread);
            CloseHandle(made.Thread);
            var gate = new object();
            var closed = false;
            var exited = Task.Factory.StartNew(() =>
            {
                WaitForSingleObject(made.Process, 0xffffffff);
                GetExitCodeProcess(made.Process, out var code);
                return code;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            done = true;
            return new Child
            {
                Id = made.ProcessId,
                Stdin = new FileStream(new SafeFileHandle(ours[0], true), FileAccess.Write, 1),
                Stdout = new FileStream(new SafeFileHandle(ours[1], true), FileAccess.Read, 1),
                Stderr = new FileStream(new SafeFileHandle(ours[2], true), FileAccess.Read, 1),
                Exited = exited,
                Kill = () =>
                {
                    lock (gate)
                        if (!closed) TerminateProcess(made.Process, 1);
                },
                // closing the job takes with it whatever the child started
                Release = () =>
                {
                    job?.Dispose();
                    exited.ContinueWith(_ =>
                    {
                        lock (gate)
                        {
                            if (!closed) CloseHandle(made.Process);
                            closed = true;
                        }
                    }, TaskScheduler.Default);
                },
            };
        }
        finally
        {
            foreach (var handle in theirs)
                if (handle != IntPtr.Zero) CloseHandle(handle);
            if (!done)
                foreach (var handle in ours)
                    if (handle != IntPtr.Zero) CloseHandle(handle);
            if (list != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
            }
            if (block != IntPtr.Zero) Marshal.FreeHGlobal(block);
        }
    }
}
