// tests/test_link.py: connecting two computers and what runs over the line, both ends on this one. Every name
// and key here is made up, and nothing leaves the loopback address.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Cswap.Tests;

/// <summary>Two computers connected: `pc` dials `mac`.</summary>
internal sealed class TwoComputers : IDisposable
{
    public RealHome Real { get; } = new();
    public TestHome Home => Real.Home;
    public Links Pc { get; }
    public Links Mac { get; }
    public string A { get; }
    public string B { get; }
    public int Port { get; } = RealHome.FreePort();

    public TwoComputers()
    {
        LinkHooks.Now.Ports = [Port];
        Pc = new Links(Real.Folder("pc"));
        Mac = new Links(Real.Folder("mac"));
        var pc = Pc.Change(_ => { });
        var mac = Mac.Change(_ => { });
        (A, B) = (pc["id"].Str()!, mac["id"].Str()!);
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        Pc.Change(d => ((JsonObject)d["links"]!)[B] = Link_(Print(mac), key, dials: true));
        Mac.Change(d => ((JsonObject)d["links"]!)[A] = Link_(Print(pc), key, dials: false));
    }

    public static string Print(JsonObject data) =>
        Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(data["cert"].Str()!))).ToLowerInvariant();

    private JsonObject Link_(string certificate, string key, bool dials) =>
        new() { ["cert"] = certificate, ["key"] = key, ["dials"] = dials, ["address"] = "127.0.0.1", ["port"] = Port };

    public static LinkIdentity Mine(Links links) => LinkIdentity.Open(links.Base, links.Read());

    private Service? _listening;

    /// <summary>Waits until the computer that dials holds this many connections ready at the other one.</summary>
    public async Task Ready(int lines = 1)
    {
        for (var i = 0; i < 400 && !(_listening!.Spare.TryGetValue(A, out var held) && held.Count >= lines); i++) await Task.Delay(50);
        Assert.True(_listening!.Spare.TryGetValue(A, out var ready) && ready.Count >= lines, "no connection is held ready");
    }

    /// <summary>Both computers' services while `what` runs.</summary>
    public T Together<T>(Func<Task<T>> what)
    {
        Service[] services = [_listening = new(Mac), new(Pc)];
        // the listening one first, as in one event loop: a dialler that comes too early looks around for a while
        var listening = services[0].Start();
        for (var i = 0; i < 500 && services[0].Listeners.Count == 0; i++) Thread.Sleep(10);
        Thread[] threads = [listening, services[1].Start()];
        try
        {
            return Loop.Run(async _ =>
            {
                await Task.Delay(300);
                return await what().WaitAsync(TimeSpan.FromSeconds(60));
            });
        }
        finally
        {
            foreach (var service in services) service.Stop();
            foreach (var thread in threads) Assert.True(thread.Join(30000), "a service did not end");
        }
    }

    public void Together(Func<Task> what) => Together(async () =>
    {
        await what();
        return true;
    });

    public static async Task<Line> Reached(Links links, string peer, JsonObject asked)
    {
        using var mine = Mine(links);
        return await Link.Reached(links, peer, asked, mine);
    }

    /// <summary>(standard output, standard error, exit code or the reason).</summary>
    public static async Task<(byte[] Out, byte[] Err, object Code)> Said(Links links, string peer, string command, byte[]? feed = null, bool end = true)
    {
        var line = await Reached(links, peer, new JsonObject { ["cmd"] = command });
        if (feed is not null) await line.Send(Line.In, feed);
        if (end) await line.Send(Line.End);
        var got = new[] { new MemoryStream(), new MemoryStream(), new MemoryStream(), new MemoryStream() };
        while (await line.Next().WaitAsync(TimeSpan.FromSeconds(20)) is var (kind, data) && kind != 0)
        {
            var at = kind switch { Line.Out => 0, Line.Err => 1, Line.Exit => 2, Line.Why => 3, _ => -1 };
            if (at >= 0) got[at].Write(data);
            if (kind is Line.Exit or Line.Why) break;
        }
        line.Close();
        object code = got[2].Length > 0 ? (int)new BigInteger(got[2].ToArray(), isUnsigned: true, isBigEndian: true) : Encoding.UTF8.GetString(got[3].ToArray());
        // Every Git bash that runs shares one /tmp, that of the first: here the folder of another test, which may be gone by now.
        var errors = Encoding.UTF8.GetString(got[1].ToArray()).Replace("bash.exe: warning: could not find /tmp, please create!\n", "");
        return (got[0].ToArray(), Encoding.UTF8.GetBytes(errors), code);
    }

    public void Dispose()
    {
        var keys = new[] { Pc, Mac }.SelectMany(l => Directory.Exists(Paths.Join(l.Base, "link-keys"))
            ? Directory.GetFiles(Paths.Join(l.Base, "link-keys")) : []).ToList();
        Real.Dispose();
        Assert.True(keys.Count == 0, "keys were left in the key store: " + string.Join(", ", keys.Select(Path.GetFileName)));
    }
}

