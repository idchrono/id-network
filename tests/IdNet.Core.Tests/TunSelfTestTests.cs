using System.Net;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>The TUN liveness probe (IcmpProbe codec + TunSelfTest decorator) — pure packet logic plus a fake "kernel" on the
/// other end of a loopback pair, so no device is needed. The regression it guards: a read loop that never reads leaves the
/// tunnel "connected" with tx=0 forever; only an active probe can see through that.</summary>
public class TunSelfTestTests
{
    private static readonly IPAddress Local = new(new byte[] { 100, 64, 0, 5 });

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void EchoRequest_IsValidIpv4Icmp_WithMagicIdSeq()
    {
        var pkt = IcmpProbe.BuildEchoRequest(Local).AsSpan();
        Assert.Equal(IcmpProbe.PacketSize, pkt.Length);
        Assert.Equal(4, pkt[0] >> 4); // IPv4
        Assert.Equal(1, pkt[9]);      // protocol=ICMP
        Assert.True(IcmpProbe.IsEchoRequest(pkt));
        Assert.False(IcmpProbe.IsEchoReply(pkt)); // a request is not its own reply
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void KernelReply_IsRecognized_AndOnlyByMagicIdSeq()
    {
        var reply = IcmpProbe.BuildKernelReply(Local).AsSpan();
        Assert.True(IcmpProbe.IsEchoReply(reply));
        Assert.False(IcmpProbe.IsEchoRequest(reply));

        // same shape, different id -> not ours (a real peer's ping must never be swallowed)
        var other = IcmpProbe.BuildKernelReply(Local);
        other[24] ^= 0xFF;
        Assert.False(IcmpProbe.IsEchoReply(other.AsSpan()));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void NonIcmp_AndShort_Packets_AreNotReplies()
    {
        var udp = UdpOverIpv4.Build(new IPAddress([100, 64, 0, 3]), Local, 53, 53, [1, 2, 3]).AsSpan();
        Assert.False(IcmpProbe.IsEchoReply(udp));
        Assert.False(IcmpProbe.IsEchoRequest(udp));
        Assert.False(IcmpProbe.IsEchoReply(new byte[] { 0x45, 0, 0 })); // too short for both headers
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Probe_Succeeds_WhenReaderIsLive_AndTheReplyNeverLeaksIntoMeshTraffic()
    {
        var (a, b) = LoopbackTun.CreatePair();
        using var sut = new TunSelfTest(a);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        // the fake local stack on the far end: answers our probe with a kernel-style echo reply; everything else it just sees and drops (like the real stack would route)
        _ = b.RunAsync((pkt, len, _) => { if (IcmpProbe.IsEchoRequest(pkt.AsSpan(0, len))) { b.Write(IcmpProbe.BuildKernelReply(Local)); } return ValueTask.CompletedTask; }, cts.Token);

        var forwarded = new List<byte[]>(); // what "MeshNode" receives through the decorator — probe traffic must never appear here
        _ = sut.RunAsync(async (pkt, len, _) => { lock (forwarded) { forwarded.Add(pkt.AsSpan(0, len).ToArray()); } }, cts.Token);

        Assert.True(await sut.ProbeAsync(Local, TimeSpan.FromSeconds(2), CancellationToken.None));

        // a normal packet from the "mesh" still reaches the node unmodified — only probe replies are swallowed
        var udp = UdpOverIpv4.Build(new IPAddress([100, 64, 0, 3]), Local, 53, 53, [9, 8, 7]);
        b.Write(udp);
        await WaitUntil(() => { lock (forwarded) { return forwarded.Count == 1; } }, cts.Token);

        lock (forwarded)
        {
            Assert.All(forwarded, p => Assert.False(IcmpProbe.IsEchoReply(p.AsSpan()))); // exactly the one UDP packet above — no probe request or reply leaked through
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Probe_Fails_WhenReaderIsAliveButTheStackNeverAnswers()
    {
        // The emulator regression itself: the reader task runs, but nothing ever comes back out of the fd.
        var (a, b) = LoopbackTun.CreatePair();
        using var sut = new TunSelfTest(a);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        _ = sut.RunAsync(async (_, _, _) => { }, cts.Token); // reader alive and idle; nobody reads `b`, so the probe request just sits there unanswered

        Assert.False(await sut.ProbeAsync(Local, TimeSpan.FromMilliseconds(300), CancellationToken.None));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Probe_Fails_WhenNothingReadsAtAll()
    {
        var (a, _) = LoopbackTun.CreatePair();
        using var sut = new TunSelfTest(a); // no reader started on `a` at all — the write goes out, nothing can ever answer

        Assert.False(await sut.ProbeAsync(Local, TimeSpan.FromMilliseconds(300), CancellationToken.None));
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the ct-only wait (no deadline of its own; the
    /// caller's cts bounds it) becomes a <see cref="TimingBudget.Beat"/> ceiling far past any test's cts, with the
    /// cancellation still reading as the <see cref="TimeoutException"/> this helper's callers have always seen.</summary>
    private static async Task WaitUntil(Func<bool> cond, CancellationToken ct)
    {
        try
        {
            await Wait.UntilAsync(cond, TimingBudget.Beat(3000), ct); // 60 s + floor — the caller's cts always fires first
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("WaitUntil timed out");
        }
    }
}
