#if PROOF
using System.Diagnostics;
using System.Net;

namespace Shiftbar.Mac;

/// An update tried out on a real Mac, between two builds in a folder of one's own (`-p:Proof=true` only: nothing that is given out
/// can be told where to look). SHIFTBAR_PROOF_RELEASE: a folder with release.json (as GitHub answers), the .zip and its .sha256.
/// SHIFTBAR_PROOF_UPDATE: it is clicked as soon as it is known. SHIFTBAR_PROOF_KILL: the old one is killed at that step.
internal static partial class Proof
{
    static string? Told(string name) => Environment.GetEnvironmentVariable("SHIFTBAR_PROOF_" + name);

    public static Func<Func<bool>, Updates>? Updates(string data)
    {
        Program.Log($"Proof: Shiftbar {typeof(Proof).Assembly.GetName().Version!.ToString(3)} runs, pid {Environment.ProcessId}");
        if (Told("RELEASE") is not { } folder) return null;
        if (double.TryParse(Told("PATIENCE"), System.Globalization.CultureInfo.InvariantCulture, out var seconds)) MacHandover.Patience = TimeSpan.FromSeconds(seconds);
        if (Told("KILL") is { } at) KillAt(at);
        return on => new(data, typeof(Proof).Assembly.GetName().Version!, mac: true, on, new Folder(folder));
    }

    static void KillAt(string step)
    {
        static void Die(string where)
        {
            Program.Log("Proof: killed " + where);
            Process.GetCurrentProcess().Kill(); // no more than a power cut would leave behind
            Thread.Sleep(Timeout.Infinite);
        }
        if (step == "planned") Shiftbar.Updates.Between = () => Die("with the plan written, nothing moved");
        var steps = 0; // the undoing: before the two change back, and before the plan is taken away
        if (step is "putback" or "cleared") Shiftbar.Updates.Between = () => { if (++steps == (step == "putback" ? 2 : 3)) Die("in the undoing, " + step); };
        var exchange = Shiftbar.Updates.Exchange;
        if (step == "swapped") Shiftbar.Updates.Exchange = (one, other) =>
        {
            exchange(one, other);
            if (!Path.GetFileName(one).StartsWith(".shiftbar-probe", StringComparison.Ordinal)) Die("with the two exchanged");
        };
        var start = MacHandover.Start;
        if (step == "started") MacHandover.Start = (program, args) =>
        {
            start(program, args);
            Die("with the new one started");
            return null;
        };
    }

    /// SHIFTBAR_PROOF_REPORT: the menu's report is made once, and said in the log.
    static void DriveReport(Controller controller)
    {
        if (Told("REPORT") == null) return;
        var asked = false;
        _ = new NS.Timer(6, true, () =>
        {
            if (!asked)
            {
                asked = true;
                Program.Log("Proof: folded " + global::Shiftbar.Report.Redact("for José, Jose\u0301 and ｊose", ["Jose\u0301"]));
                controller.Menu().First(e => e?.Text == global::Shiftbar.Report.Title)!.Do!();
            }
            else if (controller.State().Problem is { } p)
            {
                File.WriteAllText(Path.Combine(DockSettings.Dir, "report.txt"), p.Text);
                var shown = controller.State();
                Program.Log($"Proof: report made, {p.Text.Length} letters, shown {shown.Problem != null}");
            }
        });
    }

    public static void DriveUpdate(Controller controller)
    {
        DriveReport(controller);
        if (Told("UPDATE") == null) return;
        var clicked = false;
        _ = new NS.Timer(1, true, () =>
        {
            if (clicked || controller.State().Newer is not { } newer) return;
            clicked = true;
            Program.Log($"Proof: Shiftbar {newer.Version} is out; installs: {newer.Installs} {newer.Says}");
            controller.Act("update", null);
        });
        var said = "";
        _ = new NS.Timer(0.5, true, () =>
        {
            if (controller.State().Newer is not { Says.Length: > 0 } n || n.Says == said) return;
            Program.Log("Proof: the line says: " + (said = n.Says));
        });
    }

    sealed class Folder(string at) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage ask, CancellationToken ct)
        {
            var name = ask.RequestUri!.Host == "api.github.com" ? "release.json" : Path.GetFileName(ask.RequestUri.AbsolutePath);
            var file = Path.Combine(at, name);
            return Task.FromResult(File.Exists(file) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(file)) } : new(HttpStatusCode.NotFound));
        }
    }
}
#endif
