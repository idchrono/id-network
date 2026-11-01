using System.Net;
using System.Net.Sockets;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan exit-node-domain-capture at the engine level: a real CoordinationServer + LoopbackTun behind a
/// recording platform (no root needed) drives an actual Engine session. With the two-mode DNS matrix (plan
/// dns-two-mode-unification) the observe-only upstream-capture plumbing is gone — capture is fed exclusively by DoH
/// answers (covered end-to-end in ClientDnsModesTests.Doh_Answers_Feed_Observation_When_Capture_Is_Wished) — so these
/// tests pin what remains: zero-rules-without-observe leaves the kernel untouched, an observe-only wish with zero rules
/// stays zone-only and quiet (the intended state, not a fault), and the observe-only wish never changes gateway selection.
/// Also covers the inert diagnostics (plan windows-exit-rules-dns-observation): observation not running without a wish
/// never logs "exit-rules inert".</summary>
[Collection("engine-session")] // AppLog is process-wide and this class COUNTS its lines (NewLines diffs) — every Engine-constructing test class shares the collection so no concurrent engine can log "exit-rules inert" into a count window
public sealed class DnsCaptureIntegrationTests : IAsyncDisposable
{
    // One class on purpose: xunit serializes methods of a single test class, and these share Engine.LocalDnsPort.

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20).WaitAsync(ct);
        }
    }

    /// <summary>A free loopback UDP port for this test's engine (a running client on this machine may hold LocalDnsPort).</summary>
    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port; // released here — the engine binds it moments later (test-only race window)
    }

    /// <summary>The OS layer under test: records every kernel-facing call and hands the engine a loopback TUN pair end —
    /// nothing here touches this machine's real routing or DNS.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; } // the engine owns (and disposes) its end
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test"; // never an exit node here — the NAT path stays off-limits
        public void SetupExitNodeNat() => throw new NotSupportedException();

        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}");
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");

        // The per-destination machinery is out of scope for a DNS-plumbing test — refuse by name so the engine degrades to plain routing.
        public string? LocalExitUnsupported => "not needed in this test";
        public void SetupLocalExitBase(TunnelRouting r) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) { }
        public void AddTunnelRoute(IPAddress destination) { }
        public void AddTunnelSubnet(string cidr) { } // plan exit-node-lan-access: out of scope for a DNS-plumbing test — the router never gets subnets here (no advertised routes in this fixture)
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void RemoveTunnelSubnet(string cidr) { }
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) { Log("install-self-update"); return Task.FromResult<string?>(null); } // plan client-auto-update: present for the interface — this test never installs anything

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
    }

    [Fact]
    public async Task Zero_Rules_No_Observe_Installs_No_Redirection()
    {
        // The zero-kernel-changes guard (acceptance #1): with the flag OFF and no rules, nothing new touches this machine —
        // a zone-only local resolver for mesh DNS, NO system-DNS redirection.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var fx = MeshServerFixture.Create();

        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var platform = new RecordingPlatform();
            var settings = new RoutingSettings(Path.Combine(dir, "routing.json")); // fresh file: flag off by default…
            Assert.False(settings.ObserveDns);                                     // …and zero rules — the pre-feature state

            var engine = new Engine(platform) { CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"), DnsBindPort = TakeFreeUdpPort() }; // same port discipline as the helper above
            try
            {
                engine.ExitRouting = settings.Policy;
                var (cfg, _) = fx.Mint(name: "capture-client");
                Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null))); // positional — see the helper above for the shape

                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
                Assert.Equal("zone-only", engine.DnsStatus!.Mode);        // the local resolver runs for mesh DNS…
                Assert.False(engine.DnsStatus.RedirectInstalled);         // …but system DNS was NOT redirected — no observation without a wish (acceptance #1)
                Assert.Equal(0, platform.Count("dns-redirect"));          // and the kernel-facing call never happened at all
                Assert.False(engine.DnsStatus.ObservationActive);         // plan windows-exit-rules-dns-observation: nothing observes…
                Assert.Null(engine.DnsStatus.ObservationInertReason);     // …but that is no fault — no rule asked for observation…
                Assert.DoesNotContain(NewLines(baseline), l => l.Contains("exit-rules inert")); // …so the log stays quiet about it

                await engine.DisconnectAsync();
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } }
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ } }
    }

    [Fact]
    public async Task Observe_Only_Zero_Rules_Zone_Only_Never_Logs_Inert()
    {
        // Nothing asked to steer traffic: observe-only capture with ZERO rules leaves the resolver zone-only — the intended
        // state, so it must not be reported (or logged) as a fault. (The observe flag OFF with zero rules is the same verdict
        // — see Zero_Rules_No_Observe_Installs_No_Redirection.)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();

        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var platform = new RecordingPlatform();
            var settings = new RoutingSettings(Path.Combine(dir, "routing.json"));
            Assert.Null(settings.SetObserveDns(true)); // observe on, zero rules ⇒ WantsObservation without RuleCount
            var engine = new Engine(platform) { CapturedDomainsPath = Path.Combine(dir, "captured-domains.json"), DnsBindPort = TakeFreeUdpPort() };
            try
            {
                engine.ExitRouting = settings.Policy;
                Assert.Equal(0, settings.Policy.RuleCount);
                var (cfg, _) = fx.Mint(name: "capture-client");
                Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null, RouteMode: RouteMode.Full))); // plan full-tunnel-app-domain-rules: observe-only capture runs in every full-tunnel session

                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "zone-only" }, cts.Token, 20_000);
                Assert.False(engine.DnsStatus!.ObservationActive);       // inactive, but…
                Assert.Null(engine.DnsStatus.ObservationInertReason);    // …not a fault: no rule wanted observation
                Assert.Equal(0, platform.Count("dns-redirect"));         // zone-only is never redirected to
                Assert.DoesNotContain(NewLines(baseline), l => l.Contains("exit-rules inert"));

                await engine.DisconnectAsync();
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } settings.Dispose(); }
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ } }
    }

    /// <summary>AppLog is process-wide and other test classes run in parallel, so every log assertion here is scoped to the
    /// lines this test added (the house pattern from AutoUpdatePathTests).</summary>
    private static string[] LogBaseline() => AppLog.Snapshot().Split('\n');

    private static List<string> NewLines(string[] baseline)
    {
        var seen = new HashSet<string>(baseline);
        return [.. AppLog.Snapshot().Split('\n').Where(l => !seen.Contains(l))];
    }

    [Fact]
    public async Task Observe_Only_Policy_Selects_Gateways_Exactly_Like_Today()
    {
        // Acceptance #1 at the mesh level: an observe-only policy (zero rules + a persisted default) must steer egress EXACTLY as
        // today's zero-rule state does — unmapped traffic to the default gateway, nothing else. The wish never touches the pick path.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fx = MeshServerFixture.Create();

        static async Task<(MeshNode Node, ITun Obs, EgressCollector Col)> StartGatewayAsync(MeshServerFixture f, CancellationToken ct)
        {
            var (tunGw, obsGw) = LoopbackTun.CreatePair();
            var col = new EgressCollector();
            _ = obsGw.RunAsync((pkt, len, _) => { col.Record(System.Text.Encoding.UTF8.GetString(pkt.AsSpan(20, Math.Max(0, len - 20)))); return ValueTask.CompletedTask; }, ct); // the FakeIpv4 payload marker
            var node = f.Node(tunGw, with: o => o with { AdvertiseGateway = true });
            await node.StartAsync(ct);
            return (node, obsGw, col);
        }

        var (gw1, _, col1) = await StartGatewayAsync(fx, cts.Token); // the default exit…
        var (gw2, _, col2) = await StartGatewayAsync(fx, cts.Token); // …and a second one that must receive NOTHING here

        var policy = new ExitRoutingPolicy();
        policy.Set(gw1.NodeIdHex, [], wantsObservation: true);      // observe-only + the persisted default — the realistic fresh-machine state
        Assert.True(policy.WantsObservation);                        // it WISHES observation…
        Assert.Equal(0, policy.RuleCount);                           // …while expressing no per-destination opinion at all

        var domains = new IpDomainMap();                             // nothing observed yet (capture records history; with zero rules there is nothing to match)
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            GatewayCandidatesFor = ip => policy.Candidates(ip is null ? null : domains.DomainsFor(ip)), // the Engine's closure shape — byte-identical to today's zero-rule wiring
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, cts.Token, 8_000); // both gateways in the directory before any pick can resolve them

        obsC.Write(FakeIpv4(IPAddress.Parse("203.0.113.9"), "unmapped-observe-only", src: client.OverlayIp));
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!col1.Has("unmapped-observe-only") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50).WaitAsync(cts.Token);
        }

        Assert.True(col1.Has("unmapped-observe-only"), "the default gateway must receive unmapped egress exactly as today"); // the wish changed nothing about selection
        Assert.False(col2.Has("unmapped-observe-only"));                                                            // …and it leaked nowhere else
    }

    private static byte[] FakeIpv4(IPAddress dst, string payload, IPAddress? src = null)
    {
        var pkt = new byte[20 + payload.Length];
        pkt[0] = 0x45; // version 4, IHL 5 (no options) — enough for MeshNode to read the destination
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        src?.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4)); // the sending node's own overlay IP: receivers drop sources the sending peer may not use (InboundSourcePolicy)
        System.Text.Encoding.UTF8.GetBytes(payload).CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private sealed class EgressCollector // per-gateway egress accounting (the payload markers a gateway's TUN sees)
    {
        private readonly object _gate = new();
        private readonly List<string> _markers = [];
        public void Record(string marker)
        {
            lock (_gate)
            {
                _markers.Add(marker);
            }
        }
        public bool Has(string marker)
        {
            lock (_gate)
            {
                return _markers.Contains(marker);
            }
        }
    }

    public async ValueTask DisposeAsync() => await Task.CompletedTask; // per-test fixtures are disposed inside each test — nothing class-level to release
}
