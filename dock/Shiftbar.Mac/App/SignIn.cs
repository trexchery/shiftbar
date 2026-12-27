using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Shiftbar.Mac;

/// Adding an account, as `Shiftbar --add-account` and `--add-provider` in a Terminal: the CLI's own sign-in in a throwaway
/// profile, which the engine then takes over. The live login is not touched.
internal static class SignIn
{
    /// What would sign `claude` in some other way than the login asked for.
    public static readonly string[] Overrides = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN",
        "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR", "CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR"];

    /// Claude names the Keychain item of a profile by its folder's path, as it is written.
    public static string KeychainService(string folder) =>
        "Claude Code-credentials-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder))).ToLowerInvariant()[..8];

    [DllImport("libc")] static extern nint realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, nint into);
    [DllImport("libc")] static extern void free(nint p);
    [DllImport("libc")] static extern int kill(int pid, int signal);

    static string Real(string path)
    {
        if (OperatingSystem.IsWindows()) return path;
        var found = realpath(path, 0);
        if (found == 0) return path;
        var real = Marshal.PtrToStringUTF8(found)!;
        free(found);
        return real;
    }

    /// `prepare` for Claude's sign-in: its own profile folder, and no key in the environment that would outrank it. Gives that folder.
    public static string Isolate(string folder, IDictionary<string, string?> env)
    {
        foreach (var name in Overrides) env.Remove(name);
        var real = Real(folder);
        env["CLAUDE_CONFIG_DIR"] = real;
        env["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = real;
        return real;
    }

    /// Claude Code. `forget` takes the Keychain item of the throwaway profile away again.
    public static async Task<string> ClaudeAsync(Engine engine, string claude, Action<string> forget)
    {
        string? profile = null;
        try
        {
            var said = await ClaudeCli.LoginInTempHomeAsync(engine, claude, ["auth", "login"], "CLAUDE_CONFIG_DIR", null, ["enroll"],
                (dir, psi) => profile = Isolate(dir, psi.Environment));
            var last = said.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            return last.StartsWith("Enrolled ") ? last[9..] : last;
        }
        finally
        {
            if (profile != null) forget(profile);
        }
    }

    public static void Forget(string folder)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var how = new ProcessStartInfo("/usr/bin/security") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "delete-generic-password", "-s", KeychainService(folder) }) how.ArgumentList.Add(a);
        using var p = Process.Start(how);
        p?.WaitForExit(30_000);
    }

    /// Takes away what a sign-in left that was killed: its folder has a live login in it. One of today may still be running, in its
    /// own Terminal.
    public static void Sweep(string root, Action<string> forget)
    {
        try
        {
            foreach (var left in Directory.GetDirectories(root).Where(d => Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1)))
            {
                try { forget(Real(left)); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                Directory.Delete(left, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // mostly there is no such folder
    }

    /// Codex, Grok or Antigravity, as on Windows: the login already here is kept first, then the new one; a sign-in that moved the
    /// live login after all (Antigravity's running app takes the browser's answer) is switched back.
    public static async Task<string> ProviderAsync(EngineCli engine, string cli, Func<string, Task<string>> login)
    {
        if (!ProviderCli.All.Contains(cli)) throw new EngineException("Unknown CLI: " + cli);
        async Task<Snapshot?> Listed()
        {
            try { return Json.Parse<Snapshot>(await engine.Call([cli, "list", "--json"])); }
            catch (EngineException) { return null; }
        }
        try
        {
            if (await Listed() is not { Accounts.Count: > 0 }) await engine.Call([cli, "add-current", "--json"]);
        }
        catch (EngineException) { } // not signed in yet
        var before = (await Listed())?.ActiveAccountNumber;
        var said = await login(cli);
        if (before is { } b && (await Listed())?.ActiveAccountNumber != b) await engine.Call([cli, "switch", $"{b}", "--json"]);
        return said;
    }

    /// Held while a sign-in runs, which is in a program of its own: no update takes the app away from under it.
    static string Mark(string data) => Path.Combine(data, "signin.lock");

    public static IDisposable Hold(string data)
    {
        Directory.CreateDirectory(data);
        File.Open(Mark(data), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose();
        return new FileStream(Mark(data), FileMode.Open, FileAccess.Read, FileShare.Read); // several may
    }

    public static bool Running(string data)
    {
        if (!File.Exists(Mark(data))) return false;
        try
        {
            using var alone = new FileStream(Mark(data), FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
    }

    /// The whole of it in a Terminal; 0 once an account is added.
    public static int Run(string? cli, Action added)
    {
        // Ctrl+C or a closed window ends the CLI, not this: its folder, with the login in it, is taken away first.
        var ended = 0;
        var held = new[] { PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGTERM }.Select(s => PosixSignalRegistration.Create(s, c =>
        {
            c.Cancel = true;
            // Ctrl+C reaches the CLI by itself, the others may not.
            if (s != PosixSignal.SIGINT && OperatingSystem.IsMacOS() && Interlocked.Exchange(ref ended, 1) == 0) kill(0, 1);
        })).ToList();
        try
        {
            using var underway = Hold(DockSettings.Dir);
            var engine = Engine.Locate();
            string said;
            if (cli == null)
            {
                var claude = ClaudeCli.Find() ?? throw new EngineException(ProviderCli.Missing(ProviderSwitch.Claude));
                said = ClaudeAsync(engine, claude, Forget).GetAwaiter().GetResult();
            }
            else said = ProviderAsync(EngineCli.Of(engine), cli, p => ProviderCli.EnrollAsync(engine, p)).GetAwaiter().GetResult();
            added();
            Say(Console.Out, "Added account: " + said);
            return 0;
        }
        catch (Exception e) when (e is EngineException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            Say(Console.Error, "Shiftbar: " + Engine.Redact(e.Message));
            return 1;
        }
        finally { held.ForEach(h => h.Dispose()); }
    }

    static void Say(TextWriter to, string text)
    {
        try { to.WriteLine(text); }
        catch (IOException) { } // the window is closed
    }
}
