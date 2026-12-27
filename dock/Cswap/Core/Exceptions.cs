// exceptions.py. The CLI turns any ClaudeSwitchError into its error envelope. The class names are the
// Python ones: they are part of the --json output ("type").
namespace Cswap;

internal class ClaudeSwitchError : Exception
{
    public ClaudeSwitchError(string message) : base(message) { }
    public ClaudeSwitchError(string message, Exception inner) : base(message, inner) { }
    public virtual string PyName => "ClaudeSwitchError";
}

internal class CredentialError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "CredentialError";
}

internal sealed class CredentialReadError(string message) : CredentialError(message)
{
    public override string PyName => "CredentialReadError";
}

internal sealed class CredentialWriteError(string message) : CredentialError(message)
{
    public override string PyName => "CredentialWriteError";
}

internal sealed class ConfigError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "ConfigError";
}

internal sealed class SwitchError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "SwitchError";
}

internal sealed class SessionError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "SessionError";
}

internal class LockError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "LockError";
}

internal sealed class ClaudeCodeLockTimeout(string message) : LockError(message)
{
    public override string PyName => "ClaudeCodeLockTimeout";
}

internal sealed class AccountNotFoundError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "AccountNotFoundError";
}

internal sealed class ValidationError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "ValidationError";
}

internal sealed class TransferError(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "TransferError";
}

/// <summary>Python's ValueError (bad JSON and bad UTF-8 are ValueErrors there too).</summary>
internal class ValueError(string message) : Exception(message);

/// <summary>Python's UnicodeDecodeError.</summary>
internal sealed class DecodeError(string message) : ValueError(message);

/// <summary>Python's KeyboardInterrupt. `catch (Exception)` must let it through (see Errors.IsFlow).</summary>
internal sealed class KeyboardInterrupt() : Exception("interrupted");

/// <summary>Python's sys.exit(code).</summary>
internal sealed class SystemExit(int code) : Exception($"exit {code}")
{
    public int Code { get; } = code;
}

internal static class Errors
{
    /// <summary>OSError (subprocess time limits are not: see ProcessTimeout).</summary>
    public static bool IsOs(Exception e) =>
        e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Security.SecurityException;

    /// <summary>
    /// Ctrl-C and sys.exit: Python's `except Exception` does not catch them, so write
    /// `catch (Exception e) when (!Errors.IsFlow(e))`.
    /// </summary>
    public static bool IsFlow(Exception e) => e is KeyboardInterrupt or SystemExit;

    /// <summary>type(e).__name__, for messages and the JSON envelope.</summary>
    public static string PyName(Exception e) => e switch
    {
        ClaudeSwitchError c => c.PyName,
        JsonError => "JSONDecodeError",
        DecodeError => "UnicodeDecodeError",
        ProviderCredentialsError => "ProviderCredentialsError",
        ValueError => "ValueError",
        FileNotFoundException or DirectoryNotFoundException => "FileNotFoundError",
        UnauthorizedAccessException => "PermissionError",
        IOException => "OSError",
        NotImplementedException => "NotImplementedError",
        _ => e.GetType().Name,
    };
}
