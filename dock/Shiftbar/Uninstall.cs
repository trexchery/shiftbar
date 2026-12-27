using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Shiftbar;

/// What Shiftbar set up elsewhere on the computer, each switched off by the same code its setting uses.
internal interface IPutThere
{
    /// Takes the note out of the CLIs' instruction files; the files that could not be.
    Task<IReadOnlyList<string>> TurnsOff();
    /// Whether it was on: Codex windows opened meanwhile still ask Shiftbar for their login.
    Task<bool> CodexOff();
    /// Disconnects each computer; what to tell of those that did not answer.
    Task<IReadOnlyList<string>> RemoveComputers();
    /// Shiftbar's own copies of the logins. False: they are still there.
    Task<bool> DeleteAccounts();
    void StartOff();
    /// The variable an older version had people set for the tab names.
    void TabNames();
}

[SupportedOSPlatform("windows")]
internal static class Uninstall
{
    /// All that Shiftbar keeps in its data folder. The folder itself goes when nothing else is in it.
    internal static readonly string[] Data =
    [
        "settings.json", "prime.json", "prime", "carried-on.json", "hand-over", "terminal-launches", "kept-windows.json", "last-seen.json", "run-times.json",
        "enroll", "titles.json", "resumed.json", "browser_pending.json", "run-here.txt", "update.json", "update", "shiftbar.log",
        .. Program.OldNames.Select(o => o.Name + ".log"),
    ];

    /// Undoes it all and gives back what a person should know. No CLI and no window of theirs is stopped. The program's own
    /// file goes last, with `Leave`.
    public static async Task<List<string>> Run(Places at, IPutThere things, bool deleteAccounts, string? own, string userProfile)
    {
        var notes = new List<string>();
        if (!at.Sound(userProfile)) return ["Windows does not say where Shiftbar's folders are, so nothing was removed."];
        async Task Try(string what, Func<Task> step)
        {
            try { await step(); }
            catch (Exception e) when (e is EngineException or IOException or UnauthorizedAccessException or System.Security.SecurityException
                or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or InvalidOperationException or KeyNotFoundException)
            { notes.Add($"{what}: {Engine.Redact(e.Message)}"); } // said, not logged: the log goes too
        }
        await Try("Run heavy tests in turn could not be switched off", async () =>
        {
            foreach (var left in await things.TurnsOff()) notes.Add("Take Shiftbar's part out of this file yourself: " + left);
        });
        await Try("Open Codex windows could not be given back", async () =>
        {
            if (await things.CodexOff()) notes.Add("Restart the Codex windows that are open now: they asked Shiftbar for their login.");
        });
        await Try("Other computers could not be disconnected", async () => notes.AddRange(await things.RemoveComputers()));
        if (deleteAccounts) // last of the engine's work: the others write beside the accounts
        {
            var gone = false;
            await Try("The saved accounts could not be deleted", async () => gone = await things.DeleteAccounts());
            if (!gone) notes.Add("The saved accounts are still in the .claude-swap-backup folder of your user folder. Close the windows opened as one account, then delete it.");
        }
        await Try("Start with Windows could not be switched off", () => { things.StartOff(); return Task.CompletedTask; });
        await Try("BUN_OPTIONS could not be changed", () => { things.TabNames(); return Task.CompletedTask; });
        await Try("The Start menu entry stayed", () => { File.Delete(at.Shortcut); return Task.CompletedTask; });
        await Try("The entry among the installed apps stayed", () => { Registry.CurrentUser.DeleteSubKeyTree(at.UninstallKey, throwOnMissingSubKey: false); return Task.CompletedTask; });
        foreach (var name in Data) await Try("Settings or logs stayed", () => { Forget(Path.Combine(at.Data, name)); return Task.CompletedTask; });
        Empty(at.Data);
        await Try("Some program files stayed", () =>
        {
            if (RemoveProgram(at, own, notes)) notes.Add("A window opened as one account still uses part of Shiftbar. That part goes when you next sign in.");
            return Task.CompletedTask;
        });
        return notes;
    }

