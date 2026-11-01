using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;

namespace IdNet.Tests;

/// <summary>Raw control/DNS test clients shared by the coordination and DNS integration tests: no MeshNode involved,
/// so assertions target the protocol (register frames, DNS packets) rather than the agent.</summary>
internal static class ControlClient
{
    public static readonly byte[] PskDefault = System.Text.Encoding.UTF8.GetBytes("default-net-psk-0123456789abcdef");

    /// <summary>Dials the control port and sends a Register with an EXPLICIT identity (no record minting) — for tests
    /// that need a keypair the server has NOT been told about (unknown client, key mismatch, foreign network). The MAC
    /// defaults to the network-bound form for (psk, network); pass <paramref name="authMac"/> to forge a specific one
    /// (an unbound MAC, the wrong PSK, ...).</summary>
    public static async Task<(TcpClient Conn, Registered? Reg, RegisterRejected? Rej)> RawRegisterAsync(
        CoordinationServer server, string nodeIdHex, string pubKeyHex, byte[] psk, string network, string hostname, CancellationToken ct,
        string? clientVersion = null, string? authMac = null, bool gateway = false, List<string>? lanSubnets = null) // plan exit-node-lan-access: advertised LANs (server sanitizes per its authority rules)
    {
        var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        var stream = conn.GetStream();

        var mac = authMac ?? Membership.ComputeMacForNetwork(psk, network, nodeIdHex, pubKeyHex).ToHex();
        await ControlFraming.WriteAsync(stream, new Register
        {
            NodeIdHex = nodeIdHex,
            PubKeyHex = pubKeyHex,
            Hostname = hostname,
            Network = network,
            AuthMac = mac,
            ClientVersion = clientVersion,
            Gateway = gateway,
            LanSubnets = lanSubnets,
        }, ct);
        var reply = await ControlFraming.ReadAsync(stream, ct);
        return (conn, reply as Registered, reply as RegisterRejected);
    }

    /// <summary>Dials the control port and registers a freshly MINTED per-client node (the record is created first,
    /// so the server admits it); returns the connection, the reply and the identity that registered.</summary>
    public static async Task<(TcpClient Conn, Registered? Reg, RegisterRejected? Rej, KeyPair Kp)> RegisterAsync(
        MeshServerFixture fx, string hostname, CancellationToken ct,
        string? clientVersion = null, string? name = null)
    {
        var (cfg, kp) = fx.Mint(name);
        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, Identity.Display(kp.Id), kp.Public.ToHex(),
            Convert.FromHexString(cfg.PskHex), cfg.Network, hostname, ct, clientVersion);
        return (conn, reg, rej, kp);
    }

    /// <summary>Sends one DNS query to a running DnsServer and returns the parsed response (rcode + A answers).
    /// Throws on timeout — a silent resolver is a test failure, not a null.</summary>
    public static (int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers) DnsQuery(DnsServer dns, string name, ushort qtype = DnsWire.TypeA)
    {
        using var client = new UdpClient();
        const ushort id = 0xBEEF;
        var pkt = DnsWire.BuildQuery(id, name, qtype);
        client.Send(pkt, pkt.Length, new IPEndPoint(IPAddress.Loopback, dns.Port));

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        UdpReceiveResult recv;
        try { recv = client.ReceiveAsync(wait.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new TimeoutException($"no DNS response for '{name}' within 3 s"); }
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out var rid, out var rcode, out _, out var answers), $"unparseable DNS response for '{name}'");
        Assert.Equal(id, rid); // query id echoed
        return (rcode, answers);
    }

    public static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline || ct.IsCancellationRequested)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20, ct);
        }
    }
}

/// <summary>A full server stack for integration tests: a NetworkStore (the one default network) + a ClientStore wired
/// to its PSK + a started CoordinationServer, exactly as production (clientLookup + evict-on-revoke). Every
/// registration is per-client — the Node()/RegisterAsync()/Mint() helpers create the record first, so no
/// shared-PSK-only joins exist. Ephemeral ports (0) keep parallel runs from colliding. Dispose the fixture
/// to stop the server.</summary>
internal sealed class MeshServerFixture : IAsyncDisposable
{
    private int _mint;

    public NetworkStore Networks { get; }
    public ClientStore Clients { get; }
    public CoordinationServer Server { get; }

    private MeshServerFixture(NetworkStore networks, ClientStore clients, CoordinationServer server)
    {
        Networks = networks; Clients = clients; Server = server;
    }

