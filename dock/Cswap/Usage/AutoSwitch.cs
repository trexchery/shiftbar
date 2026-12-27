// autoswitch.py: switching before a limit hits (`cswap auto`), and the record of hand-made switches.
using System.Text.Json.Nodes;

namespace Cswap;

internal enum TickOutcome { Switched = 0, Error = 1, NoAction = 2, Blocked = 3 }

/// <summary>An event of the engine; ToJson is the --json line, Human the printed one.</summary>
internal abstract class AutoSwitchEvent
{
    public abstract string Kind { get; }
    public string Ts { get; } = JsonOutput.IsoZ(Sys.Time());
    public abstract JsonObject ToJson();
    public abstract string Human();
}

internal sealed class AutoSwitchEngine
{
    public AutoSwitchEngine(ClaudeAccountSwitcher switcher, AutoSwitchSettings settings, Action<AutoSwitchEvent> onEvent,
        bool dryRun = false, string? statePath = null, Func<double>? clock = null) => throw new NotImplementedException();
    public void Stop() => throw new NotImplementedException();
    public void Wake() => throw new NotImplementedException();
    public void ApplyThreshold(double pct) => throw new NotImplementedException();
    public TickOutcome Tick() => throw new NotImplementedException();
    public int RunLoop() => throw new NotImplementedException();
}

internal static class AutoSwitch
{
    public const string StateFilename = "autoswitch_state.json";
    public const string StateLockFilename = ".autoswitch_state.lock";
    public const string ManualPin = "manualPin";

    /// <summary>Run a switch made outside a tick under the tick's state lock; pin the new slot when manual.</summary>
    public static JsonObject? SwitchRecorded(ICliSwitcher switcher, Func<JsonObject?> run, bool manual, string? statePath = null) =>
        throw new NotImplementedException();
    /// <summary>`cswap auto` (argv after the word auto); returns the exit code.</summary>
    public static int RunAuto(IReadOnlyList<string> argv) => throw new NotImplementedException();
}
