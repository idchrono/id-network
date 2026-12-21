using IdNet.Core.Mesh;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Shared waits for the mesh-level egress tests (the <see cref="AppFlowGatewayPickTests"/> harness and its siblings).
/// They send real IP packets through real <see cref="MeshNode"/>s over loopback UDP. The first packet to a gateway rides its
/// lazy handshake and the relay only delivers once the target's observed endpoint is known (<c>WhoAmI</c>); under CI load a
/// handshake frame or data datagram can be lost, and a test that writes one packet once then waits fails on a routing claim
/// even though the routing decision was right. Waiting for <see cref="MeshServerFixture.RelayReady"/> and rewriting the packet
/// until its marker arrives keeps these tests about routing, not about one-shot UDP delivery.</summary>
internal static class MeshEgressTestSupport
{
    /// <summary>Enough for the node's 8 s handshake retry window plus a retried delivery.</summary>
    public static readonly TimeSpan MarkerTimeout = TimeSpan.FromSeconds(20);

    /// <summary>How often a marker wait writes its packet(s) into the TUN again.</summary>
    public const int RewriteIntervalMs = 200;

    /// <summary>Writes <paramref name="packets"/> into <paramref name="tun"/> until <paramref name="arrived"/> answers true;
    /// the packets are re-written every <see cref="RewriteIntervalMs"/> so a lost handshake or datagram recovers (a client only
    /// re-initiates an unanswered handshake on its next packet once the retry window elapses). Returns false on timeout.</summary>
    public static async Task<bool> WriteUntilAsync(ITun tun, IReadOnlyList<byte[]> packets, Func<bool> arrived, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? MarkerTimeout);
        while (!arrived())
        {
            if (DateTime.UtcNow >= deadline)
            {
                return false;
            }

            foreach (var pkt in packets)
            {
                tun.Write(pkt);
            }

            await Task.Delay(RewriteIntervalMs);
        }

        return true;
    }

    /// <summary>Waits until the fixture's own data-plane readiness condition holds: the server has observed every node's UDP
    /// endpoint and every node's directory knows the others' overlay addresses.</summary>
    public static async Task WaitRelayReadyAsync(MeshServerFixture fx, params MeshNode[] nodes)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!fx.RelayReady(nodes))
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("relay not ready in time");
            }

            await Task.Delay(20);
        }
    }
}
