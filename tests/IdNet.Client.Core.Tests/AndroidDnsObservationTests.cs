using System.Net;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan android-dns-observation #160 at the engine level: the observation sink the engine hands every
/// one-shot platform at <see cref="IClientPlatform.AnnounceConnect"/> is THE path by which the phone's on-fd resolver
/// answers reach the session's IP→domain map. An Android-shaped platform captures the announced sink and invokes it
/// exactly as the real <c>TunDnsResponder</c> would (its own hook is proven in TunDnsResponderTests; this proves the
/// sink's contract): the FILTER's domain wish alone opens the gate (zero exit rules), a recorded name steers the
/// filter verdict to an active refusal of the named IP while unlisted traffic flows, and a <c>system</c> session —
/// where the platform builds no responder and the sink therefore never fires — reports observation inactive with the
/// honest filter-inert reason. The on-device half (VpnService bake, Samsung carrier ladder) is a manual check; the
/// host runner cannot load the net10.0-android assembly.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class AndroidDnsObservationTests
{
    private static readonly IPAddress Observed = IPAddress.Parse("198.51.100.7"); // what the sink will report for the blocked name
    private static readonly IPAddress Unlisted = IPAddress.Parse("203.0.113.9");
    private static readonly IPAddress DohPin = IPAddress.Parse("203.0.113.53");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Announced_Sink_Records_And_A_Block_Row_Refuses_The_Named_Ip()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform();
        var engine = NewEngine(platform);
        var table = new RoutePolicy([new RouteRule("b1", true, RouteMatchKind.Domain, "^blocked\\.", RouteActionKind.Block)], null);
        engine.ExitRouting = table; // one block row: only an observed name can refuse (plan one-routing-table #283)
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.DnsForwarding, ["https://dns.example/dns-query"])));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.SessionIp is not null, cts.Token, 15_000);
            var sink = platform.ObservedAnswer ?? throw new InvalidOperationException("the engine announced no observation sink");
            Assert.True(engine.DnsStatus!.ObservationActive); // the wish arms this session (AC2's engine half) — and no other inert channel exists any more

            sink("blocked.example", [Observed], 60); // the on-fd responder's answer, exactly as TunDnsResponder delivers it
            await WaitUntilAsync(() => engine.DnsStatus!.MappedNames >= 1, cts.Token, 5_000);

            platform.Inject(Udp(platform.SessionIp!, 55001, Observed, 443)); // the refused name's IP → refused…
            var written = await platform.ReadUntilAsync(1, TimeSpan.FromSeconds(5), cts.Token);
            Assert.Single(written);
            Assert.Equal((byte)1, written[0][9]); // ICMP admin-prohibited
            Assert.Equal(3, written[0][20]);
            Assert.Equal(1, written[0][21]);

            platform.Inject(Udp(platform.SessionIp!, 55002, Unlisted, 443)); // …an unlisted IP flows
            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            // The gate reads the wish LIVE (decision 4): with the block row gone the same sink call records nothing new.
            table.Set([], null);
            var before = engine.DnsStatus!.MappedNames;
            sink("alsoblocked.example", [IPAddress.Parse("198.51.100.8")], 60);
            Assert.Equal(before, engine.DnsStatus!.MappedNames); // an inert-wish session drops answers — no re-bake needed

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Mode_Session_Reports_Observation_Inert_For_Its_Block_Rows()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform();
        var engine = NewEngine(platform);
        engine.ExitRouting = new RoutePolicy([new RouteRule("b1", true, RouteMatchKind.Domain, "^blocked\\.", RouteActionKind.Block)], null);
        try
        {
            Assert.Null(engine.Connect(ConnectParams(fx, ClientDnsMode.System))); // a system session bakes no responder — its sink never fires
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus?.ObservationInertReason is { } why && why.Contains("system", StringComparison.Ordinal), cts.Token, 15_000);
            Assert.False(engine.DnsStatus!.ObservationActive); // AC2's other half: the honest inert report…
            Assert.Equal(0, engine.DnsStatus.MappedNames); // …nothing was observed…

            platform.Inject(Udp(platform.SessionIp!, 56001, Observed, 443)); // …so even the answered IP is not refused by name
            Assert.Empty(await platform.ReadQuietAsync(TimeSpan.FromMilliseconds(500), cts.Token));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------------

    private static ConnectParams ConnectParams(MeshServerFixture fx, ClientDnsMode dns, IReadOnlyList<string>? providers = null)
    {
        var (cfg, _) = fx.Mint();
        return new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null,
            DnsMode: dns, DohProviders: providers);
    }

    private static Engine NewEngine(OneShotPlatform platform)
    {
        var engine = TestClientApp.CreateEngine(platform);
        engine.DohProviderRoutesStatePath = TempFile();
        engine.LocalExitStatePath = TempFile();
        engine.SocketMarkEscapes = true;
        engine.ProviderHostResolver = _ => [DohPin];
        return engine;
    }

    private static string TempFile() => Path.Combine(TestTempDir.Create("android-observation"), $"idnet-android-observation-{Guid.NewGuid():N}.json");

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat.
    /// Cancellation still surfaces as <see cref="OperationCanceledException"/>, the deadline as <see cref="TimeoutException"/>.</summary>
    private static Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs), ct);

    private static byte[] Udp(IPAddress src, int srcPort, IPAddress dst, int dstPort)
    {
        var pkt = new byte[28];
        pkt[0] = 0x45;
        pkt[2] = (byte)(pkt.Length >> 8);
        pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = 17;
        src.GetAddressBytes().CopyTo(pkt, 12);
        dst.GetAddressBytes().CopyTo(pkt, 16);
        pkt[20] = (byte)(srcPort >> 8); pkt[21] = (byte)srcPort;
        pkt[22] = (byte)(dstPort >> 8); pkt[23] = (byte)dstPort;
        pkt[26] = 0; pkt[27] = 8;
        return pkt;
    }

    /// <summary>The Android shape #160 cares about: a one-shot platform that captures the announced observation sink
    /// (the real <c>AndroidPlatform</c> hands it to the <c>TunDnsResponder</c> it bakes at Establish) and refuses
    /// nothing the engine has not refused — with a TUN pair for injections and refusal reads.</summary>
    private sealed class OneShotPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<byte[]> _written = [];
        private readonly SemaphoreSlim _packet = new(0);
        private LoopbackTun? _osSide;

        public IPAddress? SessionIp { get; private set; }

        /// <summary>The sink the engine announced — null before the connect lands.</summary>
        public Action<string, IReadOnlyList<IPAddress>, int>? ObservedAnswer { get; private set; }

        public string Name => "one-shot";
        public string? LocalExitUnsupported => "VpnService bakes routes at Establish time — Android has no per-destination route management without root";

        public void AnnounceConnect(ConnectParams p, IReadOnlyList<DnsForwarder.Provider>? dohProviders = null,
            Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)
        {
            lock (_gate)
            {
                ObservedAnswer = onObservedAnswer;
            }
        }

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

        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => SessionIp = ip;
        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => "a phone cannot NAT the mesh behind its mobile interface — run the exit role on Linux/macOS/Windows";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) { } // the phone's resolver was baked at Establish; the engine resolver stays unpointed
        public void TeardownDnsRedirect() { }
        public void SetupLocalExitBase(TunnelRouting r) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException();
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
