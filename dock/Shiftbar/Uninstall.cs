using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Shiftbar;

/// What Shiftbar set up elsewhere on the computer, each switched off by the same code its setting uses.
internal interface IPutThere
{
    /// Takes the note out of the CLIs' instruction files; the files that could not be.
    Task<IReadOnlyList<string>> TurnsOff();
    Task CodexOff();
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
    /// Undoes it all and gives back what a person should know. No CLI and no window of theirs is stopped. The program's own
    /// file goes last, with `Leave`.
    public static async Task<List<string>> Run(Places at, IPutThere things, bool deleteAccounts, string? own)
    {
        var notes = new List<string>();
        async Task Try(string what, Func<Task> step)
        {
            try { await step(); }
            catch (Exception e) when (e is EngineException or IOException or UnauthorizedAccessException or System.Security.SecurityException
                or System.Text.Json.JsonException or System.ComponentModel.Win32Exception or InvalidOperationException or KeyNotFoundException)
            {
                Program.Log(e);
                notes.Add($"{what}: {Engine.Redact(e.Message)}");
            }
        }
        await Try("Run heavy tests in turn could not be switched off", async () =>
        {
            foreach (var left in await things.TurnsOff()) notes.Add("Take Shiftbar's part out of this file yourself: " + left);
        });
        await Try("Open Codex windows could not be given back", things.CodexOff);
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
        await Try("Settings and logs stayed", () => { if (Directory.Exists(at.Data)) Directory.Delete(at.Data, recursive: true); return Task.CompletedTask; });
        await Try("Some program files stayed", () =>
        {
            if (RemoveProgram(at, own)) notes.Add("A window opened as one account still uses part of Shiftbar. That part goes when you next sign in.");
            return Task.CompletedTask;
        });
        return notes;
    }

    /// Deletes what was installed, but not `own`, the running program. True: something was in use and waits for the next sign-in.
    static bool RemoveProgram(Places at, string? own)
    {
        Swap.Tidy(at.Home);
        if (!Directory.Exists(at.Home)) return false;
        var inUse = false;
        var files = Install.Files(at.Home, at.Home).Select(f => f.From)
            .Concat(Directory.EnumerateFiles(at.Home, "*.old-????????", SearchOption.AllDirectories)).ToList();
        foreach (var file in files.Where(f => !string.Equals(f, own, StringComparison.OrdinalIgnoreCase)))
        {
            try { File.Delete(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Later(at, file);
                inUse = true;
            }
        }
        Prune(at.Home);
        return inUse;
    }

    /// A file in use can still be moved: out of the program's folder, so that a new install is never touched by the deletion
    /// Windows is asked to make at the next sign-in (which needs no administrator).
    static void Later(Places at, string file)
    {
        Directory.CreateDirectory(at.Removed);
        File.Move(file, Path.Combine(at.Removed, Guid.NewGuid().ToString("N")[..8] + "-" + Path.GetFileName(file)));
        using var once = Registry.CurrentUser.CreateSubKey(at.RunOnceKey);
        once.SetValue("ShiftbarRemove", $"cmd.exe /c rmdir /s /q \"{at.Removed}\"");
    }

    /// The very last thing: the running program itself. Nothing new may be loaded after this.
    public static void Leave(Places at, string? own)
    {
        try
        {
            if (own != null && File.Exists(own) && own.StartsWith(at.Home + "\\", StringComparison.OrdinalIgnoreCase)) Later(at, own);
            Prune(at.Home);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    /// Empty folders only: what the person put there stays, and so does its folder.
    static void Prune(string folder)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(folder).ToList())
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) == 0) Prune(sub);
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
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
internal sealed class PutThere(Engine engine) : IPutThere
{
    public async Task<IReadOnlyList<string>> TurnsOff() => (await engine.TakeTurnsAsync(false)).Left;
    public async Task CodexOff() => await engine.CodexLiveSwapAsync("off");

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
