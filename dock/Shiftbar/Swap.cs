namespace Shiftbar;

/// Puts new program files where old ones are while some are in use: the installer and the updater share it.
internal static class Swap
{
    /// All of them or none. A running program cannot be written over, but it can be renamed: the old file moves aside and is
    /// deleted now, or by `Tidy` at a later start. No process is stopped.
    public static void Files(IReadOnlyList<(string From, string To)> files)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var moved = new List<(string To, string? Old)>();
        try
        {
            foreach (var (from, to) in files) // every copy first: a full disk changes nothing
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to + ".new-" + id, overwrite: true);
            }
            foreach (var (_, to) in files)
            {
                string? old = null;
                if (File.Exists(to)) File.Move(to, old = to + ".old-" + id);
                moved.Add((to, old));
                File.Move(to + ".new-" + id, to);
            }
        }
        catch
        {
            foreach (var (to, old) in Enumerable.Reverse(moved))
            {
                Delete(to);
                try { if (old != null) File.Move(old, to); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
        finally { foreach (var (_, to) in files) Delete(to + ".new-" + id); }
        foreach (var (_, old) in moved) if (old != null) Delete(old);
    }

    /// Takes away what was in use when it was replaced.
    public static void Tidy(string folder)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            foreach (var old in Directory.EnumerateFiles(folder, "*.old-????????", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList())
                Delete(old);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void Delete(string file)
    {
        try { File.Delete(file); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