public class LinkTests
{
    private static string Posix(string path) => path.Replace('\\', '/');

    [Fact]
    public void EachRunsWhatTheOtherAsksForWithItsInputOutputAndExitCode()
    {
        using var two = new TwoComputers();
        two.Together(async () =>
        {
            // the last ones over connections the pc holds ready, more than there are at once
            foreach (var (links, peer) in new[] { (two.Pc, two.B), (two.Mac, two.A), (two.Mac, two.A), (two.Mac, two.A) })
            {
                var (output, errors, code) = await TwoComputers.Said(links, peer, "cat; echo wrong >&2; exit 7", "hello\n"u8.ToArray());
                Assert.Equal(("hello\n", "wrong", (object)7), (Encoding.UTF8.GetString(output), Encoding.UTF8.GetString(errors).Trim(), code));
            }
            var big = RandomNumberGenerator.GetBytes(700_000);
            Assert.Equal(big[..600_000], (await TwoComputers.Said(two.Mac, two.A, "cat", big[..600_000])).Out);
        });
    }

    private static async Task Appears(string file)
    {
        for (var i = 0; i < 200 && !File.Exists(file); i++) await Task.Delay(100);
        Assert.True(File.Exists(file), "the command did not start");
    }

    [Fact]
    public void WhenTheAskingEndGoesAwayWhatItStartedIsStopped()
    {
        using var two = new TwoComputers();
        var mark = Posix(Paths.Join(two.Home.Root, "alive"));
        two.Together(async () =>
        {
            var line = await TwoComputers.Reached(two.Mac, two.A, new JsonObject { ["cmd"] = $"while :; do date +%s%N > '{mark}'; sleep 0.2; done" });
            await Appears(mark);
            line.Close();
            await Task.Delay(9500);
            var before = File.GetLastWriteTimeUtc(mark);
            await Task.Delay(1000);
            Assert.Equal(before, File.GetLastWriteTimeUtc(mark));
        });
    }

    private static async Task<bool> Refused(Func<Task<Line>> dial)
    {
        try
        {
            var line = await dial();
            await line.Tell(new JsonObject { ["cmd"] = "echo in" });
            var (kind, _) = await line.Next().WaitAsync(TimeSpan.FromSeconds(15));
            line.Abort();
            return kind == 0;
        }
        catch (IOException) { return true; }
    }

