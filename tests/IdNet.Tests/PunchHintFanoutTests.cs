using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Server-side PunchHint fan-out (plan stale-endpoint-handshake-deadlock): when a member's observed UDP endpoint
/// genuinely changes, RecordObserved fans out exactly ONE PunchHint to same-network members with live control connections —
/// the in-lock "changed" comparison is the dedupe, so unchanged WhoAmI repeats stay silent. Raw control clients + raw WhoAmI
/// datagrams from separately bound sockets (loopback reality: an observed endpoint only changes when a UDP socket rebinds),
/// no MeshNode involved.</summary>
public class PunchHintFanoutTests
{
    /// <summary>Fires one plain WhoAmI probe for <paramref name="srcId"/> at the server's UDP port from this (bound) socket —
    /// its source endpoint becomes that member's observed address. Returns the "ip:port" as the server sees it on loopback.</summary>
    private static async Task<string> ProbeAsync(UdpClient sock, int serverUdpPort, byte[] srcId, CancellationToken ct)
    {
        await sock.SendAsync(Wire.Encode(UdpType.WhoAmI, srcId, Array.Empty<byte>(), ReadOnlySpan<byte>.Empty),
            new IPEndPoint(IPAddress.Loopback, serverUdpPort), ct);
        var local = (IPEndPoint)sock.Client.LocalEndPoint!; // bound by the send above — an unbound socket reports 0.0.0.0 until then
        return $"{IPAddress.Loopback}:{local.Port}"; // loopback delivery: source address arrives as 127.0.0.1, port is ours
    }

    /// <summary>Reads every control frame off an observer's stream until cancellation: PunchHints land in the queue, all other
    /// traffic (PeerJoined chatter, pongs) is drained so it can never mask or delay a hint.</summary>
    private static Task PumpHintsAsync(Stream stream, ConcurrentQueue<PunchHint> hints, CancellationToken ct) => Task.Run(async () =>
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var msg = await ControlFraming.ReadAsync(stream, ct);
                if (msg is null)
                {
                    return; // server closed the connection — nothing more will arrive
                }

                if (msg is PunchHint h)
                {
                    hints.Enqueue(h);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or SocketException) { /* teardown */ }
    }, CancellationToken.None);

    [Fact]
    public async Task Endpoint_Change_Emits_Exactly_One_PunchHint_And_Unchanged_Repeats_None()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        // Observer: a raw member of the default network whose control stream is pumped into a hint queue.
        var (connObs, regObs, rejObs, _) = await ControlClient.RegisterAsync(fx, null, "observer", cts.Token);
        using (connObs)
        {
            Assert.Null(rejObs);
            Assert.NotNull(regObs);

            // Target: another raw member of the SAME network; its observed endpoint is driven only by our probes.
            var (connT, regT, rejT, kpT) = await ControlClient.RegisterAsync(fx, null, "restart-peer", cts.Token);
            using (connT)
            {
                Assert.Null(rejT);
                Assert.NotNull(regT);

                var hints = new ConcurrentQueue<PunchHint>();
                _ = PumpHintsAsync(connObs.GetStream(), hints, cts.Token);
                var targetHex = Identity.Display(kpT.Id);

                // First observation (socket A): the endpoint merely rides the PeerJoined entry — no hint kick at join time. Unchanged repeats from the SAME source stay silent too:
                // the in-lock "changed" comparison is the dedupe.
                using var udpA = new UdpClient();
                await ProbeAsync(udpA, fx.Server.UdpPort, kpT.Id, cts.Token);
                for (int i = 0; i < 3; i++)
                {
                    await ProbeAsync(udpA, fx.Server.UdpPort, kpT.Id, cts.Token);
                    await Task.Delay(80, cts.Token);
                }

                Assert.Empty(hints); // zero hints while the source never changes ...

                // The restart scenario: socket B (new port) probes -> exactly ONE hint naming the member with its fresh "ip:port".
                using var udpB = new UdpClient();
                var epB = await ProbeAsync(udpB, fx.Server.UdpPort, kpT.Id, cts.Token);
                await ControlClient.WaitUntilAsync(() => !hints.IsEmpty, cts.Token);

                // Repeats from the NEW source: zero further hints (the change already fired).
                for (int i = 0; i < 3; i++)
                {
                    await ProbeAsync(udpB, fx.Server.UdpPort, kpT.Id, cts.Token);
                    await Task.Delay(80, cts.Token);
                }

                var all = hints.ToArray(); // settle: no echo storm behind the change either
                Assert.Single(all); // exactly one hint for the change ...
                Assert.Equal(targetHex, all[0].FromNodeIdHex); // ... naming the observed member ...
                Assert.Contains(epB, all[0].Endpoints); // ... carrying its new "ip:port" (single-entry list by construction)

                await Task.Delay(300, cts.Token);
                Assert.Single(hints); // and still silent after settling on B
            }
        }
    }

    [Fact]
    public async Task PunchHints_Do_Not_Cross_Networks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]); // mirror MultiNetworkTests isolation style

        // Observer lives in "work"; the probed member is a default-network member. Two genuine endpoint changes for it —
        // directory traffic never crosses partitions, so the work observer must see zero hints (the identical mechanics on
        // the SAME network are proven by Endpoint_Change_Emits_Exactly_One_PunchHint_And_Unchanged_Repeats_None).
        var (connObs, regObs, rejObs, _) = await ControlClient.RegisterAsync(fx, "work", "work-observer", cts.Token);
        using (connObs)
        {
            Assert.Null(rejObs);
            Assert.NotNull(regObs);

            var (connT, regT, rejT, kpT) = await ControlClient.RegisterAsync(fx, null, "default-peer", cts.Token);
            using (connT)
            {
                Assert.Null(rejT);
                Assert.NotNull(regT);

                var hints = new ConcurrentQueue<PunchHint>();
                _ = PumpHintsAsync(connObs.GetStream(), hints, cts.Token);

                using var udpA = new UdpClient();
                await ProbeAsync(udpA, fx.Server.UdpPort, kpT.Id, cts.Token); // initial observation in the default net
                using var udpB = new UdpClient();
                await ProbeAsync(udpB, fx.Server.UdpPort, kpT.Id, cts.Token); // a change (new source port) — still default-net only

                await Task.Delay(700, cts.Token); // generous: on loopback any leak would land within milliseconds
                Assert.Empty(hints);
            }
        }
    }
}
