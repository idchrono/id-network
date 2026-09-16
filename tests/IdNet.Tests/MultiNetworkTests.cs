using System.Net;
using System.Net.Sockets;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Multi-network coordination server (plan T1): per-network registries, MAC binding to the target network,
/// directory/broadcast isolation, per-subnet IP allocation, and the management-plane contracts (INetworkRegistry /
/// IDeviceDirectory) served live from the same state. Control clients are raw (no MeshNode) so the assertions are
/// about the protocol, not the agent.</summary>
public class MultiNetworkTests
{
    private static readonly byte[] PskDefault = System.Text.Encoding.UTF8.GetBytes("default-net-psk-0123456789abcdef");
    private static readonly byte[] PskWork = System.Text.Encoding.UTF8.GetBytes("work-net-psk-fedcba9876543210");

    /// <summary>Two hosted networks: the legacy default (100.64.0.0/16) and a fresh one on a /24 outside it.</summary>
    private static CoordinationServer TwoNetServer(out NetworkStore store)
    {
        store = new NetworkStore(null, PskDefault);
        store.Create("work"); // allocates 100.65.1.0/24 + its own random PSK
        var server = new CoordinationServer(store.Snapshot(), tcpPort: 0, udpPort: 0);
        server.Start();
        return server;
    }

    private static byte[] WorkPsk(NetworkStore store) => store.Snapshot().First(n => n.Id == "work").Psk;

