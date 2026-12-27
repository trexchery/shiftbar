// macos_keychain.py: generic passwords through /usr/bin/security. Always call MacKeychain.GetPassword etc.:
// they go to Sys.World.Keychain, which a test replaces.
using System.Runtime.InteropServices;
using System.Text;

namespace Cswap;

internal sealed class KeychainError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "KeychainError";
}

internal interface IKeychain
{
    string? GetPassword(string service, string account);
    void SetPassword(string service, string account, string password);
    void DeletePassword(string service, string account);
}

internal static class MacKeychain
{
    public const string Security = "/usr/bin/security"; // pinned: never resolved through PATH
    public const double TimeoutS = 5;
    public const int NotFoundRc = 44;
    // security -i reads one line at a time and truncates long ones silently
    public const int SecurityStdinLineLimit = 4096 - 64;

    /// <summary>`except KEYCHAIN_ERRORS`.</summary>
    public static bool IsKeychainError(Exception e) => e is KeychainError or ProcessTimeout || Errors.IsOs(e);

    public static string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    public static string AccountName()
    {
        if (Sys.Env("USER") is { Length: > 0 } name) return name;
        if (!OperatingSystem.IsWindows())
        {
            var entry = Native.getpwuid(Native.geteuid());
            if (entry != IntPtr.Zero && Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(entry)) is { } user) return user;
        }
        return "claude-code-user";
    }

    public static string? GetPassword(string service, string account) => Sys.World.Keychain.GetPassword(service, account);
    /// <summary>Create or update.</summary>
    public static void SetPassword(string service, string account, string password) =>
        Sys.World.Keychain.SetPassword(service, account, password);
    public static void DeletePassword(string service, string account) => Sys.World.Keychain.DeletePassword(service, account);
}

internal sealed class SecurityToolKeychain : IKeychain
{
    private static ProcessOutcome Run(string? input, params string[] args)
    {
        var spec = new ProcessSpec(MacKeychain.Security, args) { TimeoutS = MacKeychain.TimeoutS, Input = input };
        try { return Sys.World.Processes.Run(spec); }
        catch (ProcessTimeout) { throw new KeychainError($"security {args[0]} timed out"); }
    }

    private static KeychainError Fail(string action, ProcessOutcome result) =>
        new($"security {action} failed (rc {result.ExitCode}): {result.Stderr.Trim()}");

    public string? GetPassword(string service, string account)
    {
        var result = Run(null, "find-generic-password", "-a", account, "-w", "-s", service);
        if (result.ExitCode == 0) return result.Stdout.EndsWith('\n') ? result.Stdout[..^1] : result.Stdout;
        if (result.ExitCode == MacKeychain.NotFoundRc) return null;
        throw Fail("find-generic-password", result);
    }

    /// <summary>The secret goes over stdin (security -i), so it is not in argv; only one too long for a line of it (a login with
    /// several MCP servers in it) goes as an argument, which other programs of this account can see for an instant.</summary>
    public void SetPassword(string service, string account, string password)
    {
        var hex = Convert.ToHexString(new UTF8Encoding(false, true).GetBytes(password)).ToLowerInvariant();
        var command = $"add-generic-password -U -a {MacKeychain.Quote(account)} -s {MacKeychain.Quote(service)} -X {hex}\n";
        var result = Encoding.UTF8.GetByteCount(command) <= MacKeychain.SecurityStdinLineLimit
            ? Run(command, "-i")
            : Run(null, "add-generic-password", "-U", "-a", account, "-s", service, "-X", hex);
        if (result.ExitCode != 0) throw Fail("add-generic-password", result);
    }

    public void DeletePassword(string service, string account)
    {
        var result = Run(null, "delete-generic-password", "-a", account, "-s", service);
        if (result.ExitCode != 0 && result.ExitCode != MacKeychain.NotFoundRc) throw Fail("delete-generic-password", result);
    }
}
