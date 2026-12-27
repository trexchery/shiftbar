namespace Cswap.Tests;

/// <summary>A test that only Windows can run.</summary>
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute(string why = "its made-up CLI is a batch file") => Skip = OperatingSystem.IsWindows() ? null : why;
}

internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute(string why = "its made-up CLI is a batch file") => Skip = OperatingSystem.IsWindows() ? null : why;
}
