namespace Shiftbar.Fly;

internal sealed partial class SettingsList
{
    /// Each setting's name, as the panel, the tray menu and the guide call it (macOS uses the same words where it has the setting).
    public static class Names
    {
        public const string Auto = "Auto-switch near a limit", Codex = "Move open Codex windows too", Remote = "Reconnect Remote Control after a switch",
            Prime = "Start each 5-hour limit right away", Browser = "Switch the browser too", Close = "Close the old account's windows", Folders = "Give folders their own account",
            Agents = "Show what every agent runs", Tabs = "Label terminal tabs", Turns = "Run heavy tests in turn", Computers = "Run tests on other computers",
            Alerts = "Alert me about limits", Start = "Start with Windows";
    }
}
