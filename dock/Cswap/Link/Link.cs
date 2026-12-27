// link.py: connecting two computers that have Shiftbar, and running a command over that connection, without
// SSH: no password, no administrator, nothing to set up.
//
// Pairing (`cswap machines connect` on both, or the button in both apps): they find each other on the local
// network and agree on a secret (Diffie-Hellman, with the first side's part committed to before the other's
// is known). Both then show the same six digits, made from everything that was said, their certificates among
// it. Someone in between would have to guess them, with one try. Only when the person says on both that the
// numbers are the same is the other's certificate kept.
//
// Afterwards every connection is mutual TLS with those two certificates (LinkLine.cs). One side listens, on
// the local network only, the other dials; a Windows PC dials a Mac, so that neither has to open its
// firewall. The dialling side keeps spare connections open, over which the listening one can ask it to run
// something too. What is asked for runs as the person, like over SSH: a computer is connected only with
// another of one's own.
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Cswap;

internal sealed class Refused(string message) : ClaudeSwitchError(message)
{
    public override string PyName => "Refused";
}

/// <summary>The seams of the line between computers.</summary>
internal sealed class LinkHooks
{
    public int[] Ports = [.. Link.Ports];
    /// <summary>Where this computer listens: its networks (the limits and Near decide who is heard).</summary>
    public IPAddress Listen = IPAddress.Any;
    public Func<List<string>> Addresses = Link.Addresses;
    /// <summary>Asks the system what this computer's name stands for; the last answer and who is asking now.</summary>
    public Func<IPAddress[]> ByName = () => Dns.GetHostAddresses(Dns.GetHostName(), AddressFamily.InterNetwork);
    public volatile string[] Named = [];
    public Thread? Naming;
    public Func<List<Socket>> Callers = Link.Callers;
    public Func<string> ComputerName = Link.ComputerName;
    public Func<byte[], string> Promise = Link.Promise;
    /// <summary>Takes the place of reaching a computer (Python's link._reached).</summary>
    public Func<Links, string, JsonObject, Task<Line>>? Reached;

    public static LinkHooks Now => Sys.World.Local<LinkHooks>();
}

/// <summary>asyncio.run: everything a module does between its awaits happens on one thread, so none of it races.</summary>
internal sealed class Loop : SynchronizationContext
{
    private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

    public override void Post(SendOrPostCallback d, object? state)
    {
        try { _queue.Add((d, state)); }
        catch (InvalidOperationException) { } // the loop is over
    }

    public static T Run<T>(Func<Loop, Task<T>> work)
    {
        var before = Current;
        var loop = new Loop();
        SetSynchronizationContext(loop);
        try
        {
            var task = work(loop);
            task.ContinueWith(_ => loop._queue.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in loop._queue.GetConsumingEnumerable()) callback(state);
            return task.GetAwaiter().GetResult();
        }
        finally { SetSynchronizationContext(before); }
    }

    public static void Run(Func<Task> work) => Run(async _ =>
    {
        await work();
        return 0;
    });
}

/// <summary>links.json: this computer's own name and certificate on the line, and each other one's. Only the person's account can
/// read it.</summary>
internal sealed class Links
{
    public string FilePath { get; }
    public string Base { get; }

    public Links(string baseDir)
    {
        Base = baseDir;
        FilePath = Paths.Join(baseDir, "links.json");
    }

    public JsonObject Read()
    {
        foreach (var wait in new double?[] { 0.05, 0.2, null })
        {
            try { return PyJson.Parse(FsUtil.ReadText(FilePath)) as JsonObject ?? new JsonObject(); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return new JsonObject(); }
            catch (Exception e) when (Errors.IsOs(e) || e is ValueError)
            {
                if (wait is null) throw new ClaudeSwitchError("the list of connected computers cannot be read");
                Sys.Sleep(wait.Value);
            }
        }
        return new JsonObject();
    }

    private static string Token(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();

    /// <summary>Locked read-modify-write; returns the data.</summary>
    public JsonObject Change(Action<JsonObject> how)
    {
        FsUtil.MakeDirs(Paths.Parent(FilePath));
        using var held = new FileLock(Path.ChangeExtension(FilePath, ".lock")).Enter();
        var data = Read();
        var before = PyJson.Dumps(data);
        data.SetDefault("id", Token(8));
        data.SetDefault("local", Token(32));
        data.SetDefault("links", new JsonObject());
        if (data["cert"].Str() is null || data["private"].Str() is null)
        {
            var (certificate, secret) = LinkIdentity.Create();
            data["cert"] = certificate;
            data["private"] = secret;
        }
        how(data);
        if (PyJson.Dumps(data) != before) FsUtil.AtomicWriteText(FilePath, PyJson.Dumps(data, indent: 1, ensureAscii: false));
        return data;
    }

    public JsonObject? Get(string peer) => Link.Living(Read()).GetValueOrDefault(peer);

    public void Forget(string peer) => Change(d => (d["links"] as JsonObject)!.Remove(peer));

    /// <summary>From here on its certificate opens nothing here; it is kept only until the other computer was told.</summary>
    public bool End(string peer)
    {
        var found = Get(peer) is not null;
        if (found)
            Change(d =>
            {
                if (d["links"].Get(peer) is JsonObject link) link["gone"] = (long)Sys.Time();
            });
        return found;
    }

    /// <summary>Forgets one that was told, or whatever a stop in between left behind.</summary>
    public void Ended(string? peer = null)
    {
        bool Over(string p, JsonNode? link)
        {
            if (link is not JsonObject o || !o.ContainsKey("gone")) return false;
            var age = Sys.Time() - (o["gone"].Num() ?? 0);
            return p == peer || !(age >= 0 && age < 60);
        }

        if ((Read()["links"] as JsonObject)?.Any(p => Over(p.Key, p.Value)) != true) return;
        Change(d =>
        {
            var links = (d["links"] as JsonObject)!;
            foreach (var p in links.Where(p => Over(p.Key, p.Value)).Select(p => p.Key).ToList()) links.Remove(p);
        });
    }
}

/// <summary>Listens for and dials the connected computers: runs while Shiftbar does (`cswap machines watch`).</summary>
internal sealed class Service
{
    private readonly Links _links;
    private readonly Action<string> _forgotten;
    private readonly CancellationTokenSource _stop = new();
    internal readonly Dictionary<string, List<Line>> Spare = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _came = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _tasks = [];
    private readonly Dictionary<string, CancellationTokenSource> _diallers = new(StringComparer.Ordinal);
    internal List<Socket> Listeners = [];
    private int _open;
    /// <summary>Where each connected computer last came from.</summary>
    internal readonly Dictionary<string, string> Places = new(StringComparer.Ordinal);
    /// <summary>Connections of other computers that have not shown their certificate yet.</summary>
    internal readonly Dictionary<string, int> Met = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<CancellationTokenSource>> _atWork = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
    private LinkIdentity? _mine;

