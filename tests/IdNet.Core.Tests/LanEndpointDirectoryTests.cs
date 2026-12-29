using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan lan-direct #178, task 02: the server is the sanitizer and the courier of LAN endpoint claims. Covers the
/// registration path (mixed claims reach a late joiner's directory snapshot already sanitized), the live
/// <see cref="PeerJoined"/> broadcast carrying them, and a member that declared nothing reading as null (the wire key absent
/// — the JSON shape itself is pinned in <see cref="LanEndpointsTests"/>).</summary>
public class LanEndpointDirectoryTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sanitized_Claims_Reach_A_Late_Joiner_Snapshot()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (cfgA, kpA) = fx.Mint();
        var nodeIdA = Identity.Display(kpA.Id);
        var (connA, regA, rejA) = await ControlClient.RawRegisterAsync(fx.Server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "lan-claimer", cts.Token,
            lanAddresses: ["192.168.50.7:41000", "8.8.8.8:1", "100.64.1.1:1", "junk", "10.0.0.5:446"]);
        Assert.NotNull(regA); // mixed claims never reject the registration — bad entries are dropped

        try
        {
            var (cfgB, kpB) = fx.Mint();
            var (connB, regB, rejB) = await ControlClient.RawRegisterAsync(fx.Server, kpB, Convert.FromHexString(cfgB.ServerPubHex), cfgB.Network, "late-joiner", cts.Token);
            Assert.NotNull(regB);

            var entry = regB!.Peers.First(p => p.NodeIdHex == nodeIdA); // the directory snapshot holds the sanitizer's output, in order
            Assert.Equal(new[] { "192.168.50.7:41000", "10.0.0.5:446" }, entry.LanAddresses);
            connB.Dispose();
        }
        finally { connA.Dispose(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Live_PeerJoined_Carries_The_Claims()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (cfgO, kpO) = fx.Mint();
        var (connO, regO, rejO) = await ControlClient.RawRegisterAsync(fx.Server, kpO, Convert.FromHexString(cfgO.ServerPubHex), cfgO.Network, "observer", cts.Token);
        Assert.NotNull(regO);

        var (cfgA, kpA) = fx.Mint();
        var nodeIdA = Identity.Display(kpA.Id);
        var (connA, regA, rejA) = await ControlClient.RawRegisterAsync(fx.Server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "late-claimer", cts.Token,
            lanAddresses: ["172.20.0.9:50000"]);
        Assert.NotNull(regA);

        try
        {
            // Read the observer's frames until its PeerJoined arrives (control pings may interleave) and check the entry.
            PeerJoined? joined = null;
            while (!cts.IsCancellationRequested && joined is null)
            {
                if (await ControlFraming.ReadAsync(connO.GetStream(), cts.Token) is PeerJoined j)
                {
                    joined = j;
                }
            }

            Assert.Equal(nodeIdA, joined!.Peer.NodeIdHex);
            Assert.Equal(new[] { "172.20.0.9:50000" }, joined.Peer.LanAddresses);
        }
        finally
        {
            connA.Dispose();
            connO.Dispose();
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Member_Without_Claims_Reads_As_None()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (cfgA, kpA) = fx.Mint();
        var nodeIdA = Identity.Display(kpA.Id);
        var (connA, regA, rejA) = await ControlClient.RawRegisterAsync(fx.Server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "quiet", cts.Token); // pre-lan-direct register: no field
        Assert.NotNull(regA);

        try
        {
            var (cfgB, kpB) = fx.Mint();
            var (connB, regB, rejB) = await ControlClient.RawRegisterAsync(fx.Server, kpB, Convert.FromHexString(cfgB.ServerPubHex), cfgB.Network, "watcher", cts.Token);
            Assert.NotNull(regB);

            Assert.Null(regB!.Peers.First(p => p.NodeIdHex == nodeIdA).LanAddresses); // null = absent on the wire = no direct capability
            connB.Dispose();
        }
        finally { connA.Dispose(); }
    }

    // ---- transport echo (plan tcp-badge #186, task 02) --------------------------------------------------------------------------------------------------------------------------------
    // The registration-declared transport is the directory truth: stored verbatim, echoed to every reader, absent = udp.

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Declared_Transport_Reaches_A_Late_Joiner_Snapshot()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (cfgA, kpA) = fx.Mint();
        var nodeIdA = Identity.Display(kpA.Id);
        var (connA, regA, rejA) = await ControlClient.RawRegisterAsync(fx.Server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "tcp-member", cts.Token,
            transport: "tcp");
        Assert.NotNull(regA);

        try
        {
            var (cfgB, kpB) = fx.Mint();
            var (connB, regB, rejB) = await ControlClient.RawRegisterAsync(fx.Server, kpB, Convert.FromHexString(cfgB.ServerPubHex), cfgB.Network, "late-joiner", cts.Token);
            Assert.NotNull(regB);

            Assert.Equal("tcp", regB!.Peers.First(p => p.NodeIdHex == nodeIdA).Transport); // the declaration rides the snapshot verbatim
            connB.Dispose();
        }
        finally { connA.Dispose(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Live_PeerJoined_Carries_The_Declared_Transport()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (cfgO, kpO) = fx.Mint();
        var (connO, regO, rejO) = await ControlClient.RawRegisterAsync(fx.Server, kpO, Convert.FromHexString(cfgO.ServerPubHex), cfgO.Network, "observer", cts.Token);
        Assert.NotNull(regO);

        var (cfgA, kpA) = fx.Mint();
        var nodeIdA = Identity.Display(kpA.Id);
        var (connA, regA, rejA) = await ControlClient.RawRegisterAsync(fx.Server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "late-tcp", cts.Token,
            transport: "tcp");
        Assert.NotNull(regA);

        try
        {
            PeerJoined? joined = null;
            while (!cts.IsCancellationRequested && joined is null)
            {
                if (await ControlFraming.ReadAsync(connO.GetStream(), cts.Token) is PeerJoined j)
                {
                    joined = j;
                }
            }

            Assert.Equal(nodeIdA, joined!.Peer.NodeIdHex);
            Assert.Equal("tcp", joined.Peer.Transport);
        }
        finally
        {
            connA.Dispose();
            connO.Dispose();
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Member_Without_A_Transport_Reads_As_Udp()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create();

        var (cfgA, kpA) = fx.Mint();
        var nodeIdA = Identity.Display(kpA.Id);
        var (connA, regA, rejA) = await ControlClient.RawRegisterAsync(fx.Server, kpA, Convert.FromHexString(cfgA.ServerPubHex), cfgA.Network, "old-member", cts.Token); // pre-#186 register: no transport key
        Assert.NotNull(regA);

        try
        {
            var (cfgB, kpB) = fx.Mint();
            var (connB, regB, rejB) = await ControlClient.RawRegisterAsync(fx.Server, kpB, Convert.FromHexString(cfgB.ServerPubHex), cfgB.Network, "watcher", cts.Token);
            Assert.NotNull(regB);

            Assert.Null(regB!.Peers.First(p => p.NodeIdHex == nodeIdA).Transport); // null = absent = udp (an old member keeps the direct-capable reading)
            connB.Dispose();
        }
        finally { connA.Dispose(); }
    }
}
