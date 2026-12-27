namespace Shiftbar;

internal static partial class Program
{
    internal static void Log(Exception? error) => Log(error?.ToString() ?? "unknown error");
    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(DockSettings.Dir);
            var path = Path.Combine(DockSettings.Dir, "shiftbar.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Delete(path);
            File.AppendAllText(path, $"{DateTimeOffset.Now:O} {Engine.Redact(message)}\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
