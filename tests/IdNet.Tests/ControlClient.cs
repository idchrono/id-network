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

    /// <summary>A well-formed <c>serverPubHex</c> for profiles that never reach a real server (dead ports, refusals before any dial).</summary>
    public static readonly string ServerPubHexPlaceholder = KeyPair.Generate().Public.ToHex();

    /// <summary>Dials the control port and runs the client side of the session handshake (plan per-client-keys) with an
    /// EXPLICIT identity (no record minting): <paramref name="nodeKey"/> is the initiator static, <paramref name="serverPub"/>
    /// the server key it dials, and the <see cref="Register"/> rides in m1. For tests that need a key the server has NOT been
    /// told about (unknown client, revoked, wrong server key, foreign network). <paramref name="nodeIdHex"/> /
    /// <paramref name="pubKeyHex"/> override the Register's cross-check fields (default: the ones <paramref name="nodeKey"/>
    /// implies). Admitted: <c>Reg</c> holds m2's Registered and <c>Conn.GetStream()</c> is the sealed session. Refused: the
    /// server closed silently — <c>Reg</c> is null and <c>Rej</c> says so.</summary>
    public static async Task<(RawControlConn Conn, Registered? Reg, RegisterRefusal? Rej)> RawRegisterAsync(
        CoordinationServer server, KeyPair nodeKey, byte[] serverPub, string network, string hostname, CancellationToken ct,
        string? clientVersion = null, bool gateway = false,
        List<string>? lanAddresses = null, // plan lan-direct #178: declared LAN endpoints (server sanitizes RFC1918/cap)
        string? transport = null,          // plan tcp-badge #186: declared data transport ("tcp" only; null = udp)
        string? nodeIdHex = null, string? pubKeyHex = null)
    {
        var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        var counted = new ReadCountingStream(conn.GetStream()); // a silent refusal must have sent us nothing at all
        var register = new Register
        {
            NodeIdHex = nodeIdHex ?? Identity.Display(nodeKey.Id),
            PubKeyHex = pubKeyHex ?? nodeKey.Public.ToHex(),
            Hostname = hostname,
            Network = network,
            ClientVersion = clientVersion,
            Gateway = gateway,
            LanAddresses = lanAddresses,
            Transport = transport,
        };
        try
        {
            var (session, reply) = await ControlSession.ConnectAsync(counted, nodeKey.Private, serverPub, ControlFraming.Serialize(register), ct);
            return (new RawControlConn(conn, session), ControlFraming.Deserialize(reply) as Registered, null);
        }
        catch (Exception e) when (e is EndOfStreamException or IOException)
        {
            return (new RawControlConn(conn, conn.GetStream()), null, new RegisterRefusal($"server closed the connection without answering m1 ({e.GetType().Name})", counted.BytesRead));
        }
    }

    /// <summary>Dials the control port and registers a freshly MINTED per-client node (the record is created first,
    /// so the server admits it); returns the connection, the reply and the identity that registered.</summary>
    public static async Task<(RawControlConn Conn, Registered? Reg, RegisterRefusal? Rej, KeyPair Kp)> RegisterAsync(
        MeshServerFixture fx, string hostname, CancellationToken ct,
        string? clientVersion = null, string? name = null)
    {
        var (cfg, kp) = fx.Mint(name);
        var (conn, reg, rej) = await RawRegisterAsync(fx.Server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, hostname, ct, clientVersion);
        return (conn, reg, rej, kp);
    }

    /// <summary>Dials the control port and writes <paramref name="bytes"/> raw (garbage, plain JSON, a recorded m1, ...).</summary>
    public static async Task<TcpClient> SendRawAsync(CoordinationServer server, byte[] bytes, CancellationToken ct)
    {
        var conn = new TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, server.TcpPort), ct);
        if (bytes.Length > 0)
        {
            await conn.GetStream().WriteAsync(bytes, ct);
        }

        return conn;
    }

    /// <summary>Reads until the server closes the connection (EOF or reset) and returns every byte it wrote first — a
    /// silent refusal returns none. Throws <see cref="TimeoutException"/> when the connection is still open after
    /// <paramref name="timeoutMs"/>.</summary>
    public static async Task<int> ReadUntilClosedAsync(TcpClient conn, int timeoutMs = 5_000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buf = new byte[4096];
        var total = 0;
        try
        {
            while (true)
            {
                var n = await conn.GetStream().ReadAsync(buf, cts.Token);
                if (n == 0)
                {
                    return total; // clean EOF
                }

                total += n;
            }
        }
        catch (IOException) { return total; } // closed with unread data on the server side → reset: closed all the same
        catch (OperationCanceledException) { throw new TimeoutException($"the server kept the connection open for {timeoutMs} ms ({total} bytes received)"); }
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

/// <summary>A full server stack for integration tests: a NetworkStore (the one default network) + a server static
/// keypair (<see cref="ServerKey"/>, what production loads from server-key.json) + a ClientStore wired to
/// that key's public half + a started CoordinationServer, exactly as production (clientLookup + evict-on-revoke). Every
/// registration is per-client — the Node()/RegisterAsync()/Mint() helpers create the record first, so no
/// record-less joins exist. Ephemeral ports (0) keep parallel runs from colliding. Dispose the fixture
/// to stop the server.</summary>
internal sealed class MeshServerFixture : IAsyncDisposable
{
    private int _mint;

    public NetworkStore Networks { get; }
    public ClientStore Clients { get; }
    public CoordinationServer Server { get; }

    /// <summary>The server's static X25519 keypair (plan per-client-keys #17) — its public half is the <c>serverPubHex</c>
    /// stamped into every config <see cref="Clients"/> mints.</summary>
    public KeyPair ServerKey { get; }

    private MeshServerFixture(NetworkStore networks, ClientStore clients, KeyPair serverKey, CoordinationServer server)
    {
        Networks = networks; Clients = clients; ServerKey = serverKey; Server = server;
    }

    /// <param name="presenceTimeout">Shorten the presence reaper (null = the 45 s default).</param>
    /// <param name="tcpPort">Control port (0 = ephemeral).</param>
    /// <param name="udpPort">Data port (0 = ephemeral).</param>
    /// <param name="serverDiag">Optional verbose sink (the server's per-connection lines) — null in most tests.</param>
    /// <param name="updateAnnouncement">(plan client-auto-update) Resolves the published-artifact announcement stamped
    /// into <see cref="Registered.Update"/> at each registration (the same provider Program.cs builds from the downloads
    /// catalog + public address). null = no announcements, as in every pre-feature test.</param>
    public static MeshServerFixture Create(
        TimeSpan? presenceTimeout = null,
        int tcpPort = 0,
        int udpPort = 0,
        Action<string>? serverDiag = null,
        Func<UpdateAnnouncement?>? updateAnnouncement = null,
        TrafficLedger? traffic = null, // plan sqlite-storage-and-server-dashboard task 07: wire the additive per-node byte tap (null = disabled, every pre-feature caller unchanged)
        TimeSpan? firstFrameTimeout = null, // bound on the first frame (m1 / data-link hello); null = the server's 30 s default
        Action<IdNet.Core.Logging.LogLevel, string>? serverLog = null, // the server's always-on lifecycle channel (refusal reasons land here)
        FloodGuardOptions? floodGuard = null, // plan #213: admission budget override (null = production defaults; tests shrink rates or the log window — gates are unconditional since spec #236)
        Func<string?>? updateSignPublicKey = null) // spec #210: hex update-signing public key stamped into Registered (null = omitted, pre-feature shape)
    {
        var networks = new NetworkStore(null);
        var serverKey = KeyPair.Generate(); // a fresh server static key per fixture, like a first boot minting server-key.json
        var clients = new ClientStore(null, serverKey.Public);
        return Build(networks, clients, serverKey, tcpPort, udpPort, presenceTimeout, serverDiag, updateAnnouncement, traffic, firstFrameTimeout, serverLog, floodGuard, updateSignPublicKey);
    }

    /// <summary>Build a server around EXISTING stores — e.g. the same ClientStore across a restart, so minted records
    /// survive (the production case: clients.json on disk). <paramref name="serverKey"/> is the server static key whose
    /// public half <paramref name="clients"/> stamps into its configs (the production case: server-key.json on disk).</summary>
    public static MeshServerFixture Create(
        NetworkStore networks, ClientStore clients, KeyPair serverKey,
        int tcpPort = 0, int udpPort = 0, TimeSpan? presenceTimeout = null,
        Action<string>? serverDiag = null,
        Func<UpdateAnnouncement?>? updateAnnouncement = null)
        => Build(networks, clients, serverKey, tcpPort, udpPort, presenceTimeout, serverDiag, updateAnnouncement);

    private static MeshServerFixture Build(
        NetworkStore networks, ClientStore clients, KeyPair serverKey, int tcpPort, int udpPort, TimeSpan? presenceTimeout,
        Action<string>? serverDiag = null,
        Func<UpdateAnnouncement?>? updateAnnouncement = null,
        TrafficLedger? traffic = null,
        TimeSpan? firstFrameTimeout = null,
        Action<IdNet.Core.Logging.LogLevel, string>? serverLog = null,
        FloodGuardOptions? floodGuard = null,
        Func<string?>? updateSignPublicKey = null)
    {
        var server = new CoordinationServer(networks.Snapshot(), serverKey, tcpPort, udpPort, clients.FindByNodeId, persistAssignedIp: clients.SetAssignedIp, assignedIps: clients.GetAssignedIps(), presenceTimeout: presenceTimeout, diag: serverDiag, updateAnnouncement: updateAnnouncement, traffic: traffic, firstFrameTimeout: firstFrameTimeout, log: serverLog, floodGuard: floodGuard, updateSignPublicKey: updateSignPublicKey);
        server.Start();
        clients.ClientRevoked += e => server.EvictMember(e.NodeIdHex); // production wiring: drop the live session
        clients.ClientGatewayApprovalChanged += e => server.UpdateGatewayApproval(e.NodeIdHex, e.Approved); // production wiring (#213): the live entry follows the record approval
        return new MeshServerFixture(networks, clients, serverKey, server);
    }

    /// <summary>A unique, DNS-safe device name (safe label: a-z 0-9 '-', hyphen only mid-string).</summary>
    private string UniqueName()
    {
        var n = Interlocked.Increment(ref _mint);
        return "n" + n.ToString("x") + "-" + Guid.NewGuid().ToString("n")[..6];
    }

    /// <summary>Mint a per-client record (a unique name unless given) and return the one-time config plus the keypair
    /// it implies (what the client agent holds: the node key + the server public key).</summary>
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
            Name: cfg.Name,
            Direct: false); // plan lan-direct #178: the fixture keeps the pre-feature RELAY-ONLY contract every existing test relies on (same-host nodes would otherwise discover each other and pin a direct line, freezing the server's relay counters); production default stays on, and the lan-direct tests opt in with Direct = true
        var opts = with?.Invoke(baseOpts) ?? baseOpts;
        if (opts.AdvertiseGateway)
        {
            // Plan server-admission-hardening #213: the gateway ROLE needs the record's approval — a fixture node that
            // advertises it carries the operator's approval up front (the migration (a) state a real exit node reaches
            // via the web UI). The approval gate itself is tested by GatewayApprovalDirectoryTests, which mints and
            // registers raw connections directly and therefore never gets this auto-approval.
            Clients.SetApprovedGateway(cfg.ClientId!, true);
        }

        return new MeshNode(kp, Convert.FromHexString(cfg.ServerPubHex), tun, opts);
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

/// <summary>A raw test control connection: <see cref="GetStream"/> is the sealed <see cref="ControlSession"/> after an admitted
/// handshake (or the raw socket stream after a silent refusal), so tests keep reading / writing ControlFraming frames on
/// it exactly as before the session layer. Disposing closes the socket.</summary>
internal sealed class RawControlConn(TcpClient tcp, Stream stream) : IDisposable
{
    public TcpClient Tcp { get; } = tcp;

    public Socket Client => Tcp.Client;

    public bool Connected => Tcp.Connected;

    public Stream GetStream() => stream;

    /// <summary>The session's udp-c2s cipher — what a client seals its datagrams with (plan per-client-keys).</summary>
    public SessionCipher UdpTx => _udpTx ??= SessionCipher.ForDatagrams(Session.LocalKeys.Udp.Send);

    /// <summary>The session's udp-s2c cipher (with its replay window) — what opens the datagrams the server sends us.</summary>
    public SessionCipher UdpRx => _udpRx ??= SessionCipher.ForDatagrams(Session.LocalKeys.Udp.Recv);

    /// <summary>The session's link-c2s cipher — what a client seals its data-link hello and link datagrams with.</summary>
    public SessionCipher LinkTx => _linkTx ??= SessionCipher.ForDatagrams(Session.LocalKeys.Link.Send);

    /// <summary>The session's link-s2c cipher (with its replay window) — opens the accept and every datagram the server sends
    /// us over a data-link.</summary>
    public SessionCipher LinkRx => _linkRx ??= SessionCipher.ForDatagrams(Session.LocalKeys.Link.Recv);

    private SessionCipher? _udpTx, _udpRx, _linkTx, _linkRx;

    /// <summary>Seal one <see cref="Wire"/> envelope under this session's link-c2s key (the next seq) — a data-link datagram.</summary>
    public byte[] SealLinkDatagram(UdpType type, ReadOnlySpan<byte> srcId, ReadOnlySpan<byte> dstId, ReadOnlySpan<byte> body) =>
        LinkTx.Seal(Wire.Encode(type, srcId, dstId, body));

    /// <summary>Open a datagram the server sent us over a data-link (link-s2c) and parse its envelope.</summary>
    public bool TryOpenLinkDatagram(ReadOnlySpan<byte> datagram, out Wire.Parsed env)
    {
        env = default;
        return LinkRx.TryOpen(datagram, out var inner) && Wire.TryParse(inner, out env);
    }

    private ControlSession Session => stream as ControlSession ?? throw new InvalidOperationException("not an admitted session");

    /// <summary>Seal one <see cref="Wire"/> envelope under this session's udp-c2s key (the next seq).</summary>
    public byte[] SealDatagram(UdpType type, ReadOnlySpan<byte> srcId, ReadOnlySpan<byte> dstId, ReadOnlySpan<byte> body) =>
        UdpTx.Seal(Wire.Encode(type, srcId, dstId, body));

    /// <summary>Open a datagram the server sealed for us and parse its envelope; false when it is not ours (or a replay).</summary>
    public bool TryOpenDatagram(ReadOnlySpan<byte> datagram, out Wire.Parsed env)
    {
        env = default;
        return UdpRx.TryOpen(datagram, out var inner) && Wire.TryParse(inner, out env);
    }

    public void Close() => Dispose();

    public void Dispose()
    {
        if (stream is ControlSession session)
        {
            session.Dispose(); // only the session's ciphers — it does not own the socket
        }

        Tcp.Dispose();
    }
}

/// <summary>Test-side record of a refused registration: the server answers nothing and closes (plan per-client-keys), so
/// this only says that it did — there is no reason on the wire any more.</summary>
internal sealed record RegisterRefusal(string Reason, long BytesReceived);

/// <summary>Pass-through stream that counts the bytes read through it (does not own the inner stream).</summary>
internal sealed class ReadCountingStream(Stream inner) : Stream
{
    private long _read;

    public long BytesRead => Interlocked.Read(ref _read);

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer, cancellationToken);
        Interlocked.Add(ref _read, n);
        return n;
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

