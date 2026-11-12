using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan internet-filter #161: the engine wiring end-to-end — a connected full-tunnel session refuses
/// internet-bound destinations through the MeshNode pick (an active RST / ICMP lands back in the TUN, observable on
/// the loopback pair's other end), the session's own DNS egress (DoH pins + plain forwarder endpoints) rides the
/// auto-exemption even when the mode blocks everything, a 'system' session reports the domain side inert while its
/// CIDR rules keep enforcing, a policy hot swap changes verdicts on the NEXT packet without reconnect, and an
/// exit-node session wires nothing at all. Real CoordinationServer behind a recording platform that hands out a
/// loopback TUN pair, in the FullTunnelEngineTests discipline.</summary>
[Collection("engine-session")] // a real Engine logging to the process-wide AppLog — serialized with the other engine suites
public sealed class InternetFilterEngineTests
{
    /// <summary>What the fake DoH provider's host resolves to (the pin the leak guard and the filter exemption share).</summary>
    private static readonly IPAddress DohPin = IPAddress.Parse("203.0.113.53");

    private static readonly IPAddress Internet = IPAddress.Parse("203.0.113.9");
    private static readonly IPAddress PlainForwarder = IPAddress.Parse("9.9.9.9");
    private static readonly IPAddress CidrTarget = IPAddress.Parse("198.51.100.7");

    // ---- mode all: active refusal end-to-end -------------------------------------------------------------------------------

