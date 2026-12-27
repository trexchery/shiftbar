// Stand-ins for the outside world: clock, HTTP, Keychain, Credential Manager, processes.
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

/// <summary>A settable clock: Sleep moves it forward at once and is recorded.</summary>
internal sealed class FakeClock : IClock
{
    private double _now, _mono;
    public List<double> Sleeps { get; } = [];
    /// <summary>Starts at the real time, so file times make sense beside it.</summary>
    public FakeClock() => _now = new RealClock().Time();
    public double Now { get => _now; set => _now = value; }
    public void Advance(double seconds) { _now += seconds; _mono += seconds; }
    public double Time() => _now;
    public double Monotonic() => _mono;
    public void Sleep(double seconds, CancellationToken cancel)
    {
        lock (Sleeps) Sleeps.Add(seconds);
        Advance(seconds);
    }
}

/// <summary>One request as it left the engine; header names are compared without case.</summary>
internal sealed record SentRequest(string Method, string Url, Dictionary<string, string> Headers, byte[] Body)
{
    public string Text => Encoding.UTF8.GetString(Body);
    public JsonNode? Json => PyJson.TryParse(Text, out var n) ? n : null;
    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

internal sealed record FakeReply(int Status, byte[] Body, Dictionary<string, string>? Headers = null)
{
    public static FakeReply Json(JsonNode body, int status = 200) =>
        new(status, Encoding.UTF8.GetBytes(PyJson.Dumps(body)), new() { ["Content-Type"] = "application/json" });
    public static FakeReply Text(string body, int status = 200) => new(status, Encoding.UTF8.GetBytes(body));
}

/// <summary>
/// The answers of the made-up services, shared by the C# engine (through FakeHttp) and the Python one
/// (through the local server): the same routes, the same record of requests.
/// </summary>
internal sealed class FakeServer
{
    private readonly List<(string Url, Func<SentRequest, FakeReply?> Answer)> _routes = [];
    public List<SentRequest> Requests { get; } = [];

    /// <summary>Answer requests whose URL starts with url. A later route wins.</summary>
    public FakeServer On(string url, Func<SentRequest, FakeReply?> answer)
    {
        _routes.Insert(0, (url, answer));
        return this;
    }

    public FakeServer On(string url, JsonNode body, int status = 200) => On(url, _ => FakeReply.Json(body.DeepClone(), status));

    public FakeReply Handle(SentRequest request)
    {
        lock (Requests) Requests.Add(request);
        foreach (var (url, answer) in _routes)
            if (request.Url.StartsWith(url, StringComparison.Ordinal) && answer(request) is { } reply) return reply;
        return FakeReply.Text("no route", 404);
    }
}

internal sealed class FakeHttp(FakeServer server) : HttpMessageHandler
{
    public FakeServer Server { get; } = server;
    /// <summary>Set to make every request fail as if there were no network.</summary>
    public bool Offline { get; set; }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Offline) throw new HttpRequestException("offline");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(h.Key == "User-Agent" ? " " : ", ", h.Value);
        byte[] body = [];
        if (request.Content is { } content)
        {
            foreach (var h in content.Headers) headers[h.Key] = string.Join(", ", h.Value);
            using var copy = new MemoryStream();
            content.CopyToAsync(copy, cancellationToken).GetAwaiter().GetResult();
            body = copy.ToArray();
        }
        var reply = Server.Handle(new SentRequest(request.Method.Method, request.RequestUri!.AbsoluteUri, headers, body));
        var response = new HttpResponseMessage((HttpStatusCode)reply.Status) { Content = new ByteArrayContent(reply.Body), RequestMessage = request };
        foreach (var (name, value) in reply.Headers ?? [])
            if (!response.Headers.TryAddWithoutValidation(name, value)) response.Content.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(Send(request, cancellationToken));
}

internal sealed class FakeKeychain : IKeychain
{
    public Dictionary<(string Service, string Account), string> Data { get; } = new();
    /// <summary>Called before every operation ("get" | "set" | "delete"): throw to fail it.</summary>
    public Action<string, string, string>? Fail { get; set; }

    public string? GetPassword(string service, string account)
    {
        Fail?.Invoke("get", service, account);
        return Data.GetValueOrDefault((service, account));
    }

    public void SetPassword(string service, string account, string password)
    {
        Fail?.Invoke("set", service, account);
        Data[(service, account)] = password;
    }

    public void DeletePassword(string service, string account)
    {
        Fail?.Invoke("delete", service, account);
        Data.Remove((service, account));
    }
}

internal sealed class FakeWinCredentials : IWinCredentials
{
    public Dictionary<string, byte[]> Data { get; } = new();
    public byte[]? Read(string target) => Data.GetValueOrDefault(target);
    public void Write(string target, string userName, byte[] blob) => Data[target] = blob;
}

/// <summary>Records what would have been started. Nothing runs unless a test says what it answers.</summary>
internal sealed class FakeProcesses : IProcesses
{
    public List<ProcessSpec> Runs { get; } = [];
    public List<ProcessStartInfo> Starts { get; } = [];
    /// <summary>name to path, for shutil.which.</summary>
    public Dictionary<string, string> Found { get; } = new();
    public Func<ProcessSpec, ProcessOutcome> Answer { get; set; } = spec => throw new FileNotFoundException("not faked", spec.FileName);
    public Func<ProcessStartInfo, Process>? OnStart { get; set; }

    public ProcessOutcome Run(ProcessSpec spec)
    {
        lock (Runs) Runs.Add(spec);
        return Answer(spec);
    }

    public Process Start(ProcessStartInfo info)
    {
        lock (Starts) Starts.Add(info);
        return OnStart?.Invoke(info) ?? throw new FileNotFoundException("not faked", info.FileName);
    }

    public string? Which(string name) => Found.GetValueOrDefault(name);
}
