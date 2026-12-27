// link.py, pairing: finding each other on the local network and agreeing. Everything said here is unprotected
// and checked: only the number both people compare says that nobody is in between.
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Cswap;

/// <summary>A connection while pairing: lines of JSON, no longer than the limit.</summary>
internal sealed class PairingLine(Socket socket) : IDisposable
{
    private const int Limit = 8192;
    private readonly List<byte> _held = [];

    public async Task Write(byte[] data)
    {
        for (var at = 0; at < data.Length;)
            at += await socket.SendAsync(data.AsMemory(at), SocketFlags.None);
    }

    /// <summary>One line with its newline: IOException at the end of the connection or past the limit, TimeoutException when late.</summary>
    public async Task<byte[]> ReadLine(double wait, CancellationToken stop = default)
    {
        using var late = CancellationTokenSource.CreateLinkedTokenSource(stop);
        late.CancelAfter(TimeSpan.FromSeconds(wait));
        var chunk = new byte[1024];
        try
        {
            while (true)
            {
                var end = _held.IndexOf((byte)'\n');
                if (end >= Limit) throw new IOException("the line is too long");
                if (end >= 0)
                {
                    var line = _held.GetRange(0, end + 1).ToArray();
                    _held.RemoveRange(0, end + 1);
                    return line;
                }
                if (_held.Count > Limit) throw new IOException("the line is too long");
                var n = await socket.ReceiveAsync(chunk, SocketFlags.None, late.Token);
                if (n == 0) throw new IOException("the connection ended");
                _held.AddRange(chunk.AsSpan(0, n));
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { throw new IOException("the connection ended", e); }
    }

    public void Dispose()
    {
        try { socket.Shutdown(SocketShutdown.Both); }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        socket.Dispose();
    }
}

/// <summary>What one computer looking for another said about itself.</summary>
internal sealed class Found
{
    public string Name = "", System = "", Address = "";
    public int Port;
    public string? Want;
    public double At;
}

/// <summary>Looks for computers being connected at this moment and agrees with one. `tell` hears what happens.</summary>
internal sealed partial class Pairing
{
    public const int Guesses = 4;
    public double ListenAfter = 8; // a PC listens only when nobody was found: Windows then asks whether it may

    internal readonly Links Links;
    internal Action<JsonObject> Tell;
    private readonly int _find;
    public string Id { get; set; }
    public string Name { get; set; }
    private readonly string _certificate;
    internal Dictionary<string, Found> Seen = new(StringComparer.Ordinal);
    private string? _want;
    public int Port { get; private set; }
    public string? Typed;
    internal bool Busy;
    internal readonly Dictionary<string, int> Callers = new(StringComparer.Ordinal); // that have not said anything yet
    internal TaskCompletionSource<bool>? Verdict;
    internal readonly TaskCompletionSource Done = Line.New();
    public int Tries { get; private set; }
    public bool Over { get; private set; }
    /// <summary>The number that shows now.</summary>
    internal string? Number;
    private JsonArray _shown = [];
    private readonly List<Socket> _sockets = [];
    private Socket? _server;
    private CancellationTokenSource _stop = new();
    private readonly List<Task> _tasks = [];
    private bool _toldOld; // once: it is not counted as a guess, so a stranger could repeat it

    public Pairing(Links links, Action<JsonObject> tell, int find = Link.Find)
    {
        Links = links;
        Tell = tell;
        _find = find;
        var data = links.Change(_ => { });
        Id = data["id"].Str()!;
        _certificate = data["cert"].Str()!;
        Name = LinkHooks.Now.ComputerName();
    }

    // ---- finding each other ------------------------------------------------------------------

    private byte[] Here(bool say)
    {
        var said = new JsonObject
        {
            ["shiftbar"] = 1, ["id"] = Id, ["name"] = Name, ["system"] = Link.SystemName(), ["port"] = Port, ["want"] = _want,
        };
        if (say) said["say"] = 1;
        return Encoding.UTF8.GetBytes(PyJson.Dumps(said));
    }

    private void Start(Func<Task> work)
    {
        async Task Guarded()
        {
            try { await work(); }
            catch (OperationCanceledException) { }
        }

        _tasks.Add(Guarded());
    }

    /// <summary>True once connected.</summary>
    public async Task<bool> Run(double limit = 600, CancellationToken cancel = default)
    {
        var known = Link.Living(Links.Read()).SelectMany(p => new[] { p.Key, p.Value["address"].Str() })
            .Where(x => !string.IsNullOrEmpty(x)).Select(x => x!);
        Tell(new JsonObject
        {
            ["looking"] = new JsonObject
            {
                ["name"] = Name, ["at"] = PyJson.Strings(LinkHooks.Now.Addresses().Take(2)), ["known"] = PyJson.Strings(known),
            },
        });
        using var linked = cancel.Register(() => _stop.Cancel());
        foreach (var sock in await Task.Run(LinkHooks.Now.Callers))
        {
            _sockets.Add(sock);
            Start(() => Hear(sock));
        }
        try
        {
            if (!Sys.IsWindows) Listen();
            Start(Look);
            using var late = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            await Task.WhenAny(Done.Task, Task.Delay(TimeSpan.FromSeconds(limit), late.Token));
            late.Cancel();
            if (Done.Task.IsCompleted) return !Over;
            cancel.ThrowIfCancellationRequested();
            Tell(new JsonObject { ["failed"] = "No computer was connected in ten minutes." });
            return false;
        }
        finally
        {
            _stop.Cancel();
            _server?.Dispose();
            await Task.WhenAny(Task.WhenAll(_tasks.ToList()), Task.Delay(TimeSpan.FromSeconds(5)));
            foreach (var sock in _sockets) sock.Dispose();
        }
    }

    internal void Listen()
    {
        if (Port != 0) return;
        try
        {
            var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            server.Bind(new IPEndPoint(LinkHooks.Now.Listen, 0));
            server.Listen(100);
            _server = server;
            Port = ((IPEndPoint)server.LocalEndPoint!).Port;
            Start(() => Accept(server));
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.EnableBroadcast = true;
            try { sock.Bind(new IPEndPoint(LinkHooks.Now.Listen, _find)); }
            catch (SocketException)
            {
                sock.Dispose();
                return;
            }
            _sockets.Add(sock);
            Start(() => Hear(sock));
        }
        catch (SocketException) { }
    }

    internal async Task Accept(Socket server)
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket client;
            try { client = await server.AcceptAsync(_stop.Token); }
            catch (SocketException) { continue; }
            catch (ObjectDisposedException) { return; }
            Start(() => Called(client));
        }
    }

