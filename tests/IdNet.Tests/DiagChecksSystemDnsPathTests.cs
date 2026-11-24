using System.Net;
using System.Net.Sockets;
using System.Threading;
using IdNet.Client;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan #171: the <c>system-dns-path</c> doctor check — the single verdict behind the field complaint "DNS went
/// silent mid-session, only a restart fixed it". Hermetic like every DNS-check suite: liveness against an in-process
/// codec responder (answers / drops / SERVFAILs on scripted names, real UDP on loopback), redirection against platform
/// stubs scripted per observed shape, stats frames fabricated by hand. The one real wait in the suite is… none: the
/// silence test targets a closed port (instant refused), the 3 s timeout path stays the runner's own problem.</summary>
public class DiagChecksSystemDnsPathTests
{
    // ---- harness -------------------------------------------------------------------------------------------------

    /// <summary>Codec responder with a request counter — the "zero probes issued" assertions read it.</summary>
    private sealed class CountingResponder : IAsyncDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly Func<string, (int Rcode, IPAddress? Ip)> _answer;
        public int Requests;

        public CountingResponder(Func<string, (int Rcode, IPAddress? Ip)> answer)
        {
            _answer = answer;
            _ = Task.Run(RunAsync);
        }

        public IPEndPoint Endpoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

        private async Task RunAsync()
        {
            while (true)
            {
                UdpReceiveResult query;
                try { query = await _udp.ReceiveAsync(); } catch { return; }
                Interlocked.Increment(ref Requests);
                if (!DnsWire.TryParseQuery(query.Buffer, out var id, out var name, out var qtype, out var rd))
                {
                    continue;
                }

                var (rcode, ip) = _answer(name);
                try
                {
                    await _udp.SendAsync(DnsWire.BuildResponse(id, name, qtype, rcode, rd, DnsServer.TtlSeconds, ip), query.RemoteEndPoint);
                }
                catch { /* responder vanished */ }
            }
        }

