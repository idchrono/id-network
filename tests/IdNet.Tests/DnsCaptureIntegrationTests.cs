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

/// <summary>The DNS-wish plumbing at the engine level (#353 retired the observe-only capture surface): a real
/// CoordinationServer + LoopbackTun behind a recording platform (no root needed) drives an actual Engine session.
/// These tests pin what remains: zero domain rows leave the kernel untouched and stay quiet (no "routing rules inert"
/// fault — nothing was asked for), and a zero-rules policy with a persisted default steers egress exactly like the
/// zero-rule state always did. Also covers the inert diagnostics (plan windows-exit-rules-dns-observation): observation
/// not running without a wish never logs "routing rules inert".</summary>
[Collection("engine-session")] // AppLog is process-wide and this class COUNTS its lines (NewLines diffs) — every Engine-constructing test class shares the collection so no concurrent engine can log "routing rules inert" into a count window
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
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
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
        // The zero-kernel-changes guard (acceptance #1): with no domain rows and no app rows, nothing new touches this machine —
        // a zone-only local resolver for mesh DNS, NO system-DNS redirection.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var fx = MeshServerFixture.Create();

        var dir = Path.Combine(Path.GetTempPath(), $"idnet-capture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var baseline = LogBaseline();
        try
        {
            var platform = new RecordingPlatform();
            var settings = new RoutingSettings(Path.Combine(dir, "routing.json")); // fresh file: zero rules…

            var engine = new Engine(platform) { DnsBindPort = TakeFreeUdpPort() }; // same port discipline as the helper above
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
                Assert.DoesNotContain(NewLines(baseline), l => l.Contains("routing rules inert")); // …so the log stays quiet about it

                await engine.DisconnectAsync();
            }
            finally { try { engine.Shutdown(); } catch { /* best effort */ } }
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
    public async Task Zero_Rules_Policy_Selects_Gateways_Exactly_Like_Today()
    {
        // The default-selection guard (#353 retired the observe-only flag, but the zero-rule state it used to mimic is now
        // the ONLY fresh-machine state): a zero-rule policy with a persisted default must steer egress EXACTLY as the
        // zero-rule state always did — unmapped traffic to the default gateway, nothing else.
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

        var policy = new RoutePolicy([], gw1.NodeIdHex);             // zero rules + the persisted default — the fresh-machine state (#353: no observe flag)
        Assert.Equal(0, policy.RuleCount);                           // …expressing no per-destination opinion at all

        var domains = new IpDomainMap();                             // nothing observed yet (with zero rules there is nothing to match)
        var (tunC, obsC) = LoopbackTun.CreatePair();
        await using var client = fx.Node(tunC, with: o => o with
        {
            FullTunnel = true,
            RouteFor = policy.Matches,                               // the Engine's closure shape — byte-identical to today's zero-rule wiring
            RouteDefault = policy.DefaultAsDecision,
            DomainsFor = ip => domains.DomainsFor(ip),
        });

        await client.StartAsync(cts.Token);
        await WaitUntilAsync(() => client.GetPeers().Count(p => p.Gateway) == 2, cts.Token, 8_000); // both gateways in the directory before any pick can resolve them

        obsC.Write(FakeIpv4(IPAddress.Parse("203.0.113.9"), "unmapped-zero-rules", src: client.OverlayIp));
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (!col1.Has("unmapped-zero-rules") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50).WaitAsync(cts.Token);
        }

        Assert.True(col1.Has("unmapped-zero-rules"), "the default gateway must receive unmapped egress exactly as today"); // the zero-rule state changed nothing about selection
        Assert.False(col2.Has("unmapped-zero-rules"));                                                            // …and it leaked nowhere else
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
