using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.App;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Client.Web;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan internet-filter #161 on Android (v1 = CIDR only): the VpnService data path runs the SAME engine pick +
/// verdict hook as the desktops, so an Android-shaped platform (no local-exit routing, no DNS name observation —
/// <see cref="IClientPlatform.FilterDomainsUnsupported"/> set) needs no fork: IP/CIDR whitelist/blacklist verdicts refuse
/// and allow in the tunnel, the session's DoH/plain-DNS egress stays exempt under a whitelist, and the platform's reason
/// is exactly what the write gate 400s with and <c>/api/state.platform.filterDomainsReason</c> surfaces (the gate itself is
/// proven in DesktopWebApiTests; this proves the Android shape reaches it). The real <c>AndroidPlatform</c> is the
/// net10.0-android assembly the host runner cannot load — its override is a one-liner with these exact semantics, in the
/// AppVpnMembershipTests discipline of testing the platform-free half.</summary>
[Collection("engine-session")] // real Engines on the process-wide AppLog + Console-adjacent state — serialized
public sealed class InternetFilterAndroidTests
{
    private const string AndroidReason = "the VpnService tunnel does not observe DNS answers, so domain rules cannot match on Android yet — IP/CIDR entries enforce today";

    private static readonly IPAddress Internet = IPAddress.Parse("203.0.113.9");
    private static readonly IPAddress InCidr = IPAddress.Parse("10.1.2.3");
    private static readonly IPAddress DohPin = IPAddress.Parse("203.0.113.53");
    private static readonly IPAddress PlainForwarder = IPAddress.Parse("9.9.9.9");

    // ---- data path: CIDR verdicts enforce in the Android-shaped tunnel -----------------------------------------------------

