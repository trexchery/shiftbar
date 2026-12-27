using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Shiftbar;

public static class StoreSecurity
{
    // Same resolution as the engine's Path.home() (USERPROFILE first).
    public static string UserProfile =>
        Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME") is { Length: > 0 } p ? p : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// The engine's store on Windows (paths.get_backup_root).
    public static string BackupRoot => OperatingSystem.IsLinux()
        ? Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } xdg && Path.IsPathRooted(xdg)
            ? xdg : Path.Combine(UserProfile, ".local", "share"), "claude-swap")
        : Path.Combine(UserProfile, ".claude-swap-backup");

    /// Replace the directory's DACL with "current user + SYSTEM only", no
    /// inherited entries, propagated to everything below it. Backups and
    /// session profiles inside then never inherit broader profile ACLs.
    public static void Harden(string dir)
    {
        Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
        {
            if (new DirectoryInfo(dir).LinkTarget != null) throw new IOException("Private data directory must not be a symbolic link");
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            foreach (var item in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                File.SetUnixFileMode(item.FullName, item is DirectoryInfo
                    ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    : UnixFileMode.UserRead | UnixFileMode.UserWrite | (File.GetUnixFileMode(item.FullName) & UnixFileMode.UserExecute));
            return;
        }
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).SetAccessControl(sec);
        // Files created by tools that set explicit ACLs keep them; reset children to inherit.
        foreach (var f in Directory.EnumerateFileSystemEntries(dir, "*",
                     new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint })) // never through a link
        {
            if (Directory.Exists(f))
            {
                var ds = new DirectorySecurity();
                ds.SetAccessRuleProtection(false, false);
                new DirectoryInfo(f).SetAccessControl(ds);
            }
            else
            {
                var fs = new FileSecurity();
                fs.SetAccessRuleProtection(false, false);
                new FileInfo(f).SetAccessControl(fs);
            }
        }
    }

    /// True when only the current user and SYSTEM hold access entries.
    public static bool IsHardened(string dir)
    {
        if (!OperatingSystem.IsWindows()) return (File.GetUnixFileMode(dir) & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) == 0;
        var me = WindowsIdentity.GetCurrent().User!;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var acl = new DirectoryInfo(dir).GetAccessControl();
        return acl.AreAccessRulesProtected && acl.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .All(r => r.IdentityReference.Equals(me) || r.IdentityReference.Equals(system));
    }
}

public static class ClaudeCli
{
    /// Claude Code's executable (native installer, winget, or npm shim).
    public static string? Find() =>
        !OperatingSystem.IsWindows() ? Engine.FindOnPath("claude")
            ?? new[] { Path.Combine(StoreSecurity.UserProfile, ".local", "bin", "claude"), "/opt/homebrew/bin/claude", "/usr/local/bin/claude" }.FirstOrDefault(File.Exists)
        : Engine.FindOnPath("claude.exe")
        ?? new[] { Path.Combine(StoreSecurity.UserProfile, ".local", "bin", "claude.exe") }.FirstOrDefault(File.Exists)
        ?? Engine.FindOnPath("claude.cmd")
        ?? new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "claude.cmd") }.FirstOrDefault(File.Exists);

    /// Official `claude auth login` against a throwaway CLAUDE_CONFIG_DIR, then
    /// `cswap enroll` imports it. The default login is never touched.
    public static Task<string> EnrollAsync(Engine engine)
    {
        var claude = Find() ?? throw new EngineException(ProviderCli.Missing(ProviderSwitch.Claude));
        return LoginInTempHomeAsync(engine, claude, ["auth", "login"], "CLAUDE_CONFIG_DIR", ".credentials.json", ["enroll"], null);
    }

    internal static string EnrollRoot => Path.Combine(DockSettings.Dir, "enroll");

    /// Deletes login dirs left behind when the tray exited or crashed mid-login.
    /// Startup only: the single-instance mutex means no enrollment is running.
    internal static void PurgeEnrollLeftovers(string root)
    {
        try { foreach (var d in Directory.GetDirectories(root)) try { Directory.Delete(d, recursive: true); } catch { } }
        catch { } // best-effort; usually the folder doesn't exist
    }

    /// Runs `exe args` in a visible console with `homeVar` pointing at a fresh,
    /// hardened temp dir, then `cswap <enrollArgs> <dir>`; the dir is always deleted.
    internal static async Task<string> LoginInTempHomeAsync(Engine engine, string exe, string[] args, string homeVar,
        string? expectedFile, string[] enrollArgs, Action<string, ProcessStartInfo>? prepare, Func<string, ProcessStartInfo, Task>? prepareAsync = null)
    {
        using var underway = Underway.Begin();
        var root = EnrollRoot;
        StoreSecurity.Harden(root);
        var dir = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var psi = exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo(Engine.Cmd) { ArgumentList = { "/c", exe } }
                : new ProcessStartInfo(exe);
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = false; // visible console: the user completes the official login there
            psi.WorkingDirectory = dir;
            psi.Environment[homeVar] = dir;
            prepare?.Invoke(dir, psi);
            if (prepareAsync != null) await prepareAsync(dir, psi);
            using (var p = Process.Start(psi) ?? throw new EngineException($"could not start {Path.GetFileName(exe)}"))
                await p.WaitForExitAsync();
            // No expected file: the engine's enroll finds the login itself and says when there is none.
            if (expectedFile != null && !File.Exists(Path.Combine(dir, expectedFile)))
                throw new EngineException("Login was not completed.");
            var output = await engine.CommandAsync([.. enrollArgs, dir]);
            return output.Trim();
        }
        finally
        {
            // The directory holds a live credential; never leave it behind.
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}

