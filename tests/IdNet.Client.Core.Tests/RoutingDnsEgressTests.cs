using System.Net;
using System.Net.Http;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan one-routing-table #283: the session's own DNS egress stays auto-exempt under a refusing table —
/// the <c>Engine</c> closure drops <c>block</c> rows for the DoH pins and the plain forwarder endpoints (the closure
/// of plan internet-filter #161, re-pinned for the ONE table after <c>InternetFilterEngineTests</c> retired), and the
/// same predicate is fed to the node's tail so a <c>Default=block</c> refuses them neither (AC6 — it reaches the tail
/// as <c>Options.RouteDefaultExempt</c>). Refusals here ride both paths: block ROWS and the block
/// <c>Default</c>. Real CoordinationServer behind a loopback TUN pair, in the FullTunnelEngineTests discipline.</summary>
[Collection("engine-session")] // runs a real Engine/DesktopApp but shares no process-wide static (spec #617 inventory) — the engine-only lane
public sealed class RoutingDnsEgressTests
{
    /// <summary>What the fake DoH provider's host resolves to (the pin the leak guard and the exemption share).</summary>
    private static readonly IPAddress DohPin = IPAddress.Parse("203.0.113.53");

    private static readonly IPAddress Internet = IPAddress.Parse("203.0.113.9");
    private static readonly IPAddress PlainForwarder = IPAddress.Parse("9.9.9.9");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Refusing_Table_Never_Refuses_The_Sessions_Own_Dns_Egress()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform();
        var engine = NewEngine(platform, socketMarkEscapes: false); // provider pins go through the route table → DohProviderAddresses
        engine.ExitRouting = new RoutePolicy([new RouteRule("all", true, RouteMatchKind.Ip, "0.0.0.0/0", RouteActionKind.Block)], @default: null); // a table that refuses everything
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.DnsForwarding, ["https://dns.example/dns-query", "9.9.9.9:5353"])));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { RedirectInstalled: true } && platform.SessionIp is not null, cts.Token, 15_000);

            // The DoH pin (tcp/443) and the plain forwarder (a non-53 port, so no isDns carve-out could save them even
            // when one existed) pass while everything else about this machine is sealed off:
            platform.Inject(Tcp(platform.SessionIp!, 40001, DohPin, 443));
            platform.Inject(Udp(platform.SessionIp!, 40002, PlainForwarder, 5353));

            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            platform.Inject(Udp(platform.SessionIp!, 40003, Internet, 8080)); // control: not the DNS egress → refused

            var reply = await platform.ReadAsync(cts.Token);
            Assert.Equal((byte)1, reply[9]);                                    // ICMP admin-prohibited…
            Assert.Equal(3, reply[20]);
            Assert.Equal(1, reply[21]);                                         // …type 3 code 1
            Assert.Equal(Internet.GetAddressBytes(), reply[44..48]);            // quoting the refused packet (its dst at quote offset 16)

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Block_Default_Never_Refuses_The_Sessions_Own_Dns_Egress()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform();
        var engine = NewEngine(platform, socketMarkEscapes: false); // provider pins go through the route table → DohProviderAddresses
        engine.ExitRouting = new RoutePolicy([], @default: "block"); // no rows: every refusal is the Default answering in the node's tail
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.DnsForwarding, ["https://dns.example/dns-query", "9.9.9.9:5353"])));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { RedirectInstalled: true } && platform.SessionIp is not null, cts.Token, 15_000);

            // AC6: the same egress the rows exemption saves is exempt from the block Default too — the DoH pin (tcp/443)
            // and the plain forwarder (a non-53 port) pass while the Default refuses everything else this machine sends:
            platform.Inject(Tcp(platform.SessionIp!, 40011, DohPin, 443));
            platform.Inject(Udp(platform.SessionIp!, 40012, PlainForwarder, 5353));

            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            platform.Inject(Udp(platform.SessionIp!, 40013, Internet, 8080)); // control: not the DNS egress → the Default refuses it

            var reply = await platform.ReadAsync(cts.Token);
            Assert.Equal((byte)1, reply[9]);                                    // ICMP admin-prohibited…
            Assert.Equal(3, reply[20]);
            Assert.Equal(1, reply[21]);                                         // …type 3 code 1
            Assert.Equal(Internet.GetAddressBytes(), reply[44..48]);            // quoting the refused packet (its dst at quote offset 16)

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------

    private static ConnectParams ConnectParams(MeshServerFixture fx, ClientDnsMode dns, IReadOnlyList<string>? providers = null)
    {
        var (cfg, _) = fx.Mint();
        return new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null,
            DnsMode: dns, DohProviders: providers, ExitNode: false, AppMode: false);
    }

    private static Engine NewEngine(FilterPlatform platform, bool socketMarkEscapes = true)
    {
        var engine = TestClientApp.CreateEngine(platform);
        engine.DohProviderRoutesStatePath = TempFile();
        engine.LocalExitStatePath = TempFile();
        engine.SocketMarkEscapes = socketMarkEscapes; // true: no provider host routes; false: pins ride the route table
        engine.ProviderHostResolver = _ => [DohPin];
        engine.DohClientFactory = (url, pins, diag) => DohTestSupport.CreateWithHandler(url, TimeSpan.FromSeconds(2), 0, false, diag, new FakeProvider(), pinnedAddresses: pins);
        return engine;
    }

    private static string TempFile() => Path.Combine(TestTempDir.Create("dns-egress"), $"idnet-dns-egress-{Guid.NewGuid():N}.json");

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat.
    /// Cancellation still surfaces as <see cref="OperationCanceledException"/>, the deadline as <see cref="TimeoutException"/>.</summary>
    private static Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs), ct);

    /// <summary>A 20-byte-header TCP packet with the given ports (PSH+ACK — a full header is what a real dial carries).</summary>
    private static byte[] Tcp(IPAddress src, int srcPort, IPAddress dst, int dstPort)
    {
        var pkt = Header(6, src, dst, 20);
        SetPorts(pkt, srcPort, dstPort);
        pkt[32] = 0x50;                                       // data offset 5
        pkt[33] = 0x18;                                       // PSH + ACK
        return pkt;
    }

    /// <summary>An 8-byte-header UDP packet.</summary>
    private static byte[] Udp(IPAddress src, int srcPort, IPAddress dst, int dstPort)
    {
        var pkt = Header(17, src, dst, 8);
        SetPorts(pkt, srcPort, dstPort);
        pkt[26] = 0; pkt[27] = 8; // length 8, checksum 0
        return pkt;
    }

    private static byte[] Header(byte proto, IPAddress src, IPAddress dst, int transportLength)
    {
        var pkt = new byte[20 + transportLength];
        pkt[0] = 0x45;
        pkt[2] = (byte)(pkt.Length >> 8);
        pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = proto;
        src.GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        return pkt;
    }

    private static void SetPorts(byte[] pkt, int srcPort, int dstPort)
    {
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
    }

    /// <summary>Answers every DoH POST with NOERROR/A — never actually queried here, it just keeps the resolver honest.</summary>
    private sealed class FakeProvider : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.True(DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out var rd));
            var answer = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, IPAddress.Parse("198.51.100.7"));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(answer) };
        }
    }

    /// <summary>A platform that keeps the OTHER end of the engine's loopback TUN pair: tests inject packets as the
    /// local stack and read back everything the engine writes (refusals ride exactly this path into the OS).</summary>
    private sealed class FilterPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<byte[]> _written = [];
        private readonly SemaphoreSlim _packet = new(0);
        private LoopbackTun? _tun;

        public bool ExitNodeSupported { get; init; }
        public IPAddress? SessionIp { get; private set; }
        public int TunCreations { get; private set; }

        public string Name => "filter-platform";

        public ITun CreateTun()
        {
            TunCreations++;
            var (a, b) = LoopbackTun.CreatePair();
            _tun = a; // the OS side: the test injects through it and reads everything the engine writes back
            _ = a.RunAsync((pkt, len, _) =>
            {
                lock (_gate)
                {
                    _written.Add(pkt.AsSpan(0, len).ToArray());
                }

                _packet.Release();
                return ValueTask.CompletedTask;
            }, CancellationToken.None);
            return b; // the engine reads/writes b — its writes surface on a, its reads pick up a's injections
        }

        /// <summary>Write as the local stack: the packet lands on the engine's TUN.</summary>
        public void Inject(byte[] ipPacket) => _tun!.Write(ipPacket);

        /// <summary>The next packet the engine wrote, waiting up to the default test patience.</summary>
        public async Task<byte[]> ReadAsync(CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await _packet.WaitAsync(timeout.Token);
            return Take();
        }

        /// <summary>Drain everything written so far, after a quiet window — "nothing must arrive" checks.</summary>
        public async Task<List<byte[]>> ReadQuietAsync(TimeSpan quiet, CancellationToken ct)
        {
            await Task.Delay(quiet, ct);
            return Drain();
        }

        private int Count()
        {
            lock (_gate)
            {
                return _written.Count;
            }
        }

        private List<byte[]> Drain()
        {
            lock (_gate)
            {
                var all = _written.ToList();
                _written.Clear();
                return all;
            }
        }

        private byte[] Take()
        {
            lock (_gate)
            {
                if (_written.Count == 0)
                {
                    throw new TimeoutException("the engine wrote nothing to the TUN");
                }

                var pkt = _written[0];
                _written.RemoveAt(0);
                return pkt;
            }
        }

        // The engine-side plumbing needs no real kernel — everything below records and succeeds.

        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => SessionIp = ip;
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => ExitNodeSupported ? null : "not supported in this test";
        public void SetupExitNodeNat() { }
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { }
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
