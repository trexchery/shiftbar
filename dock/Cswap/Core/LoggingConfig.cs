// logging_config.py: the engine's logger (claude-swap.log, rotated at 1 MiB, three old ones). The folder is
// made only when the first line is written. Before SetupLogging, warnings and errors go to stderr as their
// bare text, which is what Python does with a logger that has no handler.
using System.Globalization;
using System.Text;

namespace Cswap;

internal enum LogLevel { Debug, Info, Warning, Error }

internal static class Log
{
    public const string LogName = "claude-swap.log";
    public const long MaxBytes = 1024 * 1024;
    public const int BackupCount = 3;

    private sealed class State
    {
        public string? File;
        public bool Console;
        public LogLevel Level = LogLevel.Warning;
        public readonly object Gate = new();
    }

    public static void SetupLogging(string logDirectory, bool debug = false)
    {
        var state = Sys.World.Local<State>();
        state.File = Paths.Join(logDirectory, LogName);
        state.Console = debug;
        state.Level = debug ? LogLevel.Debug : LogLevel.Info;
    }

    public static bool DebugEnabled => Sys.World.Local<State>().Level == LogLevel.Debug;

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warning(string message) => Write(LogLevel.Warning, message);
    public static void Error(string message) => Write(LogLevel.Error, message);

    private static void Write(LogLevel level, string message)
    {
        var state = Sys.World.Local<State>();
        if (level < state.Level) return;
        if (state.File is null)
        {
            Sys.PrintErr(message);
            return;
        }
        var name = level.ToString().ToUpperInvariant();
        if (state.Console) Sys.PrintErr($"{name}: {message}");
        var stamp = PyCompat.LocalFromUnix(Sys.Time()).ToString("yyyy-MM-dd HH:mm:ss,fff", CultureInfo.InvariantCulture);
        var line = $"{stamp} - {name} - {message}\n";
        if (OperatingSystem.IsWindows()) line = line.Replace("\n", "\r\n");
        try
        {
            lock (state.Gate)
            {
                FsUtil.MakeDirs(Paths.Parent(state.File));
                var bytes = Encoding.UTF8.GetBytes(line);
                var size = System.IO.File.Exists(state.File) ? new FileInfo(state.File).Length : 0;
                if (size + bytes.Length >= MaxBytes) Rotate(state.File);
                using var file = new FileStream(state.File, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                file.Write(bytes);
            }
        }
        catch (Exception e) when (Errors.IsOs(e)) { } // a log that cannot be written never stops a command
    }

    private static void Rotate(string file)
    {
        for (var i = BackupCount - 1; i >= 1; i--)
            if (System.IO.File.Exists($"{file}.{i}")) System.IO.File.Move($"{file}.{i}", $"{file}.{i + 1}", true);
        if (System.IO.File.Exists(file)) System.IO.File.Move(file, $"{file}.1", true);
    }
}
