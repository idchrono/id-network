using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan mesh-only-mode: the engine's zero-host-footprint connect mode. A mesh-only session joins the mesh and
/// makes peers reachable by overlay IP ONLY — no default route / local-exit base, no DoH provider routes, no
/// per-destination carve-ins, no system-DNS redirection — and the stored DNS mode / exit rules / observation wishes are
/// all ignored (the resolver is forced zone-only). The mesh-only + exit-node combination is refused before ANYTHING is
/// installed. End-to-end against a real CoordinationServer behind a recording platform (no root needed), in the
/// <c>ClientDnsModesTests</c> style; the settings store itself is covered by RoutingSettingsTests, the API slot by
/// DesktopWebApiTests.</summary>
[Collection("engine-session")] // runs a real Engine (capture path) — shares the process-wide AppLog with DnsCaptureIntegrationTests' line counts; serialized there to keep those windows noise-free
public sealed class MeshOnlyModeTests
{
    [Fact]
    public async Task Mesh_Only_Connect_Installs_No_Routes_And_Reports_The_Mode()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.SocketMarkEscapes = false; // the macOS/Windows shape: a stored doh mode WOULD install provider routes here
        Engine.SessionInfo? info = null;
        engine.SessionStarted += i => info = i; // fires synchronously inside Connect — set before it returns
        try
        {
            Assert.Null(Connect(engine, fx, meshOnly: true, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000);

            // The live-session mode reporting: MeshOnly true, ExitNode untouched…
            Assert.True(engine.MeshOnly);
            Assert.False(engine.ExitNode);
            // …and SessionStarted carries the new slot while FullTunnel keeps its historical "not an exit node"
            // meaning, so existing stats rows never shift semantics (plan mesh-only-mode risk #2).
            Assert.NotNull(info);
            Assert.True(info!.MeshOnly);
            Assert.True(info.FullTunnel);

            // Zero host footprint: nothing beyond the TUN itself and its overlay addressing (the peer-reachability
            // source) was ever handed to the platform.
            Assert.Equal(0, platform.Count("setup-full-tunnel"));
            Assert.Equal(0, platform.Count("setup-local-exit-base"));
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.Equal(0, platform.Count("add-tunnel"));
            Assert.Equal(0, platform.Count("add-subnet"));
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Equal(1, platform.Count("create-tun"));
            Assert.Equal(1, platform.Count("configure-interface"));

            // The connect line says "mesh only" (with the EFFECTIVE resolver shape), and the routing skip logs why
            // nothing else happens — internet and system DNS stay exactly as they were.
            var log = AppLog.Snapshot();
            Assert.Contains("· mesh only · dns zone-only", log);
            Assert.Contains("mesh only ON: no routes beyond", log);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Mesh_Only_Ignores_A_Plain_Entry_Too_No_Address_Ever_Used() // plan dns-forwarding #135: the plain kind rides the same ignore-path
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var resolverCalls = 0;
        var engine = NewEngine(platform, TempFile(), out var handler);
        engine.SocketMarkEscapes = false; // the route-platform shape: even the plain entry WOULD install a host route here
        engine.ProviderHostResolver = _ => { resolverCalls++; return [Ip("203.0.113.53")]; };
        try
        {
            var (cfg, _) = fx.Mint(name: "mesh-plain");
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, "mesh-plain",
                DnsMode: ClientDnsMode.DnsForwarding, DohProviders: ["192.0.2.1"], MeshOnly: true)));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
            var st = engine.DnsStatus!;
            Assert.Equal("zone-only", st.Mode);
            Assert.Equal("system", st.DnsMode);
            Assert.Empty(st.DnsPinned!); // the plain entry never pins either — the mode is not asked to
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.Equal(0, resolverCalls);
            Assert.Equal(0, handler.Requests);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Mesh_Only_Forces_Zone_Only_Dns_Even_With_Dns_Forwarding_Stored()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        const string deviceName = "mesh-dns"; // DNS-safe label: registered under it, then queried through the local zone
        var platform = new RecordingPlatform();
        var resolverCalls = 0;
        var engine = NewEngine(platform, TempFile(), out var handler);
        engine.SocketMarkEscapes = false;
        engine.ProviderHostResolver = _ => { resolverCalls++; return [Ip("203.0.113.53")]; };
        try
        {
            Assert.Null(Connect(engine, fx, meshOnly: true, ClientDnsMode.DnsForwarding, deviceName));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);

            // The stored dns-forwarding mode is IGNORED: the resolver runs zone-only, nothing was redirected at it, and the
            // provider was never even pre-resolved — no pin exists in this mode, so nothing DoH ever left this process.
            var st = engine.DnsStatus!;
            Assert.Equal("zone-only", st.Mode);
            Assert.False(st.RedirectInstalled);
            Assert.Equal("system", st.DnsMode); // the EFFECTIVE mode reports the truth, not the stored wish
            Assert.Empty(st.DnsPinned!);
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.Equal(0, resolverCalls);
            Assert.Equal(0, handler.Requests);

            // *.idnet still answers from the directory through the (unredirected) loopback resolver…
            Assert.True(fx.Server.TryResolve(deviceName, out var ownIp), "the registered member must resolve on the server authority");
            var (rcode, answers) = await QueryAsync(st.Port, $"{deviceName}.{NetworkInfo.DefaultNetworkId}.idnet");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(Ip(ownIp!), Assert.Single(answers).A);
            // …while foreign names are REFUSED — system DNS was never pointed here, the host keeps its own resolver.
            var (foreignRc, _) = await QueryAsync(st.Port, "www.example.com");
            Assert.Equal(DnsWire.RcodeRefused, foreignRc);

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Mesh_Only_Ignores_Exit_Rules_No_Carve_Ins_And_Zone_Only_Resolver()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        // A rule present means the policy WISHES observation — a full-tunnel session would install a forwarding
        // resolver plus the system-DNS redirection for it. Mesh-only must ignore all of it.
        engine.ExitRouting = new ExitRoutingPolicy("gw-default", [new ExitNodeRule("r1", "^mail\\.", "gw-mail")]);
        try
        {
            Assert.Null(Connect(engine, fx, meshOnly: true));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);