    [Fact]
    public async Task Cidrs_Enforce_In_The_Android_Shaped_Data_Path()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new AndroidShapedPlatform();
        var engine = NewEngine(platform);
        engine.InternetFilter = new InternetFilterPolicy();
        engine.InternetFilter.Set(InternetFilterMode.Whitelist, [], ["10.0.0.0/8"]); // v1 shape: CIDR list, no domains
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.System)));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.SessionIp is not null, cts.Token, 15_000);

            platform.Inject(Udp(platform.SessionIp!, 51001, Internet, 443)); // outside the whitelist → refused
            var written = await platform.ReadUntilAsync(1, TimeSpan.FromSeconds(5), cts.Token);
            Assert.Single(written);
            Assert.Equal(1, written[0][9]);      // ICMP admin-prohibited answering the UDP…
            Assert.Equal(3, written[0][20]);
            Assert.Equal(1, written[0][21]);     // …type 3 code 1
            Assert.Equal(17, written[0][28 + 9]); // quoting the refused UDP packet

            platform.Inject(Udp(platform.SessionIp!, 51002, InCidr, 443)); // inside → allowed, nothing written back
            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Whitelist_Keeps_The_Android_Session_Dns_Egress_Exempt()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new AndroidShapedPlatform();
        var engine = NewEngine(platform, socketMarkEscapes: false); // pins ride the route table → DohProviderAddresses
        engine.InternetFilter = new InternetFilterPolicy();
        engine.InternetFilter.Set(InternetFilterMode.Whitelist, [], []); // empty whitelist = refuse everything…
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.DnsForwarding, ["https://dns.example/dns-query", "9.9.9.9:5353"])));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.SessionIp is not null, cts.Token, 15_000);

            // …except the machine's own name resolution: the DoH pin and the plain forwarder pass (Android v1 leans on this —
            // the filter can never isolate the phone from DNS it needs even to reach an allow-listed CIDR).
            platform.Inject(Tcp(platform.SessionIp!, 52001, DohPin, 443));
            platform.Inject(Udp(platform.SessionIp!, 52002, PlainForwarder, 5353));
            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            platform.Inject(Udp(platform.SessionIp!, 52003, Internet, 443)); // control: refused
            Assert.Single(await platform.ReadUntilAsync(1, TimeSpan.FromSeconds(5), cts.Token));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- the platform voice: gate + state surface on the Android shape ------------------------------------------------------

    [Fact]
    public async Task Android_Shape_Rejects_Domain_Writes_And_Surfaces_The_Reason()
    {
        await using var web = new AndroidWeb();

        var res = await web.PutAsync("""{"internetFilter":{"mode":"whitelist","domains":["^mail\\."],"cidrs":["8.8.8.8/32"]}}""");
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains(AndroidReason, await res.Content.ReadAsStringAsync()); // the write gate 400s with the platform's exact words

        Assert.Equal(HttpStatusCode.OK, (await web.PutAsync("""{"internetFilter":{"mode":"whitelist","cidrs":["10.0.0.0/8"]}}""")).StatusCode); // CIDR-only passes — the whole v1 method

        using var state = JsonDocument.Parse(await (await web.SendAsync(HttpMethod.Get, "/api/state")).Content.ReadAsStringAsync());
        var platform = state.RootElement.GetProperty("platform");
        Assert.False(platform.GetProperty("filterDomains").GetBoolean());
        Assert.Equal(AndroidReason, platform.GetProperty("filterDomainsReason").GetString()); // what the UI's lock + tooltip read
    }

    [Fact]
    public void Desktop_Shapes_Keep_The_Default_Null()
    {
        // No regression: a platform that says nothing (every desktop) filters domains — the interface default.
        Assert.Null(((IClientPlatform)new DesktopShapedPlatform()).FilterDomainsUnsupported);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------

    private static ConnectParams ConnectParams(MeshServerFixture fx, ClientDnsMode dns, IReadOnlyList<string>? providers = null)
    {
        var (cfg, _) = fx.Mint();
        return new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null,
            DnsMode: dns, DohProviders: providers);
    }

    private static Engine NewEngine(IClientPlatform platform, bool socketMarkEscapes = true) => new(platform)
    {
        CapturedDomainsPath = TempFile(),
        DnsBindPort = TakeFreeUdpPort(),
        DohProviderRoutesStatePath = TempFile(),
        LocalExitStatePath = TempFile(),
        SocketMarkEscapes = socketMarkEscapes,
        ProviderHostResolver = _ => [DohPin],
        DohClientFactory = (url, pins, diag) => new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, new FakeProvider(), pinnedAddresses: pins),
    };

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-android-filter-{Guid.NewGuid():N}.json");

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

    private static byte[] Udp(IPAddress src, int srcPort, IPAddress dst, int dstPort)
    {
        var pkt = Header(17, src, dst, 8);
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        pkt[26] = 0; pkt[27] = 8;
        return pkt;
    }

    private static byte[] Tcp(IPAddress src, int srcPort, IPAddress dst, int dstPort)
    {
        var pkt = Header(6, src, dst, 20);
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        pkt[32] = 0x50;
        pkt[33] = 0x18;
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

    /// <summary>Answers every DoH POST with NOERROR/A — keeps the forwarding session's resolver honest.</summary>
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

    /// <summary>The Android shape the host runner can exercise: no per-destination routing, no domain filtering — both
    /// refused with the real <c>AndroidPlatform</c>'s wording — and a TUN pair the test injects through and reads refusals
    /// from (the engine's writes surface here exactly like the VpnService fd would).</summary>
    private sealed class AndroidShapedPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<byte[]> _written = [];
        private readonly SemaphoreSlim _packet = new(0);
        private LoopbackTun? _osSide;

        public IPAddress? SessionIp { get; private set; }

        public string Name => "android-shaped";
        public string? LocalExitUnsupported => "VpnService bakes routes at Establish time — Android has no per-destination route management without root";
        public string? FilterDomainsUnsupported => AndroidReason;

        public ITun CreateTun()
        {
            var (a, b) = LoopbackTun.CreatePair();
            _osSide = a;
            _ = a.RunAsync((pkt, len, _) =>
            {
                lock (_gate)
                {
                    _written.Add(pkt.AsSpan(0, len).ToArray());
                }

                _packet.Release();
                return ValueTask.CompletedTask;
            }, CancellationToken.None);
            return b;
        }

        public void Inject(byte[] ipPacket) => _osSide!.Write(ipPacket);

        public async Task<List<byte[]>> ReadQuietAsync(TimeSpan quiet, CancellationToken ct)
        {
            await Task.Delay(quiet, ct);
            return Drain();
        }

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

        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => SessionIp = ip;
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => "a phone cannot NAT the mesh behind its mobile interface — run the exit role on Linux/macOS/Windows";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { }
        public void TeardownDnsRedirect() { }
        public void SetupLocalExitBase(TunnelRouting r) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { } // per-IP routes for the DNS pins exist on Android too (VpnService routes baked per Establish)
        public void AddTunnelRoute(IPAddress d) { }
        public void AddTunnelSubnet(string cidr) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void AdvertisedSubnetsChanged() { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    /// <summary>A desktop shape: says nothing about filter domains.</summary>
    private sealed class DesktopShapedPlatform : IClientPlatform
    {
        public string Name => "desktop-shaped";
        public ITun CreateTun() => throw new NotSupportedException();
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => throw new NotSupportedException();
        public void SetupFullTunnel(TunnelRouting r) => throw new NotSupportedException();
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new NotSupportedException();
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) => throw new NotSupportedException();
        public void AddTunnelRoute(IPAddress d) => throw new NotSupportedException();
        public void AddTunnelSubnet(string cidr) => throw new NotSupportedException();
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A web server over a DesktopApp on the Android shape — the real write gate + state mirror, not a mock of them.</summary>
    private sealed class AndroidWeb : IAsyncDisposable
    {
        private const string Token = "test-android-token";
        private readonly string _dir = Directory.CreateTempSubdirectory("idnet-android-web-").FullName;
        private readonly ClientWebServer _web;
        private readonly HttpClient _http;
        private readonly DesktopApp _app;

        public AndroidWeb()
        {
            _app = new DesktopApp(Path.Combine(_dir, "profiles.json"), Path.Combine(_dir, "stats.json"), Path.Combine(_dir, "rules.json"),
                Path.Combine(_dir, "port-forwards.json"), Path.Combine(_dir, "routing.json"), new AndroidShapedPlatform(),
                Path.Combine(_dir, "update-settings.json"), Path.Combine(_dir, "connection-state.json"));
            _web = new ClientWebServer(new WebOptions("127.0.0.1", 0, Token, _app));
            _web.Start();
            _http = new HttpClient { BaseAddress = new Uri(_web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
        }

        public async Task<HttpResponseMessage> SendAsync(HttpMethod m, string path)
        {
            using var req = New(m, path, null);
            return await _http.SendAsync(req);
        }

        public async Task<HttpResponseMessage> PutAsync(string rawBody)
        {
            using var req = New(HttpMethod.Put, "/api/routing", rawBody);
            return await _http.SendAsync(req);
        }

        private static HttpRequestMessage New(HttpMethod m, string path, string? rawBody)
        {
            var req = new HttpRequestMessage(m, path)
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Token) },
            };
            if (rawBody is not null)
            {
                req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
            }

            return req;
        }

        public async ValueTask DisposeAsync()
        {
            _http.Dispose();
            await _web.DisposeAsync();
            _app.Engine.Shutdown();
            _app.Dispose();
            try { Directory.Delete(_dir, true); } catch { /* temp cleanup */ }
        }
    }
}
