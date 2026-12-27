namespace Shiftbar.Fly;

/// A newer version, as the line over the settings says it. `Percent`: it is being downloaded, so much of it so far.
internal sealed record Newer(string Version, string Own)
{
    /// This copy can put it in its own place; else the download page is offered.
    public bool Installs { get; init; } = true;
    public int? Percent { get; init; }
    /// Downloaded, and only waiting for a switch or a sign-in to be done.
    public bool Waits { get; init; }
    /// Why the last try did not work, or why this copy cannot try.
    public string Says { get; init; } = "";
    /// The line's words, the same on both systems.
    public string Title => Percent == null ? $"Shiftbar {Version} is out" : $"Updating to Shiftbar {Version}";
    public string Under => Percent is { } done ? done < 100 ? $"downloading, {done}%" : Waits ? "waits until your switch or sign-in is done" : "starting it…" : $"you have {Own}";
    public string Button => Installs ? "Update" : "Download page";
}

internal sealed partial class SettingsList
{
    /// Each setting's name, as the panel, the tray menu and the guide call it (macOS uses the same words where it has the setting).
    public static class Names
    {
        public const string Auto = Runs.Setup.AutoName, Codex = "Move open Codex windows too", Remote = "Reconnect Remote Control after a switch",
            Prime = "Start each 5-hour limit right away", Browser = Runs.Setup.BrowserName, Close = "Close the old account's windows", Minimized = "Open it minimized", Behind = "Open it in the background", Folders = "Give folders their own account",
            Agents = "Show what every agent runs", Tabs = "Label terminal tabs", Turns = Runs.Setup.TurnsName, Computers = Runs.Setup.ComputersName,
            Alerts = "Alert me about limits", Updates = "Tell me about new versions", Start = "Start with Windows";
    }
}
