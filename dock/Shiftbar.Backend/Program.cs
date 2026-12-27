using System.Text;

namespace Shiftbar;

/// The desktop host supplies the same single-thread context as the Windows tray.
internal static partial class Program
{
    static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("Shiftbar backend: --serve | --agents (what every agent runs now) | rc-nudge --probe <pid> (whether its window can be read) | --version");
            return 0;
        }
        if (args is ["--version"]) { Console.WriteLine($"Shiftbar {typeof(Program).Assembly.GetName().Version!.ToString(3)}"); return 0; }
        if (args is ["rc-nudge", ..]) return MacWindows.Command(args[1..]);
        if (args is ["--agents"]) { AgentsReport.Print(); return 0; }
        if (args is not ["--serve"])
        {
            Console.Error.WriteLine("Usage: shiftbar-backend --serve | --agents | --version");
            return 2;
        }
        try
        {
            HostContext.Host(new BackendHost().RunAsync);
            return 0;
        }
        catch (Exception e)
        {
            Log(e);
            Console.Error.WriteLine(Engine.Redact(e.Message));
            return 1;
        }
    }
}