    /// <summary>Dials the control port and sends a Register (optionally for a named network, with the matching MAC
    /// form); returns the connection, the reply and the identity that registered.</summary>
    private static async Task<(TcpClient Conn, Registered? Reg, RegisterRejected? Rej, KeyPair Kp)> RegisterAsync(
        CoordinationServer server, byte[] psk, string? network, string hostname, CancellationToken ct, bool legacyMacForm = false)
    {
        var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        var stream = conn.GetStream();

        var kp = KeyPair.Generate();
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();
        // The MAC form must match the Network field: absent field = legacy form, named network = network-bound form.
        var mac = legacyMacForm
            ? Membership.ComputeMac(psk, nodeId, pub).ToHex()
            : (network is null ? Membership.ComputeMac(psk, nodeId, pub) : Membership.ComputeMacForNetwork(psk, network, nodeId, pub)).ToHex();

        await ControlFraming.WriteAsync(stream, new Register { NodeIdHex = nodeId, PubKeyHex = pub, Hostname = hostname, Network = network, AuthMac = mac }, ct);
        var reply = await ControlFraming.ReadAsync(stream, ct);
        return (conn, reply as Registered, reply as RegisterRejected, kp);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline || ct.IsCancellationRequested) throw new TimeoutException("condition not met in time");
            await Task.Delay(20, ct);
        }
    }

    [Fact]
    public async Task Legacy_Client_Without_Network_Joins_Default_On_Legacy_Subnet()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = TwoNetServer(out _);

        var (conn, reg, rej, _) = await RegisterAsync(server, PskDefault, network: null, "legacy-laptop", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            var r = reg!;
            Assert.Equal(NetworkStore.DefaultSubnet, r.Subnet); // legacy clients see the legacy range
            Assert.StartsWith("100.64.0.", r.AssignedIp);
        }
    }

    [Fact]
    public async Task Named_Network_Uses_Bound_Mac_And_Its_Subnet()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = TwoNetServer(out var store);

        var (conn, reg, rej, _) = await RegisterAsync(server, WorkPsk(store), "work", "work-pc", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            var r = reg!;
            Assert.Equal("100.65.1.0/24", r.Subnet);
            Assert.StartsWith("100.65.1.", r.AssignedIp);
        }
    }

    [Theory]
    [InlineData(true)]  // legacy (unbound) MAC form against a NAMED network must not be enough
    [InlineData(false)] // and the OTHER network's PSK (bound form) must not be enough
    public async Task Wrong_Mac_For_Target_Network_Is_Rejected(bool legacyForm)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = TwoNetServer(out var store);
        var refused = new List<RegistrationRefused>();
        server.RegistrationRefused += r => { lock (refused) refused.Add(r); };

        var (conn, reg, rej, _) = await RegisterAsync(
            server, legacyForm ? WorkPsk(store) : PskDefault, "work", "intruder", cts.Token, legacyMacForm: legacyForm);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej); Assert.Contains("PSK", rej!.Reason);
        }
        await WaitUntilAsync(() => { lock (refused) return refused.Count > 0; }, cts.Token);
        lock (refused) Assert.Equal("work", refused[0].NetworkId); // operator sees WHICH network was targeted
    }

    [Fact]
    public async Task Unknown_Network_Is_Rejected_With_Its_Id()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = TwoNetServer(out var store);

        var (conn, reg, rej, _) = await RegisterAsync(server, WorkPsk(store), "nope", "ghost", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej); Assert.Contains("unknown network 'nope'", rej!.Reason);
        }
    }

    [Fact]
    public async Task Directories_And_Broadcasts_Dont_Cross_Networks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = TwoNetServer(out var store);

        // Alice (default) registers first, then Bob (work). Bob's snapshot must be empty of Alice, and Alice must
        // never receive a PeerJoined for Bob.
        var (connA, regA, rejA, _) = await RegisterAsync(server, PskDefault, null, "alice-laptop", cts.Token);
        using (connA)
        {
            Assert.NotNull(regA);
            Assert.Empty(regA.Peers);

            var (connB, regB, rejB, _) = await RegisterAsync(server, WorkPsk(store), "work", "bob-pc", cts.Token);
            using (connB)
            {
                Assert.NotNull(regB);
                Assert.Empty(regB.Peers); // work network has no other members — and default's Alice is invisible

                // Management plane (while both are live: the server drops a member the moment its control socket closes):
                // per-network device lists are disjoint and named.
                var a = server.GetDevices("default").Single();
                var b = server.GetDevices("work").Single();
                Assert.Equal(("alice-laptop", "bob-pc"), (a.Name, b.Name));
                Assert.NotEqual(a.NodeIdHex, b.NodeIdHex);
                Assert.Empty(server.GetDevices("nope"));

                // No cross-network broadcast may arrive on Alice's control stream (a 2 s quiet window is enough: a
                // same-network join would have delivered PeerJoined instantly).
                using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(2_000));
                var linked = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, quiet.Token);
                ControlMessage? late = null;
                try { late = await ControlFraming.ReadAsync(connA.GetStream(), linked.Token); }
                catch (OperationCanceledException) { }
                Assert.Null(late); // silence = Bob's join stayed inside the "work" partition
            }
        }
    }

    [Fact]
    public async Task Same_NodeId_Cannot_Join_Two_Networks()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = TwoNetServer(out var store);

        // One keypair, two networks: the second join (with a valid MAC for ITS network) must be refused.
        var kp = KeyPair.Generate();
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();
        var macDefault = Membership.ComputeMac(PskDefault, nodeId, pub).ToHex();

        using var conn1 = new TcpClient();
        await conn1.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), cts.Token);
        var s1 = conn1.GetStream();
        await ControlFraming.WriteAsync(s1, new Register { NodeIdHex = nodeId, PubKeyHex = pub, Hostname = "dual", AuthMac = macDefault }, cts.Token);
        Assert.IsType<Registered>(await ControlFraming.ReadAsync(s1, cts.Token));

        var macWork = Membership.ComputeMacForNetwork(WorkPsk(store), "work", nodeId, pub).ToHex();
        using var conn2 = new TcpClient();
        await conn2.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), cts.Token);
        var s2 = conn2.GetStream();
        await ControlFraming.WriteAsync(s2, new Register { NodeIdHex = nodeId, PubKeyHex = pub, Hostname = "dual", Network = "work", AuthMac = macWork }, cts.Token);
        var reply = Assert.IsType<RegisterRejected>(await ControlFraming.ReadAsync(s2, cts.Token));
        Assert.Contains("already registered", reply.Reason);
    }

    [Fact]
    public async Task Presence_Events_Carry_Network_And_Directory_Resolves_Within_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var server = TwoNetServer(out var store);

        var events = new List<DeviceEvent>();
        ((INetworkRegistry)server).PresenceChanged += e => { lock (events) events.Add(e); };

        var (conn, reg, rej, kp) = await RegisterAsync(server, WorkPsk(store), "work", "alice-pc", cts.Token);
        using (conn)
        {
            Assert.NotNull(reg);
            var r = reg!;
            await WaitUntilAsync(() => { lock (events) return events.Any(e => e.Joined && e.NetworkId == "work" && e.NodeIdHex == Identity.Display(kp.Id)); }, cts.Token);

            // DNS-by-name directory: case-insensitive within the network, NXDOMAIN across networks and when absent.
            Assert.True(server.TryResolve("work", "ALICE-PC", out var ip));
            Assert.Equal(r.AssignedIp, ip);
            Assert.False(server.TryResolve("default", "alice-pc", out _));
            Assert.False(server.TryResolve("nope", "alice-pc", out _));
        }
    }
}
