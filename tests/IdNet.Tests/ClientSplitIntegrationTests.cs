using System.Net;
using System.Net.Sockets;
using IdNet.Core;
using Xunit;

namespace IdNet.Tests;

/// <summary>End-to-end for the server/client split (plan SPLIT T9): web-UI-minted per-client configs (node key + the
/// shared network PSK, from a real ClientStore) drive actual MeshNodes over localhost, against a server wired to the
/// store exactly as production (clientLookup + evict on revoke). Covers: two per-client configs join and ping over
/// the mesh (network stealth on both planes, both directions); revoke severs the live session and refuses rejoin; a
/// server restart restores clients.json and the client reconnects with the same config. In-process like
/// <see cref="IntegrationTests"/> — no TUN root, no Android, no docker.</summary>
public class ClientSplitIntegrationTests
{
    private static readonly byte[] SharedPsk = System.Text.Encoding.UTF8.GetBytes("split-e2e-default-psk-0123456789");

    /// <summary>A server wired to a store the way Program.cs does it. The store may be in-memory (null path) or
    /// file-backed (for the restart test).</summary>
    private static CoordinationServer MakeServer(NetworkStore networks, ClientStore clients)
    {
        var server = new CoordinationServer(networks.Snapshot(), tcpPort: 0, udpPort: 0,
            clientLookup: clients.FindByNodeId);
        server.Start();
        clients.ClientRevoked += e => server.EvictMember(e.NetworkId, e.NodeIdHex); // R7: drop the live session
        return server;
    }

    private static NetworkStore TwoNetworks()
    {
        var networks = new NetworkStore(null, SharedPsk);
        networks.Create("work");
        return networks;
    }

    /// <summary>An in-memory (or file-backed) ClientStore resolving each network to its shared PSK, exactly as the
    /// production wiring does — the value stamped into every generated config's pskHex.</summary>
    private static ClientStore MakeStore(NetworkStore networks, string? path) =>
        new(path, 7443, 7443, id => networks.Snapshot().First(n => n.Id == id).Psk);