    public Service(Links links, Action<string>? forgotten = null)
    {
        _links = links;
        _forgotten = forgotten ?? (_ => { });
    }

    /// <summary>In a thread of its own, for as long as the process.</summary>
    public Thread Start()
    {
        var thread = new Thread(() => Loop.Run(() => Run(_stop.Token))) { IsBackground = true, Name = "links" };
        thread.Start();
        return thread;
    }

    public void Stop() => _stop.Cancel();

    private LinkIdentity Mine(JsonObject data)
    {
        if (_mine is not null) return _mine;
        if (data["cert"].Str() is null) data = _links.Change(_ => { });
        return _mine = LinkIdentity.Open(_links.Base, data);
    }

    private void Start(Func<Task> work)
    {
        async Task Guarded()
        {
            try { await work(); }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException or TimeoutException) { }
            catch (Exception e) when (!Errors.IsFlow(e)) { Sys.PrintErr($"links: {Errors.PyName(e)}"); }
        }

        var task = Guarded();
        _tasks.Add(task);
        _tasks.RemoveWhere(t => t.IsCompleted);
    }

    public async Task Run(CancellationToken stop)
    {
        using var linked = stop.Register(() => _stop.Cancel());
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    _links.Ended();
                    Follow(_links.Read());
                }
                catch (Exception e) when (e is ClaudeSwitchError || Errors.IsOs(e) || e is SocketException) { }
                await Task.Delay(2000, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            await Shut();
        }
    }

    private async Task Shut()
    {
        _stop.Cancel();
        foreach (var each in Listeners) each.Dispose();
        Listeners = [];
        foreach (var line in Spare.Values.SelectMany(l => l).ToList()) line.Abort();
        Spare.Clear();
        await Task.WhenAny(Task.WhenAll(_tasks.ToList()), Task.Delay(TimeSpan.FromSeconds(10)));
        _mine?.Dispose();
        _mine = null;
    }

    /// <summary>Listens while someone dials here, and dials whom this computer dials.</summary>
    internal void Follow(JsonObject data)
    {
        var links = Link.Living(data);
        foreach (var gone in _diallers.Keys.Where(p => !(links.TryGetValue(p, out var l) && l["dials"].Truthy())).ToList())
        {
            _diallers.Remove(gone, out var dialler);
            dialler!.Cancel();
        }
        // Removed, or connected anew under another certificate: whatever still goes on with it ends.
        bool Changed(string p) => !links.TryGetValue(p, out var link) || _keys.GetValueOrDefault(p, Cert(link)) != Cert(link);
        foreach (var gone in Spare.Keys.Concat(_atWork.Keys).Concat(_diallers.Keys).Distinct().Where(Changed).ToList())
        {
            // while it is being removed, one of its connections tells it so
            if (links.ContainsKey(gone) || !data["links"].Has(gone))
                if (Spare.Remove(gone, out var lines))
                    foreach (var line in lines) line.Close();
            if (_atWork.Remove(gone, out var work))
                foreach (var each in work) each.Cancel();
            if (_diallers.Remove(gone, out var dialler)) dialler.Cancel();
        }
        _keys.Clear();
        foreach (var (peer, link) in links) _keys[peer] = Cert(link);
        foreach (var peer in Places.Keys.Where(p => !links.ContainsKey(p)).ToList()) Places.Remove(peer);
        foreach (var (peer, link) in links)
        {
            if (!link["dials"].Truthy() || Cert(link).Length == 0 || _diallers.ContainsKey(peer)) continue;
            var dialler = _diallers[peer] = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            for (var i = 0; i < Link.Spares; i++) Start(() => StandBy(peer, dialler.Token));
        }
        // also for one that is being removed: `machines remove` tells it so through here
        var listens = data["links"] is JsonObject known && known.Any(l => !l.Value["dials"].Truthy() && Cert(l.Value as JsonObject ?? []).Length > 0);
        if (listens && Listeners.Count == 0) Listen();
        else if (!listens && Listeners.Count > 0)
        {
            foreach (var each in Listeners) each.Dispose();
            Listeners = [];
        }
    }

    private static string Cert(JsonObject link) => link["cert"].Str() ?? "";

    // ---- listening --------------------------------------------------------------------------

    private void Listen()
    {
        Mine(_links.Read());
        foreach (var port in LinkHooks.Now.Ports)
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (OperatingSystem.IsWindows()) sock.ExclusiveAddressUse = true;
                sock.Bind(new IPEndPoint(LinkHooks.Now.Listen, port));
                sock.Listen(32);
            }
            catch (SocketException)
            {
                sock.Dispose();
                continue;
            }
            Socket? found = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp); // answers "where are you now?", see Seek
            try { found.Bind(new IPEndPoint(LinkHooks.Now.Listen, port)); }
            catch (SocketException)
            {
                found.Dispose();
                found = null;
            }
            try { _links.Change(d => d["port"] = port); }
            catch // tried again at the next look
            {
                sock.Dispose();
                found?.Dispose();
                throw;
            }
            Listeners = found is null ? [sock] : [sock, found];
            Start(() => Accept(sock));
            if (found is not null) Start(() => Answer(found, port));
            return;
        }
    }

    private async Task Accept(Socket listener)
    {
        while (Listeners.Contains(listener))
        {
            Socket sock;
            try { sock = await listener.AcceptAsync(_stop.Token); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                if (!Listeners.Contains(listener)) return;
                await Task.Delay(500, _stop.Token);
                continue;
            }
            var address = ((IPEndPoint)sock.RemoteEndPoint!).Address;
            var text = address.ToString();
            if (!Link.Near(text) || Crowded(text, IPAddress.IsLoopback(address)) || _open >= (IPAddress.IsLoopback(address) ? 2 * Link.Most : Link.Most))
            {
                sock.Dispose();
                continue;
            }
            Start(() => Greet(sock, text, IPAddress.IsLoopback(address)));
        }
    }

    internal bool Crowded(string address, bool here) =>
        here ? Met.GetValueOrDefault("here") >= 32
            : Met.GetValueOrDefault(address) >= 6 || (Met.Values.Sum() - Met.GetValueOrDefault("here") >= 24 && !Places.ContainsValue(address));

    private async Task Greet(Socket sock, string address, bool here)
    {
        var who = here ? "here" : address;
        Met[who] = Met.GetValueOrDefault(who) + 1;
        (Line Line, string Who)? met;
        try { met = await Known(sock, here); }
        finally
        {
            if (--Met[who] <= 0) Met.Remove(who); // forgets those at none
        }
        if (met is not { } known) return;
        var (line, peer) = known;
        if (!here) Places[peer] = address; // strangers cannot take its place
        _open++;
        using var stopped = _stop.Token.Register(line.Abort);
        try
        {
            var asked = await line.Ask().WaitAsync(TimeSpan.FromSeconds(10));
            if (peer == "local") await Between(line, asked);
            else if (asked["spare"].Truthy()) await Keep(peer, line);
            else await Serve(peer, line, asked);
        }
        finally
        {
            _open--;
            line.Close();
        }
    }

    private async Task<(Line Line, string Who)?> Known(Socket sock, bool here)
    {
        JsonObject data;
        LinkIdentity mine;
        try
        {
            data = _links.Read();
            mine = Mine(data);
        }
        catch (ClaudeSwitchError)
        {
            sock.Dispose();
            return null;
        }
        var links = Link.Living(data);
        return await Line.Welcome(sock, mine, shown =>
        {
            if (here && shown == mine.Fingerprint) return "local";
            return links.FirstOrDefault(l => Cert(l.Value) == shown && !l.Value["dials"].Truthy()).Key;
        });
    }

    /// <summary>A connection the other computer holds ready, asked now and then whether it is still there.</summary>
    private async Task Keep(string peer, Line line)
    {
        line.Taken = Line.New();
        if (!Spare.TryGetValue(peer, out var spare)) Spare[peer] = spare = [];
        spare.Add(line);
        Came(peer).TrySetResult();
        try
        {
            while (!line.Taken.Task.IsCompleted)
            {
                await line.Lock.WaitAsync(_stop.Token);
                try
                {
                    if (line.Taken.Task.IsCompleted) break;
                    await line.Send(Line.Ping);
                    if ((await line.Next().WaitAsync(TimeSpan.FromSeconds(10))).Kind != Line.Ping) return;
                }
                finally { line.Lock.Release(); }
                await Task.WhenAny(line.Taken.Task, Task.Delay(15000, _stop.Token));
                _stop.Token.ThrowIfCancellationRequested();
            }
            await line.Over.Task.WaitAsync(_stop.Token);
        }
        catch (Exception e) when (e is IOException or TimeoutException) { }
        finally
        {
            if (Spare.TryGetValue(peer, out var left)) left.Remove(line);
        }
    }

    private TaskCompletionSource Came(string peer) => _came.TryGetValue(peer, out var came) ? came : _came[peer] = Line.New();

    private async Task<Line?> Take(string peer, double wait = 6)
    {
        var until = System.Diagnostics.Stopwatch.StartNew();
        while (wait - until.Elapsed.TotalSeconds is var left and > 0)
        {
            while (Spare.TryGetValue(peer, out var spare) && spare.Count > 0)
            {
                var line = spare[0];
                spare.RemoveAt(0);
                await line.Lock.WaitAsync(_stop.Token);
                line.Over = Line.New();
                line.Taken.TrySetResult();
                line.Lock.Release();
                if (!line.Gone) return line;
                line.Over.TrySetResult();
            }
            _came[peer] = Line.New();
            await Task.WhenAny(_came[peer].Task, Task.Delay(TimeSpan.FromSeconds(left), _stop.Token));
            _stop.Token.ThrowIfCancellationRequested();
        }
        return null;
    }

    /// <summary>A program here wants a computer that dials: over one of the connections that one holds ready.</summary>
    private async Task Between(Line line, JsonObject asked)
    {
        var peer = asked["to"].Str() ?? PyCompat.Repr(asked["to"]);
        var other = _links.Read()["links"].Has(peer) ? await Take(peer) : null;
        if (other is null)
        {
            await line.Send(Line.Why, "it is not connected right now"u8.ToArray());
            return;
        }
        try
        {
            var passed = new JsonObject();
            foreach (var (k, v) in asked)
                if (k != "to") passed[k] = v?.DeepClone();
            await other.Tell(passed);

            static async Task Pour(Line a, Line b)
            {
                try
                {
                    while (await a.Next() is var (kind, data) && kind != 0) await b.Send(kind, data);
                }
                catch (IOException) { }
            }

            await Task.WhenAny(Pour(line, other), Pour(other, line)).WaitAsync(_stop.Token);
        }
        finally
        {
            other.Over.TrySetResult();
            other.Close();
        }
    }

    private async Task Serve(string peer, Line line, JsonObject asked)
    {
        var now = _links.Get(peer);
        if (now is null || Cert(now) != line.Key) return; // removed since this connection was opened
        var forgotten = false;
        void Forget()
        {
            if (forgotten || !asked["forget"].Truthy()) return;
            forgotten = true;
            _links.Forget(peer);
            _forgotten(peer);
        }

        if (asked["cmd"].Str() is null)
        {
            if (!asked["forget"].Truthy()) return;
            Forget();
            await line.Send(Line.Exit, new byte[4]);
        }
        else
        {
            using var removed = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            if (!_atWork.TryGetValue(peer, out var work)) _atWork[peer] = work = [];
            work.Add(removed);
            try { await Link.RunHere(line, asked, removed.Token, Forget); }
            finally
            {
                Forget(); // also when the last command did not end, or could not start
                if (_atWork.TryGetValue(peer, out var still)) still.Remove(removed);
            }
        }
    }

    /// <summary>
    /// Tells a connected computer that looks for this one where it is. Whoever asks shows that it has the
    /// secret of the pairing, and so does the answer; to everyone else both are noise that is another each time.
    /// </summary>
    internal async Task Answer(Socket sock, int port)
    {
        var buffer = new byte[512];
        while (Listeners.Contains(sock))
        {
            try
            {
                var got = await sock.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                var from = (IPEndPoint)got.RemoteEndPoint;
                foreach (var reply in Answers(buffer.AsSpan(0, got.ReceivedBytes).ToArray(), from.Address.ToString(), port))
                    await sock.SendToAsync(reply, SocketFlags.None, from, _stop.Token);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException)
            {
                if (!Listeners.Contains(sock)) return;
                await Task.Delay(500, _stop.Token);
            }
        }
    }

    /// <summary>What is said back to one question heard from an address.</summary>
    internal List<byte[]> Answers(byte[] data, string address, int port)
    {
        var replies = new List<byte[]>();
        try
        {
            if (PyJson.Parse(Encoding.UTF8.GetString(data)) is not JsonObject asked) return replies;
            var known = _links.Read();
            var once = asked["seek"].Str();
            if (!Link.Near(address) || once is null || once.Length != 32) return replies;
            foreach (var link in Link.Living(known).Values)
                if (link["key"].Str() is { } key && Link.Same(asked["by"], Link.Sign(key, "seek", once)))
                    replies.Add(Encoding.UTF8.GetBytes(PyJson.Dumps(new JsonObject { ["here"] = once, ["port"] = port, ["by"] = Link.Sign(key, "here", once, port) })));
        }
        catch (Exception e) when (e is ValueError or ClaudeSwitchError or FormatException) { }
        return replies;
    }

    // ---- dialling ---------------------------------------------------------------------------

    /// <summary>Holds one connection ready for the other computer to use; the next one as soon as it does.</summary>
    private async Task StandBy(string peer, CancellationToken stop)
    {
        var pause = 2;
        while (!stop.IsCancellationRequested)
        {
            Line? line = null;
            var handed = false;
            try
            {
                line = await Link.Call(_links, peer, Mine(_links.Read())).WaitAsync(stop);
                using var stopped = stop.Register(line.Abort);
                await line.Tell(new JsonObject { ["spare"] = true });
                while (true)
                {
                    var (kind, data) = await line.Next().WaitAsync(TimeSpan.FromSeconds(60), stop);
                    if (kind == Line.Ping)
                    {
                        pause = 2;
                        await line.Send(Line.Ping);
                    }
                    else if (kind == Line.Open)
                    {
                        var asked = PyJson.Parse(Encoding.UTF8.GetString(data)) as JsonObject ?? new JsonObject();
                        var taken = line;
                        handed = true;
                        Start(() => Do(peer, taken, asked));
                        break;
                    }
                    else break;
                }
            }
            catch (Exception e) when (!Errors.IsFlow(e) && e is not OperationCanceledException) { } // whatever came, the next one is held ready all the same
            finally
            {
                if (!handed) line?.Close();
            }
            if (line is not null && !handed)
            {
                await Task.Delay(pause * 1000, stop);
                pause = Math.Min(30, pause * 2);
            }
            else if (line is null) await Task.Delay(100, stop);
        }
    }

    private async Task Do(string peer, Line line, JsonObject asked)
    {
        using var stopped = _stop.Token.Register(line.Abort);
        try { await Serve(peer, line, asked); }
        finally { line.Close(); }
    }
}

