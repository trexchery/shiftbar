namespace Shiftbar.Fly;

internal sealed partial class SettingsList
{
    /// Each setting's name, as the panel, the tray menu and the guide call it (macOS uses the same words where it has the setting).
    public static class Names
    {
        public const string Auto = Runs.Setup.AutoName, Codex = "Move open Codex windows too", Remote = "Reconnect Remote Control after a switch",
            Prime = "Start each 5-hour limit right away", Browser = "Switch the browser too", Close = "Close the old account's windows", Folders = "Give folders their own account",
            Agents = "Show what every agent runs", Tabs = "Label terminal tabs", Turns = Runs.Setup.TurnsName, Computers = Runs.Setup.ComputersName,
            Alerts = "Alert me about limits", Updates = "Tell me about new versions", Start = "Start with Windows";
    }
}
