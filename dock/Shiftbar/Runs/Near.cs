// The Macs and PCs beside this one, found by asking the network who is there: mDNS (every Mac answers) and WS-Discovery (a Windows
// PC with network discovery on). Nothing is scanned: two questions go to everybody at once, and only what answers is known. The
// answers come from strangers: they are read with limits, shown as a name, and never trusted for anything else.
using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Shiftbar.Runs;

/// <summary>System: "macOS" or "Windows", as in link.py.</summary>
public sealed record NearComputer(string Name, string System, string Address);

internal sealed partial class Near
{
    const int Most = 12;
    static readonly IPEndPoint Mdns = new(IPAddress.Parse("224.0.0.251"), 5353), Wsd = new(IPAddress.Parse("239.255.255.250"), 3702);
    static readonly string[] Services = ["_companion-link._tcp.local", "_airplay._tcp.local", "_device-info._tcp.local", "_ssh._tcp.local", "_smb._tcp.local", "_rfb._tcp.local"];

    readonly object _lock = new();
    readonly List<NearComputer> _found = [];
    readonly HashSet<string> _asked = [], _mine;
    readonly Dictionary<string, int> _tries = [];
    readonly Func<string, string, CancellationToken, Task<string?>> _nameOf;

    internal Near(IEnumerable<string> mine, Func<string, string, CancellationToken, Task<string?>>? nameOf = null) =>
        (_mine, _nameOf) = ([.. mine], nameOf ?? NameOf);

    internal IReadOnlyList<NearComputer> Found { get { lock (_lock) return [.. _found]; } }

    /// <summary>Looks until it is stopped; tells the whole list, oldest first, each time it is another one.</summary>
    /// `refused`: not one question could be sent (macOS, where the person has not allowed it).
    public static async Task Look(Action<IReadOnlyList<NearComputer>> tell, Action refused, CancellationToken stop)
    {
        var mine = Addresses();
        var near = new Near(mine.Select(a => a.ToString()));
        var sockets = mine.Select(Open).OfType<Socket>().ToList();
        var told = 0;
        void Tell()
        {
            lock (near._lock)
            {
                var found = near.Found;
                if (found.Count == told) return;
                told = found.Count;
                tell(found);
            }
        }
        try
        {
            var hearing = sockets.Select(s => near.Hear(s, Tell, stop)).ToList();
            for (var (round, sent) = (0, 0); ; round++)
            {
                foreach (var s in sockets)
                    foreach (var (what, to) in new[] { (Question(), Mdns), (Encoding.UTF8.GetBytes(Probe()), Wsd) })
                        try { await s.SendToAsync(what, to, stop); sent++; } catch (SocketException) { }
                if (round == 1 && sent == 0 && sockets.Count > 0) refused();
                await Task.Delay(round < 3 ? 1000 : 10_000, stop);
            }
        }
        catch (OperationCanceledException) { }
        finally { foreach (var s in sockets) s.Dispose(); }
    }

    /// The same until what it gives is called.
    public static Action Start(Action<IReadOnlyList<NearComputer>> tell, Action refused)
    {
        var stop = new CancellationTokenSource();
        _ = Task.Run(async () => { try { await Look(tell, refused, stop.Token); } catch (Exception e) when (e is SocketException or NetworkInformationException) { } });
        return stop.Cancel;
    }

