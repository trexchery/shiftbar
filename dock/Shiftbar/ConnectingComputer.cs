using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Shiftbar;

/// Two computers being connected (`cswap machines connect --json`), a line of JSON for each thing said, either way.
public sealed class ConnectingComputer : IDisposable
{
    readonly Process _p;
    volatile bool _over;

    internal ConnectingComputer(string exe, IReadOnlyList<string> args, Action<JsonElement> heard)
    {
        var si = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = StoreSecurity.UserProfile,
        };
        foreach (var a in args) si.ArgumentList.Add(a);
        si.Environment["PYTHONUTF8"] = "1";
        _p = Process.Start(si) ?? throw new EngineException("failed to start engine");
        _p.ErrorDataReceived += (_, _) => { }; // drained
        _p.BeginErrorReadLine();
        new Thread(() =>
        {
            var last = false;
            try
            {
                while (!_over && _p.StandardOutput.ReadLine() is { } line)
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                        last = doc.RootElement.TryGetProperty("done", out _) || doc.RootElement.TryGetProperty("failed", out _);
                        if (!_over) heard(doc.RootElement.Clone());
                    }
                    catch (JsonException) { }
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
            if (!_over && !last) heard(JsonDocument.Parse("""{"failed":"It stopped. Try again."}""").RootElement);
        }) { IsBackground = true, Name = "connecting" }.Start();
    }

    /// `{"pick": id}`, `{"yes": true}` or `{"at": address}`.
    public void Tell(object what)
    {
        try { _p.StandardInput.WriteLine(JsonSerializer.Serialize(what)); _p.StandardInput.Flush(); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { } // it has just ended, and says so itself
    }

    public void Dispose()
    {
        if (_over) return;
        _over = true;
        try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
