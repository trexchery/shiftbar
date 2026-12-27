namespace Shiftbar;

/// Puts new program files where old ones are while some are in use.
internal static class Swap
{
    /// The ends of the names of what was replaced, and of what is not in its place yet: after the file's own name and a dot.
    internal const string Old = ".shiftbar-old", New = ".shiftbar-new";

    /// All of them or none, in this order: the program itself last, so that a swap cut short by a power cut still has the old
    /// version's number and is offered again. A running program cannot be written over, but it can be renamed: the old file moves
    /// aside and is deleted now, or by `Tidy` at a later start. No process is stopped.
    public static void Files(IReadOnlyList<(string From, string To)> files)
    {
        var id = "." + Guid.NewGuid().ToString("N")[..8];
        var moved = new List<(string To, string? Old)>();
        try
        {
            foreach (var (from, to) in files) // every copy first: a full disk changes nothing
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                Copy(from, to + id + New);
            }
            foreach (var (_, to) in files)
            {
                string? old = null;
                if (File.Exists(to)) Move(to, old = to + id + Old);
                moved.Add((to, old));
                Move(to + id + New, to);
            }
        }
        catch
        {
            foreach (var (to, old) in Enumerable.Reverse(moved))
            {
                Delete(to);
                try { if (old != null) Move(old, to); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        finally { foreach (var (_, to) in files) Delete(to + id + New); }
        foreach (var (_, old) in moved) if (old != null) Delete(old);
    }

    /// The bytes alone: not a read-only mark from a disc or a share, nor the mark of a download, over which Windows would ask again
    /// at every sign-in. On the disk before it takes the place of what works.
    static void Copy(string from, string to)
    {
        using var read = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var write = new FileStream(to, FileMode.CreateNew, FileAccess.Write);
        read.CopyTo(write, 1 << 20);
        write.Flush(flushToDisk: true);
    }

    /// A virus scanner holds a new file for a moment.
    static void Move(string from, string to)
    {
        for (var n = 0; ; n++)
            try { File.Move(from, to); return; }
            catch (Exception e) when (n < 10 && e is IOException or UnauthorizedAccessException && File.Exists(from) && !File.Exists(to)) { Thread.Sleep(100); }
    }

    /// Takes away what replacing these files left behind. Nothing else is looked at.
    public static void Tidy(IEnumerable<string> files)
    {
        foreach (var file in files) foreach (var left in Left(file)) Delete(left);
    }

    internal static List<string> Left(string file)
    {
        try
        {
            var folder = Path.GetDirectoryName(file)!;
            if (!Directory.Exists(folder)) return [];
            return [.. new[] { Old, New }.SelectMany(end => Directory.GetFiles(folder, Path.GetFileName(file) + ".????????" + end, new EnumerationOptions { MatchType = MatchType.Simple }))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static void Delete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
