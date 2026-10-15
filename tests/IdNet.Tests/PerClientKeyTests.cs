using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using Xunit;

namespace IdNet.Tests;

/// <summary>Per-client registration (plan SPLIT T2, revised): a node is admitted only when it holds a web-UI record —
/// not revoked, pubkey matches, MAC verifies against the shared NETWORK PSK (the record's config carries exactly that
/// PSK). A node without a record is refused (the removed legacy path). Raw control clients (no MeshNode) so the
/// assertions are about the protocol. The server is wired to a real (in-memory) ClientStore via clientLookup.</summary>
public class PerClientKeyTests
{
    /// <summary>Server wired to an in-memory ClientStore, exactly as production.</summary>
    private sealed class Fixture : IAsyncDisposable
    {
        public readonly CoordinationServer Server;
        public readonly ClientStore Clients;

        private Fixture(CoordinationServer server, ClientStore clients)
        { Server = server; Clients = clients; }

        public static Fixture Create()
        {
            var networks = new NetworkStore(null, ControlClient.PskDefault);
            var clients = new ClientStore(null, networks.Snapshot().Psk);
            var server = new CoordinationServer(networks.Snapshot(), tcpPort: 0, udpPort: 0, clientLookup: clients.FindByNodeId);
            server.Start();
            return new Fixture(server, clients);
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    /// <summary>The identity + secret a generated config implies (what the client-side agent would use).</summary>
    private static (string NodeId, string Pub, byte[] Psk, string Network) IdentOf(ClientConfig cfg)
    {
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex));
        return (Identity.Display(kp.Id), kp.Public.ToHex(), Convert.FromHexString(cfg.PskHex), cfg.Network);
    }

    [Fact]
    public async Task Per_Client_Record_Is_Admitted_With_The_Network_Psk()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("office-phone", stealth: false, serverHost: "vps");
        var (nodeId, pub, psk, network) = IdentOf(cfg); // psk here is the NETWORK's PSK (the config carries it)

        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, psk, network, "office-phone", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.NotNull(reg);
            Assert.StartsWith("100.64.0.", reg!.AssignedIp); // default-network subnet
        }
    }

    [Fact]
    public async Task Register_For_A_Non_Default_Network_Is_Refused_With_A_Clear_Reason()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("work-laptop", stealth: false, serverHost: "vps");
        var (nodeId, pub, psk, _) = IdentOf(cfg);

        // The wire field stays (old configs carry it) but the server hosts exactly one network: anything else is
        // refused with the reason that tells the operator what to do — re-import from the web ui.
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, psk, "work", "work-laptop", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("single-network server", rej!.Reason);
            Assert.Contains("re-import a config from the server web ui", rej.Reason);
        }
    }

    [Fact]
    public async Task Revoked_Client_Is_Refused_And_Cannot_Rejoin()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("doomed", stealth: false, serverHost: "vps");
        var (nodeId, pub, psk, network) = IdentOf(cfg);

        Assert.True(fx.Clients.RevokeClient(cfg.ClientId!));
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, psk, network, "doomed", cts.Token);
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
        var cfg = fx.Clients.CreateClient("phone", stealth: false, serverHost: "vps");
        var (nodeId, _, psk, network) = IdentOf(cfg);

        // Claim the record's node id but present a DIFFERENT public key: the node id was minted for the record's key,
        // so a foreign key under the same id is a tampered/stolen config — refuse it.
        var impostor = KeyPair.Generate();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, impostor.Public.ToHex(), psk, network, "phone", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("key mismatch", rej!.Reason);
            Assert.Contains(cfg.ClientId!, rej.Reason);
        }
    }

    [Fact]
    public async Task Record_With_Wrong_Psk_Is_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();
        var cfg = fx.Clients.CreateClient("phone", stealth: false, serverHost: "vps");
        var (nodeId, pub, _, network) = IdentOf(cfg);
        var wrongPsk = System.Text.Encoding.UTF8.GetBytes("wrong-psk-0123456789abcdefghij");

        // Right keypair, but the wrong PSK: the MAC won't verify against the network's PSK, so a client that holds
        // the wrong secret must not register.
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, wrongPsk, network, "phone", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("PSK", rej!.Reason);
        }
    }

    [Fact]
    public async Task Unrecorded_Client_Is_Refused_Even_On_Default_Network()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();

        // The removed legacy form: local keypair + the shared default PSK, no clients.json record. Refused even on the
        // default network — every network is per-client now.
        var kp = KeyPair.Generate();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(),
            ControlClient.PskDefault, "default", "legacy-laptop", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("unknown client", rej!.Reason);
        }
    }

    [Fact]
    public async Task Register_For_An_Unknown_Network_Is_Refused_With_Its_Id()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = Fixture.Create();

        // A network id that is neither default nor known: refused before any record/MAC check, with the id quoted.
        var kp = KeyPair.Generate();
        var nodeId = Identity.Display(kp.Id);
        var pub = kp.Public.ToHex();
        var (conn, reg, rej) = await ControlClient.RawRegisterAsync(fx.Server, nodeId, pub, ControlClient.PskDefault, "nope", "ghost", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("single-network server", rej!.Reason);
            Assert.Contains("'nope'", rej.Reason);
        }
    }
}