    private async Task Look()
    {
        var began = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var question = Here(true);
            foreach (var sock in _sockets.ToList())
                foreach (var to in Typed is null ? new[] { "255.255.255.255" } : ["255.255.255.255", Typed])
                {
                    try { await sock.SendToAsync(question, SocketFlags.None, new IPEndPoint(IPAddress.Parse(to), _find), _stop.Token); }
                    catch (Exception e) when (e is SocketException or FormatException or ObjectDisposedException) { }
                }
            var now = began.Elapsed.TotalSeconds;
            foreach (var gone in Seen.Where(p => Sys.Monotonic() - p.Value.At >= 6).Select(p => p.Key).ToList()) Seen.Remove(gone);
            Show();
            if (Port == 0 && Seen.Count == 0 && now > ListenAfter) Listen();
            foreach (var (peer, found) in Seen.ToList())
                if (peer == _want || found.Want == Id)
                    if (MineToDial(peer, found) && !Busy)
                    {
                        Start(() => Calls(peer, found.Address, found.Port));
                        break;
                    }
            await Task.Delay(1000, _stop.Token);
        }
    }

    private bool MineToDial(string peer, Found found)
    {
        if (found.Port == 0) return false;
        if (Port == 0) return true;
        var mine = Link.SystemName() != "Windows";
        var theirs = found.System != "Windows";
        return mine != theirs ? !mine : string.CompareOrdinal(Id, peer) < 0;
    }

    internal void Show()
    {
        if (Number is not null) return; // the person is comparing it: nobody new takes its place
        var found = PyJson.Arr(Seen.OrderBy(p => p.Value.Name, CodePointOrder.Instance).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => (JsonNode?)new JsonObject { ["id"] = p.Key, ["name"] = p.Value.Name, ["system"] = p.Value.System, ["at"] = p.Value.Address }).ToList());
        if (PyJson.Same(found, _shown)) return;
        _shown = found;
        Tell(new JsonObject { ["found"] = found.DeepClone() });
    }

    [GeneratedRegex(@"^[0-9a-f]{16}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Ids();

    private static string Known(JsonNode? system) => system.Str() is "Windows" or "macOS" or "Linux" ? system.Str()! : "";

    private async Task Hear(Socket sock)
    {
        var buffer = new byte[1024];
        while (true)
        {
            JsonObject? said;
            IPEndPoint from;
            try
            {
                var got = await sock.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                from = (IPEndPoint)got.RemoteEndPoint;
                said = PyJson.Parse(Encoding.UTF8.GetString(buffer, 0, got.ReceivedBytes)) as JsonObject;
            }
            catch (ValueError) { continue; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) // Windows tells of an unreachable port here
            {
                await Task.Delay(100, _stop.Token);
                continue;
            }
            if (said is null) continue;
            var address = from.Address.ToString();
            var peer = said["id"].Str();
            if (said["shiftbar"].Num() != 1 || peer is null || !Ids().IsMatch(peer) || peer == Id || !Link.Near(address)) continue;
            if (!Seen.ContainsKey(peer) && Seen.Count >= 20) continue;
            var fresh = !Seen.ContainsKey(peer);
            var port = said["port"].Int();
            var name = Link.Tidy(said["name"]);
            Seen[peer] = new Found
            {
                Name = name.Length > 0 ? name : "A computer", System = Known(said["system"]), Address = address,
                Port = port is > 0 and < 65536 ? (int)port.Value : 0, Want = said["want"].Str(), At = Sys.Monotonic(),
            };
            if (fresh) Show(); // anything else shows at the next look, however often it is said
            if (said["say"].Truthy())
            {
                try { await sock.SendToAsync(Here(false), SocketFlags.None, from, _stop.Token); }
                catch (SocketException) { }
            }
        }
    }

    // ---- agreeing ----------------------------------------------------------------------------

    public void Pick(string peer) => _want = peer;

    /// <summary>A yes is to the number the person saw: should another connection have taken its place since, it is to nothing.</summary>
    public void Answer(bool yes, string? number = null)
    {
        if (Verdict is { Task.IsCompleted: false } && (!yes || number == Number)) Verdict.TrySetResult(yes);
    }

    private async Task<JsonObject> Me()
    {
        var git = await Task.Run(() => Sys.IsWindows ? Link.Shell() is not null : Sys.World.Processes.Which("git") is not null);
        return new JsonObject
        {
            ["v"] = Link.Version, ["id"] = Id, ["name"] = Name, ["system"] = Link.SystemName(), ["cores"] = Turns.CpuCount(), ["git"] = git,
            ["cert"] = _certificate,
        };
    }

    private static byte[] Json(JsonObject what) => Encoding.UTF8.GetBytes(PyJson.Dumps(what) + "\n");

    private static async Task<(JsonObject Said, byte[] Raw)> HearLine(PairingLine line, double wait, CancellationToken stop)
    {
        var raw = await line.ReadLine(wait, stop);
        JsonNode? said;
        try { said = PyJson.Parse(new UTF8Encoding(false, true).GetString(raw)); }
        catch (Exception e) when (e is ValueError or DecoderFallbackException) { said = null; }
        return said is JsonObject o ? (o, raw) : throw new Refused("that computer said something it should not");
    }

    private const string Wrong = "that computer said something it should not";

    /// <summary>Why the other computer's version will not do; null when it does.</summary>
    private static string? Outdated(JsonObject other)
    {
        var version = other["v"].Num() ?? 1;
        if (version == Link.Version) return null;
        return version < Link.Version
            ? "The other computer has an older Shiftbar. Update Shiftbar on it, then connect again."
            : "The other computer has a newer Shiftbar. Update Shiftbar on this one, then connect again.";
    }

    /// <summary>The SHA-256 of the certificate the other computer sent.</summary>
    private static byte[] Printed(JsonObject other)
    {
        try
        {
            var der = Convert.FromBase64String(other["cert"].Str() ?? throw new FormatException());
            // a stranger's bytes: only ever a plain certificate, never a container of keys
            if (X509Certificate2.GetCertContentType(der) != X509ContentType.Cert) throw new FormatException();
            using var certificate = new X509Certificate2(der);
            if (!certificate.RawData.AsSpan().SequenceEqual(der)) throw new FormatException();
            return SHA256.HashData(der);
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { throw new Refused(Wrong); }
    }

    private static byte[] Public(JsonObject said)
    {
        try { return Convert.FromHexString(said["pub"].Str() ?? "?"); }
        catch (FormatException) { throw new Refused(Wrong); }
    }

    /// <summary>Dials the computer that listens.</summary>
    internal async Task Calls(string peer, string address, int port)
    {
        if (Busy) return;
        Busy = true;
        var tried = false;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var line = new PairingLine(socket);
        try
        {
            try
            {
                using var soon = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                soon.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Parse(address), port), soon.Token);
            }
            catch (Exception e) when (e is SocketException or FormatException || (e is OperationCanceledException && !_stop.IsCancellationRequested))
            {
                return; // tried again while it is wanted
            }
            try
            {
                var (secret, pub) = Link.Dh();
                var third = Json(new JsonObject { ["pub"] = Convert.ToHexString(pub).ToLowerInvariant(), ["nonce"] = Nonce() });
                var me = await Me();
                me["promise"] = LinkHooks.Now.Promise(third);
                var first = Json(me);
                await line.Write(first);
                var (other, second) = await HearLine(line, 10, _stop.Token);
                if (Outdated(other) is { } old) throw new Refused(old);
                tried = true;
                await line.Write(third);
                if (other["id"].Str() != peer) throw new Refused(Wrong);
                var said = new[] { first, second, third, SHA256.HashData(Convert.FromBase64String(_certificate)), Printed(other) };
                await Settle(line, other, Link.Agree(secret, Public(other), said), Convert.ToHexString(Printed(other)).ToLowerInvariant(),
                    dials: true, address, other["link"].Int());
            }
            catch (Exception why) when (why is not OperationCanceledException && !Errors.IsFlow(why)) // whatever it sent, the person is told that it ended
            {
                Fail(why, tried);
            }
        }
        finally { Busy = false; }
    }

    private static string Nonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>Somebody dialled this computer.</summary>
    internal async Task Called(Socket socket)
    {
        using var line = new PairingLine(socket);
        var address = ((IPEndPoint)socket.RemoteEndPoint!).Address.ToString();
        if (Busy || !Link.Near(address) || Done.Task.IsCompleted || Callers.GetValueOrDefault(address) >= 3 || Callers.Values.Sum() >= 24) return;
        Callers[address] = Callers.GetValueOrDefault(address) + 1;
        JsonObject other;
        byte[] first;
        try { (other, first) = await HearLine(line, 10, _stop.Token); }
        catch (Exception e) when (e is IOException or TimeoutException or Refused) { return; }
        finally
        {
            if (--Callers[address] <= 0) Callers.Remove(address);
        }
        if (Busy || Done.Task.IsCompleted) return;
        Busy = true;
        var met = false;
        var tried = false;
        try
        {
            var id = other["id"].Str() ?? "";
            if (!Ids().IsMatch(id) || id == Id) return;
            if (Outdated(other) is { } old)
            {
                if (!_toldOld) Tell(new JsonObject { ["failed"] = old });
                _toldOld = true;
                return;
            }
            var (secret, pub) = Link.Dh();
            var me = await Me();
            me["link"] = LinkHooks.Now.Ports[0];
            me["pub"] = Convert.ToHexString(pub).ToLowerInvariant();
            me["nonce"] = Nonce();
            var second = Json(me);
            await line.Write(second);
            tried = true;
            var (opened, third) = await HearLine(line, 10, _stop.Token);
            if (!Link.Same(other["promise"], LinkHooks.Now.Promise(third))) throw new Refused(Wrong);
            var theirs = Public(opened);
            met = true;
            var said = new[] { first, second, third, Printed(other), SHA256.HashData(Convert.FromBase64String(_certificate)) };
            await Settle(line, other, Link.Agree(secret, theirs, said), Convert.ToHexString(Printed(other)).ToLowerInvariant(),
                dials: false, address, null);
        }
        catch (Exception why) when (why is not OperationCanceledException && !Errors.IsFlow(why))
        {
            Fail(why, tried, quiet: !met);
        }
        finally { Busy = false; }
    }

    /// <summary>`tried`: it had what it needs to know the number, so this was one guess in a million. A few are bad luck; more are
    /// somebody guessing, and it ends.</summary>
    private void Fail(Exception why, bool tried, bool quiet = false)
    {
        Tries += tried ? 1 : 0;
        if (Tries >= Guesses)
        {
            Over = true;
            Done.TrySetResult();
            Tell(new JsonObject { ["failed"] = "Something on this network keeps breaking in. Try again on a network you trust." });
            return;
        }
        if (quiet) return;
        _want = null;
        Tell(new JsonObject { ["failed"] = why is Refused ? why.Message : "The other computer stopped. Try again." });
    }

    /// <summary>Shows the number, and keeps the certificate once the person said on both computers that it is the same.</summary>
    private async Task Settle(PairingLine line, JsonObject other, (string Number, byte[] Key, byte[] Proof) agreed, string certificate,
        bool dials, string address, long? port)
    {
        var (number, key, proof) = agreed;
        var name = Link.Tidy(other["name"]) is { Length: > 0 } given ? given : "A computer";
        Verdict = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Number = number;
        Tell(new JsonObject { ["number"] = number, ["name"] = name });
        using var enough = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var heard = HearLine(line, 180, enough.Token);
        try
        {
            var verdict = Verdict.Task;
            await Task.WhenAny(heard, verdict, Task.Delay(180_000, enough.Token));
            _stop.Token.ThrowIfCancellationRequested();
            if (heard.IsFaulted || heard.IsCanceled) throw new Refused($"{name} did not agree.");
            if (!verdict.IsCompleted) await Task.WhenAny(verdict, Task.Delay(180_000, enough.Token));
            _stop.Token.ThrowIfCancellationRequested();
            if (!verdict.IsCompleted || !verdict.Result) throw new Refused("Not connected.");
            var (mine, theirs) = dials ? ("dials", "listens") : ("listens", "dials");
            await line.Write(Json(new JsonObject { ["yes"] = Proof(proof, mine) }));
            if (!heard.IsCompleted) Tell(new JsonObject { ["waiting"] = name });
            JsonObject said;
            try { (said, _) = await heard; }
            catch (Exception e) when (e is IOException or TimeoutException) { throw new Refused($"{name} did not agree."); }
            if (!Link.Same(said["yes"], Proof(proof, theirs))) throw new Refused("The numbers did not match.");
        }
        finally
        {
            enough.Cancel();
            _ = heard.ContinueWith(t => t.Exception, TaskScheduler.Default);
            Verdict = null;
            Number = null;
        }
        var cores = other["cores"].Int();
        var about = new JsonObject
        {
            ["name"] = name, ["system"] = Known(other["system"]), ["cores"] = cores is > 0 and < 4096 ? cores.Value : 1,
        };
        var link = new JsonObject
        {
            ["cert"] = certificate,
            ["key"] = Convert.ToHexString(key).ToLowerInvariant(), // only to find each other again, see Service.Answers
            ["dials"] = dials, ["address"] = address, ["port"] = port is > 0 and < 65536 ? port.Value : Link.Ports[0],
            ["about"] = about.DeepClone(),
        };
        var id = other["id"].Str()!;
        Links.Change(d => (d["links"] as JsonObject)![id] = link);
        var done = new JsonObject { ["id"] = id };
        foreach (var (k, v) in about) done[k] = v?.DeepClone();
        done["git"] = !(other["git"].Bool() is false);
        Tell(new JsonObject { ["done"] = done });
        Done.TrySetResult();
    }

    private static string Proof(byte[] proof, string what) =>
        Convert.ToHexString(HMACSHA256.HashData(proof, Encoding.UTF8.GetBytes(what))).ToLowerInvariant();
}

