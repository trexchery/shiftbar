// The two engines of a comparison: the Python one (a child process through the wrapper py_engine.py) and
// the C# one (in this process, on a TestHome), and the local server that answers the Python one's requests
// with the same FakeServer routes.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Cswap.Tests;

internal static class Python
{
    public static string Repository { get; } = FindRepository();
    private static readonly Lazy<string> Interpreter = new(Find);

    private static string FindRepository()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "pyproject.toml")) && Directory.Exists(Path.Combine(d.FullName, "src", "claude_swap")))
                return d.FullName;
        throw new InvalidOperationException("The Python engine (src/claude_swap) is not beside these tests");
    }

    /// <summary>The interpreter `uv run` uses, asked once with the machine's own environment.</summary>
    private static string Find()
    {
        var info = new ProcessStartInfo("uv") { WorkingDirectory = Repository, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "run", "python", "-c", "import sys; print(sys.executable)" }) info.ArgumentList.Add(a);
        info.Environment.Clear();
        foreach (var (k, v) in Guard.OriginalEnv) info.Environment[k] = v;
        using var process = Process.Start(info)!;
        var errors = process.StandardError.ReadToEndAsync();
        var path = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(path))
            throw new InvalidOperationException("uv run python failed: " + errors.Result);
        return path;
    }

    private static readonly string[] SystemVariables = ["SystemRoot", "SystemDrive", "windir", "COMSPEC", "NUMBER_OF_PROCESSORS", "LANG"];

    /// <summary>Runs a Python script of the tests (or -c code) in a made-up environment.</summary>
    public static (int Code, string Out, string Err) Run(IEnumerable<string> arguments, Dictionary<string, string> environment,
        string cwd, string stdin = "", double timeoutS = 90)
    {
        var info = new ProcessStartInfo(Interpreter.Value)
        {
            WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        info.Environment.Clear();
        foreach (var name in SystemVariables)
            if (Guard.OriginalEnv.TryGetValue(name, out var v)) info.Environment[name] = v;
        foreach (var (k, v) in environment) info.Environment[k] = v;
        info.Environment["PYTHONPATH"] = Path.Combine(Repository, "src");
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        info.Environment["PYTHONIOENCODING"] = "utf-8";
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        if (!process.WaitForExit((int)(timeoutS * 1000)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The Python engine did not finish");
        }
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr.Result);
    }
}

/// <summary>A small HTTP server on 127.0.0.1 that answers from a FakeServer.</summary>
internal sealed class LocalServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly FakeServer _server;

    public string Url { get; }

    public LocalServer(FakeServer server)
    {
        _server = server;
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        new Thread(Accept) { IsBackground = true }.Start();
    }

    private void Accept()
    {
        while (true)
        {
            TcpClient client;
            try { client = _listener.AcceptTcpClient(); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
            new Thread(() => Serve(client)) { IsBackground = true }.Start();
        }
    }

    private void Serve(TcpClient client)
    {
        try
        {
            using var _ = client;
            var stream = client.GetStream();
            stream.ReadTimeout = 10000;
            var head = new List<byte>();
            while (head.Count < 4 || !(head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10))
            {
                var b = stream.ReadByte();
                if (b < 0) return;
                head.Add((byte)b);
            }
            var lines = Encoding.Latin1.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var first = lines[0].Split(' ');
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                headers[line[..colon]] = line[(colon + 1)..].Trim();
            }
            var body = new byte[headers.TryGetValue("Content-Length", out var n) ? int.Parse(n) : 0];
            stream.ReadExactly(body);
            var parts = first[1].TrimStart('/').Split('/', 2); // scheme/rest
            var reply = _server.Handle(new SentRequest(first[0], $"{parts[0]}://{parts[1]}", headers, body));
            var text = new StringBuilder($"HTTP/1.1 {reply.Status} {(HttpStatusCode)reply.Status}\r\nConnection: close\r\n")
                .Append($"Content-Length: {reply.Body.Length}\r\n");
            foreach (var (name, value) in reply.Headers ?? []) text.Append($"{name}: {value}\r\n");
            stream.Write(Encoding.Latin1.GetBytes(text.Append("\r\n").ToString()));
            stream.Write(reply.Body);
        }
        catch (IOException) { }
    }

    public void Dispose() => _listener.Stop();
}
