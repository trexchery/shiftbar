// Tests that need another part of the engine are skipped while that part still throws
// NotImplementedException, and run by themselves once it is there.
using System.Reflection;

namespace Cswap.Tests;

internal static class Built
{
    /// <summary>True when the method's body is more than `throw new NotImplementedException()`.</summary>
    public static bool Is(Type type, string name) => type
        .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
        .Where(m => m.Name == name).All(m => !Stub(m));

    private static bool Stub(MethodInfo method)
    {
        var il = method.GetMethodBody()?.GetILAsByteArray();
        return il is { Length: 6 } && il[0] == 0x73 && il[5] == 0x7a // newobj, throw
               && method.Module.ResolveMethod(BitConverter.ToInt32(il, 1))?.DeclaringType == typeof(NotImplementedException);
    }

    private static readonly (Type Type, string Name)[] SwitcherParts =
    [
        (typeof(CredentialStore), "ReadActiveCredentials"), (typeof(CredentialStore), "ReadAccountCredentials"),
        (typeof(CredentialStore), "WriteAccountCredentials"), (typeof(CredentialStore), "WriteCredentials"),
        (typeof(CredentialStore), "ListUnclaimedCredentials"), (typeof(Credentials), "LooksLikeApiKey"),
        (typeof(ClaudeAccountSwitcher), "ReadAccountCredentials"), (typeof(ClaudeAccountSwitcher), "ReadActive"),
        (typeof(ClaudeAccountSwitcher), "SessionDir"), (typeof(ClaudeAccountSwitcher), "LiveSessionPids"),
        (typeof(ClaudeAccountSwitcher), "AccountKind"), (typeof(ClaudeAccountSwitcher), "ConsumeBackupGrant"),
        (typeof(ClaudeAccountSwitcher), "RefreshActive"), (typeof(ClaudeAccountSwitcher), "ResyncRotatedBackup"),
        (typeof(SwitcherGate), "Fp"), (typeof(SwitcherGate), "IsExpired"), (typeof(Session), "ReadSessionCredentials"),
    ];

    /// <summary>What the usage collection still waits for; empty when it can run.</summary>
    public static string Missing(params (Type Type, string Name)[] more) =>
        string.Join(", ", SwitcherParts.Concat(more).Where(p => !Is(p.Type, p.Name)).Select(p => $"{p.Type.Name}.{p.Name}"));
}

/// <summary>A test that goes through the real switcher.</summary>
internal sealed class SwitcherFactAttribute : FactAttribute
{
    public SwitcherFactAttribute()
    {
        if (Built.Missing() is { Length: > 0 } missing) Skip = "waits for " + missing;
    }
}

internal sealed class SwitcherTheoryAttribute : TheoryAttribute
{
    public SwitcherTheoryAttribute()
    {
        if (Built.Missing() is { Length: > 0 } missing) Skip = "waits for " + missing;
    }
}

/// <summary>A test of a command that also switches accounts.</summary>
internal sealed class SwitchingFactAttribute : FactAttribute
{
    public SwitchingFactAttribute()
    {
        if (Built.Missing((typeof(ClaudeAccountSwitcher), "SwitchTo"), (typeof(ClaudeAccountSwitcher), "SwitchableAccountNumbers"),
                (typeof(ClaudeAccountSwitcher), "AccountIdentity")) is { Length: > 0 } missing)
            Skip = "waits for " + missing;
    }
}

/// <summary>A test of import-usage.</summary>
internal sealed class TransferFactAttribute : FactAttribute
{
    public TransferFactAttribute()
    {
        if (!Built.Is(typeof(Transfer), "ImportUsage")) Skip = "waits for Transfer.ImportUsage";
    }
}
