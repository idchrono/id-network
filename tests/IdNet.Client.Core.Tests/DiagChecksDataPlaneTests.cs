using System.Net;
using System.Net.Http;
using System.Text;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The DataPlane/Egress doctor checks (plan diagnostics-doctor-page task 05): peer-path across fabricated directory
/// joins (pass / offline-warn / drop-growth detection with scripted two-sample counters), and gateway-egress
/// against stubbed ip-echo handlers — every network touch goes through context hooks, so nothing dials out and the sample
/// spacing is a completed task: no test sleeps.</summary>
public class DiagChecksDataPlaneTests
{
    // ---- shared fixtures -------------------------------------------------------------------------------------------

    private static readonly DateTime BaseStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>A diag peer row: online by default, liveness knobs per test (online flag / last-seen stamp).</summary>
    private static DiagPeerPath Peer(string name, bool online = true, DateTime? lastSeenUtc = null, bool sameSubnet = false, bool directActive = false)
        => new($"node-{name}", name, online, lastSeenUtc, sameSubnet, directActive); // lan-direct fields optional — the pre-#178 rows are plain relay peers

    /// <summary>A live-session stats frame carrying only the drops under observation (counters otherwise flat).</summary>
    private static StatsSnapshot SnapWithDrops(StatsDrops drops)
        => new(0, 0,
            new StatsSessionLive("p", "h", "net", true, BaseStart, 120, 0, 0, 0, 0, 0, 0, drops),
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerPath_Skip_WithoutStateSource()
    {
        var result = await new PeerPathCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerPath_Skip_OnEmptyDirectory()
    {
        var result = await new PeerPathCheck().RunAsync(PeerCtx([]), CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status); // connected but nobody else in the mesh — nothing to trace
        Assert.Contains("empty mesh peer list", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerPath_Pass_AllOnline_CountersStable()
    {
        var drops = new StatsDrops(5, 0, 0, 0, 0, 0, 0); // nonzero but FLAT across both samples → no growth signal
        var peers = new[] { Peer("alice"), Peer("bob") };
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers, SnapWithDrops(drops)), CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("alice: online — relay", result.Detail); // plan lan-direct #178: every peer names its path now; no lan relation → relay
        Assert.Contains("bob: online — relay", result.Detail);
        Assert.Contains("stable", result.Detail);
        Assert.DoesNotContain("lan", result.Detail); // no same-subnet peers in this fixture
        Assert.DoesNotContain("candidate", result.Detail);
        Assert.Null(result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerPath_Reports_Lan_And_Direct_Per_Peer()
    {
        // plan lan-direct #178: a same-subnet peer says lan; once an authenticated frame pinned the direct line, it says so.
        var peers = new[] { Peer("alice"), Peer("nas", sameSubnet: true), Peer("laptop", sameSubnet: true, directActive: true) };
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers), CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status); // the lan path is information, never a warning
        Assert.Contains("alice: online — relay", result.Detail);
        Assert.Contains("nas: online — lan", result.Detail);
        Assert.Contains("laptop: online — lan, direct", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerPath_Warn_OnOfflinePeer_HintsFm8()
    {
        var peers = new[]
        {
            Peer("alice"),
            Peer("carol", online: false, lastSeenUtc: DateTime.UtcNow - TimeSpan.FromSeconds(90)),
        };
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers), CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status); // offline members listed — degraded mesh, not proven breakage
        Assert.Contains("carol: offline", result.Detail);
        Assert.Contains("last seen", result.Detail);
        Assert.Contains("FM8", result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerPath_Warn_OnGrowingDropCountersWithCounts()
    {
        var peers = new[] { Peer("alice"), Peer("bob") };
        var first = SnapWithDrops(new StatsDrops(NoPeer: 2, NoExit: 0, Unroutable: 0, QueueOverflow: 0, RxAuthFailed: 0, StaleSessions: 0));
        var second = SnapWithDrops(new StatsDrops(NoPeer: 5, NoExit: 0, Unroutable: 0, QueueOverflow: 0, RxAuthFailed: 1, StaleSessions: 0));
        var result = await new PeerPathCheck(sampleSpacing: TimeSpan.FromSeconds(2)).RunAsync(PeerCtx(peers, first, second), CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status); // peers look online but frames are dying locally — growth is the tell
        Assert.Contains("no-peer +3", result.Detail);
        Assert.Contains("auth-failed +1", result.Detail);
        Assert.DoesNotContain("no-exit", result.Detail); // flat reasons stay out of the report
        Assert.DoesNotContain("access-blocked", result.Detail); // #361: the per-peer access rules left — the doctor's drop line left with them (and the counter is not a member to grow)
        Assert.Contains("handshake", result.Hint); // stale-session / handshake-loop signature
        Assert.DoesNotContain("direct", result.Hint); // relay-only data plane: the hint names no per-peer path
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task PeerPath_Pass_EvaluatesOnlineStateOnly_WithoutStatsSource()
    {
        var peers = new[] { Peer("alice") };
        var result = await new PeerPathCheck().RunAsync(PeerCtx(peers), CancellationToken.None); // no stats snapshots → no StatsSnapshotProvider

        Assert.Equal(DiagStatus.Pass, result.Status); // no counters to compare is not a verdict against the peers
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task GatewayEgress_Skip_WithoutStateSource()
    {
        var result = await new GatewayEgressCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task GatewayEgress_Skip_NoGatewaySelected()
    {
        var result = await new GatewayEgressCheck().RunAsync(
            new DiagContext { GatewayProvider = () => new DiagGatewaySelection(null, null) }, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
        Assert.Contains("no gateway selected", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task GatewayEgress_Pass_EchoIpAttributedToActiveGateway()
    {
        var handler = new EchoHandler(_ => Echo("93.184.216.34"));
        var result = await new GatewayEgressCheck().RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabbcc", "office-exit"), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("93.184.216.34", result.Detail); // the echoed egress IP …
        Assert.Contains("office-exit", result.Detail);   // … attributed to the active gateway (same source as /api/gateways)
        Assert.Null(result.Hint);
        Assert.Equal(["https://ifconfig.me/ip"], handler.RequestedUrls); // first echo answered → no second attempt
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task GatewayEgress_Pass_FallsBackToSecondEchoUrl()
    {
        var handler = new EchoHandler(i => i == 0
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("not an ip") }
            : Echo("8.8.8.8"));
        var result = await new GatewayEgressCheck().RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabb", null), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("8.8.8.8", result.Detail);
        Assert.Equal(["https://ifconfig.me/ip", "https://api.ipify.org/"], handler.RequestedUrls); // PublicAddress-style chain (Uri normalizes the bare host with a trailing slash)
        Assert.Contains("'aabb'", result.Detail); // unknown display name falls back to the node id
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task GatewayEgress_Fail_OnHandlerThrow_BlackholedWithGatewayHint()
    {
        var handler = new EchoHandler(_ => throw new HttpRequestException("no route to host"));
        var result = await new GatewayEgressCheck().RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabb", "office-exit"), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("blackhol", result.Detail);
        Assert.Contains("office-exit", result.Detail);
        Assert.Contains("NAT", result.Hint); // points at the gateway host's own uplink
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task GatewayEgress_Fail_OnEchoTimeout_Blackholed()
    {
        var handler = new EchoHandler(_ => throw new TaskCanceledException("echo timeout")); // HttpClient.Timeout signature, runner token untouched
        var result = await new GatewayEgressCheck(probeBudget: TimeSpan.FromSeconds(4)).RunAsync(
            GatewayCtx(new DiagGatewaySelection("aabb", "gw"), handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("timed out", result.Detail);
        Assert.Contains("blackhol", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task GatewayEgress_RethrowsRunnerCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new EchoHandler(_ => Echo("1.2.3.4")); // would pass if it ever ran — cancellation must win instead
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GatewayEgressCheck().RunAsync(GatewayCtx(new DiagGatewaySelection("aabb", "gw"), handler), cts.Token));
    }
}