internal static partial class Link
{
    // RFC 3526, group 15 (3072 bits), with 2.
    public static readonly BigInteger Prime = BigInteger.Parse("0"
        + "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD"
        + "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED"
        + "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F"
        + "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B"
        + "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510"
        + "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7"
        + "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C"
        + "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF",
        System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture);

    private static byte[] Wide(BigInteger value)
    {
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var wide = new byte[384];
        bytes.CopyTo(wide, 384 - bytes.Length);
        return wide;
    }

    public static (BigInteger Secret, byte[] Public) Dh()
    {
        var random = RandomNumberGenerator.GetBytes(64);
        random[0] |= 0x80;
        var secret = new BigInteger(random, isUnsigned: true, isBigEndian: true);
        return (secret, Wide(BigInteger.ModPow(2, secret, Prime)));
    }

    /// <summary>(the six digits, the secret for finding each other, what proves a yes) from the shared secret and every byte exchanged.</summary>
    public static (string Number, byte[] Key, byte[] Proof) Agree(BigInteger secret, byte[] theirs, IReadOnlyList<byte[]> said)
    {
        var y = new BigInteger(theirs, isUnsigned: true, isBigEndian: true);
        if (theirs.Length != 384 || !(y > 1 && y < Prime - 1)) throw new Refused("that computer said something it should not");
        var everything = new MemoryStream();
        everything.Write("shiftbar link 2"u8);
        var length = new byte[4];
        foreach (var message in said)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, (uint)message.Length);
            everything.Write(length);
            everything.Write(message);
        }
        var root = HMACSHA256.HashData(SHA256.HashData(everything.ToArray()), Wide(BigInteger.ModPow(y, secret, Prime)));
        byte[] Of(string what) => HMACSHA256.HashData(root, Encoding.UTF8.GetBytes(what));
        var digits = ((int)(new BigInteger(Of("number"), isUnsigned: true, isBigEndian: true) % 1_000_000)).ToString("000000", System.Globalization.CultureInfo.InvariantCulture);
        return ($"{digits[..3]} {digits[3..]}", Of("key"), Of("yes"));
    }

    /// <summary>Of the very bytes sent later, which the number is made of: were it only of their meaning, spaces could be tried until
    /// two numbers match.</summary>
    public static string Promise(byte[] third) =>
        Convert.ToHexString(SHA256.HashData([.. "shiftbar promise"u8, .. third])).ToLowerInvariant();

    /// <summary>commands: lines of JSON as they come, null at the end (then it stops). True once connected.</summary>
    public static bool Pair(string baseDir, Action<JsonObject> tell, Func<string?> commands)
    {
        var world = Sys.World;
        try
        {
            return Loop.Run(async loop =>
            {
                var pairing = new Pairing(new Links(baseDir), tell);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(world.Interrupt.Token);
                var running = pairing.Run(cancel: stop.Token);

                void Obey(JsonObject? said)
                {
                    if (said is null) stop.Cancel();
                    else if (said["pick"].Str() is { } peer) pairing.Pick(peer);
                    else if (said["yes"].Bool() is { } yes) pairing.Answer(yes, said["number"].Str());
                    else if (said["at"].Str() is { } at && Near(at.Trim())) pairing.Typed = at.Trim();
                }

                new Thread(() =>
                {
                    try
                    {
                        while (commands() is { } line)
                            if (PyJson.ParseObject(line) is { } said) loop.Post(_ =>
                            {
                                try { Obey(said); }
                                catch (ObjectDisposedException) { } // over
                            }, null);
                    }
                    catch (Exception e) when (Errors.IsOs(e) || e is ObjectDisposedException) { }
                    loop.Post(_ =>
                    {
                        try { Obey(null); }
                        catch (ObjectDisposedException) { }
                    }, null);
                }) { IsBackground = true }.Start();

                try { return await running; }
                catch (OperationCanceledException) { return pairing.Done.Task.IsCompleted; }
            });
        }
        catch (Exception e) when (e is KeyboardInterrupt or LockError) { return false; }
    }
}