            Assert.Equal("zone-only", engine.DnsStatus!.Mode); // not forwarding — observation is ignored
            Assert.False(engine.DnsStatus.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Equal(0, platform.Count("add-tunnel"));    // no per-domain carve-ins…
            Assert.Equal(0, platform.Count("add-subnet"));    // …and no advertised-subnet routes either
            Assert.Equal(0, platform.Count("setup-full-tunnel"));
            Assert.Equal(0, platform.Count("setup-local-exit-base"));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public void Mesh_Only_With_Exit_Node_Is_Refused_Before_Anything_Is_Installed()
    {
        var platform = new RecordingPlatform();
        var engine = new Engine(platform); // bare engine: the refusal must need no harness at all
        // An unresolvable host and a dead port on purpose: the refusal has to come BEFORE endpoint resolution, the
        // platform check (RecordingPlatform refuses the exit role too — with a DIFFERENT message) and any TUN creation.
        var err = engine.Connect(new ConnectParams("test", "refusal.idnet-test.invalid", 1, 1, new byte[32],
            Convert.ToHexString(new byte[32]), "net", null, ExitNode: true, MeshOnly: true));

        Assert.Equal("mesh only conflicts with the exit-node role", err); // the exact wire contract
        Assert.Equal(0, platform.Total); // NOT even create-tun — nothing was installed before the refusal
        Assert.Equal(TunnelState.Idle, engine.State);
    }

    [Fact]
    public async Task Default_Connect_Keeps_Todays_Full_Tunnel_Behavior()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        try
        {
            Assert.Null(Connect(engine, fx, meshOnly: false)); // MeshOnly defaults to false — today's path
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 15_000);

            Assert.False(engine.MeshOnly);
            Assert.Equal(1, platform.Count("setup-full-tunnel")); // guards the byte-for-byte AC: the default still full-tunnels
            Assert.Equal(0, platform.Count("setup-local-exit-base"));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- helpers (the ClientDnsModesTests harness, adapted) ----------------------------------------------------------------

    private static Engine NewEngine(RecordingPlatform platform, string routesState, out FakeProvider handler, string? capturePath = null)
    {
        var provider = new FakeProvider();
        handler = provider;
        return new Engine(platform)
        {
            CapturedDomainsPath = capturePath ?? TempFile(),
            DnsBindPort = TakeFreeUdpPort(),
            DohProviderRoutesStatePath = routesState,
            LocalExitStatePath = TempFile(), // never the real client state dir
            ProviderHostResolver = _ => [Ip("203.0.113.53")],
            DohClientFactory = (url, pins, diag) => new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, provider, pinnedAddresses: pins),
        };
    }

    private static string? Connect(Engine engine, MeshServerFixture fx, bool meshOnly, ClientDnsMode mode = ClientDnsMode.System, string? deviceName = null)
    {
        var (cfg, _) = fx.Mint(name: deviceName);
        return engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, deviceName,
            DnsMode: mode, DohProviders: ["cloudflare"], MeshOnly: meshOnly));
    }

    private static IPAddress Ip(string s) => IPAddress.Parse(s);

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-meshonly-{Guid.NewGuid():N}.json");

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

    private static async Task<(int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers)> QueryAsync(int port, string name)
    {
        using var udp = new UdpClient();
        var id = (ushort)(Environment.TickCount & 0xFFFF);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), new IPEndPoint(IPAddress.Loopback, port));
        var recv = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out _, out var rcode, out _, out var answers));
        return (rcode, answers);
    }

    /// <summary>Answers a DoH POST body with NOERROR/A 198.51.100.7 — mesh-only sessions must NEVER reach it.</summary>
    private sealed class FakeProvider : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            Assert.True(DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out var rd));
            var answer = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, Ip("198.51.100.7"));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(answer) };
        }
    }

    /// <summary>Records every kernel-facing call (adapted from ClientDnsModesTests): per-destination routing is
    /// supported, and <see cref="Total"/> proves the refusal path recorded NOTHING at all.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}{(serverAddress is null ? "" : $" @{serverAddress}")}");
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) => Log("setup-local-exit-base");
        public void InstallGlobalTunnelDefault() => Log("install-global");
        public void RemoveGlobalTunnelDefault() => Log("remove-global");
        public void AddDirectRoute(IPAddress d) => Log($"add-direct {d}");
        public void AddTunnelRoute(IPAddress d) => Log($"add-tunnel {d}");
        public void AddTunnelSubnet(string cidr) => Log($"add-subnet {cidr}");
        public void RemoveDirectRoute(IPAddress d) => Log($"remove-direct {d}");
        public void RemoveTunnelRoute(IPAddress d) => Log($"remove-tunnel {d}");
        public void RemoveTunnelSubnet(string cidr) => Log($"remove-subnet {cidr}");
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) { Log("install-self-update"); return Task.FromResult<string?>(null); }

        private void Log(string what)
        {
            lock (_gate)
            {
                _calls.Add(what);
            }
        }

        public int Count(string prefix)
        {
            lock (_gate)
            {
                return _calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
            }
        }

        /// <summary>Every recorded call, whatever its name — zero is the refusal path's whole proof.</summary>
        public int Total
        {
            get { lock (_gate) { return _calls.Count; } }
        }
    }
}
