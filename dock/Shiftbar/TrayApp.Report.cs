using System.Diagnostics;
using System.Windows.Forms;
using Shiftbar.Runs;

namespace Shiftbar;

/// "Report a problem" (the tray menu): the text is copied and shown; the person pastes it into a new issue, or does not.
public sealed partial class TrayApp
{
    RunsView _shown = RunsView.Empty;

    async Task ReportAsync()
    {
        try
        {
            var clis = await Task.Run(async () =>
            {
                var found = new[] { ProviderSwitch.Claude }.Concat(ProviderCli.All).Distinct()
                    .Select(p => (Name: p == ProviderSwitch.Claude ? "Claude Code" : ProviderCli.Title(p), Path: p == ProviderSwitch.Claude ? ClaudeCli.Find() : ProviderCli.Find(p))).ToList();
                return await Task.WhenAll(found.Select(async c => (c.Name, c.Path == null ? null : await VersionOfAsync(c.Path))));
            });
            var accounts = (_snap?.Accounts ?? []).Concat(_others.Values.SelectMany(o => o.Snap?.Accounts ?? [])).ToList();
            var names = new List<string?> { Environment.UserName, Environment.MachineName, Environment.UserDomainName, Path.GetFileName(StoreSecurity.UserProfile) };
            names.AddRange(accounts.SelectMany(a => new[] { a.Alias, a.Email.Split('@')[0], Path.GetFileNameWithoutExtension(a.Email.Split('@')[^1]) }));
            names.AddRange(_shown.Windows.Select(w => Path.GetFileName(w.Window.Folder?.TrimEnd('\\', '/'))));
            names.AddRange(_computers.Select(c => c.Name));
            names.AddRange(ProjectMap.Load().Select(m => m.Leaf));
            var text = Report.Build(typeof(TrayApp).Assembly.GetName().Version!.ToString(3), $"Windows {Environment.OSVersion.Version}", clis,
                Report.SettingsOn(_settings, Startup.IsEnabled()), Program.LogTail(), names);
            var copied = true;
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.ExternalException) { copied = false; } // another program holds the clipboard
            ShowDashboard();
            _dash.ShowReport(text, copied, () => Process.Start(new ProcessStartInfo(Report.NewIssue) { UseShellExecute = true })?.Dispose());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Error("Could not make the report", e); }
    }

    /// What `--version` says, or "" when it says nothing in a few seconds.
    static async Task<string> VersionOfAsync(string cli)
    {
        var batch = cli.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || cli.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(batch ? Engine.Cmd : cli) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = StoreSecurity.UserProfile };
        if (batch) start.Arguments = $"/d /s /c \"\"{cli}\" --version\"";
        else start.ArgumentList.Add("--version");
        try
        {
            using var p = Process.Start(start)!;
            p.StandardInput.Close();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var said = p.StandardOutput.ReadToEndAsync(limit.Token);
            var complained = p.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await p.WaitForExitAsync(limit.Token);
                return await said + await complained;
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { } // our own child only
                return "";
            }
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return ""; }
    }
}