        public ValueTask DisposeAsync()
        {
            _udp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Platform stub scripted to answer DnsRedirectProbe with a fixed observation (null = no diagnostics seam).</summary>
    private sealed class StubPlatform(DnsRedirectObserved? observed) : IClientDiagnostics
    {
        public string Name => "Stub";

        public DnsRedirectObserved? LastProbeResult { get; private set; }

        public DiagProbeResult TunProbe() => new(true, "n/a");

        public DiagProbeResult RoutingProbe(TunnelRouting? active) => new(true, "n/a");

        public LeakGuardObserved? LeakGuardProbe(GuardPolicy? expected) => null;

        public DnsRedirectObserved? DnsRedirectProbe(string resolverAddress, int resolverPort)
            => LastProbeResult = observed;
    }

    private static Engine.DnsObservationStatus Frame(int port, long receiveErrors = 0,
        bool observation = false, string? observationReason = null, bool redirectInstalled = true) =>
        new(Port: port, Mode: "doh", RedirectInstalled: redirectInstalled, ForwardedQueries: 42, FailedForwards: 2, AnsweredLocal: 7, MappedNames: 1, Recent: [], CapturedDomainCount: 3,
            DnsMode: ClientDnsModes.DnsForwarding, DnsProviders: ["https://cloudflare.example/dns-query"], DnsPinned: [["203.0.113.53"]],
            DoH: new DohStats(DateTime.UnixEpoch, 4, "upstream timeout"), ReceiveErrors: receiveErrors, BindAddress: "127.0.0.1",
            ObservationActive: observation, ObservationInertReason: observationReason);

    private static StatsSnapshot Stats(Engine.DnsObservationStatus? frame) => new(0, 0, null, null!, [], [], Dns: frame);

    private static DiagContext Ctx(
        IPEndPoint? resolver = null,
        string mode = ClientDnsModes.DnsForwarding,
        StatsSnapshot? stats = null,
        IClientDiagnostics? platform = null) => new()
        {
            MeshResolverEndpointProvider = () => resolver,
            DnsEgressProvider = () => new DiagDnsEgress(mode, mode, ["https://cloudflare.example/dns-query"]),
            StatsSnapshotProvider = () => stats,
            Platform = platform,
        };

    private static DnsRedirectObserved Healthy(int port) => new(true, true, port, true, "REDIRECT → :{0}, OUTPUT jump ok, guard-allow ok".Replace("{0}", port.ToString()));

    /// <summary>The AppLog ring is process-global and xunit parallelizes classes — assert per unique verdict token.</summary>
    private static bool Logged(string verdictToken) => AppLog.Entries().Any(e =>
        e.Level == LogLevel.Warn && e.Message.Contains("dns-path:", StringComparison.Ordinal) && e.Message.Contains(verdictToken, StringComparison.Ordinal));

    // ---- liveness --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Pass_When_Resolver_Answers_And_Redirect_Healthy()
    {
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeNxDomain, null)); // NXDOMAIN = alive, just not real
        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, stats: Stats(Frame(responder.Endpoint.Port)), platform: new StubPlatform(Healthy(responder.Endpoint.Port))),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("NXDOMAIN", result.Detail);
        Assert.Contains("REDIRECT", result.Detail); // the platform's own observation travels along
    }

    [Fact]
    public async Task Fail_When_Resolver_Is_Silent_And_Warn_Evidence_Line_Lands()
    {
        var dead = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)dead.Client.LocalEndPoint!).Port;
        dead.Dispose(); // closed port: connected UDP answers refused — the check's silence shape

        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: new IPEndPoint(IPAddress.Loopback, port), stats: Stats(Frame(port, receiveErrors: 3))),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("not answering", result.Detail);
        Assert.Contains("reconnect", result.Hint);
        Assert.True(Logged("resolver silent")); // the machine evidence line, received-errors included
        Assert.Contains(AppLog.Entries(), e => e.Message.Contains("received-errors=3", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fail_When_Forwarder_Chain_Is_Dead()
    {
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeServFail, null));
        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, stats: Stats(Frame(responder.Endpoint.Port))),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("forwarder chain is dead", result.Detail);
        Assert.Contains("upstream timeout", result.Hint); // the doH tail names WHY
        Assert.Contains("doh-reachability", result.Hint);
    }

    // ---- mode gate -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task System_Mode_Skips_And_Issues_Zero_Probes()
    {
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeNxDomain, null));
        var platform = new StubPlatform(Healthy(responder.Endpoint.Port));
        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, mode: ClientDnsModes.System, platform: platform),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
        Assert.Equal(0, responder.Requests); // not a byte sent in system mode
        Assert.Null(platform.LastProbeResult); // and no platform capture either
    }

    // ---- redirection reality -----------------------------------------------------------------------------------------

    private static async Task<DiagCheckResult> WithRedirectAsync(DnsRedirectObserved? observed)
    {
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeNxDomain, null));
        return await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, stats: Stats(Frame(responder.Endpoint.Port)), platform: new StubPlatform(observed)),
            CancellationToken.None);
    }

    [Fact]
    public async Task Fail_When_Redirection_Is_Gone()
    {
        var result = await WithRedirectAsync(new DnsRedirectObserved(false, false, null, true, "no REDIRECT in chain 'IDNETDNS'"));
        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("redirection is gone", result.Detail);
        Assert.Contains("no REDIRECT", result.Detail); // the observed fact is quoted verbatim
    }

    [Fact]
    public async Task Fail_When_Redirection_Points_At_A_Stale_Bind()
    {
        var result = await WithRedirectAsync(new DnsRedirectObserved(true, false, 53, true, "REDIRECT → :53, resolver listens on :15353"));
        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("does not point", result.Detail);
    }

    [Fact]
    public async Task Fail_When_Guard_Eats_The_Redirect()
    {
        var result = await WithRedirectAsync(new DnsRedirectObserved(true, true, 15353, false, "guard-allow MISSING (the #147 shape)"));
        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("leak guard is dropping", result.Detail);
        Assert.Contains("#147", result.Hint);
    }

    [Fact]
    public async Task Fail_When_The_Loopback_Redirect_Is_Inert_Naming_The_Layer()
    {
        // spec #312: macOS has no in-process redirect capture — the frame's own proof (a fresh stub query counted by the
        // resolver) and its failing layer word decide, and an inert redirect is a FAIL, not an honest unknown.
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeNxDomain, null));
        var frame = Frame(responder.Endpoint.Port, observation: false,
            observationReason: "the system DNS redirection is not proven: loopback redirect inert (self-test not seen) — a fresh query to 127.0.0.53:53 did not reach the session resolver");
        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, stats: Stats(frame), platform: new StubPlatform(null)),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("loopback redirect is inert", result.Detail);
        Assert.Contains("loopback redirect inert (self-test not seen)", result.Detail); // the layer, quoted verbatim
        Assert.DoesNotContain("not probeable", result.Detail);
        Assert.True(Logged("loopback redirect inert")); // machine evidence survives into the report's log tail
    }

    [Fact]
    public async Task Fail_When_The_MacOS_Redirection_Is_Not_Installed()
    {
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeNxDomain, null));
        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, stats: Stats(Frame(responder.Endpoint.Port, redirectInstalled: false)), platform: new StubPlatform(null)),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("redirection is not installed", result.Detail);
        Assert.DoesNotContain("not probeable", result.Detail);
    }

    [Fact]
    public async Task macOS_Proven_Loopback_Redirect_Passes()
    {
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeNxDomain, null));
        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, stats: Stats(Frame(responder.Endpoint.Port, observation: true)), platform: new StubPlatform(null)),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("loopback redirect proven", result.Detail);
        Assert.Contains("127.0.0.53:53", result.Detail); // the path the proof went through, not the in-process resolver
        Assert.DoesNotContain("not probeable", result.Detail);
    }

    [Fact]
    public async Task macOS_Without_A_Stats_Frame_Warns_Instead_Of_Claiming_Health()
    {
        // No frame ⇒ no record of any fresh name being received: a warn naming the unknown, never a pass.
        await using var responder = new CountingResponder(_ => (DnsWire.RcodeNxDomain, null));
        var result = await new SystemDnsPathCheck().RunAsync(
            Ctx(resolver: responder.Endpoint, platform: new StubPlatform(null)),
            CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status);
        Assert.Contains("no live stats frame proves the loopback redirect", result.Detail);
        Assert.DoesNotContain("not probeable", result.Detail);
    }

    [Fact]
    public async Task Unknown_Egress_Mode_Skips()
    {
        var result = await new SystemDnsPathCheck().RunAsync(new DiagContext { DnsEgressProvider = () => null }, CancellationToken.None);
        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    // ---- suite registration ------------------------------------------------------------------------------------------

    [Fact]
    public void Registered_As_The_Last_Dns_Check_After_Doh_Reachability()
    {
        var ids = DiagSuite.Create(DiagContext.Empty).Select(c => c.Id).ToList();
        Assert.Equal(ids.IndexOf("doh-reachability") + 1, ids.IndexOf("system-dns-path")); // display order = registration order
        var check = DiagSuite.Create(DiagContext.Empty).First(c => c.Id == "system-dns-path");
        Assert.Equal(DiagLayer.Dns, check.Layer);
        Assert.False(check.Gate); // the Dns layer's own verdict — it gates nothing above it
    }
}
