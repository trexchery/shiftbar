// fsutil.py: file helpers that survive Windows antivirus/indexer contention and write atomically.
using System.Text;

namespace Cswap;

internal static class FsUtil
{
    // access denied, sharing violation, lock violation: another process briefly holds the file
    private static readonly int[] TransientWinErrors = [5, 32, 33];
    private const double MaxDelay = 0.25;
    private static readonly UTF8Encoding Strict = new(false, true);

    public static T WithRetry<T>(Func<T> op, int attempts = 10, double initialDelay = 0.002)
    {
        if (attempts < 1) throw new ValueError("attempts must be >= 1");
        var delay = initialDelay;
        for (var attempt = 0; ; attempt++)
        {
            try { return op(); }
            catch (Exception error) when (Errors.IsOs(error))
            {
                var transient = Sys.IsWindows && TransientWinErrors.Contains(error.HResult & 0xffff)
                    && (error.HResult >>> 16) == 0x8007;
                if (!transient || attempt == attempts - 1) throw;
                Sys.Sleep(delay);
                delay = Math.Min(delay * 2, MaxDelay);
            }
        }
    }

    /// <summary>What Python's text mode reads: strict UTF-8 (a BOM stays), \r\n and \r as \n.</summary>
    public static string DecodeText(byte[] bytes)
    {
        string text;
        try { text = Strict.GetString(bytes); }
        catch (DecoderFallbackException) { throw new DecodeError("'utf-8' codec can't decode the file"); }
        return text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;
    }

    public static byte[] ReadBytes(string path)
    {
        Sys.CheckPath(path);
        if (Directory.Exists(path)) throw new UnauthorizedAccessException($"Is a directory: '{path}'");
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var all = new MemoryStream();
        file.CopyTo(all);
        return all.ToArray();
    }

    /// <summary>Path(p).read_text(encoding="utf-8")</summary>
    public static string ReadText(string path) => DecodeText(ReadBytes(path));

    public static string ReadTextWithRetry(string path, int attempts = 10, double initialDelay = 0.002) =>
        WithRetry(() => ReadText(path), attempts, initialDelay);

    /// <summary>os.replace</summary>
    public static void Replace(string source, string destination)
    {
        Sys.CheckPath(destination);
        if (Directory.Exists(source)) Directory.Move(source, destination);
        else File.Move(source, destination, overwrite: true);
    }

    public static void ReplaceWithRetry(string source, string destination, int attempts = 10, double initialDelay = 0.002) =>
        WithRetry(() => { Replace(source, destination); return 0; }, attempts, initialDelay);

    /// <summary>mkdir(parents=True, exist_ok=True)</summary>
    public static void MakeDirs(string path)
    {
        if (path.Length == 0) return;
        Sys.CheckPath(path);
        Directory.CreateDirectory(path);
    }

    /// <summary>os.chmod on macOS; does nothing on Windows.</summary>
    public static void Chmod(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows() && !Sys.IsWindows) File.SetUnixFileMode(path, mode);
    }

    public const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    public const UnixFileMode PrivateDir = Private | UnixFileMode.UserExecute;

    /// <summary>tempfile.mkstemp: a new, empty 0600 file in the folder; returns its path.</summary>
    public static string MakeTemp(string directory, string prefix = "", string suffix = "")
    {
        const string letters = "abcdefghijklmnopqrstuvwxyz0123456789_";
        Sys.CheckPath(directory);
        while (true)
        {
            var name = prefix + string.Create(8, 0, static (chars, _) =>
            {
                for (var i = 0; i < chars.Length; i++) chars[i] = letters[System.Security.Cryptography.RandomNumberGenerator.GetInt32(letters.Length)];
            }) + suffix;
            var path = Paths.Join(directory, name);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
            try
            {
                using var file = new FileStream(path, options);
                return path;
            }
            catch (IOException) when (File.Exists(path)) { }
        }
    }

    /// <summary>
    /// Write text (UTF-8, newlines as given) through a temporary file in the same folder, then rename over
    /// the target. A symlinked target is written through. On macOS the file ends up 0600 and, with
    /// privateDir, the parent folder 0700.
    /// </summary>
    public static void AtomicWriteText(string path, string text, string prefix = "", bool privateDir = false, bool durable = false) =>
        AtomicWriteBytes(path, new UTF8Encoding(false, true).GetBytes(text), prefix, privateDir, durable);

    /// <summary>The bytes are on the disk itself when this returns, not only in the system's memory.</summary>
    public static void WriteDurably(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    /// <summary>durable: a power cut leaves the old file or the new one, never an empty one (for logins).</summary>
    public static void AtomicWriteBytes(string path, byte[] bytes, string prefix = "", bool privateDir = false, bool durable = false)
    {
        path = Paths.Normalize(path);
        var parent = Paths.Parent(path);
        MakeDirs(parent);
        if (privateDir) Chmod(parent, PrivateDir);
        var target = new FileInfo(path).LinkTarget is not null ? Paths.RealPath(path) : path;
        MakeDirs(Paths.Parent(target));
        var temp = MakeTemp(Paths.Parent(target), prefix, ".tmp");
        try
        {
            if (durable) WriteDurably(temp, bytes);
            else File.WriteAllBytes(temp, bytes);
            ReplaceWithRetry(temp, target);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (Errors.IsOs(e)) { }
            throw;
        }
        Chmod(target, Private);
    }

    /// <summary>Path.unlink(missing_ok=True): a read-only file refuses, as in Python.</summary>
    public static void Unlink(string path)
    {
        Sys.CheckPath(path);
        if (Directory.Exists(path)) throw new UnauthorizedAccessException($"Is a directory: '{path}'");
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) { }
    }
}