internal static partial class Link
{
    /// <summary>The line between connected computers; the next where another person of this computer has the first.</summary>
    public static readonly int[] Ports = [48731, 48733, 48735];
    public const int Find = 48732; // where computers being connected look for each other
    public const int Spares = 2;
    public const int Most = 64; // connections at a time
    public const int Version = 2; // of the pairing: 2 pins certificates, 1 agreed on a shared TLS key

    [GeneratedRegex(@"^link-([0-9a-f]{16})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Peer();

    public static string HostOf(string peer) => "link-" + peer;

    public static string? PeerOf(string host) => Peer().Match(host) is { Success: true } m ? m.Groups[1].Value : null;

    // ipaddress's private IPv4 networks, their two exceptions, and 100.64.0.0/10 (a private VPN)
    private static readonly (uint Net, int Bits)[] NearNets =
    [
        Net(0, 0, 0, 0, 8), Net(10, 0, 0, 0, 8), Net(127, 0, 0, 0, 8), Net(169, 254, 0, 0, 16), Net(172, 16, 0, 0, 12), Net(192, 0, 0, 0, 24),
        Net(192, 0, 0, 170, 31), Net(192, 0, 2, 0, 24), Net(192, 168, 0, 0, 16), Net(198, 18, 0, 0, 15), Net(198, 51, 100, 0, 24),
        Net(203, 0, 113, 0, 24), Net(240, 0, 0, 0, 4), Net(100, 64, 0, 0, 10),
    ];

    private static (uint, int) Net(byte a, byte b, byte c, byte d, int bits) => (((uint)a << 24) | ((uint)b << 16) | ((uint)c << 8) | d, bits);

    [GeneratedRegex(@"^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]{0,2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Dotted();

    /// <summary>On this computer or its own network (a private VPN counts), not from the internet.</summary>
    public static bool Near(string address)
    {
        if (Dotted().Match(address) is not { Success: true } m) return false;
        uint ip = 0;
        for (var i = 1; i <= 4; i++)
        {
            var part = uint.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture);
            if (part > 255) return false;
            ip = (ip << 8) | part;
        }
        if (ip is 0xC0000009 or 0xC000000A) return false;
        return NearNets.Any(n => (ip >> (32 - n.Bits)) == (n.Net >> (32 - n.Bits)));
    }

    public static string SystemName() => Sys.IsWindows ? "Windows" : Sys.IsMac ? "macOS" : "Linux";

    public static string ComputerName()
    {
        var name = "";
        if (Sys.IsMac)
        {
            try { name = Sys.World.Processes.Run(new ProcessSpec("scutil", "--get", "ComputerName") { Input = "", TimeoutS = 5 }).Stdout; }
            catch (Exception e) when (Errors.IsOs(e) || e is ProcessTimeout) { }
        }
        if (Tidy(name) is { Length: > 0 } given) return given;
        try { name = Dns.GetHostName().Split('.')[0]; }
        catch (SocketException) { name = ""; }
        return Tidy(name) is { Length: > 0 } own ? own : SystemName();
    }

    private static bool Printable(Rune r) => r.Value == ' ' || Rune.GetUnicodeCategory(r) is not
        (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or
         UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or
         UnicodeCategory.SpaceSeparator);

    private static string Shown(string text) => string.Concat(text.EnumerateRunes().Select(r => Printable(r) ? r.ToString() : " "));

    /// <summary>A name from elsewhere, fit to be shown.</summary>
    public static string Tidy(string name) =>
        Turns.Cut(string.Join(' ', Shown(name).Split(' ', StringSplitOptions.RemoveEmptyEntries)), 40);

    public static string Tidy(JsonNode? name) => Tidy(name.Str() ?? PyCompat.Repr(name));

    public static string TidyLine(byte[] data) => Turns.Cut(Shown(Encoding.UTF8.GetString(data)), 200);

    /// <summary>What the system says this computer's name stands for. Where nobody on the network answers that, it takes many
    /// seconds: then what it said before.</summary>
    private static string[] ByName()
    {
        var hooks = LinkHooks.Now;
        Thread naming;
        lock (hooks)
        {
            if (hooks.Naming is not { IsAlive: true })
            {
                hooks.Naming = new Thread(() =>
                {
                    try { hooks.Named = [.. hooks.ByName().Select(a => a.ToString())]; }
                    catch (Exception e) when (e is SocketException or ArgumentException) { }
                }) { IsBackground = true };
                hooks.Naming.Start();
            }
            naming = hooks.Naming;
        }
        naming.Join(300);
        return hooks.Named;
    }

    /// <summary>This computer's own addresses, on its networks; the one its traffic takes first.</summary>
    public static List<string> Addresses()
    {
        var found = new List<string>();
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("192.0.2.1", 9); // sends nothing: it only asks which way it would go
            found.Add(((IPEndPoint)s.LocalEndPoint!).Address.ToString());
        }
        catch (SocketException) { }
        found.AddRange(ByName());
        return [.. found.Distinct().Where(a => Near(a) && !a.StartsWith("127.", StringComparison.Ordinal))];
    }

    /// <summary>The connected computers, without any that is being removed.</summary>
    public static Dictionary<string, JsonObject> Living(JsonObject data)
    {
        var living = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (peer, link) in data["links"] as JsonObject ?? new JsonObject())
            if (link is JsonObject o && !o.ContainsKey("gone")) living[peer] = o;
        return living;
    }

    /// <summary>Raw bytes to standard error.</summary>
    internal static Stream ErrorBytes() => TurnsHooks.Now.Inside ? new TextStream(Sys.Err) : Console.OpenStandardError();

    private sealed class TextStream(TextWriter to) : Stream
    {
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
        public override void Write(byte[] buffer, int offset, int count)
        {
            var chars = new char[count + 4];
            to.Write(new string(chars, 0, _decoder.GetChars(buffer, offset, count, chars, 0)));
        }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int which);

    /// <summary>
    /// Writes a line to standard output and says whether its reader is gone. .NET's own console streams stay
    /// silent about that, and `machines watch` must end with whoever reads it.
    /// </summary>
    internal static Func<string, bool> ReaderGone()
    {
        if (TurnsHooks.Now.Inside || Sys.StdoutTty)
            return text =>
            {
                Sys.Out.Write(text);
                Sys.Out.Flush();
                return false;
            };
        var handle = OperatingSystem.IsWindows() ? GetStdHandle(-11) : new IntPtr(1);
        var pipe = new FileStream(new SafeFileHandle(handle, ownsHandle: false), FileAccess.Write, 1);
        var windows = Sys.IsWindows;
        return text =>
        {
            try
            {
                pipe.Write(Encoding.UTF8.GetBytes(windows ? text.Replace("\n", "\r\n") : text));
                pipe.Flush();
                return false;
            }
            catch (IOException) { return true; }
        };
    }

    // ---- running what is asked for ----------------------------------------------------------

    /// <summary>A POSIX shell: on Windows the one that comes with Git.</summary>
    public static string? Shell()
    {
        if (!Sys.IsWindows) return "/bin/sh";
        var git = Sys.World.Processes.Which("git");
        if (git is null) return null;
        try
        {
            // Its input is never ours: a program that starts while another thread waits for ours would wait as well.
            var said = Sys.World.Processes.Run(new ProcessSpec(git, "--exec-path") { Input = "", TimeoutS = 10, NoWindow = true }).Stdout.Trim();
            for (var up = Paths.Parent(said); ; up = Paths.Parent(up))
            {
                if (File.Exists(Paths.Join(up, "bin", "sh.exe")) && Directory.Exists(Paths.Join(up, "usr", "bin")))
                    return Paths.Join(up, "bin", "sh.exe");
                if (Paths.Parent(up) == up) break;
            }
        }
        catch (Exception e) when (Errors.IsOs(e) || e is ProcessTimeout) { }
        return null;
    }

    /// <summary>The person's own environment, without what this program or an agent added for itself.</summary>
    public static Dictionary<string, string> Environment()
    {
        string[] own = ["SHIFTBAR_", "CLAUDE", "CODEX_", "ANTIGRAVITY_", "GROK_", "_PYI", "PYTHON", "RESOURCEPATH"];
        var env = new Dictionary<string, string>(Sys.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var (k, v) in Sys.World.Env)
            if (!own.Any(p => k.ToUpperInvariant().StartsWith(p, StringComparison.Ordinal))) env[k] = v;
        if (!Sys.IsWindows)
            env["PATH"] = string.Join(Path.PathSeparator, env.GetValueOrDefault("PATH", "/usr/bin:/bin:/usr/sbin:/sbin")
                .Split(Path.PathSeparator).Concat(["/usr/local/bin", "/opt/homebrew/bin"]).Distinct());
        return env;
    }

    /// <summary>While a check of another computer runs here, this one does not fall asleep (macOS: caffeinate, in the script itself).</summary>
    private static class Awake
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Reason
        {
            public uint Version, Flags;
            [MarshalAs(UnmanagedType.LPWStr)] public string Text;
        }

        [DllImport("kernel32.dll")] private static extern IntPtr PowerCreateRequest(ref Reason reason);
        [DllImport("kernel32.dll")] private static extern bool PowerSetRequest(IntPtr request, int kind);
        [DllImport("kernel32.dll")] private static extern bool PowerClearRequest(IntPtr request, int kind);

        private static readonly object Gate = new();
        private static int _running;
        private static IntPtr _request;

        public static void Count(int change)
        {
            if (!OperatingSystem.IsWindows()) return;
            lock (Gate)
            {
                _running += change;
                if (_request == IntPtr.Zero)
                {
                    var reason = new Reason { Version = 0, Flags = 1, Text = "Shiftbar runs a check for your other computer" };
                    _request = PowerCreateRequest(ref reason);
                }
                if (_running > 0) PowerSetRequest(_request, 1); // PowerRequestSystemRequired
                else PowerClearRequest(_request, 1);
            }
        }
    }

