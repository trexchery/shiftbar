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

    public void Start(string exe)
    {
        try { Launch(exe, ""); }
        catch (System.ComponentModel.Win32Exception e) { Tell($"Windows did not start Shiftbar: {e.Message}\n\nIt is at {exe}"); } // blocked by a rule or a virus scanner
    }

    // Through the shell: a tray that inherited our output would hold whoever waits for it.
    static void Launch(string exe, string args) =>
        Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! })?.Dispose();

    /// `--install --quiet` and `--uninstall --quiet`: no window, no question; what went wrong is written to the error stream, and
    /// the answer is 0 when it is done. The saved accounts always stay.
    public static int Quietly(bool install, Places at, Version version, string userProfile)
    {
        if (install)
            return Install.Quietly(AppContext.BaseDirectory, version, at, userProfile, Console.Error.WriteLine, exe =>
            {
                try { Launch(exe, "--minimized"); }
                catch (System.ComponentModel.Win32Exception e) { Console.Error.WriteLine(e.Message); }
            });
        using var alone = Install.Alone(at, TimeSpan.FromSeconds(15));
        if (alone == null || !Install.AskToQuit(at, TimeSpan.FromSeconds(15))) { Console.Error.WriteLine("Shiftbar is still running. Exit it first."); return 1; }
        foreach (var note in Undo(at, deleteAccounts: false, userProfile)) Console.Error.WriteLine(note);
        Uninstall.Leave(at, Environment.ProcessPath);
        return File.Exists(at.Exe) ? 1 : 0;
    }

    /// Always with the engine beside this program, whatever a variable says. Its work waits on no window, and this thread stays the
    /// dialogs' own.
    static List<string> Undo(Places at, bool deleteAccounts, string userProfile)
    {
        var engine = new[] { AppContext.BaseDirectory, at.Home }.Select(f => Path.Combine(f, "engine", "cswap.exe")).FirstOrDefault(File.Exists);
        return Task.Run(() => Uninstall.Run(at, new PutThere(engine == null ? null : new Engine(engine)), deleteAccounts, Environment.ProcessPath, userProfile)).GetAwaiter().GetResult();
    }

    /// `shiftbar.exe --uninstall`, also from Windows' list of installed apps.
    public static void Remove(Places at, string userProfile)
    {
        var ui = new InstallDialogs();
        var keep = new TaskDialogCommandLinkButton("Remove, keep saved accounts", "A later install finds them again.");
        var delete = new TaskDialogCommandLinkButton("Remove and delete saved accounts", "Only Shiftbar's own copies.");
        var said = TaskDialog.ShowDialog(new TaskDialogPage
        {
            Caption = "Shiftbar",
            Heading = "Remove Shiftbar?",
            Text = "Its settings go. The logins your CLIs use now stay, and no window of theirs is closed.",
            Icon = new TaskDialogIcon(TrayIcons.App),
            Buttons = { keep, delete, TaskDialogButton.Cancel },
            DefaultButton = keep,
            AllowCancel = true,
        });
        if (said != keep && said != delete) return;
        using var alone = Install.Alone(at, TimeSpan.FromSeconds(15));
        if (alone == null) { ui.Tell("Shiftbar is being installed or removed already."); return; }
        while (!Install.AskToQuit(at, TimeSpan.FromSeconds(15)))
            if (!ui.Retry()) return;
        var own = Environment.ProcessPath;
        var notes = Undo(at, said == delete, userProfile);
        if (own?.StartsWith(at.Home + "\\", StringComparison.OrdinalIgnoreCase) != true) notes.Add("Delete the folder you unzipped Shiftbar into.");
        ui.Tell("Shiftbar is removed." + (notes.Count > 0 ? "\n\n" + string.Join("\n\n", notes) : ""));
        Uninstall.Leave(at, own);
    }
}
