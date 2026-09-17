using System.Net;
using System.Net.Sockets;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>Per-client registration (plan SPLIT T2, revised): a node with a web-UI record is admitted when the record
/// is not revoked, its pubkey matches, and the MAC verifies against the shared NETWORK PSK (the record's config
/// carries exactly that PSK). A node without a record falls back to the shared-PSK join on the default network only,
/// and is refused on any other (record-only) network. Raw control clients (no MeshNode) so the assertions are about
/// the protocol. The server is wired to a real (in-memory) ClientStore via clientLookup.</summary>
public class PerClientKeyTests
{
    /// <summary>Two-network server (legacy default + a record-only "work") wired to an in-memory ClientStore.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly CoordinationServer Server;
        public readonly ClientStore Clients;
        public readonly NetworkStore Networks;

        private Fixture(CoordinationServer server, ClientStore clients, NetworkStore networks)
        { Server = server; Clients = clients; Networks = networks; }

        public static Fixture Create()
        {
            var networks = new NetworkStore(null, ControlClient.PskDefault);
            networks.Create("work"); // a record-only network (no shared-PSK joins accepted here)
            var clients = new ClientStore(null, 7443, 7443, id => networks.Snapshot().First(n => n.Id == id).Psk);
            var server = new CoordinationServer(networks.Snapshot(), tcpPort: 0, udpPort: 0, clientLookup: clients.FindByNodeId);
            server.Start();
            return new Fixture(server, clients, networks);
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    /// <summary>The identity + secret a generated config implies (what the client-side agent would use).</summary>
    private static (string NodeId, string Pub, byte[] Psk, string Network) IdentOf(ClientConfig cfg)
    {
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex!));
        return (Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network!);
    }

    private static async Task<(TcpClient Conn, Registered? Reg, RegisterRejected? Rej)> RawRegisterAsync(
        CoordinationServer server, string nodeId, string pub, byte[] psk, string? network, string hostname, CancellationToken ct)
    {
        var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        var stream = conn.GetStream();
        // MAC form must match the Network field: absent = legacy form, named = network-bound form (the client's rule).
        var mac = (network is null
            ? Membership.ComputeMac(psk, nodeId, pub)
            : Membership.ComputeMacForNetwork(psk, network, nodeId, pub)).ToHex();
        await ControlFraming.WriteAsync(stream, new Register { NodeIdHex = nodeId, PubKeyHex = pub, Hostname = hostname, Network = network, AuthMac = mac }, ct);
        var reply = await ControlFraming.ReadAsync(stream, ct);
        return (conn, reply as Registered, reply as RegisterRejected);
    }

    [Fact]
    public async Task Per_Client_Record_Is_Admitted_With_The_Network_Psk()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("default", "office-phone", stealth: false, dns: null, serverHost: "vps");
        var (nodeId, pub, psk, network) = IdentOf(cfg); // psk here is the NETWORK's PSK (the config carries it)

        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, nodeId, pub, psk, network, "office-phone", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            Assert.StartsWith("100.64.0.", reg!.AssignedIp); // default-network subnet
        }
    }

    [Fact]
    public async Task Per_Client_On_Named_Network_Is_Admitted()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("work", "work-laptop", stealth: false, dns: null, serverHost: "vps");
        var (nodeId, pub, psk, network) = IdentOf(cfg);

        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, nodeId, pub, psk, network, "work-laptop", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            Assert.StartsWith("100.65.", reg!.AssignedIp); // the work network's own subnet, not the legacy range
        }
    }

    [Fact]
    public async Task Revoked_Client_Is_Refused_And_Cannot_Rejoin()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("default", "doomed", stealth: false, dns: null, serverHost: "vps");
        var (nodeId, pub, psk, network) = IdentOf(cfg);

        Assert.True(fx.Clients.RevokeClient("default", cfg.ClientId!));
        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, nodeId, pub, psk, network, "doomed", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("client revoked", rej!.Reason);
            Assert.Contains(cfg.ClientId!, rej.Reason);
        }
    }

    [Fact]
    public async Task Key_Mismatch_For_The_Record_Is_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("default", "phone", stealth: false, dns: null, serverHost: "vps");
        var (nodeId, _, psk, network) = IdentOf(cfg);

        // Claim the record's node id but present a DIFFERENT public key: the node id was minted for the record's key,
        // so a foreign key under the same id is a tampered/stolen config — refuse it.
        var impostor = KeyPair.Generate();
        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, nodeId, impostor.Public.ToHex(), psk, network, "phone", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("key mismatch", rej!.Reason);
            Assert.Contains(cfg.ClientId!, rej.Reason);
        }
    }

    [Fact]
    public async Task Record_With_Wrong_Network_Psk_Is_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("default", "phone", stealth: false, dns: null, serverHost: "vps");
        var (nodeId, pub, _, network) = IdentOf(cfg);
        var workPsk = fx.Networks.Snapshot().First(n => n.Id == "work").Psk;

        // Right keypair, but the OTHER network's PSK: the MAC won't verify against the default network's PSK, so a
        // client that holds the wrong network's secret must not register onto this one.
        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, nodeId, pub, workPsk, network, "phone", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("PSK", rej!.Reason);
        }
    }

    [Fact]
    public async Task Legacy_Default_Network_Still_Joins_Without_A_Record()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();

        // A pre-split client: local keypair + the shared default PSK, no clients.json record. Must keep working (R8).
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx.Server, ControlClient.PskDefault, null, "legacy-laptop", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            Assert.StartsWith("100.64.0.", reg!.AssignedIp);
        }
    }

    [Fact]
    public async Task Unknown_Client_For_A_Named_Network_Is_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var workPsk = fx.Networks.Snapshot().First(n => n.Id == "work").Psk;

        // A valid MAC for the "work" network's shared PSK is NOT enough: named networks are per-client only now.
        var kp = KeyPair.Generate();
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();
        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, nodeId, pub, workPsk, "work", "ghost", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("unknown client for network 'work'", rej!.Reason);
        }
    }
}