    /// <summary>Build a MeshNode from a server-generated config, dialing the server's real ephemeral ports (the
    /// config's published ports are placeholders in-test; the agent dials what we point it at).</summary>
    private static MeshNode NodeFromConfig(CoordinationServer server, ClientConfig cfg, ITun tun)
    {
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex!));
        var psk = Convert.FromHexString(cfg.PskHex);
        var opt = new MeshNode.Options(
            new IPEndPoint(IPAddress.Loopback, server.TcpPort),
            new IPEndPoint(IPAddress.Loopback, server.UdpPort),
            Stealth: cfg.Stealth, NetworkId: cfg.Network, Name: cfg.Name);
        return new MeshNode(kp, psk, tun, opt);
    }

    /// <summary>A minimal IPv4 header (enough for MeshNode to read the destination) carrying a payload.</summary>
    private static byte[] FakeIpv4(IPAddress dst, string payload)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45;
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 8_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }

    /// <summary>A plain (non-stealth) control Register — used to assert the explicit refusal reason, since a revoked
    /// client's key is out of the sniffer's candidate list and a stealth channel would simply fail to open.</summary>
    private static async Task<(TcpClient Conn, Registered? Reg, RegisterRejected? Rej)> RawRegisterAsync(
        CoordinationServer server, string nodeId, string pub, byte[] psk, string? network, string hostname, CancellationToken ct)
    {
        var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        var stream = conn.GetStream();
        var mac = (network is null
            ? Membership.ComputeMac(psk, nodeId, pub)
            : Membership.ComputeMacForNetwork(psk, network, nodeId, pub)).ToHex();
        await ControlFraming.WriteAsync(stream, new Register { NodeIdHex = nodeId, PubKeyHex = pub, Hostname = hostname, Network = network, AuthMac = mac }, ct);
        var reply = await ControlFraming.ReadAsync(stream, ct);
        return (conn, reply as Registered, reply as RegisterRejected);
    }

    [Fact]
    public async Task Two_Per_Client_Configs_Join_And_Ping_Over_Mesh()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var networks = TwoNetworks();
        var clients = MakeStore(networks, null); // in-memory
        await using var server = MakeServer(networks, clients);

        var cfgA = clients.CreateClient("default", "alice", stealth: true, dns: null, serverHost: "vps");
        var cfgB = clients.CreateClient("default", "bob", stealth: true, dns: null, serverHost: "vps");

        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        await using var a = NodeFromConfig(server, cfgA, tunA);
        await using var b = NodeFromConfig(server, cfgB, tunB);

        var gotB = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = obsB.RunAsync((pkt, len, _) => { gotB.TrySetResult(pkt[..len]); return ValueTask.CompletedTask; }, cts.Token);

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);

        // Both admitted via the per-client path (overlay IPs assigned) and each learned the other's endpoint.
        await WaitUntilAsync(() => a.OverlayIp is not null && b.OverlayIp is not null
            && a.GetEndpointsFor(b.NodeIdHex).Count > 0 && b.GetEndpointsFor(a.NodeIdHex).Count > 0, 12_000);

        // The server lists both as live members of the default network.
        var devices = server.GetDevices("default");
        Assert.Contains(devices, d => d.NodeIdHex == a.NodeIdHex && d.Online);
        Assert.Contains(devices, d => d.NodeIdHex == b.NodeIdHex && d.Online);

        // A ping rides the data plane end to end: network stealth sealed both control and UDP (the shared PSK, which
        // is why B can open A's datagram), and the payload survived A's encrypt -> server relay/direct -> B's decrypt.
        const string payload = "per-client-ping";
        obsA.Write(FakeIpv4(b.OverlayIp!, payload));
        var arrived = await gotB.Task.WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal(payload, System.Text.Encoding.UTF8.GetString(arrived[20..]));
    }

    [Fact]
    public async Task Revoked_Client_Is_Dropped_And_Refused()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var networks = TwoNetworks();
        var clients = MakeStore(networks, null);
        await using var server = MakeServer(networks, clients);

        var cfg = clients.CreateClient("default", "doomed", stealth: true, dns: null, serverHost: "vps");
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = NodeFromConfig(server, cfg, tun);
        await node.StartAsync(cts.Token);
        await WaitUntilAsync(() => server.GetDevices("default").Any(d => d.NodeIdHex == node.NodeIdHex && d.Online), 12_000);

        // Revoke: the live session is evicted (R7); the next (re)register is refused as revoked.
        Assert.True(clients.RevokeClient("default", cfg.ClientId!));
        await WaitUntilAsync(() => !server.GetDevices("default").Any(d => d.NodeIdHex == node.NodeIdHex), 12_000);

        // A plain (re)register with the now-revoked record is refused with the explicit reason.
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex!));
        var (conn, reg, rej) = await RawRegisterAsync(server, Identity.Display(kp.Id), kp.Public.ToHex(),
            Convert.FromHexString(cfg.PskHex), cfg.Network, "doomed", cts.Token);
        using (conn)
        {
            Assert.Null(reg);
            Assert.NotNull(rej);
            Assert.Contains("client revoked", rej!.Reason);
        }
    }

    [Fact]
    public async Task Server_Restart_Restores_Clients_And_Client_Reconnects()
    {
        var dir = Path.Combine(Path.GetTempPath(), "idnet-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var networks = TwoNetworks();
            string path = Path.Combine(dir, "clients.json");

            // Boot 1: file-backed store, mint a client, connect it. The server is wired to THIS store (lookup + events),
            // so the minted record is immediately visible to it.
            ClientConfig cfg;
            string nodeId;
            var store1 = MakeStore(networks, path);
            await using (var server = MakeServer(networks, store1))
            {
                cfg = store1.CreateClient("default", "persistent", stealth: false, dns: null, serverHost: "vps");
                nodeId = Identity.Display(KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex!)).Id);
                var (tun, _) = LoopbackTun.CreatePair();
                await using var node = NodeFromConfig(server, cfg, tun);
                await node.StartAsync(cts.Token);
                await WaitUntilAsync(() => server.GetDevices("default").Any(d => d.NodeIdHex == nodeId && d.Online), 12_000);
            } // server stopped; clients.json is on disk (the config's private key is NOT persisted — it lives on the client)

            // Restart: reload the store from the same file and wire a fresh server (same networks).
            var reloaded = MakeStore(networks, path);
            var saved = reloaded.GetClients("default").Single();
            Assert.Equal(nodeId, saved.NodeIdHex); // the record survived the restart
            await using var server2 = MakeServer(networks, reloaded);

            // The client still has its one-time config — reconnect to the new server with it.
            var (tun2, _) = LoopbackTun.CreatePair();
            await using var node2 = NodeFromConfig(server2, cfg, tun2);
            await node2.StartAsync(cts.Token);
            await WaitUntilAsync(() => server2.GetDevices("default").Any(d => d.NodeIdHex == nodeId && d.Online), 12_000);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort on a flaky FS */ }
        }
    }
}
