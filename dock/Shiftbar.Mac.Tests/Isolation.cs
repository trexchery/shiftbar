using System.Runtime.CompilerServices;

namespace Shiftbar.Mac.Tests;

/// Before any test: the app's data folder (its log, its settings) and the user folder are temporary ones for the whole assembly,
/// so that nothing of the person's own is written, also not by what only goes wrong and is logged.
static class Isolation
{
    public static readonly string Root = Directory.CreateTempSubdirectory("shiftbar-mac-tests-").FullName;

    [ModuleInitializer]
    internal static void Set()
    {
        Environment.SetEnvironmentVariable("SHIFTBAR_DATA", Path.Combine(Root, "data"));
        foreach (var name in new[] { "HOME", "USERPROFILE" }) Environment.SetEnvironmentVariable(name, Path.Combine(Root, "home"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(Root, true); }
            catch (IOException) { }
        };
    }
}
