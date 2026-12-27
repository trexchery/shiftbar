// paths.py: filesystem locations, resolved at call time. Also the path operations of pathlib and os.path
// that .NET lacks. Path syntax follows the real operating system; which locations are used follows Sys.
using System.Runtime.InteropServices;
using System.Text;

namespace Cswap;

internal static class Paths
{
    public const string BackupDirname = ".claude-swap-backup";

    public static string GetDefaultClaudeConfigHome() => Join(Sys.Home, ".claude");

    public static string GetClaudeConfigHome() =>
        Sys.Env("CLAUDE_CONFIG_DIR") is { Length: > 0 } over ? Checked(Normalize(over)) : GetDefaultClaudeConfigHome();

    /// <summary>Claude Code's choice between &lt;dir&gt;/.config.json and &lt;base&gt;/.claude.json.</summary>
    public static string PickGlobalConfig(string legacy, string modern)
    {
        try
        {
            var info = new FileInfo(legacy);
            if (info.LinkTarget is not null && info.ResolveLinkTarget(true) is FileInfo target) info = target;
            if (info.Exists)
            {
                if (info.Length > 0) return legacy;
                var writable = !info.IsReadOnly;
                if (writable && !Exists(modern)) return legacy;
            }
        }
        catch (Exception e) when (Errors.IsOs(e)) { }
        return modern;
    }

    public static string GetDefaultGlobalConfigPath()
    {
        var home = Sys.Home;
        return PickGlobalConfig(Join(home, ".claude", ".config.json"), Join(home, ".claude.json"));
    }

    public static string GetGlobalConfigPath()
    {
        var over = Sys.Env("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(over)) return GetDefaultGlobalConfigPath();
        return PickGlobalConfig(Checked(Join(over, ".config.json")), Checked(Join(over, ".claude.json")));
    }

    public static string GetCredentialsPath() => Join(GetClaudeConfigHome(), ".credentials.json");

    public static string GetBackupRoot() => Join(Sys.Home, BackupDirname);

    private static string Checked(string path)
    {
        Sys.CheckPath(path);
        return path;
    }

    // ---- pathlib ---------------------------------------------------------------------------

    /// <summary>
    /// str(Path(text)): this system's separator, no doubled or trailing separators, no "." parts.
    /// ".." stays. An empty path is ".".
    /// </summary>
    public static string Normalize(string path)
    {
        var windows = OperatingSystem.IsWindows();
        var sep = windows ? '\\' : '/';
        if (windows) path = path.Replace('/', '\\');
        var root = "";
        if (windows && path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var server = path.IndexOf('\\', 2);
            var share = server < 0 ? -1 : path.IndexOf('\\', server + 1);
            root = share < 0 ? path.TrimEnd('\\') + (server < 0 ? "" : "\\") : path[..(share + 1)];
            path = share < 0 ? "" : path[(share + 1)..];
        }
        else if (windows && path.Length >= 2 && path[1] == ':')
        {
            var rooted = path.Length > 2 && path[2] == '\\';
            root = path[..2] + (rooted ? "\\" : "");
            path = path[root.Length..];
        }
        else if (path.Length > 0 && path[0] == sep)
        {
            root = !windows && path.StartsWith("//", StringComparison.Ordinal) && !path.StartsWith("///", StringComparison.Ordinal)
                ? "//" : sep.ToString();
            path = path[root.Length..];
        }
        var joined = root + string.Join(sep, path.Split(sep, StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."));
        return joined.Length == 0 ? "." : joined;
    }

    /// <summary>str(Path(first) / more[0] / ...): an absolute part starts over.</summary>
    public static string Join(string first, params string[] more)
    {
        var path = first;
        foreach (var part in more)
            path = path.Length == 0 ? part : Path.IsPathRooted(part) ? Path.Combine(path, part) : path.TrimEnd('/', '\\') + "/" + part;
        return Normalize(path);
    }

    /// <summary>Path(p).name</summary>
    public static string Name(string path) => Path.GetFileName(Normalize(path));
    /// <summary>str(Path(p).parent)</summary>
    public static string Parent(string path)
    {
        var p = Normalize(path);
        var parent = Path.GetDirectoryName(p);
        return parent is null ? p : parent.Length == 0 ? "." : parent;
    }

    /// <summary>os.path.exists</summary>
    public static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>expanduser: a leading "~" (of this user) becomes the home folder.</summary>
    public static string ExpandUser(string path)
    {
        if (!path.StartsWith('~')) return path;
        var end = path.IndexOfAny(OperatingSystem.IsWindows() ? ['/', '\\'] : ['/']);
        var head = end < 0 ? path : path[..end];
        var home = Sys.Home;
        if (head.Length > 1)
        {
            // ~other: a sibling of our own home folder, as Python guesses on Windows.
            if (Name(home) != Sys.Env("USERNAME")) return path;
            home = Join(Parent(home), head[1..]);
        }
        return end < 0 ? home : home + path[end..];
    }

    /// <summary>The path seen from the World's current directory (os.path.abspath without folding "..").</summary>
    public static string FromCwd(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var p = path.Replace('/', '\\');
            if (p.Length >= 3 && p[1] == ':' && p[2] == '\\') return Normalize(p);
            if (p.StartsWith(@"\\", StringComparison.Ordinal)) return Normalize(p);
            var cwd = Sys.Cwd;
            if (p.StartsWith('\\')) return Normalize(cwd[..2] + p);
            if (p.Length >= 2 && p[1] == ':')
                return cwd.StartsWith(p[..2], StringComparison.OrdinalIgnoreCase) ? Join(cwd, p[2..]) : Normalize(p[..2] + "\\" + p[2..]);
            return Join(cwd, p);
        }
        return path.StartsWith('/') ? Normalize(path) : Join(Sys.Cwd, path);
    }

    /// <summary>os.path.normcase</summary>
    public static string NormCase(string path) =>
        OperatingSystem.IsWindows() ? path.Replace('/', '\\').ToLowerInvariant() : path;

    /// <summary>Path.resolve() / os.path.realpath: absolute, links followed, the file system's own spelling.</summary>
    public static string RealPath(string path)
    {
        var full = FromCwd(path);
        if (OperatingSystem.IsWindows()) full = Path.GetFullPath(full);
        var tail = new List<string>();
        var at = full;
        while (true)
        {
            var real = Exact(at);
            if (real is not null)
            {
                for (var i = tail.Count - 1; i >= 0; i--) real = tail[i] == ".." ? Parent(real) : Join(real, tail[i]);
                return real;
            }
            var parent = Path.GetDirectoryName(at);
            if (string.IsNullOrEmpty(parent)) return full;
            tail.Add(Path.GetFileName(at));
            at = parent;
        }
    }

    /// <summary>The real name of something that exists; null when it does not.</summary>
    private static string? Exact(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var buffer = new byte[4096];
            return realpath(Encoding.UTF8.GetBytes(path + "\0"), buffer) == IntPtr.Zero
                ? null : Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0));
        }
        const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000;
        using var handle = CreateFileW(path, 0, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var name = new char[32768];
        var length = GetFinalPathNameByHandleW(handle, name, name.Length, 0);
        if (length <= 0 || length >= name.Length) return path;
        var result = new string(name, 0, length);
        if (result.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + result[8..];
        return result.StartsWith(@"\\?\", StringComparison.Ordinal) ? result[4..] : result;
    }

    [DllImport("libc")] private static extern IntPtr realpath(byte[] path, byte[] resolved);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        [Out] char[] path, int length, int flags);
}
