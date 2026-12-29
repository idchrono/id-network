using Xunit;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The macOS utun's 4-byte packet framing ([0,0,0,AF]) — pure logic, so it is verified off-macOS where
/// the real control socket does not exist.</summary>
public class MacTunFramingTests
{
    private static byte[] V4Packet() => [0x45, 0, 0, 0x3c, 0, 0, 0, 0, 64, 6, 0, 0, 192, 0, 2, 1, 198, 51, 100, 1]; // version nibble = 4
    private static byte[] V6Packet() => [0x60, 0, 0, 0, 0x11, 0x11, 0x11, 0x11]; // version nibble = 6

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Prepend_Uses_AfInet_For_V4()
    {
        var framed = UtunFraming.Prepend(V4Packet());
        Assert.Equal(V4Packet().Length + 4, framed.Length);
        Assert.Equal(0, framed[0]);
        Assert.Equal(0, framed[1]);
        Assert.Equal(0, framed[2]);
        Assert.Equal(UtunFraming.AF_INET, framed[3]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Prepend_Uses_AfInet6_For_V6()
    {
        var framed = UtunFraming.Prepend(V6Packet());
        Assert.Equal(UtunFraming.AF_INET6, framed[3]);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [MemberData(nameof(Packets))]
    public void Prepend_Then_Strip_Roundtrips_The_Packet(byte[] pkt)
    {
        var (stripped, valid) = UtunFraming.Strip(UtunFraming.Prepend(pkt), pkt.Length + UtunFraming.HeaderLen);
        Assert.True(valid);
        Assert.Equal(pkt, stripped);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Strip_A_Short_Read_Is_Invalid(int n)
    {
        var (_, valid) = UtunFraming.Strip(new byte[n], n);
        Assert.False(valid);
    }

    public static TheoryData<byte[]> Packets { get; } = new() { V4Packet(), V6Packet(), new byte[] { 0x45, 1, 2, 3 } };
}
