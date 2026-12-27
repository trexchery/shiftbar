using System.Buffers.Binary;
using System.Net;
using System.Text;
using Xunit;

using Shiftbar.Runs;

namespace Shiftbar.Tests;

public class NearTests
{
    static byte[] Name(params string[] parts) => [.. parts.SelectMany(p => Encoding.UTF8.GetBytes(p) is var b ? b.Prepend((byte)b.Length) : []), 0];

    static byte[] Answer(byte[] name, int type, byte[] data)
    {
        var tail = new byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(tail, (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(tail.AsSpan(8), (ushort)data.Length);
        return [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, .. name, .. tail, .. data];
    }

    static byte[] Txt(params string[] parts) => [.. parts.SelectMany(p => Encoding.UTF8.GetBytes(p) is var b ? b.Prepend((byte)b.Length) : [])];

    [Theory]
    [InlineData("Mac18,5", true)]
    [InlineData("MacBookPro18,1", true)]
    [InlineData("Macmini9,1", true)]
    [InlineData("iMac21,1", true)]
    [InlineData("AppleTV14,1", false)]
    [InlineData("AudioAccessory5,1", false)]
    [InlineData("iPhone17,1", false)]
    public void Only_a_Mac_is_a_Mac(string model, bool mac) =>
        Assert.Equal(mac ? "Ann’s Mac" : null, Near.Mac(Answer(Name("Ann’s Mac", "_airplay", "_tcp", "local"), 16, Txt("features=1", "model=" + model))));

    [Fact]
    public void An_answer_that_is_no_answer_is_nothing()
    {
        var good = Answer(Name("Ann", "_airplay", "_tcp", "local"), 16, Txt("model=Mac18,5"));
        for (var n = 0; n < good.Length; n++) Assert.Null(Near.Mac(good.AsSpan(0, n)));
        Assert.Null(Near.Mac(Answer([0xC0, 12], 16, Txt("model=Mac18,5")))); // a name that points at itself
        var many = (byte[])good.Clone();
        many[4] = many[6] = 0xFF;
        Assert.Null(Near.Mac(many));
        var random = new Random(7);
        var noise = new byte[400];
        for (var n = 0; n < 20_000; n++)
        {
            random.NextBytes(noise);
            noise[4] = 0; noise[6] = 0;
            Near.Mac(noise.AsSpan(0, random.Next(noise.Length)));
            var bent = (byte[])good.Clone();
            bent[random.Next(bent.Length)] = (byte)random.Next(256);
            Near.Mac(bent);
        }
    }

    [Fact]
    public void One_computer_with_two_addresses_is_one_and_this_one_is_none()
    {
        var near = new Near(["192.168.1.2"]);
        Assert.True(near.Add(new("Studio", "macOS", "192.168.1.3")));
        Assert.False(near.Add(new("studio", "macOS", "192.168.1.4")));
        Assert.False(near.Add(new("Me", "macOS", "192.168.1.2")));
        for (var n = 0; n < 40; n++) near.Add(new("PC" + n, "Windows", "192.168.1." + (10 + n)));
        Assert.Equal(12, near.Found.Count);
    }

    const string Match = "<w:Types>wsdp:Device pub:Computer</w:Types><w:XAddrs>{0}</w:XAddrs><a:Address>urn:uuid:01234567-89ab-cdef-0123-456789abcdef</a:Address>";

    [Fact]
    public async Task A_PC_is_asked_for_its_name_once_and_at_its_own_address_only()
    {
        List<string> asked = [];
        var near = new Near([], (url, _, _) => { asked.Add(url); return Task.FromResult<string?>("STUDIO"); });
        foreach (var bad in new[] { "http://192.168.1.99:5357/x", "https://192.168.1.5:5357/x", "http://evil.example/x", "http://192.168.1.5@evil.example:5357/", "file:///c:/x", "http://192.168.1.5:80/x" })
            await near.Windows(string.Format(Match, bad), "192.168.1.5", () => { }, default);
        Assert.Empty(asked);
        for (var n = 0; n < 3; n++) await near.Windows(string.Format(Match, "http://192.168.1.5:5357/a"), "192.168.1.5", () => { }, default);
        Assert.Equal(["http://192.168.1.5:5357/a"], asked);
        Assert.Equal([new NearComputer("STUDIO", "Windows", "192.168.1.5")], near.Found);
        await near.Windows("<w:Types>wprt:PrintDeviceType</w:Types>", "192.168.1.6", () => { }, default);
        Assert.Single(near.Found);
    }

    [Fact]
    public void Names_are_fit_to_be_shown()
    {
        Assert.Equal("STUDIO", Near.PcName("<pub:Computer>STUDIO/Workgroup:WORKGROUP</pub:Computer>"));
        Assert.Equal("A&B", Near.PcName("<pub:Computer>A&amp;B\\Domain:X</pub:Computer>"));
        Assert.Null(Near.PcName("<pub:Computer>/Workgroup:W</pub:Computer>"));
        Assert.Equal("a b", Near.Tidy("a\u202E\r\n\u001b b"));
        Assert.InRange(Near.Tidy("e" + new string('\u0301', 30) + "x").Length, 2, 4); // a pile of marks
        Assert.Equal("é", Near.Tidy("e\u0301"));
        Assert.Equal("", Near.Tidy("\u3164\u2800"));
        Assert.Equal(40, Near.Tidy(new string('x', 90)).Length);
        Assert.Equal(39, Near.Tidy(new string('x', 39) + "😀😀").Length);
    }

    [Theory]
    [InlineData("192.168.4.4", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    public void Only_our_own_network_counts(string address, bool own) => Assert.Equal(own, Near.Own(IPAddress.Parse(address)));
}