    /// <param name="defaultPsk">PSK of the implicit default network (its authorization + stealth key).</param>
    /// <param name="presenceTimeout">Shorten the presence reaper (null = the 45 s default).</param>
    /// <param name="tcpPort">Control port (0 = ephemeral).</param>
    /// <param name="udpPort">Data port (0 = ephemeral).</param>
    /// <param name="serverDiag">Optional verbose sink (the server's per-connection lines, incl. the plain/stealth
    /// control-mode sniff decision) — null in most tests.</param>
    /// <param name="updateAnnouncement">(plan client-auto-update) Resolves the published-artifact announcement stamped
    /// into <see cref="Registered.Update"/> at each registration (the same provider Program.cs builds from the downloads
    /// catalog + public address). null = no announcements, as in every pre-feature test.</param>
    public static MeshServerFixture Create(
        byte[]? defaultPsk = null,
        TimeSpan? presenceTimeout = null,
        int tcpPort = 0,
        int udpPort = 0,
        Action<string>? serverDiag = null,
        Func<UpdateAnnouncement?>? updateAnnouncement = null,
        TrafficLedger? traffic = null) // plan sqlite-storage-and-server-dashboard task 07: wire the additive per-node byte tap (null = disabled, every pre-feature caller unchanged)
    {
        var networks = new NetworkStore(null, defaultPsk ?? ControlClient.PskDefault);
        var clients = new ClientStore(null, networks.Snapshot().Psk);
        return Build(networks, clients, tcpPort, udpPort, presenceTimeout, serverDiag, updateAnnouncement, traffic);
    }

    /// <summary>Build a server around EXISTING stores — e.g. the same ClientStore across a restart, so minted records
    /// survive (the production case: clients.json on disk).</summary>
    public static MeshServerFixture Create(
        NetworkStore networks, ClientStore clients,
        int tcpPort = 0, int udpPort = 0, TimeSpan? presenceTimeout = null,
        Action<string>? serverDiag = null,
        Func<UpdateAnnouncement?>? updateAnnouncement = null)
        => Build(networks, clients, tcpPort, udpPort, presenceTimeout, serverDiag, updateAnnouncement);

    private static MeshServerFixture Build(
        NetworkStore networks, ClientStore clients, int tcpPort, int udpPort, TimeSpan? presenceTimeout,
        Action<string>? serverDiag = null,
        Func<UpdateAnnouncement?>? updateAnnouncement = null,
        TrafficLedger? traffic = null)
    {
        var server = new CoordinationServer(networks.Snapshot(), tcpPort, udpPort, clients.FindByNodeId, persistAssignedIp: clients.SetAssignedIp, assignedIps: clients.GetAssignedIps(), presenceTimeout: presenceTimeout, diag: serverDiag, updateAnnouncement: updateAnnouncement, traffic: traffic);
        server.Start();
        clients.ClientRevoked += e => server.EvictMember(e.NodeIdHex); // production wiring: drop the live session
        return new MeshServerFixture(networks, clients, server);
    }

    /// <summary>A unique, DNS-safe device name (safe label: a-z 0-9 '-', hyphen only mid-string).</summary>
    private string UniqueName()
    {
        var n = Interlocked.Increment(ref _mint);
        return "n" + n.ToString("x") + "-" + Guid.NewGuid().ToString("n")[..6];
    }

    /// <summary>Mint a per-client record (a unique name unless given) and return the one-time config plus the keypair
    /// it implies (what the client agent holds: the node key + the network PSK).</summary>
    public (ClientConfig Cfg, KeyPair Kp) Mint(string? name = null)
    {
        name ??= UniqueName();
        var cfg = Clients.CreateClient(name, serverHost: "127.0.0.1");
        return (cfg, KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex)));
    }

    /// <summary>Mint a record and build a MeshNode ready for StartAsync on <paramref name="tun"/>, dialing the
    /// server's ephemeral ports. <paramref name="with"/> tweaks the Options via a record with-expression
    /// (AdvertiseGateway, DnsServers, KeepaliveInterval, ...).</summary>
    public MeshNode Node(ITun tun, string? name = null,
        Func<MeshNode.Options, MeshNode.Options>? with = null)
    {
        var (cfg, kp) = Mint(name);
        var baseOpts = new MeshNode.Options(
            ServerControlTcp: new IPEndPoint(IPAddress.Loopback, Server.TcpPort),
            ServerUdp: new IPEndPoint(IPAddress.Loopback, Server.UdpPort),
            NetworkId: cfg.Network,
            Name: cfg.Name);
        var opts = with?.Invoke(baseOpts) ?? baseOpts;
        return new MeshNode(kp, Convert.FromHexString(cfg.PskHex), tun, opts);
    }

    /// <summary>Relay-ready: the server has observed every node's UDP source (its relay send target — <c>ObservedUdp</c>
    /// is learned from the first WhoAmI probe) and every node holds every other one in its peer directory (overlay IP
    /// known). Use it as the "peers can exchange traffic" wait instead of anything endpoint-based.</summary>
    public bool RelayReady(params MeshNode[] nodes) => RelayReady(Server, nodes);

    /// <inheritdoc cref="RelayReady(MeshNode[])"/>
    public static bool RelayReady(CoordinationServer server, params MeshNode[] nodes)
    {
        var members = server.SnapshotMembers();
        foreach (var n in nodes)
        {
            if (!members.Any(m => m.NodeIdHex == n.NodeIdHex && m.ObservedUdp is not null))
            {
                return false;
            }

            var known = n.GetPeers();
            if (!nodes.All(o => o == n || known.Any(p => p.NodeIdHex == o.NodeIdHex && p.OverlayIp is not null)))
            {
                return false;
            }
        }
        return true;
    }

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}