    /// One of ours, a file or a folder with all in it (what a link in it points to stays), and what a write of it cut short left.
    static void Forget(string path)
    {
        var folder = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(folder)) return;
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else File.Delete(path);
        foreach (var part in Directory.GetFiles(folder, Path.GetFileName(path) + ".*tmp")) File.Delete(part);
    }

    /// Deletes the files that were installed, by name, but not `own`, the running program. True: something was in use and waits
    /// for the next sign-in. A file that is not one of them stays, and so does its folder.
    static bool RemoveProgram(Places at, string? own, List<string> notes)
    {
        if (!Directory.Exists(at.Home)) return false;
        var inUse = false;
        var files = AppFiles.Reach(at.Home); // read before the list itself goes
        var folders = files.Select(f => Path.GetDirectoryName(f)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var file in Updates.Left(at.Home).Concat(files).Where(f => File.Exists(f) && !string.Equals(f, own, StringComparison.OrdinalIgnoreCase)))
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                try { Later(at, file); inUse = true; }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException or System.Security.SecurityException) { notes.Add($"Delete this file yourself: {file}"); }
            }
        if (Path.Combine(at.Home, "engine") is var engine && !AppFiles.IsLink(engine)) Engine.RemoveOldRuntime(engine);
        try { Forget(Path.Combine(at.Home, Updates.StageName)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { notes.Add($"Delete this folder yourself: {Path.Combine(at.Home, Updates.StageName)}"); }
        foreach (var folder in folders.OrderByDescending(f => f.Length))
            for (var up = folder; up.Length > at.Home.Length; up = Path.GetDirectoryName(up)!) Empty(up);
        Empty(at.Home);
        return inUse;
    }

    /// A file in use can still be moved: out of the program's folder, so that a new install is never touched by the deletion
    /// Windows is asked to make at the next sign-in (which needs no administrator).
    static void Later(Places at, string file)
    {
        Directory.CreateDirectory(at.Removed);
        File.Move(file, Path.Combine(at.Removed, Guid.NewGuid().ToString("N")[..8] + "-" + Path.GetFileName(file)));
        using var once = Registry.CurrentUser.CreateSubKey(at.RunOnceKey);
        // Again after one second and after five: a virus scanner that has the program open just then keeps the folder until it lets go, and this is asked once.
        once.SetValue("ShiftbarRemove", $"cmd.exe /c for %i in (1 2 6) do @if exist \"{at.Removed}\" (ping -n %i 127.0.0.1 >nul & rmdir /s /q \"{at.Removed}\")"); // Windows takes 260 characters
    }

    /// The very last thing: the running program itself. Nothing new may be loaded after this.
    public static void Leave(Places at, string? own)
    {
        try
        {
            if (own != null && File.Exists(own) && own.StartsWith(at.Home + "\\", StringComparison.OrdinalIgnoreCase)) Later(at, own);
            Empty(at.Home);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    /// Only a folder with nothing left in it goes. A link in the place of one stays.
    static void Empty(string folder)
    {
        try { if (Directory.Exists(folder) && (File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0 && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// The value without a preload of our tab tag file, or null when nothing of it is left.
    internal static string? WithoutTabTag(string value)
    {
        var rest = Regex.Replace(value, @"(^|\s)--preload(=|\s+)(""[^""]*tabtag\.js""|'[^']*tabtag\.js'|\S*tabtag\.js)(?=\s|$)", "", RegexOptions.IgnoreCase).Trim();
        return rest.Length > 0 ? rest : null;
    }
}

/// The real ones, through the installed engine.
[SupportedOSPlatform("windows")]
internal sealed class PutThere(Engine? found) : IPutThere
{
    /// Without its engine (a virus scanner took it, say) Shiftbar can still be removed: what only the engine can undo is told.
    Engine engine => found ?? throw new EngineException("part of Shiftbar is missing. Install it once more and remove it again.");

    public async Task<IReadOnlyList<string>> TurnsOff() => (await engine.TakeTurnsAsync(false)).Left;
    public async Task<bool> CodexOff()
    {
        var (on, _) = await engine.CodexLiveSwapAsync("status");
        await engine.CodexLiveSwapAsync("off");
        return on;
    }

    public async Task<IReadOnlyList<string>> RemoveComputers()
    {
        var said = new List<string>();
        foreach (var c in (await engine.ComputersAsync()).Mine)
            if (await engine.RemoveComputerAsync(c.Host) is { } left) said.Add(left);
        return said;
    }

    public async Task<bool> DeleteAccounts()
    {
        await engine.CommandWithInputAsync("y\n", "purge");
        return !Directory.Exists(StoreSecurity.BackupRoot);
    }

    public void StartOff() => Startup.Set(false);

    public void TabNames()
    {
        if (Environment.GetEnvironmentVariable("BUN_OPTIONS", EnvironmentVariableTarget.User) is { } value && value.Contains("tabtag.js", StringComparison.OrdinalIgnoreCase))
            Environment.SetEnvironmentVariable("BUN_OPTIONS", Uninstall.WithoutTabTag(value), EnvironmentVariableTarget.User);
    }
}