    [Fact]
    public void NobodyWithoutTheCertificateGetsIn()
    {
        using var two = new TwoComputers();
        var other = new Links(two.Real.Folder("stranger"));
        other.Change(_ => { });
        two.Together(async () =>
        {
            using var stranger = TwoComputers.Mine(other);
            using var pc = TwoComputers.Mine(two.Pc);
            using var mac = TwoComputers.Mine(two.Mac);
            Assert.True(await Refused(() => Line.Dial("127.0.0.1", two.Port, stranger, mac.Fingerprint)));
            // the other computer's own certificate is for connecting, the pc is not "this computer" to it
            Assert.True(await Refused(() => Line.Dial("127.0.0.1", two.Port, mac, stranger.Fingerprint)));
            // no certificate at all, and no TLS at all
            using (var client = new TcpClient())
            {
                await client.ConnectAsync(IPAddress.Loopback, two.Port);
                await using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
                var answered = false;
                try
                {
                    await tls.AuthenticateAsClientAsync("shiftbar").WaitAsync(TimeSpan.FromSeconds(12));
                    await tls.WriteAsync((byte[])[1, 0, 0, 0, 16, .. "{\"cmd\":\"echo in\"}"u8.ToArray()[..16]]);
                    answered = await tls.ReadAsync(new byte[100]).AsTask().WaitAsync(TimeSpan.FromSeconds(12)) > 0;
                }
                catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException or System.ComponentModel.Win32Exception) { }
                Assert.False(answered);
            }
            using (var plain = new TcpClient())
            {
                await plain.ConnectAsync(IPAddress.Loopback, two.Port);
                var stream = plain.GetStream();
                await stream.WriteAsync((byte[])[1, 0, 0, 0, 16, .. "{\"cmd\":\"echo in\"}"u8.ToArray()]);
                var reply = new byte[100];
                var n = 0;
                try { n = await stream.ReadAsync(reply).AsTask().WaitAsync(TimeSpan.FromSeconds(12)); }
                catch (IOException) { }
                Assert.DoesNotContain("in", Encoding.Latin1.GetString(reply, 0, n));
            }
            // The other way round: whoever answers in its place has another certificate.
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen();
            var posing = Task.Run(async () => await Line.Welcome(await listener.AcceptAsync(), stranger, _ => "whoever"));
            await Assert.ThrowsAsync<IOException>(() => Line.Dial("127.0.0.1", ((IPEndPoint)listener.LocalEndPoint!).Port, pc, mac.Fingerprint));
            var met = await posing.WaitAsync(TimeSpan.FromSeconds(12));
            if (met is { } m) Assert.Equal(0, (await m.Line.Next().WaitAsync(TimeSpan.FromSeconds(12))).Kind); // TLS 1.3 learns it a moment later
        });
    }

    [Fact]
    public void OnlyThatOneCertificateNotAnotherOfTheSameNameAndKeyOrNot()
    {
        using var two = new TwoComputers();
        two.Together(async () =>
        {
            using var pc = TwoComputers.Mine(two.Pc);
            using var mac = TwoComputers.Mine(two.Mac);
            var line = await Line.Dial("127.0.0.1", two.Port, pc, mac.Fingerprint); // the right one gets in
            await line.Tell(new JsonObject { ["cmd"] = "echo in" });
            await line.Send(Line.End);
            Assert.NotEqual(0, (await line.Next().WaitAsync(TimeSpan.FromSeconds(20))).Kind);
            line.Abort();
            var twin = LinkIdentity.Create(); // the same name and dates, another key
            var copy = new Links(two.Real.Folder("twin"));
            copy.Change(d =>
            {
                d["cert"] = twin.Certificate;
                d["private"] = twin.Private;
            });
            using var other = TwoComputers.Mine(copy);
            Assert.True(await Refused(() => Line.Dial("127.0.0.1", two.Port, other, mac.Fingerprint)));
        });
    }

    [Fact]
    public void RemovingOneEndsItOnBothAndItsCertificateOpensNothingAfter()
    {
        using var two = new TwoComputers();
        two.Together(async () =>
        {
            var line = await TwoComputers.Reached(two.Pc, two.B, new JsonObject { ["forget"] = true });
            Assert.Equal(Line.Exit, (await line.Next().WaitAsync(TimeSpan.FromSeconds(20))).Kind);
            line.Close();
            Assert.Null(two.Mac.Get(two.A));
            using var pc = TwoComputers.Mine(two.Pc);
            using var mac = TwoComputers.Mine(two.Mac);
            await Task.Delay(2500); // the service stops listening: nobody dials here any more
            Assert.True(await Refused(() => Line.Dial("127.0.0.1", two.Port, pc, mac.Fingerprint)));
        });
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.1.4", true)]
    [InlineData("10.0.0.9", true)]
    [InlineData("100.101.2.3", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", false)]
    [InlineData("x", false)]
    public void OnlyThisNetworkIsAnswered(string address, bool near) => Assert.Equal(near, Link.Near(address));

    // ---- pairing

    private sealed class Pairs : IDisposable
    {
        public RealHome Real { get; } = new();
        public Pairing A { get; }
        public Pairing B { get; }
        public List<JsonObject> HeardA { get; } = [];
        public List<JsonObject> HeardB { get; } = [];

        public Pairs(string folder = "")
        {
            A = Make(folder + "a", "Desk PC", HeardA);
            B = Make(folder + "b", "Mac mini", HeardB);
        }

        public Pairing Make(string folder, string name, List<JsonObject> heard) =>
            new(new Links(Real.Folder(folder)), e => heard.Add((JsonObject)e.DeepClone()), find: 0) { Name = name };

        public void Dispose() => Real.Dispose();
    }

    private static (Socket Server, int Port, CancellationTokenSource Stop) Serve(Pairing pairing)
    {
        var server = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        server.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        server.Listen(100);
        var stop = new CancellationTokenSource();

        async Task Accept()
        {
            try
            {
                while (true)
                {
                    var client = await server.AcceptAsync(stop.Token);
                    _ = pairing.Called(client);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        _ = Accept();
        return (server, ((IPEndPoint)server.LocalEndPoint!).Port, stop);
    }

    /// <summary>`a` dials `b`, as after a click; each person's answer.</summary>
    private static async Task Meet(Pairing a, Pairing b, bool first = true, bool second = true)
    {
        var (server, port, stop) = Serve(b);
        var calling = a.Calls(b.Id, "127.0.0.1", port);
        for (var i = 0; i < 300 && !(a.Verdict is not null && b.Verdict is not null) && !calling.IsCompleted; i++) await Task.Delay(20);
        a.Answer(first, a.Number);
        b.Answer(second, b.Number);
        await calling.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(200);
        stop.Cancel();
        server.Dispose();
    }

    private static string Number(List<JsonObject> heard) => heard.First(e => e.ContainsKey("number"))["number"].Str()!;
    private static JsonObject Kept(Pairing p) => (JsonObject)p.Links.Read()["links"]!;

    [Fact]
    public void BothShowTheSameNumberAndKeepEachOthersCertificateOnceBothSaidYes()
    {
        using var p = new Pairs();
        Loop.Run(() => Meet(p.A, p.B));
        Assert.Equal(Number(p.HeardA), Number(p.HeardB));
        Assert.Equal(7, Number(p.HeardA).Length);
        Assert.Equal(["Mac mini", "Desk PC"], new[] { p.HeardA, p.HeardB }.Select(h => h.First(e => e.ContainsKey("number"))["name"].Str()!).ToArray());
        var a = p.A.Links.Get(p.B.Id)!;
        var b = p.B.Links.Get(p.A.Id)!;
        Assert.Equal(a["key"].Str(), b["key"].Str());
        Assert.Equal(64, a["key"].Str()!.Length);
        Assert.Equal((true, false), (a["dials"].Truthy(), b["dials"].Truthy()));
        Assert.Equal(TwoComputers.Print(p.B.Links.Read()), a["cert"].Str());
        Assert.Equal(TwoComputers.Print(p.A.Links.Read()), b["cert"].Str());
        Assert.All(new[] { p.HeardA, p.HeardB }, h => Assert.True(h[^1].ContainsKey("done")));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OneNoAndNeitherKeepsAnything(bool first, bool second)
    {
        using var p = new Pairs();
        Loop.Run(() => Meet(p.A, p.B, first, second));
        Assert.Empty(Kept(p.A));
        Assert.Empty(Kept(p.B));
        Assert.All(new[] { p.HeardA, p.HeardB }, h => Assert.True(h[^1].ContainsKey("failed")));
    }

    [Fact]
    public void SomeoneInBetweenMakesTheNumbersDiffer()
    {
        using var p = new Pairs("x");
        var heard = new List<JsonObject>();
        var posingB = p.Make("ya", "Desk PC", heard);
        var posingA = p.Make("yb", "Mac mini", []);
        (posingB.Id, posingA.Id) = (p.B.Id, p.A.Id); // it shows each the other's name
        Loop.Run(() => Task.WhenAll(Meet(p.A, posingB, false, true), Meet(posingA, p.B, true, false)));
        Assert.NotEqual(Number(p.HeardA), Number(p.HeardB));
        Assert.Empty(Kept(p.A));
        Assert.Empty(Kept(p.B));
    }

    [Fact]
    public void AFirstPartOtherThanThePromisedOneIsRefused()
    {
        using var p = new Pairs();
        var calls = 0;
        LinkHooks.Now.Promise = third => ++calls == 1 ? new string('0', 64) : Link.Promise(third);
        Loop.Run(() => Meet(p.A, p.B));
        Assert.DoesNotContain(p.HeardB, e => e.ContainsKey("number"));
        Assert.Empty(Kept(p.A));
        Assert.Empty(Kept(p.B));
    }

    /// <summary>Dials `b` by hand, as somebody else on the network could; what was promised, and what is then sent.</summary>
    private static async Task Posing(int port, Pairing b, Func<string, string>? third, int version = 2)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, port);
        using var line = new PairingLine(socket);
        var said = PyJson.Dumps(new JsonObject { ["pub"] = Convert.ToHexString(Link.Dh().Public).ToLowerInvariant(), ["nonce"] = new string('0', 64) }) + "\n";
        var mine = new JsonObject
        {
            ["v"] = version, ["id"] = new string('a', 16), ["name"] = "x", ["cert"] = LinkIdentity.Create().Certificate,
            ["promise"] = Link.Promise(Encoding.UTF8.GetBytes(said)),
        };
        await line.Write(Encoding.UTF8.GetBytes(PyJson.Dumps(mine) + "\n"));
        await line.ReadLine(10);
        if (third is not null)
        {
            await line.Write(Encoding.UTF8.GetBytes(third(said)));
            await Task.Delay(200);
        }
    }

    [Fact]
    public void ThePromiseIsOfTheVeryBytesSoNoneCanBeTriedUntilTheNumbersMatch()
    {
        using var p = new Pairs();
        Loop.Run(async () =>
        {
            var (server, port, stop) = Serve(p.B);
            await Posing(port, p.B, t => t.Replace("}", ", \"x\": 7}"));
            await Task.Delay(100);
            await Posing(port, p.B, t => t.Replace(": ", ":  "));
            await Task.Delay(100);
            Assert.DoesNotContain(p.HeardB, e => e.ContainsKey("number"));
            await Posing(port, p.B, t => t);
            Assert.Contains(p.HeardB, e => e.ContainsKey("number"));
            stop.Cancel();
            server.Dispose();
        });
    }

    [Fact]
    public void WhoeverKeepsCallingAndHangingUpEndsIt()
    {
        using var p = new Pairs();
        Loop.Run(async () =>
        {
            var (server, port, stop) = Serve(p.B);
            for (var i = 0; i < Pairing.Guesses + 2; i++)
            {
                try { await Posing(port, p.B, null); }
                catch (Exception e) when (e is IOException or SocketException or TimeoutException) { }
                await Task.Delay(100);
            }
            stop.Cancel();
            server.Dispose();
        });
        Assert.True(p.B.Over && p.B.Done.Task.IsCompleted);
        Assert.Equal(Pairing.Guesses, p.B.Tries);
        Assert.Contains("keeps breaking in", p.HeardB[^1]["failed"].Str());
        Assert.DoesNotContain(p.HeardB, e => e.ContainsKey("number"));
    }

    [Fact]
    public void AnOlderShiftbarIsToldToUpdate()
    {
        using var p = new Pairs();
        Loop.Run(async () =>
        {
            var (server, port, stop) = Serve(p.B);
            try { await Posing(port, p.B, null, version: 1); }
            catch (IOException) { }
            await Task.Delay(200);
            stop.Cancel();
            server.Dispose();
        });
        Assert.Equal("The other computer has an older Shiftbar. Update Shiftbar on it, then connect again.", p.HeardB.Single()["failed"].Str());
        Assert.Equal(0, p.B.Tries);
        Assert.Empty(Kept(p.B));
    }

    [Fact]
    public void AComputerConnectedByTheOlderOneStaysListedAndIsNotReached()
    {
        using var shop = new Shop(repo: false);
        var links = new Links(shop.Base);
        links.Change(d => ((JsonObject)d["links"]!)["0123456789abcdef"] = new JsonObject
        {
            ["key"] = new string('0', 64), ["dials"] = true, ["address"] = "127.0.0.1", ["port"] = 1,
            ["about"] = new JsonObject { ["name"] = "Mac mini", ["cores"] = 12, ["system"] = "macOS" },
        });
        Assert.Single(new Machines(shop.Base).All());
        Assert.Equal(255, Link.Reach(shop.Base, "link-0123456789abcdef", "true"));
        Assert.Contains("connect the two computers again", shop.Home.Stderr);
    }

    [Fact]
    public void AYesToANumberThatNoLongerShowsIsToNothing()
    {
        using var p = new Pairs();
        p.A.Verdict = new TaskCompletionSource<bool>();
        p.A.Number = "111 222";
        p.A.Answer(true, "333 444");
        p.A.Answer(true);
        Assert.False(p.A.Verdict.Task.IsCompleted);
        p.A.Answer(true, "111 222");
        Assert.True(p.A.Verdict.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public void StrangersDoNotKeepOthersOut()
    {
        using var two = new TwoComputers();
        two.Together(async () =>
        {
            var quiet = new List<TcpClient>();
            for (var i = 0; i < 3; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, two.Port);
                quiet.Add(client);
            }
            var service = new Service(two.Mac);
            service.Met["192.168.1.9"] = 6; // one of them has all it may have
            Assert.True(service.Crowded("192.168.1.9", false));
            Assert.False(service.Crowded("192.168.1.10", false));
            var (output, _, _) = await TwoComputers.Said(two.Pc, two.B, "echo hi");
            quiet.ForEach(c => c.Dispose());
            Assert.Equal("hi", Encoding.UTF8.GetString(output).Trim());
        });
    }

    [Fact]
    public void WhereAComputerIsNowIsToldOnlyToWhoHasTheSecret()
    {
        using var two = new TwoComputers();
        var key = two.Pc.Get(two.B)!["key"].Str()!;
        var service = new Service(two.Mac);
        var once = new string('1', 32);
        byte[] Asked(string seek, string by) => Encoding.UTF8.GetBytes(PyJson.Dumps(new JsonObject { ["seek"] = seek, ["by"] = by }));
        Assert.Empty(service.Answers(Asked(once, new string('0', 64)), "127.0.0.1", 7));
        Assert.Empty(service.Answers(Asked(two.B, two.A), "127.0.0.1", 7));
        Assert.Empty(service.Answers(Asked(once, Link.Sign(key, "seek", once)), "8.8.8.8", 7));
        Assert.Empty(service.Answers("not json"u8.ToArray(), "127.0.0.1", 7));
        var reply = PyJson.ParseObject(Encoding.UTF8.GetString(Assert.Single(service.Answers(Asked(once, Link.Sign(key, "seek", once)), "127.0.0.1", 7))));
        Assert.Equal(PyJson.Dumps(new JsonObject { ["here"] = once, ["port"] = 7, ["by"] = Link.Sign(key, "here", once, 7) }), PyJson.Dumps(reply));
    }

    [Fact]
    public void RemovingAComputerStopsWhatItRunsHere()
    {
        using var two = new TwoComputers();
        var mark = Posix(Paths.Join(two.Home.Root, "beat"));
        Assert.True(two.Together(async () =>
        {
            var line = await TwoComputers.Reached(two.Pc, two.B, new JsonObject { ["cmd"] = $"while :; do echo x >> '{mark}'; sleep 0.2; done" });
            await Appears(mark);
            two.Mac.Forget(two.A);
            await Task.Delay(9000); // noticed within two seconds, and given a moment to end by itself
            var size = new FileInfo(mark).Length;
            await Task.Delay(1000);
            line.Close();
            return size == new FileInfo(mark).Length;
        }));
    }

    [Fact]
    public void ACommandThatReadsNothingStillEndsWithWhoAsked()
    {
        using var two = new TwoComputers();
        var mark = Posix(Paths.Join(two.Home.Root, "beat"));
        Assert.True(two.Together(async () =>
        {
            var line = await TwoComputers.Reached(two.Pc, two.B, new JsonObject { ["cmd"] = $"while :; do echo x >> '{mark}'; sleep 0.2; done" });
            await Appears(mark);
            await Task.WhenAny(line.Send(Line.In, new byte[900_000]), Task.Delay(2000));
            line.Abort();
            await Task.Delay(20000);
            var size = new FileInfo(mark).Length;
            await Task.Delay(1000);
            return size == new FileInfo(mark).Length;
        }));
    }

    private sealed class Slow : Line
    {
        public long Got;
        public byte[]? Ended;
        private bool _slept;
        public override bool Closing => false;

        public override async Task<(int Kind, byte[] Data)> Next()
        {
            await Task.Delay(60000);
            return (0, []);
        }

        public override async Task Send(int kind, byte[]? data = null)
        {
            if (kind == Out)
            {
                if (!_slept)
                {
                    _slept = true;
                    await Task.Delay(5000);
                }
                Interlocked.Add(ref Got, data!.Length);
            }
            else if (kind == Exit) Ended = data;
        }
    }

    [Fact]
    public void ASlowLineLosesNothingOfWhatACommandSaid()
    {
        using var real = new RealHome();
        var line = new Slow();
        Loop.Run(() => Link.RunHere(line, new JsonObject { ["cmd"] = "head -c 300000 /dev/zero" }).WaitAsync(TimeSpan.FromSeconds(40)));
        Assert.Equal(300000, line.Got);
        Assert.Equal(new byte[4], line.Ended);
    }

    [Fact]
    public void TheGroupIsASafePrimeAndItsEndsAreRefused()
    {
        Assert.Equal(BigInteger.One, BigInteger.ModPow(2, (Link.Prime - 1) / 2, Link.Prime));
        foreach (var bad in new[] { BigInteger.Zero, BigInteger.One, Link.Prime - 1, Link.Prime })
        {
            var bytes = bad.ToByteArray(isUnsigned: true, isBigEndian: true);
            var wide = new byte[384];
            bytes.CopyTo(wide, 384 - bytes.Length);
            Assert.Throws<Cswap.Refused>(() => Link.Agree(5, wide, [[], [], []]));
        }
    }

    [Fact]
    public void TwoFindEachOtherAndThePcDials()
    {
        using var p = new Pairs();
        var find = RealHome.FreePort(SocketType.Dgram);
        var heard = new[] { new List<JsonObject>(), new List<JsonObject>() };
        LinkHooks.Now.Addresses = () => [];
        var pc = new Pairing(new Links(p.Real.Folder("pc")), e => heard[0].Add((JsonObject)e.DeepClone()), find) { Name = "Desk PC", Typed = "127.0.0.1", ListenAfter = 999 };
        var mac = new Pairing(new Links(p.Real.Folder("mac")), e => heard[1].Add((JsonObject)e.DeepClone()), find) { Name = "Mac mini", ListenAfter = 999 };
        // only the Mac listens here, as on a PC and a Mac: the PC's own run must not start a listener
        p.Real.Home.World.Platform = Platform.Windows;
        Loop.Run(async () =>
        {
            var runs = new[] { pc.Run(30), mac.Run(30) };
            await Task.Delay(200);
            mac.Listen();
            for (var i = 0; i < 100 && !(mac.Seen.ContainsKey(pc.Id) && pc.Seen.ContainsKey(mac.Id)); i++) await Task.Delay(50);
            mac.Pick(pc.Id); // clicked on the Mac: the PC, which cannot be dialled, dials
            for (var i = 0; i < 200 && !(pc.Verdict is not null && mac.Verdict is not null); i++) await Task.Delay(50);
            pc.Answer(true, pc.Number);
            mac.Answer(true, mac.Number);
            Assert.Equal(new[] { true, true }, await Task.WhenAll(runs).WaitAsync(TimeSpan.FromSeconds(30)));
        });
        Assert.Contains(heard[0], e => e["found"] is JsonArray { Count: > 0 } found && found[0]!["name"].Str() == "Mac mini");
        Assert.True(pc.Links.Get(mac.Id)!["dials"].Truthy());
        Assert.False(mac.Links.Get(pc.Id)!["dials"].Truthy());
    }

    [Fact]
    public void NamesFromElsewhereAreTidied()
    {
        using var home = new TestHome();
        Assert.Equal(("Mac [31m mini" + new string('x', 99))[..40], Link.Tidy("Mac\u001b[31m\n mini" + new string('x', 99)));
    }

    // ---- as the rest of Shiftbar uses it

    [Fact]
    public void AConnectedComputerIsOnTheListAndIsReachedByOurOwnProgram()
    {
        using var home = new TestHome();
        var machines = new Machines(Paths.Join(home.Root, "checks"));
        machines.Connected(new JsonObject { ["id"] = "0123456789abcdef", ["name"] = "Mac mini", ["cores"] = 12, ["system"] = "macOS", ["git"] = true });
        Assert.Equal(["link-0123456789abcdef"], machines.All().Select(m => m["host"].Str()!).ToArray());
        var command = Machines.SshCommand("link-0123456789abcdef", awake: true);
        Assert.Equal(["machines", "reach", "--awake", "link-0123456789abcdef", "sh -s"], command.TakeLast(5).ToArray());
    }

    /// <summary>The whole way with the real programs: git, the shell and the check itself, asked for by the listening one.</summary>
    [Fact]
    public void ACheckGoesOverTheLineAndItsChangesComeBack()
    {
        if (RealHome.Program() is not { } program) return; // needs Cswap.Cli built
        using var two = new TwoComputers();
        var folder = two.Real.Folder("shop");
        RealHome.Git(folder, "init", "-q");
        RealHome.Put(folder, "test_ok.py", "import unittest\nclass T(unittest.TestCase):\n    def test(self): open('made.txt', 'w').write('x')\n");
        RealHome.Git(folder, "add", "-A");
        RealHome.Git(folder, "commit", "-q", "-m", "one");
        var there = two.Real.Folder("there");
        var env = two.Home.World.Env;
        env["HOME"] = env["USERPROFILE"] = there; // the far side's home
        env["SHELL"] = "/bin/sh";
        env["SHIFTBAR_CHECKS"] = Posix(two.Mac.Base); // what `machines reach` reads
        MachinesHooks.Now.Reach = () => [.. program, "machines", "reach"];
        var done = two.Together(async () =>
        {
            var project = new Project(folder, two.Mac.Base);
            var machine = new JsonObject { ["host"] = Link.HostOf(two.A), ["name"] = "Desk PC", ["cores"] = 4 };
            var command = OperatingSystem.IsWindows() ? "python -m unittest -q test_ok" : "python3 -m unittest -q test_ok";
            return await Task.Run(() => Machines.RunThere(machine, project, command, new Dictionary<string, string> { ["CHECK_JOBS"] = "2" }, "0123", "c1ient", 60, _ => { }));
        });
        Assert.True(done is { Code: 0, Why: "" }, $"{done.Code} {done.Why}\n{two.Home.Stderr}");
        Assert.Equal("x", File.ReadAllText(Paths.Join(folder, "made.txt")));
    }

    [Fact]
    public void LinksAreThePersonsOwnFile()
    {
        using var two = new TwoComputers();
        if (!OperatingSystem.IsWindows())
            Assert.Equal((UnixFileMode)0, File.GetUnixFileMode(two.Pc.FilePath) & (UnixFileMode)63);
        var data = PyJson.ParseObject(File.ReadAllText(two.Pc.FilePath))!;
        foreach (var name in new[] { "id", "local", "links", "cert", "private" }) Assert.True(data.ContainsKey(name), name);
    }

    [Theory]
    [InlineData("pc")]
    [InlineData("mac")]
    public void AConnectionFromBeforeTheRemovalRunsNothingAfterIt(string remover)
    {
        using var two = new TwoComputers();
        var mark = Paths.Join(two.Home.Root, "ran");
        two.Together(async () =>
        {
            using var pc = TwoComputers.Mine(two.Pc);
            var line = await Link.Call(two.Pc, two.B, pc); // known, and quiet until it was removed
            if (remover == "mac") two.Mac.End(two.A);
            else two.Mac.Forget(two.A);
            await line.Tell(new JsonObject { ["cmd"] = $"echo x > '{Posix(mark)}'" });
            Assert.Equal(0, (await line.Next().WaitAsync(TimeSpan.FromSeconds(8))).Kind);
            using var mac = TwoComputers.Mine(two.Mac);
            Assert.True(await Refused(() => Line.Dial("127.0.0.1", two.Port, pc, mac.Fingerprint))); // and its certificate opens nothing
            line.Abort();
        });
        Assert.False(File.Exists(mark));
    }

    [Fact]
    public void AComputerCannotPutOffItsOwnRemoval()
    {
        using var two = new TwoComputers();
        var seen = new List<(string, bool, bool)>();
        LinkHooks.Now.Reached = (links, peer, asked) =>
        {
            seen.Add((string.Join(",", asked.Select(p => p.Key).Order()), links.Get(peer) is null, links.Read()["links"].Has(peer)));
            throw new TimeoutException();
        };
        Assert.False(Link.Forget(two.Pc.Base, Link.HostOf(two.B), "true"));
        Assert.Equal([("cmd,forget", true, true)], seen);
        Assert.False(two.Pc.Read()["links"].Has(two.B));
    }

    [Fact]
    public void RemovingFromEitherSideCleansUpThereAndEndsItOnBoth()
    {
        using var two = new TwoComputers();
        var mark = Paths.Join(two.Home.Root, "cleaned");
        Assert.True(two.Together(async () =>
        {
            await two.Ready();
            return await Task.Run(() => Link.Forget(two.Mac.Base, Link.HostOf(two.A), $"echo x > '{Posix(mark)}'"));
        }));
        Assert.True(File.Exists(mark));
        Assert.Null(two.Pc.Get(two.B));
        Assert.Null(two.Mac.Get(two.A));
        Assert.False(two.Mac.Read()["links"].Has(two.A));
    }

    /// <summary>The service looks at the list every two seconds: a slow removal must still be able to tell the other one.</summary>
    [Fact]
    public void ASlowCleanUpStillTellsTheOtherComputer()
    {
        using var two = new TwoComputers();
        Assert.True(two.Together(async () =>
        {
            await two.Ready();
            return await Task.Run(() => Link.Forget(two.Mac.Base, Link.HostOf(two.A), "sleep 4"));
        }));
        Assert.Null(two.Pc.Get(two.B));
        Assert.False(two.Mac.Read()["links"].Has(two.A));
    }

    /// <summary>One connection is enough: from the removal on, no other is let in.</summary>
    [Fact]
    public void ARemovalNeedsOneConnectionOnly()
    {
        using var two = new TwoComputers();
        var mark = Paths.Join(two.Home.Root, "cleaned");
        Assert.True(two.Together(async () =>
        {
            await two.Ready(Link.Spares);
            two.Mac.End(two.A);
            var held = await TwoComputers.Reached(two.Mac, two.A, new JsonObject { ["cmd"] = "sleep 30" });
            await Task.Delay(500); // has taken one of the two
            var done = await Task.Run(() => Link.Forget(two.Mac.Base, Link.HostOf(two.A), $"echo x > '{Posix(mark)}'"));
            held.Abort();
            return done;
        }));
        Assert.True(File.Exists(mark));
        Assert.Null(two.Pc.Get(two.B));
    }

    [Fact]
    public void ACleanUpThatFailsStillEndsTheConnectionThere()
    {
        using var two = new TwoComputers();
        Assert.False(two.Together(async () =>
        {
            await two.Ready();
            return await Task.Run(() => Link.Forget(two.Mac.Base, Link.HostOf(two.A), "exit 3"));
        }));
        Assert.Null(two.Pc.Get(two.B));
        Assert.False(two.Mac.Read()["links"].Has(two.A));
    }

    [Fact]
    public void WhatAStopInTheMiddleOfARemovalLeftIsForgotten()
    {
        using var two = new TwoComputers();
        two.Pc.End(two.B);
        two.Pc.Ended();
        Assert.True(two.Pc.Read()["links"].Has(two.B)); // someone may be telling it right now
        Assert.Null(two.Pc.Get(two.B));
        two.Pc.Change(d => d["links"]![two.B]!["gone"] = 1);
        two.Pc.Ended();
        Assert.False(two.Pc.Read()["links"].Has(two.B));
    }

    [Fact]
    public void EveryComputerWithAKeyIsOnTheList()
    {
        using var home = new TestHome();
        var folder = Paths.Join(home.Root, "checks");
        var machines = new Machines(folder);
        var links = new Links(folder);
        links.Change(d => d["links"]!["0123456789abcdef"] = new JsonObject
        {
            ["cert"] = "00", ["dials"] = true, ["about"] = new JsonObject { ["name"] = "Mac mini", ["cores"] = 12, ["system"] = "macOS" },
        });
        Assert.Equal("""[{"host": "link-0123456789abcdef", "name": "Mac mini", "cores": 12, "system": "macOS"}]""",
            PyJson.Dumps(PyJson.Arr(machines.All())));
        links.End("0123456789abcdef");
        Assert.Empty(machines.All());
    }

    [Fact]
    public void NobodyNewTakesThePlaceOfTheNumberBeingCompared()
    {
        using var p = new Pairs();
        var heard = new List<JsonObject>();
        p.A.Tell = heard.Add;
        p.A.Seen = new() { [new string('1', 16)] = new Found { Name = "Mine", System = "macOS" } };
        p.A.Show();
        p.A.Number = "111 222";
        p.A.Seen[new string('2', 16)] = new Found { Name = "Stranger" };
        p.A.Show();
        Assert.Single(heard);
        p.A.Number = null;
        p.A.Show();
        Assert.Equal(2, heard.Count);
    }

    [Fact]
    public void SilentCallersDoNotKeepTheOtherComputerFromPairing()
    {
        using var p = new Pairs();
        Loop.Run(async () =>
        {
            var (server, port, stop) = Serve(p.B);
            var quiet = new List<TcpClient>();
            for (var i = 0; i < 5; i++)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                quiet.Add(client);
            }
            await Task.Delay(300);
            Assert.False(p.B.Busy);
            Assert.Equal(3, p.B.Callers.Values.Sum());
            quiet.ForEach(c => c.Dispose());
            stop.Cancel();
            server.Dispose();
        });
    }

    [Fact]
    public void ANameNobodyOnTheNetworkKnowsHoldsNothingUp()
    {
        using var home = new TestHome(fixedClock: false);
        var asked = 0;
        LinkHooks.Now.ByName = () =>
        {
            Interlocked.Increment(ref asked);
            Thread.Sleep(3000);
            return [];
        };
        var began = Stopwatch.StartNew();
        Link.Addresses();
        Link.Addresses();
        Assert.True(began.Elapsed.TotalSeconds < 1.5);
        Assert.Equal(1, asked);
    }
}