    [Fact]
    public async Task Mode_All_Refuses_An_Internet_Packet_With_A_Tcp_Rst_Into_The_Tun()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform();
        var engine = NewEngine(platform);
        engine.InternetFilter = new InternetFilterPolicy();
        engine.InternetFilter.Set(InternetFilterMode.All, [], []);
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.System)));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.SessionIp is not null, cts.Token, 15_000);

            platform.Inject(Tcp(platform.SessionIp!, 44567, Internet, 443));

            var reply = await platform.ReadAsync(cts.Token); // the refusal written back into the session TUN
            Assert.Equal(40, reply.Length);                  // 20 IP + 20 TCP
            Assert.Equal((byte)6, reply[9]);                 // still TCP
            Assert.Equal(Internet.GetAddressBytes(), reply[12..16]);  // src = the refused destination…
            Assert.Equal(platform.SessionIp!.GetAddressBytes(), reply[16..20]); // …dst = this machine's overlay IP
            Assert.Equal(new byte[] { (byte)(443 >> 8), (byte)(443 & 0xFF) }, reply[20..22]); // ports swapped: RST comes FROM port 443
            Assert.Equal(new byte[] { (byte)(44567 >> 8), (byte)(44567 & 0xFF) }, reply[22..24]);
            Assert.Equal(0x14, reply[33] & 0x14);            // RST + ACK
            Assert.Equal(0x50, reply[32]);                   // data offset 5, no options

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- auto-exemption: the filter must never kill the session's own DNS ----------------------------------------------------

    [Fact]
    public async Task Mode_All_Never_Refuses_The_Sessions_Own_Dns_Egress()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform();
        var engine = NewEngine(platform, socketMarkEscapes: false); // provider pins go through the route table → DohProviderAddresses
        engine.InternetFilter = new InternetFilterPolicy();
        engine.InternetFilter.Set(InternetFilterMode.All, [], []);
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.DnsForwarding, ["https://dns.example/dns-query", "9.9.9.9:5353"])));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { RedirectInstalled: true } && platform.SessionIp is not null, cts.Token, 15_000);

            // The DoH pin (tcp/443) and the plain forwarder (a non-53 port, so even the isDns carve-out cannot save it)
            // pass while everything else about this machine is sealed off:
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

    // ---- inert diagnosis: 'system' mode blinds the domain side, the CIDR side keeps enforcing --------------------------------

    [Fact]
    public async Task System_Mode_Blacklist_Reports_Domains_Inert_But_Enforces_Cidrs()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform();
        var engine = NewEngine(platform);
        engine.InternetFilter = new InternetFilterPolicy();
        engine.InternetFilter.Set(InternetFilterMode.Blacklist, ["^bad\\."], ["198.51.100.0/24"]);
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.System)));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus?.FilterInertReason is { } why && why.Contains("system", StringComparison.Ordinal), cts.Token, 15_000);
            Assert.NotNull(engine.DnsStatus!.FilterInertReason); // the domain side says WHY it cannot match

            platform.Inject(Udp(platform.SessionIp!, 41001, CidrTarget, 443)); // inside the blacklisted CIDR → refused
            platform.Inject(Udp(platform.SessionIp!, 41002, Internet, 443));   // no observed name → the domain rule cannot match → allowed

            var written = await platform.ReadUntilAsync(1, TimeSpan.FromSeconds(5), cts.Token);
            Assert.Single(written);
            Assert.Equal((byte)1, written[0][9]); // the CIDR refusal only — the blind domain rule refused nothing
            Assert.Equal(3, written[0][20]);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- hot swap: the shared policy changes verdicts on the next packet, no reconnect -------------------------------------

    [Fact]
    public async Task Blacklist_Domains_Record_And_Refuse_With_Zero_Exit_Rules()
    {
        // Plan internet-filter #161 follow-up (#160 task 03): the FILTER's domain wish alone arms observation — a
        // forwarding session with zero exit rules must RECORD what its resolver forwards (the pre-fix record gate checked
        // only the exit-rules wish and threw these answers away) and refuse the named IP by the next packet.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform();
        var engine = NewEngine(platform);
        engine.InternetFilter = new InternetFilterPolicy();
        engine.InternetFilter.Set(InternetFilterMode.Blacklist, ["^blocked\\."], []); // no CIDR entries: only a recorded NAME can refuse
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.DnsForwarding, ["https://dns.example/dns-query"])));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { RedirectInstalled: true } && platform.SessionIp is not null, cts.Token, 15_000);
            Assert.True(engine.DnsStatus!.ObservationActive); // the wish arms the resolver (#161)…
            Assert.Null(engine.DnsStatus.FilterInertReason); // …and nothing about this session is inert

            using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // a real lookup through the engine resolver
            await probe.SendAsync(DnsWire.BuildQuery(7, "blocked.example", DnsWire.TypeA), new IPEndPoint(IPAddress.Loopback, engine.DnsStatus.Port));
            await WaitUntilAsync(() => engine.DnsStatus!.MappedNames >= 1, cts.Token, 10_000); // …and its forwarded answer was recorded (pre-fix: this timed out)

            platform.Inject(Udp(platform.SessionIp!, 44001, CidrTarget, 443)); // 198.51.100.7 — what FakeProvider answered for the blocked name
            var written = await platform.ReadUntilAsync(1, TimeSpan.FromSeconds(5), cts.Token);
            Assert.Single(written);
            Assert.Equal((byte)1, written[0][9]); // ICMP admin-prohibited — the NAME rule refused without a single CIDR
            Assert.Equal(3, written[0][20]);
            Assert.Equal(1, written[0][21]);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Hot_Swap_Changes_Verdicts_On_The_Next_Packet_Without_Reconnecting()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform();
        var engine = NewEngine(platform);
        var filter = new InternetFilterPolicy();
        engine.InternetFilter = filter;
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.System)));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.SessionIp is not null, cts.Token, 15_000);
            var ip = platform.SessionIp!;

            // Off: nothing is refused.
            platform.Inject(Tcp(ip, 42001, Internet, 443));
            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            // A live edit (the same policy object, no session touched) refuses from the next packet on…
            filter.Set(InternetFilterMode.All, [], []);
            platform.Inject(Tcp(ip, 42002, Internet, 443));
            Assert.Single(await platform.ReadUntilAsync(1, TimeSpan.FromSeconds(5), cts.Token));

            // …and switching back to off releases again — still the very same TUN and session.
            filter.Set(InternetFilterMode.Off, [], []);
            platform.Inject(Tcp(ip, 42003, Internet, 443));
            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            Assert.Equal(1, platform.TunCreations);
            Assert.Equal(TunnelState.Connected, engine.State);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- exit node: no refusals, no observation wish ------------------------------------------------------------------------

    [Fact]
    public async Task Exit_Node_Session_Refuses_Nothing_And_Wishes_No_Observation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new FilterPlatform { ExitNodeSupported = true };
        var engine = NewEngine(platform, socketMarkEscapes: false);
        engine.InternetFilter = new InternetFilterPolicy();
        engine.InternetFilter.Set(InternetFilterMode.Blacklist, ["^bad\\."], ["198.51.100.0/24"]);
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.DnsForwarding, ["https://dns.example/dns-query"], exitNode: true)));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.SessionIp is not null, cts.Token, 15_000);

            platform.Inject(Udp(platform.SessionIp!, 43001, CidrTarget, 443)); // inside the filter's list…
            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token)); // …the exit node never refuses: it forwards others' traffic, it does not filter itself

            Assert.False(engine.DnsStatus!.ObservationActive); // and the filter's domain wish never reaches this session
            Assert.Null(engine.DnsStatus.FilterInertReason);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------

    private static ConnectParams ConnectParams(MeshServerFixture fx, ClientDnsMode dns, IReadOnlyList<string>? providers = null, bool exitNode = false)
    {
        var (cfg, _) = fx.Mint();
        return new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null,
            DnsMode: dns, DohProviders: providers, ExitNode: exitNode, AppMode: false);
    }

    private static Engine NewEngine(FilterPlatform platform, bool socketMarkEscapes = true) => new(platform)
    {
        CapturedDomainsPath = TempFile(),
        DnsBindPort = TakeFreeUdpPort(),
        DohProviderRoutesStatePath = TempFile(),
        LocalExitStatePath = TempFile(),
        SocketMarkEscapes = socketMarkEscapes, // true: no provider host routes (the FullTunnelEngineTests discipline); false: pins ride the route table
        ProviderHostResolver = _ => [DohPin],
        DohClientFactory = (url, pins, diag) => new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, new FakeProvider(), pinnedAddresses: pins),
    };

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-internetfilter-{Guid.NewGuid():N}.json");

    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20, ct);
        }
    }

    /// <summary>A 20-byte-header TCP packet with the given ports (flags SYN|ACK — the refusal builder only refuses what it can
    /// fully see, and a full header is what a real dial carries).</summary>
    private static byte[] Tcp(IPAddress src, int srcPort, IPAddress dst, int dstPort)
    {
        var pkt = Header(6, src, dst, 20);
        SetPorts(pkt, srcPort, dstPort); // seq/ack stay 0 ([24..32]), data offset at 32, flags at 33
        pkt[32] = 0x50;                                       // data offset 5
        pkt[33] = 0x18;                                       // PSH + ACK (any non-RST flags refuse the same way)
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
        src.GetAddressBytes().CopyTo(pkt, 12); // the session's own overlay IP (InboundSourcePolicy)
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

    /// <summary>A recording platform that keeps the OTHER end of the engine's loopback TUN pair: tests inject packets as the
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

        /// <summary>Wait until at least <paramref name="count"/> packets have been written (whatever already arrived counts).</summary>
        public async Task<List<byte[]>> ReadUntilAsync(int count, TimeSpan timeout, CancellationToken ct)
        {
            var deadline = DateTime.UtcNow.Add(timeout);
            while (Count() < count && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                try { await _packet.WaitAsync(TimeSpan.FromMilliseconds(50), ct); } catch (OperationCanceledException) { break; }
            }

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

        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => SessionIp = ip;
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
        public void AddTunnelSubnet(string cidr) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void AdvertisedSubnetsChanged() { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
