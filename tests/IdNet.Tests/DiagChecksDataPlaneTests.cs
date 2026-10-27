using System.Net;
using System.Net.Http;
using System.Text;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The DataPlane/Egress doctor checks (plan diagnostics-doctor-page task 05): peer-path across fabricated directory
/// joins (pass / offline-warn / no-path-warn / drop-growth detection with scripted two-sample counters), and gateway-egress
/// against stubbed ip-echo handlers — every network touch goes through context hooks, so nothing dials out and the sample
/// spacing is a completed task: no test sleeps.</summary>
public class DiagChecksDataPlaneTests
{
    // ---- shared fixtures -------------------------------------------------------------------------------------------

    private static readonly DateTime BaseStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A diag peer row: online by default, path knobs per test (direct endpoint / relay pin / candidate list).</summary>
    private static DiagPeerPath Peer(
        string name, bool online = true, DateTime? lastSeenUtc = null,
        string? direct = null, IReadOnlyList<string>? candidates = null, bool relay = false)
        => new($"node-{name}", name, online, lastSeenUtc, candidates ?? [], direct, relay);

    /// <summary>A live-session stats frame carrying only the drops under observation (counters otherwise flat).</summary>
    private static StatsSnapshot SnapWithDrops(StatsDrops drops)
        => new(0, 0,
            new StatsSessionLive("p", "h", "net", true, false, BaseStart, 120, 0, 0, 0, 0, 0, 0, drops),
            new StatsCumulative(0, 0, 0, 0, 0, 0, 0, 0, drops), [], []);

    /// <summary>Context serving the queued snapshots in order (last one repeats) with a zero-cost sample delay.</summary>
    private static DiagContext PeerCtx(IReadOnlyList<DiagPeerPath> peers, params StatsSnapshot[] samples)
    {
        var queue = new Queue<StatsSnapshot>(samples);
        return new DiagContext
        {
            PeerPathsProvider = () => peers,
            StatsSnapshotProvider = samples.Length == 0 ? null : () => queue.Count > 1 ? queue.Dequeue() : queue.Peek(),
            SampleDelay = (_, _) => Task.CompletedTask,
        };
    }

    // ---- peer-path -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task PeerPath_Skip_WithoutStateSource()
    {
        var result = await new PeerPathCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    [Fact]
    public async Task PeerPath_Skip_OnEmptyDirectory()
    {
        var result = await new PeerPathCheck().RunAsync(PeerCtx([]), CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status); // connected but nobody else in the mesh — nothing to trace
        Assert.Contains("empty mesh directory", result.Detail);
    }

    [Fact]
    public async Task PeerPath_Pass_AllOnlineWithPaths_CountersStable()
    {
        var drops = new StatsDrops(5, 0, 0, 0, 0, 0, 0); // nonzero but FLAT across both samples → no growth signal
        var peers = new[] { Peer("alice", direct: "1.2.3.4:7001"), Peer("bob", relay: true) };
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers, SnapWithDrops(drops)), CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("alice: online, direct 1.2.3.4:7001", result.Detail);
        Assert.Contains("bob: online, relay", result.Detail);
        Assert.Contains("stable", result.Detail);
        Assert.Null(result.Hint);
    }

