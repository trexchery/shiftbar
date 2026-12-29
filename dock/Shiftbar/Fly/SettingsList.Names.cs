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
        public const string Auto = Runs.Setup.AutoName, Codex = "Move open Codex windows too",
            Prime = "Start each 5-hour limit right away", Browser = Runs.Setup.BrowserName, Close = "Close the old account's windows",
            CloseSays = "minimized first, closed when no session needs them",
            Turns = Runs.Setup.TurnsName, Alerts = "Alert me about limits", Start = "Start with Windows",
            Top = "Scroll up when I click away", TopSays = "the list goes back to its top",
            // In the foot, the first time it does.
            WentUp = "Back at the top", Keep = "Keep my place", Stays = "It stays where you leave it";

        /// Under the browser's setting: which one it is.
        public static string BrowserSays(string? browser) => browser is { Length: > 0 } ? $"in {browser}, each account's own profile" : "opens each account's own profile";

        /// Under the heavy tests' setting: where they run.
        public static string TurnsSays(IReadOnlyList<string> computers) => computers.Count switch
        {
            0 => "so they share this computer, or one you connect", 1 => $"so they share this computer and {computers[0]}", var k => $"so they share this computer and {k} others",
        };
    }
}