/// Other coding CLIs (Codex, Grok Build, Antigravity): their accounts show under Claude's, with usage and a hand switch
/// and the same auto-switch (`cswap <provider> auto`, ProviderSwitch). `agy` is the Antigravity CLI.
public static class ProviderCli
{
    public static readonly string[] All = ["codex", "grok", "agy"];

    public static string Title(string provider) => provider switch { "codex" => "Codex", "grok" => "Grok", "agy" => "Antigravity", _ => "Claude" };

    /// What to tell a person who wants an account of a CLI that is not here.
    public static string Missing(string provider) =>
        $"{(provider == ProviderSwitch.Claude ? "Claude Code" : Title(provider))} is not installed on this computer. Install it, then click + again:\n\n" + provider switch
        {
            "codex" => "https://github.com/openai/codex", "grok" => "https://x.ai", "agy" => "https://antigravity.google", _ => "https://claude.com/claude-code",
        };

    /// Arguments that go before everything else when Shiftbar opens the CLI. Codex 0.17x starts as a client of one shared
    /// background server that keeps the login it started with: a swap never reaches it, and it ignores `CODEX_HOME`. So
    /// Shiftbar's own Codex windows run without it and read the login the swap wrote.
    public static string[] Prefix(string provider) => provider == "codex" ? ["--no-daemon"] : [];

    /// Environment for a window Shiftbar opens: a `CODEX_API_KEY` in the user's environment outranks the ChatGPT login of the
    /// account that was picked (empty counts as unset to Codex), so it is cleared for that window only.
    public static IReadOnlyDictionary<string, string>? Env(string provider) =>
        provider == "codex" ? new Dictionary<string, string> { ["CODEX_API_KEY"] = "" } : null;

    public static string? Find(string provider)
    {
        var home = StoreSecurity.UserProfile;
        if (!OperatingSystem.IsWindows()) return Engine.FindOnPath(provider)
            ?? new[] { Path.Combine(home, ".local", "bin", provider), Path.Combine(home, "." + provider, "bin", provider), Path.Combine("/opt/homebrew/bin", provider), Path.Combine("/usr/local/bin", provider) }.FirstOrDefault(File.Exists);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Engine.FindOnPath(provider + ".exe")
            ?? new[]
            {
                Path.Combine(home, ".local", "bin", provider + ".exe"),
                Path.Combine(home, "." + provider, "bin", provider + ".exe"),
                Path.Combine(local, provider, "bin", provider + ".exe"),
            }.FirstOrDefault(File.Exists)
            ?? Engine.FindOnPath(provider + ".cmd")
            ?? new[] { Path.Combine(appData, "npm", provider + ".cmd") }.FirstOrDefault(File.Exists);
    }

    /// `--model …` for an Antigravity session on `on` when one of its model groups is out (`ProviderSwitch.ModelFor`, from
    /// the CLI's own `agy models`), else nothing. Any failure: nothing, and the CLI starts on its default.
    public static async Task<string[]> ModelArgsAsync(string provider, string exe, Account? on, double line)
    {
        if (provider != ProviderSwitch.Agy || on == null || ProviderSwitch.HasRoom(on, line)) return [];
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe, "models") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return [];
            var read = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch (InvalidOperationException) { } return []; }
            return ProviderSwitch.ModelArgs(ProviderSwitch.ModelFor(on, line, ProviderSwitch.ParseModels(await read)));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return []; }
    }

    /// First sight of a CLI that is signed in but has no account in Shiftbar: the login already there becomes an account, once
    /// (a local read, nothing is sent). Not signed in yet: nothing happens, and it is tried again at the next look.
    public static async Task<Snapshot> AdoptAsync(Engine engine, DockSettings settings, string provider, Snapshot snap, bool refresh)
    {
        if (snap.Accounts.Count > 0 || settings.AdoptedClis.Contains(provider)) return snap;
        try { await engine.CommandAsync(provider == ProviderSwitch.Claude ? ["add"] : [provider, "add-current", "--json"]); }
        catch (EngineException) { return snap; }
        settings.AdoptedClis = [.. settings.AdoptedClis, provider];
        settings.Save();
        var listed = await engine.ListAsync(refresh, provider);
        return listed;
    }

    /// Worth polling: the CLI is installed or accounts were enrolled earlier.
    public static bool Present(string provider) =>
        Find(provider) != null || File.Exists(Path.Combine(StoreSecurity.BackupRoot, "providers", provider, "accounts.json"));

    public static Task<string> EnrollAsync(Engine engine, string provider)
    {
        var exe = Find(provider) ?? throw new EngineException(Missing(provider));
        if (provider == "agy")
            // agy has no auth-location setting: the engine names the environment (profile folders redirected into the temp
            // dir, token kept in a file there) that keeps the sign-in away from the live login. The user signs in, then exits.
            return ClaudeCli.LoginInTempHomeAsync(engine, exe, [], "AGY_ENROLL_DIR", null, [provider, "enroll"], null, async (dir, psi) =>
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await engine.CommandAsync(provider, "login-env", dir, "--json"));
                foreach (var kv in doc.RootElement.GetProperty("env").EnumerateObject())
                    psi.Environment[kv.Name] = kv.Value.GetString();
            });
        var homeVar = provider == "codex" ? "CODEX_HOME" : "GROK_HOME";
        return ClaudeCli.LoginInTempHomeAsync(engine, exe, ["login"], homeVar, "auth.json", [provider, "enroll"], (dir, psi) =>
        {
            // Codex may otherwise pick the OS keyring; the engine imports auth.json.
            if (provider == "codex") File.WriteAllText(Path.Combine(dir, "config.toml"), "cli_auth_credentials_store = \"file\"\n");
            // An inline or relocated grok credential would bypass the temp home.
            psi.Environment.Remove("GROK_AUTH");
            psi.Environment.Remove("GROK_AUTH_PATH");
        });
    }
}
