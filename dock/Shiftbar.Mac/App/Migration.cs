namespace Shiftbar.Mac;

/// The one-time carry-over from Patch Goblins, the name before this one: its data folder and its login item. The engine's data
/// (~/.claude-swap-backup, the Keychain service) never moved and is not touched.
internal static class Migration
{
    static readonly string[] OldLabels = ["com.patchgoblins.app", "com.patch-goblins.menubar"];
    /// Its retired agents and their git worktrees: git knows them by that path.
    const string LeftBehind = "agents";

    public const string StillRunning = "The old Patch Goblins app is still running. Quit it (menu bar, Quit), then open Shiftbar again: it carries over your settings.";

    static bool HasData(string old)
    {
        try { return Directory.Exists(old) && Directory.EnumerateFileSystemEntries(old).Any(e => Path.GetFileName(e) != LeftBehind); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    /// The process that holds the folder's lock, as the old backend did.
    public static bool Held(string file)
    {
        if (!File.Exists(file)) return false;
        try
        {
            using var f = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// Throws while the old app runs: two menu bars must never manage the same accounts.
    /// `running`: whether it does, asked only when there is something to carry over.
    public static void FromPatchGoblins(string home, Func<string, bool> running, LaunchAgent agent)
    {
        var support = Path.Combine(home, "Library", "Application Support");
        var (old, now) = (Path.Combine(support, "patch-goblins"), Path.Combine(support, "shiftbar"));
        var items = OldLabels.Select(l => LaunchAgent.PlistPath(home, l)).Where(File.Exists).ToList();
        if (!HasData(old) && items.Count == 0) return;
        if (running(old)) throw new EngineException(StillRunning);
        // Its throwaway Terminal launch scripts lay beside the data folder, not in it.
        var scripts = Path.Combine(support, "Patch Goblins");
        try
        {
            if (Directory.Exists(Path.Combine(scripts, "terminal"))) Directory.Delete(Path.Combine(scripts, "terminal"), true);
            if (Directory.Exists(scripts)) Directory.Delete(scripts);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (Directory.Exists(old))
        {
            // Entry by entry, as on Windows: what stands in a Shiftbar folder that already exists stays; the rest moves in.
            Directory.CreateDirectory(now);
            foreach (var entry in Directory.GetFileSystemEntries(old))
            {
                var to = Path.Combine(now, Path.GetFileName(entry));
                if (Path.GetFileName(entry) == LeftBehind || File.Exists(to) || Directory.Exists(to)) continue;
                try
                {
                    if (Directory.Exists(entry)) Directory.Move(entry, to);
                    else File.Move(entry, to);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // one locked entry stays behind
            }
            if (!Directory.EnumerateFileSystemEntries(old).Any()) Directory.Delete(old);
        }
        if (items.Count == 0) return;
        foreach (var item in items) File.Delete(item);
        if (!agent.On) agent.Write(); // start at login was on: it stays on under the new label
    }
}
