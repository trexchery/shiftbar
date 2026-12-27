// appearance.py: resolve ui.theme (dark | light | auto); for auto on a macOS terminal, ask for its background.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Cswap;

internal static class Appearance
{
    private const double ProbeTimeoutS = 1.0;
    private const int ProbeMaxBytes = 256;
    private const string Osc11Query = "\x1b]11;?\x1b\\";
    private const string DeviceAttributesQuery = "\x1b[c"; // answered after the colour reply: it marks the end

    private sealed class State
    {
        public bool Probed;
        public string? Result;
    }

    public static string? ClassifyReply(byte[] reply) => ClassifyReply(Encoding.Latin1.GetString(reply));

    /// <summary>"light" or "dark" from a terminal's background-colour reply; null when it holds no colour.</summary>
    public static string? ClassifyReply(string text)
    {
        double[] channels;
        var match = Regex.Match(text, "rgb:([0-9a-fA-F]{1,4})/([0-9a-fA-F]{1,4})/([0-9a-fA-F]{1,4})");
        if (match.Success)
            channels = [.. Enumerable.Range(1, 3).Select(i => match.Groups[i].Value)
                .Select(p => int.Parse(p, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) / (Math.Pow(16, p.Length) - 1))];
        else
        {
            match = Regex.Match(text, @"#([0-9a-fA-F]{6})(?![0-9A-Za-z_])");
            if (!match.Success) return null;
            var digits = match.Groups[1].Value;
            channels = [.. new[] { 0, 2, 4 }.Select(i =>
                int.Parse(digits.AsSpan(i, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture) / 255.0)];
        }
        var luminance = 0.2126 * channels[0] + 0.7152 * channels[1] + 0.0722 * channels[2];
        return luminance > 0.5 ? "light" : "dark";
    }

    private static bool ProbeAllowed()
    {
        var term = Sys.Env("TERM") ?? "dumb";
        if (Sys.IsWindows || OperatingSystem.IsWindows() || term is "dumb" or "linux"
            || Sys.Env("TMUX") is { Length: > 0 } || Sys.Env("STY") is { Length: > 0 }) return false;
        return Sys.StdinTty && Sys.StdoutTty;
    }

    /// <summary>Ask the terminal once; null whenever asking is not safe or gets no answer.</summary>
    public static string? DetectTerminalTheme()
    {
        var state = Sys.World.Local<State>();
        if (state.Probed) return state.Result;
        state.Probed = true;
        if (!ProbeAllowed() || !OperatingSystem.IsMacOS()) return null;
        // struct termios of macOS: four unsigned long flags, cc_t c_cc[20], two unsigned long speeds.
        var saved = new byte[72];
        if (tcgetattr(0, saved) != 0) return null;
        try
        {
            var cbreak = (byte[])saved.Clone();
            var local = BitConverter.ToUInt64(cbreak, 24) & ~(0x100UL | 0x8UL); // ICANON, ECHO
            BitConverter.GetBytes(local).CopyTo(cbreak, 24);
            cbreak[32 + 16] = 1; // VMIN
            cbreak[32 + 17] = 0; // VTIME
            tcsetattr(0, 2 /* TCSAFLUSH */, cbreak);
            Sys.Out.Write(Osc11Query + DeviceAttributesQuery);
            Sys.Out.Flush();
            var reply = new List<byte>();
            var deadline = Sys.Monotonic() + ProbeTimeoutS;
            var chunk = new byte[ProbeMaxBytes];
            while (reply.Count < ProbeMaxBytes && !Regex.IsMatch(Encoding.Latin1.GetString([.. reply]), "\x1b\\[\\?[0-9;]*c"))
            {
                var wait = deadline - Sys.Monotonic();
                if (wait <= 0 || !Readable((int)(wait * 1000))) break;
                var n = (int)read(0, chunk, ProbeMaxBytes - reply.Count);
                if (n <= 0) break;
                reply.AddRange(chunk.AsSpan(0, n).ToArray());
            }
            state.Result = ClassifyReply([.. reply]);
        }
        catch (Exception e) when (!Errors.IsFlow(e)) { state.Result = null; }
        finally { tcsetattr(0, 1 /* TCSADRAIN */, saved); }
        return state.Result;
    }

    /// <summary>Discard late terminal replies right before the TUI takes the terminal (macOS only).</summary>
    public static void DrainStdin()
    {
        if (Sys.IsWindows || OperatingSystem.IsWindows() || !Sys.StdinTty) return;
        var sink = new byte[256];
        while (Readable(50))
            if (read(0, sink, sink.Length) <= 0) break;
        tcflush(0, 1 /* TCIFLUSH (macOS) */);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Fd;
        public short Events, Returned;
    }

    private static bool Readable(int milliseconds)
    {
        var fd = new PollFd { Fd = 0, Events = 1 /* POLLIN */ };
        return poll(ref fd, 1, milliseconds) > 0;
    }

    [DllImport("libc")] private static extern int tcgetattr(int fd, byte[] termios);
    [DllImport("libc")] private static extern int tcsetattr(int fd, int actions, byte[] termios);
    [DllImport("libc")] private static extern int tcflush(int fd, int queue);
    [DllImport("libc")] private static extern int poll(ref PollFd fds, uint count, int timeout);
    [DllImport("libc")] private static extern nint read(int fd, byte[] buffer, nint count);

    public static string ResolveTheme(string setting, Func<string?>? detect = null)
    {
        if (setting is "dark" or "light") return setting;
        return (detect ?? DetectTerminalTheme)() ?? "dark";
    }

    /// <summary>Only interactive coloured output is worth a terminal query: never for run, --json or piped use.</summary>
    public static bool CliShouldProbe(IReadOnlyList<string> argv, bool colorsEnabled) =>
        colorsEnabled && !(argv.Count > 0 && argv[0] == "run") && !argv.Contains("--json");

    /// <summary>auto with colours off is dark without asking the terminal anything.</summary>
    public static string CliTheme(string setting, bool colors, Func<string?>? detect = null) =>
        setting == "auto" && !colors ? "dark" : ResolveTheme(setting, detect);
}
