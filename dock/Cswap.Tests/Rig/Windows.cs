namespace Cswap.Tests;

/// <summary>A test whose made-up CLI is a Windows batch file.</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute() => Skip = OperatingSystem.IsWindows() ? null : "its made-up CLI is a batch file";
}

internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute() => Skip = OperatingSystem.IsWindows() ? null : "its made-up CLI is a batch file";
}