    private static Child StartShell(string shell, string command)
    {
        var env = Environment();
        if (OperatingSystem.IsWindows())
            return Spawn.Suspended([shell, "-c", command], env, Sys.Home, Turns.JobOfHandle);
        return Spawn.Posix([shell, "-c", command], env, Sys.Home, pipeIn: true, pipeOut: true, pipeErr: true);
    }

    /// <summary>
    /// Runs a command for the other computer and passes its input and output along. When the other one goes (or
    /// <paramref name="removed"/> fires), so does it. <paramref name="then"/> is done before the other one hears of the end.
    /// </summary>
    public static async Task RunHere(Line line, JsonObject asked, CancellationToken removed = default, Action? then = null)
    {
        var shell = await Task.Run(Shell);
        if (shell is null)
        {
            await line.Send(Line.Why, "it has no Git; install it there first"u8.ToArray());
            return;
        }
        var command = asked["cmd"].Truthy() ? asked["cmd"].Str() ?? PyCompat.Repr(asked["cmd"]) : "";
        var child = StartShell(shell, command);
        var sent = new int[2]; // frames passed on; how many are on their way
        var over = false;

        async Task Feed()
        {
            try
            {
                while (true)
                {
                    var (kind, data) = await line.Next();
                    if (kind == Line.In)
                        await Task.Run(() =>
                        {
                            child.Stdin!.Write(data);
                            child.Stdin.Flush();
                        });
                    else if (kind == Line.End) child.Stdin!.Dispose();
                    else if (kind == 0) return;
                }
            }
            catch (Exception e) when (Errors.IsOs(e) || e is ObjectDisposedException or NotSupportedException) // it reads no more
            {
                while ((await line.Next()).Kind != 0) { }
            }
        }

        Task PassOn(Stream stream, int kind) => Task.Factory.StartNew(() =>
        {
            var data = new byte[65536];
            try
            {
                int n;
                while ((n = stream.Read(data, 0, data.Length)) > 0 && !Volatile.Read(ref over))
                {
                    Interlocked.Increment(ref sent[1]);
                    try { line.Send(kind, data[..n]).GetAwaiter().GetResult(); }
                    finally
                    {
                        Interlocked.Increment(ref sent[0]);
                        Interlocked.Decrement(ref sent[1]);
                    }
                }
            }
            catch (Exception e) when (Errors.IsOs(e) || e is ObjectDisposedException) { }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        // Ends when the other computer is gone, also while it is not read from (a command that takes no input).
        async Task Alive()
        {
            try
            {
                while (!line.Closing && !Volatile.Read(ref over))
                {
                    await Task.Delay(5000);
                    if (Volatile.Read(ref over)) return;
                    await line.Send(Line.Ping);
                }
            }
            catch (IOException) { }
        }

        var awake = asked["awake"].Truthy();
        try
        {
            var listening = Feed();
            var telling = Task.WhenAll(PassOn(child.Stdout!, Line.Out), PassOn(child.Stderr!, Line.Err));
            Task ended = child.Exited;
            var living = Alive();
            if (awake) Awake.Count(1);
            var cancelled = Task.Delay(Timeout.Infinite, removed);
            await Task.WhenAny(listening, living, ended, cancelled);
            removed.ThrowIfCancellationRequested();
            if (!ended.IsCompleted) // the other side is gone: the script's own end first, then the hard one
            {
                try { child.Stdin!.Dispose(); }
                catch (IOException) { }
                await Task.WhenAny(ended, Task.Delay(8000, removed));
                return;
            }
            while (true) // all it said is passed on, however slow the line; something it left behind may still hold them, though
            {
                var before = Volatile.Read(ref sent[0]);
                await Task.WhenAny(telling, Task.Delay(3000, removed));
                removed.ThrowIfCancellationRequested();
                if (telling.IsCompleted || living.IsCompleted || (Volatile.Read(ref sent[0]) == before && Volatile.Read(ref sent[1]) == 0)) break;
            }
            var code = child.Exited.Result;
            var status = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(status, code >= 0 || OperatingSystem.IsWindows() ? code : 128 - code);
            then?.Invoke();
            try { await line.Send(Line.Exit, status); }
            catch (IOException) { }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Volatile.Write(ref over, true);
            if (awake) Awake.Count(-1);
            await EndChild(child);
        }
    }

    private static async Task EndChild(Child child)
    {
        if (OperatingSystem.IsWindows())
        {
            child.Release?.Invoke(); // closing the job takes with it whatever it started
            if (!child.HasExited) child.Kill();
        }
        else if (!child.HasExited)
        {
            foreach (var (signal, wait) in new[] { (Spawn.SigTerm, 5), (Spawn.SigKill, 2) })
            {
                Spawn.SignalGroup(child.Id, signal);
                if (await Task.WhenAny(child.Exited, Task.Delay(wait * 1000)) == child.Exited) break;
            }
        }
        child.Dispose();
    }

    // ---- reaching a connected computer ------------------------------------------------------

    /// <summary>A connection to a computer this one dials; where its address is another by now, it is looked for.</summary>
    internal static async Task<Line> Call(Links links, string peer, LinkIdentity mine)
    {
        var data = links.Read();
        var link = data["links"].Get(peer) as JsonObject ?? throw new Refused("it is no longer connected");
        var theirs = link["cert"].Str() ?? throw new Refused(Older);
        var address = link["address"].Str() ?? "";
        var port = (int)(link["port"].Int() ?? 0);
        try { return await Line.Dial(address, port, mine, theirs); }
        catch (Exception wrong) when (wrong is IOException or TimeoutException or SocketException or ArgumentException)
        {
            var places = link["key"].Str() is { } key ? await Seek(key) : [];
            foreach (var (at, door) in places)
            {
                if (at == address && door == port) continue;
                try
                {
                    var line = await Line.Dial(at, door, mine, theirs);
                    links.Change(d =>
                    {
                        if (d["links"].Get(peer) is JsonObject found)
                        {
                            found["address"] = at;
                            found["port"] = door;
                        }
                    });
                    return line;
                }
                catch (Exception e) when (e is IOException or TimeoutException or SocketException or ArgumentException) { }
            }
            throw new IOException("it did not answer", wrong);
        }
    }

    private const string Older = "it was connected by an older Shiftbar; connect the two computers again";

    /// <summary>One socket for each network this computer is on: a broadcast leaves by one of them only.</summary>
    public static List<Socket> Callers()
    {
        var sockets = new List<Socket>();
        foreach (var address in new[] { "" }.Concat(LinkHooks.Now.Addresses()))
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                sock.EnableBroadcast = true;
                sock.Bind(new IPEndPoint(address.Length == 0 ? IPAddress.Any : IPAddress.Parse(address), 0));
                sockets.Add(sock);
            }
            catch (Exception e) when (e is SocketException or FormatException) { sock.Dispose(); }
        }
        return sockets;
    }

