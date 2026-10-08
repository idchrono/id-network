using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Multi-network coordination server (plan T1): per-network registries, MAC binding to the target network,
/// directory/broadcast isolation, per-subnet IP allocation, and the management-plane contracts (INetworkRegistry /
/// IDeviceDirectory) served live from the same state. Control clients are raw (no MeshNode) so the assertions are
/// about the protocol, not the agent. Every admission is per-client: the node holds a web-UI record + the network PSK.</summary>
public class MultiNetworkTests
{
    [Fact]
    public async Task Registration_Without_A_Network_Is_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);

        // The removed legacy client form: a Register frame with no Network field. Refused with an explicit reason —
        // no silent hang, no implicit default-network join (the record check would refuse it even with one).
        var kp = KeyPair.Generate();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(),
            ControlClient.PskDefault, null, "legacy-laptop", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("legacy client", rej!.Reason);
        }
    }

    [Fact]
    public async Task Named_Network_Uses_Bound_Mac_And_Its_Subnet()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);

        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx, "work", "work-pc", cts.Token);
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
    [InlineData(true)]  // a legacy (unbound) MAC form against a NAMED network must not be enough
    [InlineData(false)] // and the OTHER network's PSK (bound form) must not be enough
    public async Task Wrong_Mac_For_Target_Network_Is_Rejected(bool legacyForm)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);
        var refused = new List<RegistrationRefused>();
        fx.Server.RegistrationRefused += r => { lock (refused) { refused.Add(r); } };

        // A known "work" client (the record exists), but a MAC that cannot verify against the work network's PSK:
        var (_, kp) = fx.Mint("work");
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();
        var mac = legacyForm
            ? Crypto.HmacSha256(ControlClient.WorkPsk(fx.Networks), System.Text.Encoding.UTF8.GetBytes($"{nodeId}|{pub}")).ToHex() // the removed legacy form, for show
            : Membership.ComputeMacForNetwork(ControlClient.PskDefault, "work", nodeId, pub).ToHex();

        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, ControlClient.WorkPsk(fx.Networks), "work", "intruder", cts.Token, authMac: mac);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej); Assert.Contains("PSK", rej!.Reason);
        }
        await ControlClient.WaitUntilAsync(() => { lock (refused) { return refused.Count > 0; } }, cts.Token);
        lock (refused)
        {
            Assert.Equal("work", refused[0].NetworkId); // operator sees WHICH network was targeted
        }
    }

    [Fact]
    public async Task Unknown_Network_Is_Rejected_With_Its_Id()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);

        // The network check precedes the record check, so any keypair will do.
        var kp = KeyPair.Generate();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(),
            ControlClient.WorkPsk(fx.Networks), "nope", "ghost", cts.Token);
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
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);
        var server = fx.Server;

        // Alice (default) registers first, then Bob (work). Bob's snapshot must be empty of Alice, and Alice must
        // never receive a PeerJoined for Bob.
        var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, null, "alice-laptop", cts.Token);
        using (connA)
        {
            Assert.NotNull(regA);
            Assert.Empty(regA.Peers);

            var (connB, regB, rejB, _) = await ControlClient.RegisterAsync(fx, "work", "bob-pc", cts.Token);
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
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);

        // One keypair, two networks (a record minted per network): the second join (with a valid MAC for ITS network)
        // must be refused.
        var (_, kp) = fx.Mint("default");
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();
        fx.Clients.EnsureClient("work", "dual-work", nodeId, pub); // the same identity configured for work too

        // conn1 stays open through the second attempt: the cross-network check only sees LIVE members.
        var (conn1, reg1, _) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, ControlClient.PskDefault, "default", "dual", cts.Token);
        using var keep1 = conn1; // disposed at the end of the method, after the second attempt
        Assert.NotNull(reg1);

        var (conn2, reg2, rej2) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, ControlClient.WorkPsk(fx.Networks), "work", "dual", cts.Token);
        using (conn2)
        {
            Assert.Null(reg2);
            Assert.NotNull(rej2);
            Assert.Contains("already registered", rej2!.Reason);
        }
    }

    [Fact]
    public async Task Presence_Events_Carry_Network_And_Directory_Resolves_Within_It()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(extraNetworks: ["work"]);
        var server = fx.Server;

        var events = new List<DeviceEvent>();
        ((INetworkRegistry)server).PresenceChanged += e => { lock (events) { events.Add(e); } };

        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, "work", "alice-pc", cts.Token);
        using (conn)
        {
            Assert.NotNull(reg);
            var r = reg!;
            await ControlClient.WaitUntilAsync(() => { lock (events) { return events.Any(e => e.Joined && e.NetworkId == "work" && e.NodeIdHex == Identity.Display(kp.Id)); } }, cts.Token);

            // DNS-by-name directory: case-insensitive within the network, NXDOMAIN across networks and when absent.
            Assert.True(server.TryResolve("work", "ALICE-PC", out var ip));
            Assert.Equal(r.AssignedIp, ip);
            Assert.False(server.TryResolve("default", "alice-pc", out _));
            Assert.False(server.TryResolve("nope", "alice-pc", out _));
        }
    }

    [Fact]
    public async Task Static_Ip_Persists_Across_Server_Restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var networks = new NetworkStore(null, ControlClient.PskDefault);
        var clients = new ClientStore(null, 7443, 7443, id => networks.Snapshot().First(n => n.Id == id).Psk);

        string assignedIp;
        KeyPair kp;
        await using (var fx = MeshServerFixture.Create(networks, clients))
        {
            var (conn, reg, rej, k) = await ControlClient.RegisterAsync(fx, "default", "persist-test", cts.Token);
            using (conn)
            {
                Assert.Null(rej);
                Assert.NotNull(reg);
                assignedIp = reg!.AssignedIp;
                kp = k;
            }
        }

        await using (var fx2 = MeshServerFixture.Create(networks, clients))
        {
            var nodeId = Identity.Display(kp.Id);
            var mac = Membership.ComputeMacForNetwork(ControlClient.PskDefault, "default", nodeId, kp.Public.ToHex()).ToHex();
            var (conn2, reg2, rej2) = await ControlClient.RawRegisterAsync(fx2.Server, nodeId, kp.Public.ToHex(),
                ControlClient.PskDefault, "default", "persist-test", cts.Token, authMac: mac);
            using (conn2)
            {
                Assert.Null(rej2);
                Assert.NotNull(reg2);
                Assert.Equal(assignedIp, reg2!.AssignedIp);
            }
        }
    }

    [Fact]
    public async Task New_Client_Does_Not_Collide_With_Persisted_Ip()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var networks = new NetworkStore(null, ControlClient.PskDefault);
        var clients = new ClientStore(null, 7443, 7443, id => networks.Snapshot().First(n => n.Id == id).Psk);

        string firstIp;
        await using (var fx = MeshServerFixture.Create(networks, clients))
        {
            var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx, "default", "first-client", cts.Token);
            using (conn)
            {
                Assert.Null(rej);
                firstIp = reg!.AssignedIp;
            }
        }

        await using (var fx2 = MeshServerFixture.Create(networks, clients))
        {
            var (conn2, reg2, rej2, _) = await ControlClient.RegisterAsync(fx2, "default", "second-client", cts.Token);
            using (conn2)
            {
                Assert.Null(rej2);
                Assert.NotEqual(firstIp, reg2!.AssignedIp);
            }
        }
    }

    [Fact]
    public async Task Revoked_Client_Ip_Is_Reused_By_New_Client()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var networks = new NetworkStore(null, ControlClient.PskDefault);
        var clients = new ClientStore(null, 7443, 7443, id => networks.Snapshot().First(n => n.Id == id).Psk);

        string revokedIp;
        ClientConfig revokedCfg;
        await using (var fx = MeshServerFixture.Create(networks, clients))
        {
            var (cfg, kp) = fx.Mint("default", "to-revoke");
            revokedCfg = cfg;
            var mac = Membership.ComputeMacForNetwork(ControlClient.PskDefault, "default", Identity.Display(kp.Id), kp.Public.ToHex()).ToHex();
            var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(),
                ControlClient.PskDefault, "default", "to-revoke", cts.Token, authMac: mac);
            using (conn)
            {
                Assert.Null(rej);
                revokedIp = reg!.AssignedIp;
            }
            clients.RevokeClient("default", cfg.ClientId!);
        }

        await using (var fx2 = MeshServerFixture.Create(networks, clients))
        {
            var (conn2, reg2, rej2, _) = await ControlClient.RegisterAsync(fx2, "default", "after-revoke", cts.Token);
            using (conn2)
            {
                Assert.Null(rej2);
                Assert.Equal(revokedIp, reg2!.AssignedIp);
            }
        }
    }
}