    static Socket? Open(IPAddress address)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
            s.Bind(new IPEndPoint(address, 0));
            return s;
        }
        catch (SocketException) { s.Dispose(); return null; }
    }

    async Task Hear(Socket s, Action tell, CancellationToken stop)
    {
        var buffer = new byte[9000];
        while (!stop.IsCancellationRequested)
            try
            {
                var got = await s.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), stop);
                var from = ((IPEndPoint)got.RemoteEndPoint).Address;
                if (!Own(from)) continue;
                if (got.ReceivedBytes > 0 && buffer[0] == (byte)'<') _ = Windows(Encoding.UTF8.GetString(buffer, 0, got.ReceivedBytes), from.ToString(), tell, stop);
                else if (Mac(buffer.AsSpan(0, got.ReceivedBytes)) is { } name && Add(new(name, "macOS", from.ToString()))) tell();
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { try { await Task.Delay(100, stop); } catch (OperationCanceledException) { return; } }
    }

    /// <summary>One computer often answers from two addresses (cable and Wi-Fi), under one name.</summary>
    internal bool Add(NearComputer c)
    {
        lock (_lock)
        {
            if (_mine.Contains(c.Address) || _found.Count >= Most || _found.Any(f => f.System == c.System && f.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase))
                || _found.Count(f => f.Address == c.Address) >= 3) return false; // one may answer for others that sleep, but not fill the list
            _found.Add(c);
            return true;
        }
    }

    // ---- Macs ----

    /// <summary>The name of the Mac this answer is from. An Apple TV, a HomePod or a printer says another model, or none.</summary>
    internal static string? Mac(ReadOnlySpan<byte> b)
    {
        if (b.Length < 12) return null;
        int records = BinaryPrimitives.ReadUInt16BigEndian(b[6..]) + BinaryPrimitives.ReadUInt16BigEndian(b[8..]) + BinaryPrimitives.ReadUInt16BigEndian(b[10..]), i = 12;
        for (var q = BinaryPrimitives.ReadUInt16BigEndian(b[4..]); q > 0; q--)
        {
            if (Label(b, ref i) == null || (i += 4) > b.Length) return null;
        }
        for (; records > 0; records--)
        {
            if (Label(b, ref i) is not { } first || i + 10 > b.Length) return null;
            int type = BinaryPrimitives.ReadUInt16BigEndian(b[i..]), size = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 8)..]);
            i += 10;
            if (i + size > b.Length) return null;
            if (type == 16 && Model(b.Slice(i, size)) is { } model && MacModel().IsMatch(model) && Tidy(first) is { Length: > 0 } name && !first.Contains('@')) return name;
            i += size;
        }
        return null;
    }

    /// <summary>The first part of the name at `i` ("Studio" of Studio._ssh._tcp.local), and `i` after the name. Null: it is no name.</summary>
    static string? Label(ReadOnlySpan<byte> b, ref int i)
    {
        string? first = null;
        int at = i, jumps = 0;
        var end = -1;
        while (true)
        {
            if (at >= b.Length) return null;
            int n = b[at];
            if ((n & 0xC0) == 0xC0)
            {
                if (at + 1 >= b.Length || ++jumps > 8) return null;
                if (end < 0) end = at + 2;
                at = (n & 0x3F) << 8 | b[at + 1];
                if (first != null) break; // the rest is not needed
                continue;
            }
            if (n > 63 || ++at + n > b.Length) return null;
            if (n == 0) break;
            first ??= Encoding.UTF8.GetString(b.Slice(at, n));
            at += n;
        }
        i = end < 0 ? at : end;
        return first ?? "";
    }

    static string? Model(ReadOnlySpan<byte> b)
    {
        for (var i = 0; i < b.Length; i += 1 + b[i])
            if (i + 1 + b[i] <= b.Length && b.Slice(i + 1, b[i]) is var part && part.StartsWith("model="u8)) return Encoding.UTF8.GetString(part[6..]);
        return null;
    }

    [GeneratedRegex("^i?Mac(book|mini|pro)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MacModel();

    static byte[] Question()
    {
        var b = new List<byte> { 0, 0, 0, 0, 0, (byte)Services.Length, 0, 0, 0, 0, 0, 0 };
        foreach (var s in Services)
        {
            foreach (var part in s.Split('.')) { b.Add((byte)part.Length); b.AddRange(Encoding.ASCII.GetBytes(part)); }
            b.AddRange([0, 0, 12, 0x80, 1]); // its instances; answered to us alone
        }
        return [.. b];
    }

    // ---- Windows PCs ----

    static string Envelope(string action, string to, string header, string body) =>
        "<?xml version=\"1.0\" encoding=\"utf-8\"?><s:Envelope xmlns:s=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:a=\"http://schemas.xmlsoap.org/ws/2004/08/addressing\" "
        + "xmlns:d=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\" xmlns:p=\"http://schemas.microsoft.com/windows/pub/2005/07\"><s:Header>"
        + $"<a:Action>{action}</a:Action><a:MessageID>urn:uuid:{Guid.NewGuid()}</a:MessageID>{header}<a:To>{to}</a:To></s:Header><s:Body>{body}</s:Body></s:Envelope>";

    static string Probe() => Envelope("http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe", "urn:schemas-xmlsoap-org:ws:2005:04:discovery", "", "<d:Probe><d:Types>p:Computer</d:Types></d:Probe>");

    [GeneratedRegex("<(?:[a-zA-Z0-9]+:)?Types>[^<]{0,200}:Computer[ <]")] private static partial Regex IsComputer();
    [GeneratedRegex("<(?:[a-zA-Z0-9]+:)?XAddrs>([^<]{1,500})<")] private static partial Regex Where();
    [GeneratedRegex("<(?:[a-zA-Z0-9]+:)?Address>(urn:uuid:[0-9a-fA-F-]{36})<")] private static partial Regex Who();
    [GeneratedRegex("<(?:[a-zA-Z0-9]+:)?Computer>([^<]{1,200})<")] private static partial Regex Called();

    internal async Task Windows(string said, string from, Action tell, CancellationToken stop)
    {
        if (!IsComputer().IsMatch(said) || Who().Match(said) is not { Success: true } who) return;
        if (Where().Match(said).Groups[1].Value.Split(' ').FirstOrDefault(x => Door(x, from)) is not { } at) return;
        lock (_lock)
        {
            if (_mine.Contains(from) || _tries.Count >= 64 && !_tries.ContainsKey(from) || _tries.GetValueOrDefault(from) >= 3 || !_asked.Add(from)) return;
            _tries[from] = _tries.GetValueOrDefault(from) + 1;
        }
        if (await _nameOf(at, who.Groups[1].Value, stop) is not { } name) { lock (_lock) _asked.Remove(from); return; } // the next round asks it again
        if (Add(new(name, "Windows", from))) tell();
    }

    /// <summary>Only the computer that answered is asked for its name, whatever address it gave.</summary>
    internal static bool Door(string url, string from) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "http" && u.Host == from && u.UserInfo == "" && u.Port == 5357; // where every Windows answers this

    /// <summary>"STUDIO/Workgroup:WORKGROUP" is STUDIO.</summary>
    internal static string? PcName(string said) =>
        Called().Match(said) is { Success: true } m && Tidy(WebUtility.HtmlDecode(m.Groups[1].Value).Split('/', '\\')[0]) is { Length: > 0 } name ? name : null;

    static async Task<string?> NameOf(string url, string who, CancellationToken stop)
    {
        try
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(2) })
                { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 65536 };
            using var ask = new ByteArrayContent(Encoding.UTF8.GetBytes(Envelope("http://schemas.xmlsoap.org/ws/2004/09/transfer/Get", who,
                "<a:ReplyTo><a:Address>http://schemas.xmlsoap.org/ws/2004/08/addressing/role/anonymous</a:Address></a:ReplyTo>", "")));
            ask.Headers.TryAddWithoutValidation("Content-Type", "application/soap+xml");
            using var said = await http.PostAsync(url, ask, stop);
            return PcName(Encoding.UTF8.GetString(await said.Content.ReadAsByteArrayAsync(stop)));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException) { return null; }
    }

    // ---- this computer ----

    /// <summary>A home or office network's own address, as link.py's `near`.</summary>
    internal static bool Own(IPAddress a) => a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is var b
        && (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254);

    static List<IPAddress> Addresses()
    {
        try
        {
            return [.. NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(u => u.Address).Where(Own).Distinct().Take(8)];
        }
        catch (NetworkInformationException) { return []; }
    }

    /// <summary>A name from elsewhere, fit to be shown.</summary>
    internal static string Tidy(string name)
    {
        var b = new StringBuilder();
        var marks = 0;
        foreach (var r in Clean(name).EnumerateRunes())
        {
            // Letters that carry a mark or two are names; a pile of them is drawn over its neighbours.
            marks = Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark ? marks + 1 : 0;
            if (marks <= 2) b.Append(r.ToString());
        }
        var words = string.Join(' ', b.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return words.Length <= 40 ? words : words[..(char.IsHighSurrogate(words[39]) ? 39 : 40)];
    }

    /// Without what steers the text, and what looks like nothing.
    static string Clean(string name)
    {
        var b = new StringBuilder();
        foreach (var r in name.EnumerateRunes())
            b.Append(Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.OtherNotAssigned or System.Globalization.UnicodeCategory.PrivateUse
                || r == Rune.ReplacementChar || r.Value is 0x3164 or 0x2800 or 0x115F or 0x1160 or 0xFFA0 ? " " : r.ToString());
        return b.ToString().Normalize();
    }
}
