using System.Diagnostics;
using System.Runtime.Versioning;
using System.Windows.Forms;

namespace Shiftbar;

/// Windows' own dialogs for installing and removing: there is no panel then.
[SupportedOSPlatform("windows")]
internal sealed class InstallDialogs : IInstallUi
{
    public Answer Ask(Arrival step, Version? installed, Version version)
    {
        var update = step == Arrival.Update;
        var yes = new TaskDialogCommandLinkButton(update ? "Update Shiftbar" : "Install Shiftbar",
            update ? $"From {installed} to {version}. Accounts and settings stay." : "For you only, with a Start menu entry. No administrator.");
        var here = new TaskDialogCommandLinkButton("Just run it here");
        var said = TaskDialog.ShowDialog(new TaskDialogPage
        {
            Caption = "Shiftbar",
            Heading = update ? "Update Shiftbar?" : "Install Shiftbar?",
            Icon = new TaskDialogIcon(TrayIcons.App),
            Buttons = { yes, here },
            DefaultButton = yes,
            AllowCancel = true,
        });
        return said == yes ? Answer.Install : said == here ? Answer.Here : Answer.Closed;
    }

    public bool Retry() => TaskDialog.ShowDialog(new TaskDialogPage
    {
        Caption = "Shiftbar",
        Heading = "Shiftbar is still running",
        Text = "Right-click its icon in the tray, choose Exit, then click Retry.",
        Buttons = { TaskDialogButton.Retry, TaskDialogButton.Cancel },
        AllowCancel = true,
    }) == TaskDialogButton.Retry;

    public void Tell(string text) => MessageBox.Show(text, "Shiftbar", MessageBoxButtons.OK, MessageBoxIcon.Information);

    public void Start(string exe) => Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)! })?.Dispose();

    /// `shiftbar.exe --uninstall`, also from Windows' list of installed apps.
    public static void Remove(Places at)
    {
        var ui = new InstallDialogs();
        var keep = new TaskDialogCommandLinkButton("Remove, keep saved accounts", "A later install finds them again.");
        var delete = new TaskDialogCommandLinkButton("Remove and delete saved accounts", "Only Shiftbar's own copies.");
        var said = TaskDialog.ShowDialog(new TaskDialogPage
        {
            Caption = "Shiftbar",
            Heading = "Remove Shiftbar?",
            Text = "The logins your CLIs use now stay either way, and nothing that runs is stopped.",
            Icon = new TaskDialogIcon(TrayIcons.App),
            Buttons = { keep, delete, TaskDialogButton.Cancel },
            DefaultButton = keep,
            AllowCancel = true,
        });
        if (said != keep && said != delete) return;
        while (!Install.AskToQuit(at, TimeSpan.FromSeconds(15)))
            if (!ui.Retry()) return;
        Engine engine;
        try { engine = Engine.Locate(); }
        catch (EngineException e) { ui.Tell(e.Message); return; }
        var own = Environment.ProcessPath;
        // The engine's work waits on no window, and this thread stays the dialogs' own.
        var notes = Task.Run(() => Uninstall.Run(at, new PutThere(engine), said == delete, own)).GetAwaiter().GetResult();
        if (own?.StartsWith(at.Home + "\\", StringComparison.OrdinalIgnoreCase) != true) notes.Add("Delete the folder you unzipped Shiftbar into.");
        ui.Tell("Shiftbar is removed." + (notes.Count > 0 ? "\n\n" + string.Join("\n\n", notes) : ""));
        Uninstall.Leave(at, own);
    }
}