    [Fact]
    public async Task PeerPath_Warn_OnOfflinePeer_HintsFm8()
    {
        var peers = new[]
        {
            Peer("alice", direct: "1.2.3.4:7001"),
            Peer("carol", online: false, lastSeenUtc: DateTime.UtcNow - TimeSpan.FromSeconds(90), candidates: ["5.6.7.8:9"]),
        };
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers), CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status); // offline members listed — degraded mesh, not proven breakage
        Assert.Contains("carol: offline", result.Detail);
        Assert.Contains("last seen", result.Detail);
        Assert.Contains("FM8", result.Hint);
    }

    [Fact]
    public async Task PeerPath_Warn_OnOnlinePeerWithoutPath_HintsFm5()
    {
        var peers = new[] { Peer("dave") }; // online but no endpoint learned and never heard from — nothing routes to it
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers), CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status);
        Assert.Contains("no-path", result.Detail);
        Assert.Contains("FM5", result.Hint); // stale-endpoint / handshake-loop signature
    }

    [Fact]
    public async Task PeerPath_Warn_OnGrowingDropCountersWithCounts()
    {
        var peers = new[] { Peer("alice", direct: "1.2.3.4:7001"), Peer("bob", relay: true) };
        var first = SnapWithDrops(new StatsDrops(NoPeer: 2, NoExit: 0, Unroutable: 0, QueueOverflow: 0, RxAuthFailed: 0, StaleSessions: 0, AccessBlocked: 0));
        var second = SnapWithDrops(new StatsDrops(NoPeer: 5, NoExit: 0, Unroutable: 0, QueueOverflow: 0, RxAuthFailed: 1, StaleSessions: 0, AccessBlocked: 0));
        var result = await new PeerPathCheck(sampleSpacing: TimeSpan.FromSeconds(2)).RunAsync(PeerCtx(peers, first, second), CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status); // paths look fine but frames are dying locally — growth is the tell
        Assert.Contains("no-peer +3", result.Detail);
        Assert.Contains("auth-failed +1", result.Detail);
        Assert.DoesNotContain("no-exit", result.Detail); // flat reasons stay out of the report
        Assert.Contains("FM5", result.Hint);
    }

    [Fact]
    public async Task PeerPath_Pass_EvaluatesPathsOnly_WithoutStatsSource()
    {
        var peers = new[] { Peer("alice", direct: "1.2.3.4:7001") };
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers), CancellationToken.None); // no stats snapshots → no StatsSnapshotProvider

        Assert.Equal(DiagStatus.Pass, result.Status); // no counters to compare is not a verdict against the paths
        Assert.Contains("not observed", result.Detail);
    }

    // ---- gateway-egress ----------------------------------------------------------------------------------------------

    /// <summary>Scripted ip-echo endpoint: answers per URL in call order (exception entries throw), recording every request.</summary>
    private sealed class EchoHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); // real handlers observe the token — so does this one (runner-cancellation test)
            lock (RequestedUrls)
            {
                RequestedUrls.Add(request.RequestUri!.ToString());
            }

            try
            {
                return Task.FromResult(respond(RequestedUrls.Count - 1));
            }
            catch (Exception e)
            {
                return Task.FromException<HttpResponseMessage>(e);
            }
        }
    }

    private static HttpResponseMessage Echo(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body + "\n", Encoding.UTF8) };

    private static DiagContext GatewayCtx(DiagGatewaySelection selection, HttpMessageHandler handler)
        => new() { GatewayProvider = () => selection, ProbeHandler = handler };

    [Fact]
    public async Task GatewayEgress_Skip_WithoutStateSource()
    {
        var result = await new GatewayEgressCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    [Fact]
    public async Task GatewayEgress_Skip_MeshOnlySession()
    {
        var result = await new GatewayEgressCheck().RunAsync(
            new DiagContext { GatewayProvider = () => new DiagGatewaySelection(null, null, MeshOnly: true) }, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
        Assert.Contains("mesh-only", result.Detail);
    }

    [Fact]
    public async Task GatewayEgress_Skip_NoGatewaySelected()
    {
        var result = await new GatewayEgressCheck().RunAsync(
            new DiagContext { GatewayProvider = () => new DiagGatewaySelection(null, null, MeshOnly: false) }, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
        Assert.Contains("no gateway selected", result.Detail);
    }

    [Fact]
    public async Task GatewayEgress_Pass_EchoIpAttributedToActiveGateway()
    {
        var handler = new EchoHandler(_ => Echo("93.184.216.34"));
        var result = await new GatewayEgressCheck().RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabbcc", "office-exit", MeshOnly: false), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("93.184.216.34", result.Detail); // the echoed egress IP …
        Assert.Contains("office-exit", result.Detail);   // … attributed to the active gateway (same source as /api/gateways)
        Assert.Null(result.Hint);
        Assert.Equal(["https://ifconfig.me/ip"], handler.RequestedUrls); // first echo answered → no second attempt
    }

    [Fact]
    public async Task GatewayEgress_Pass_FallsBackToSecondEchoUrl()
    {
        var handler = new EchoHandler(i => i == 0
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not an ip") }
            : Echo("8.8.8.8"));
        var result = await new GatewayEgressCheck().RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabb", null, MeshOnly: false), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("8.8.8.8", result.Detail);
        Assert.Equal(["https://ifconfig.me/ip", "https://api.ipify.org/"], handler.RequestedUrls); // PublicAddress-style chain (Uri normalizes the bare host with a trailing slash)
        Assert.Contains("'aabb'", result.Detail); // unknown display name falls back to the node id
    }

    [Fact]
    public async Task GatewayEgress_Fail_OnHandlerThrow_BlackholedWithGatewayHint()
    {
        var handler = new EchoHandler(_ => throw new HttpRequestException("no route to host"));
        var result = await new GatewayEgressCheck().RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabb", "office-exit", MeshOnly: false), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("blackhol", result.Detail);
        Assert.Contains("office-exit", result.Detail);
        Assert.Contains("NAT", result.Hint); // points at the gateway host's own uplink
    }

    [Fact]
    public async Task GatewayEgress_Fail_OnEchoTimeout_Blackholed()
    {
        var handler = new EchoHandler(_ => throw new TaskCanceledException("echo timeout")); // HttpClient.Timeout signature, runner token untouched
        var result = await new GatewayEgressCheck(probeBudget: TimeSpan.FromSeconds(4)).RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabb", "gw", MeshOnly: false), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("timed out", result.Detail);
        Assert.Contains("blackhol", result.Detail);
    }

    [Fact]
    public async Task GatewayEgress_RethrowsRunnerCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new EchoHandler(_ => Echo("1.2.3.4")); // would pass if it ever ran — cancellation must win instead
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GatewayEgressCheck().RunAsync(GatewayCtx(new DiagGatewaySelection("aabb", "gw", MeshOnly: false), handler), cts.Token));
    }
}
