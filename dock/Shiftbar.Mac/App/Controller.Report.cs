using System.Diagnostics;

namespace Shiftbar.Mac;

/// "Report a problem" (the menu): the text is copied and shown; the person pastes it into a new issue, or does not. The same words
/// and ways as the tray's (TrayApp.Report.cs).
internal sealed partial class Controller
{
    Problem? _problem;

    async Task ReportAsync()
    {
        try
        {
            var clis = await Task.Run(async () =>
            {
                var found = new[] { ProviderSwitch.Claude }.Concat(ProviderCli.All).Distinct()
                    .Select(p => (Name: p == ProviderSwitch.Claude ? "Claude Code" : ProviderCli.Title(p), Path: p == ProviderSwitch.Claude ? ClaudeCli.Find() : ProviderCli.Find(p))).ToList();
                return await Task.WhenAll(found.Select(async c => (c.Name, c.Path == null ? null : await VersionOf(c.Path))));
            });
            var accounts = (_status?.Accounts?.Accounts ?? []).Concat(_status?.Providers.Values.SelectMany(a => a) ?? []).ToList();
            List<string?> names = [.. _front.Names(), Path.GetFileName(_places.Home.TrimEnd('/', '\\'))];
            names.AddRange(accounts.SelectMany(a => new[] { a.Alias, a.Email.Split('@')[0], Path.GetFileNameWithoutExtension(a.Email.Split('@')[^1]) }));
            names.AddRange((_agents?.Windows ?? []).Select(w => Path.GetFileName(w.Folder?.TrimEnd('/', '\\'))));
            names.AddRange((_computers?.Machines ?? []).SelectMany(c => new[] { c.Name, c.Host }));
            names.AddRange(ProjectMap.Load(Path.Combine(_places.Backup, "mappings.json")).Select(m => m.Leaf));
            var text = Report.Build(typeof(Controller).Assembly.GetName().Version!.ToString(3), $"macOS {Environment.OSVersion.Version}", clis,
                Report.SettingsOn(_status?.Config ?? DockSettings.Load(), _login.On, "Start at login"), Report.Tail(Path.Combine(_places.Data, "shiftbar.log")), names);
            _problem = new(text, _front.Copy(text));
            _front.PanelOpen();
            _front.PanelRefresh();
        }
        catch (Exception e) when (Expected(e)) { _front.Alert("Could not make the report: " + Engine.Redact(e.Message)); }
    }

    /// What `--version` says, or "" when it says nothing in a few seconds.
    static async Task<string> VersionOf(string cli)
    {
        var start = new ProcessStartInfo(cli, ["--version"]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, WorkingDirectory = StoreSecurity.UserProfile };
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