    public static string Sign(string key, params object[] what) =>
        Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(key),
            Encoding.UTF8.GetBytes(string.Join('|', new[] { "shiftbar" }.Concat(what.Select(w => Convert.ToString(w, CultureInfo.InvariantCulture)!))))))
            .ToLowerInvariant();

    public static bool Same(JsonNode? a, string b) =>
        a.Str() is { } text && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(b));

    /// <summary>Where the computer that has this secret says it is.</summary>
    public static async Task<List<(string Address, int Port)>> Seek(string key, double wait = 1.5)
    {
        var found = new List<(string, int)>();
        var once = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var sockets = await Task.Run(LinkHooks.Now.Callers);
        using var done = new CancellationTokenSource();

        async Task Hear(Socket sock)
        {
            var buffer = new byte[512];
            while (!done.IsCancellationRequested)
            {
                try
                {
                    var got = await sock.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), done.Token);
                    var from = ((IPEndPoint)got.RemoteEndPoint).Address.ToString();
                    if (PyJson.Parse(Encoding.UTF8.GetString(buffer, 0, got.ReceivedBytes)) is JsonObject said && said["port"].Int() is { } port
                        && port > 0 && port < 65536 && Near(from) && found.Count < 4 && Same(said["by"], Sign(key, "here", once, port)))
                        found.Add((from, (int)port));
                }
                catch (ValueError) { }
                catch (SocketException) { await Task.Delay(200, done.Token); }
                catch (ObjectDisposedException) { return; }
            }
        }

        var hearing = sockets.Select(Hear).ToList();
        try
        {
            var question = Encoding.UTF8.GetBytes(PyJson.Dumps(new JsonObject { ["seek"] = once, ["by"] = Sign(key, "seek", once) }));
            for (var i = 0; i < 3; i++)
            {
                foreach (var sock in sockets)
                    foreach (var port in LinkHooks.Now.Ports)
                    {
                        try { await sock.SendToAsync(question, SocketFlags.None, new IPEndPoint(IPAddress.Broadcast, port)); }
                        catch (SocketException) { }
                    }
                await Task.Delay(TimeSpan.FromSeconds(wait / 3));
                if (found.Count > 0) break;
            }
        }
        finally
        {
            done.Cancel();
            try { await Task.WhenAll(hearing); }
            catch (OperationCanceledException) { }
            foreach (var sock in sockets) sock.Dispose();
        }
        return [.. found.Distinct()];
    }

    /// <summary>A line on which `asked` has been said to the computer: dialled by us, or over the local service.</summary>
    internal static async Task<Line> Reached(Links links, string peer, JsonObject asked, LinkIdentity mine)
    {
        if (LinkHooks.Now.Reached is { } instead) return await instead(links, peer, asked);
        var data = links.Read();
        var link = data["links"].Get(peer) as JsonObject ?? throw new Refused("it is no longer connected");
        if (link["cert"].Str() is null) throw new Refused(Older);
        if (link["dials"].Truthy())
        {
            var called = await Call(links, peer, mine);
            await called.Tell(asked);
            return called;
        }
        Line line;
        try { line = await Line.Dial("127.0.0.1", data["port"].Truthy() ? (int)data["port"].Int()!.Value : LinkHooks.Now.Ports[0], mine, mine.Fingerprint); }
        catch (Exception wrong) when (wrong is IOException or TimeoutException or SocketException)
        {
            throw new Refused("Shiftbar is not running on this computer");
        }
        var said = new JsonObject { ["to"] = peer };
        foreach (var (k, v) in asked) said[k] = v?.DeepClone();
        await line.Tell(said);
        return line;
    }

    private static LinkIdentity Mine(Links links)
    {
        var data = links.Read();
        if (data["cert"].Str() is null) data = links.Change(_ => { });
        return LinkIdentity.Open(links.Base, data);
    }

    private static async Task<int> Ask(Links links, string peer, string command, bool awake)
    {
        if (links.Get(peer) is null) throw new Refused("it is no longer connected");
        using var mine = Mine(links);
        var line = await Reached(links, peer, new JsonObject { ["cmd"] = command, ["awake"] = awake }, mine);
        var world = Sys.World;
        var input = world.InBytes();
        var output = world.OutBytes();
        var errors = ErrorBytes();

        new Thread(() =>
        {
            var data = new byte[65536];
            while (true)
            {
                int n;
                try { n = input.Read(data, 0, data.Length); }
                catch (Exception e) when (Errors.IsOs(e) || e is ObjectDisposedException) { n = 0; }
                try { (n > 0 ? line.Send(Line.In, data[..n]) : line.Send(Line.End)).GetAwaiter().GetResult(); }
                catch (IOException) { return; } // over
                if (n <= 0) return;
            }
        }) { IsBackground = true }.Start();

        try
        {
            while (true)
            {
                var (kind, data) = await line.Next().WaitAsync(world.Interrupt.Token);
                switch (kind)
                {
                    case Line.Out or Line.Err:
                        var to = kind == Line.Out ? output : errors;
                        await Task.Run(() =>
                        {
                            to.Write(data);
                            to.Flush();
                        });
                        break;
                    case Line.Exit when data.Length == 4:
                        return BinaryPrimitives.ReadInt32BigEndian(data);
                    case Line.Why:
                        Sys.PrintErr(TidyLine(data));
                        return 255;
                    case Line.Ping:
                        break;
                    case 0:
                        Sys.PrintErr("the connection ended");
                        return 255;
                }
            }
        }
        finally { line.Close(); }
    }

    /// <summary>As `ssh host cmd`, for a connected computer.</summary>
    public static int Reach(string baseDir, string host, string cmd, bool awake = false)
    {
        try { return Loop.Run(_ => Ask(new Links(baseDir), PeerOf(host) ?? "", cmd, awake)); }
        catch (Exception e) when (e is KeyboardInterrupt || (e is OperationCanceledException && Sys.World.Interrupt.IsCancellationRequested)) { return 130; }
        catch (Exception why) when (why is ClaudeSwitchError or TimeoutException or SocketException || Errors.IsOs(why))
        {
            Sys.PrintErr(why.Message.Length > 0 ? why.Message : "it did not answer");
            return 255;
        }
    }

    /// <summary>
    /// Ends the connection on both computers, here first: nothing the other one does or leaves undone keeps it.
    /// <paramref name="last"/> is run there before it forgets this one, both over one connection: there may be only one left, and
    /// from here on no other is let in. False when that did not work.
    /// </summary>
    public static bool Forget(string baseDir, string host, string? last = null)
    {
        var links = new Links(baseDir);
        var peer = PeerOf(host) ?? "";
        links.End(peer);

        async Task<bool> Tell(double wait, JsonObject what)
        {
            LinkIdentity? mine = null;
            Line? line = null;

            async Task<bool> Go()
            {
                mine = Mine(links);
                line = await Reached(links, peer, what, mine);
                while (true)
                {
                    var (kind, data) = await line.Next();
                    if (kind is 0 or Line.Exit) return kind == Line.Exit && data.AsSpan().SequenceEqual(new byte[4]);
                }
            }

            try { return await Go().WaitAsync(TimeSpan.FromSeconds(wait)); }
            catch (Exception e) when (e is TimeoutException or ClaudeSwitchError or SocketException || Errors.IsOs(e)) { return false; }
            finally
            {
                line?.Close();
                mine?.Dispose();
            }
        }

        var what = new JsonObject { ["forget"] = true };
        if (last is not null) what["cmd"] = last;
        try { return Loop.Run(_ => Tell(last is null ? 10 : 30, what)); }
        finally { links.Ended(peer); }
    }
}
