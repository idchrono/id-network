using System.Net;
using IdNet.Core.Protocol;

namespace IdNet.Tests;

/// <summary>The exit-peer probe half of the <see cref="IcmpProbe"/> codec (plan #190): a request whose source is OUR OWN
/// overlay address (so the remote kernel answers us), a second magic pair that never crosses with the self-test pair,
/// and the reply matchers the node uses to recognize samples on the mesh-ingress path.</summary>
public class IcmpProbeTests
{
    private static readonly IPAddress Self = new(new byte[] { 100, 64, 0, 5 });
    private static readonly IPAddress Peer = new(new byte[] { 100, 64, 0, 9 });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void PeerRequest_IsValidIpv4Icmp_FromOurOwnSrc_WithPeerMagic()
    {
        var pkt = IcmpProbe.BuildPeerEchoRequest(Self, Peer).AsSpan();
        Assert.Equal(IcmpProbe.PacketSize, pkt.Length);
        Assert.Equal(4, pkt[0] >> 4); // IPv4
        Assert.Equal(1, pkt[9]);      // protocol=ICMP
        Assert.Equal(Self.GetAddressBytes(), pkt.Slice(12, 4).ToArray());   // src = us, so the reply comes back to us
        Assert.Equal(Peer.GetAddressBytes(), pkt.Slice(16, 4).ToArray());   // dst = the exit peer
        Assert.True(IcmpProbe.IsPeerEchoRequest(pkt));

        // the self-test matchers must NOT claim a peer probe (the two magics never cross)
        Assert.False(IcmpProbe.IsEchoRequest(pkt));
        Assert.False(IcmpProbe.IsEchoReply(pkt));

        AssertChecksumValid(icmpSegment(pkt)); // the ICMP checksum lands right
        Assert.True(IcmpChecksumIpHeaderSum(pkt.ToArray())); // and so does the IP header checksum
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void PeerKernelReply_IsRecognized_ButOnlyFromTheProbedPeer()
    {
        var reply = IcmpProbe.BuildPeerKernelReply(Peer, Self).AsSpan();
        Assert.True(IcmpProbe.IsPeerEchoReply(reply));
        Assert.True(IcmpProbe.IsPeerEchoReplyFrom(reply, Peer)); // src = the peer we probed
        Assert.False(IcmpProbe.IsPeerEchoReplyFrom(reply, Self));  // any other source is not our sample
        Assert.False(IcmpProbe.IsEchoReply(reply));                // the self-test pair is untouched

        var other = IcmpProbe.BuildPeerKernelReply(Peer, Self);
        other[24] ^= 0xFF; // same shape, id mutated -> not ours (a real ping must never be swallowed)
        Assert.False(IcmpProbe.IsPeerEchoReply(other.AsSpan()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void SelfTestAndPeerProbes_NeverMatchEachOther()
    {
        Assert.False(IcmpProbe.IsPeerEchoReply(IcmpProbe.BuildKernelReply(Self).AsSpan()));
        Assert.False(IcmpProbe.IsEchoReply(IcmpProbe.BuildPeerKernelReply(Peer, Self).AsSpan()));
        Assert.False(IcmpProbe.IsPeerEchoRequest(IcmpProbe.BuildEchoRequest(Self).AsSpan()));
    }

    private static ReadOnlySpan<byte> icmpSegment(ReadOnlySpan<byte> pkt) => pkt.Slice(UdpOverIpv4.IpHeaderLen);

    // The one's-complement sum over the ICMP segment INCLUDING its own checksum field must be 0xFFFF for a valid packet.
    private static void AssertChecksumValid(ReadOnlySpan<byte> b)
    {
        uint sum = 0;
        for (int i = 0; i < b.Length; i += 2)
        {
            sum += (uint)((b[i] << 8) | b[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        Assert.Equal(0xFFFF, (int)sum);
    }

    private static bool IcmpChecksumIpHeaderSum(byte[] pkt)
    {
        uint sum = 0;
        for (int i = 0; i < UdpOverIpv4.IpHeaderLen; i += 2)
        {
            sum += (uint)((pkt[i] << 8) | pkt[i + 1]);
        }

        while ((sum >> 16) != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (int)sum == 0xFFFF;
    }
}
