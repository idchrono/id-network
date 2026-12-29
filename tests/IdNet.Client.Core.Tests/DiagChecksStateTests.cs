using System.Net;
using System.Net.Sockets;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Storage;
using Xunit;

namespace IdNet.Tests;

/// <summary>The state-based doctor checks (plan diagnostics-doctor-page task 02): server-tcp against a real loopback listener
/// and a refused port, control-session across fabricated liveness projections (pass / fail / FM2-flavoured warn), and the FM1
/// two-sample heuristic with a queued fake stats provider plus a completed-task delay so no test ever sleeps for the sampling
/// interval.</summary>
public class DiagChecksStateTests
{
    // ---- server-tcp ----------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_Pass_AgainstLoopbackListener()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(async () =>
        {
            try { using var accepted = await listener.AcceptTcpClientAsync(); } catch { /* test over */ }
        });

        var ctx = new DiagContext { ServerEndpoint = new Uri($"http://127.0.0.1:{port}") };
        var result = await new ServerTcpCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("ms", result.Detail);
        Assert.Null(result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_Fail_OnRefusedConnection_WithActionableHint()
    {
        int refusedPort;
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            refusedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop(); // closed loopback port → immediate RST → deterministic ConnectionRefused
        }

        var ctx = new DiagContext { ServerEndpoint = new Uri($"http://127.0.0.1:{refusedPort}") };
        var result = await new ServerTcpCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("unreachable", result.Detail);
        Assert.Contains("refused", result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_Skip_WithoutProfileEndpoint()
    {
        var result = await new ServerTcpCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ServerTcp_UsesInjectedProbe_AndRethrowsRunnerCancellation()
    {
        double? probedTls = null;
        var ctx = new DiagContext
        {
            ServerEndpoint = new Uri("https://probe.invalid:7443"),
            TcpProbe = (host, port, tls, _) =>
            {
                probedTls = tls ? port : -port; // prove host/port/tls all arrive at the seam
                return Task.FromResult(3.5);
            },
        };
        var result = await new ServerTcpCheck().RunAsync(ctx, CancellationToken.None);
        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Equal(7443d, probedTls); // https endpoint → tls=true reached the probe with the right port

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        // cooperative checks must let the runner's cancellation escape so it can attribute "timed out" itself
        var cancellingCtx = new DiagContext
        {
            ServerEndpoint = new Uri("https://example.invalid:7443"),
            TcpProbe = (_, _, _, ct) => Task.FromCanceled<double>(ct),
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new ServerTcpCheck().RunAsync(cancellingCtx, cts.Token));
    }

    // ---- control-session -----------------------------------------------------------------------------------------

    private static DiagControlStatus Status(
        bool connected = true, bool linkUp = true, DateTime? lastRx = null,
        bool acked = true, bool fullTunnel = false)
        => new(connected, connected ? "connected" : "idle", linkUp, lastRx ?? DateTime.UtcNow.AddSeconds(-3), acked, fullTunnel, 42);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ControlSession_Skip_WithoutLiveState()
    {
        var result = await new ControlSessionCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ControlSession_Pass_OnFreshAcknowledgedLink()
    {
        var ctx = new DiagContext { ControlStatusProvider = () => Status() };
        var result = await new ControlSessionCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("RTT", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ControlSession_Fail_WhenNotConnected()
    {
        var ctx = new DiagContext { ControlStatusProvider = () => Status(connected: false) };
        var result = await new ControlSessionCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("idle", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ControlSession_Fail_LinkDown_CallsOutFm2UnderFullTunnel()
    {
        var plain = await new ControlSessionCheck().RunAsync(
            new DiagContext { ControlStatusProvider = () => Status(linkUp: false) }, CancellationToken.None);
        Assert.Equal(DiagStatus.Fail, plain.Status);
        Assert.DoesNotContain("FM2", plain.Hint);

        var selfDoS = await new ControlSessionCheck().RunAsync(
            new DiagContext { ControlStatusProvider = () => Status(linkUp: false, fullTunnel: true) }, CancellationToken.None);
        Assert.Equal(DiagStatus.Fail, selfDoS.Status);
        Assert.Contains("FM2", selfDoS.Hint); // the escape-route/fwmark check is the one worth running first
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ControlSession_Fail_OnUnacknowledgedRegistration()
    {
        var ctx = new DiagContext { ControlStatusProvider = () => Status(acked: false) };
        var result = await new ControlSessionCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("registration", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ControlSession_Warn_OnQuietLink()
    {
        var quiet = DateTime.UtcNow - TimeSpan.FromSeconds(60); // past the 45 s default threshold
        var ctx = new DiagContext { ControlStatusProvider = () => Status(lastRx: quiet, fullTunnel: true) };
        var result = await new ControlSessionCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status); // fading but not provably dead — never blocks higher layers
        Assert.Contains("FM2", result.Hint);
    }

    // ---- data-plane-health ---------------------------------------------------------------------------------------

    private static readonly DateTime BaseStart = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly StatsDrops NoDrops = new(0, 0, 0, 0, 0, 0, 0);
    private static readonly StatsCumulative ZeroCum = new(0, 0, 0, 0, 0, 0, 0, 0, NoDrops);

    /// <summary>A live-session stats frame with fixed start time (so two samples compare as one session) and scripted counters.</summary>
    private static StatsSnapshot Snap(double uptimeSec, long txBytes, long rxBytes, DateTime? startedUtc = null)
        => new(0, 0,
            new StatsSessionLive("p", "h", "net", true, startedUtc ?? BaseStart, uptimeSec, txBytes, rxBytes, 0, 0, 0, 0, NoDrops),
            ZeroCum, [], []);

    /// <summary>Context serving the queued snapshots in order (last one repeats) with a zero-cost sample delay — no test sleeps.</summary>
    private static DiagContext StatsCtx(params StatsSnapshot[] samples)
    {
        var queue = new Queue<StatsSnapshot>(samples);
        return new DiagContext
        {
            StatsSnapshotProvider = () => queue.Count > 1 ? queue.Dequeue() : queue.Peek(),
            SampleDelay = (_, _) => Task.CompletedTask,
        };
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataPlaneHealth_Skip_WithoutStatsOrSession()
    {
        Assert.Equal(DiagStatus.Skip, (await new DataPlaneHealthCheck().RunAsync(DiagContext.Empty, CancellationToken.None)).Status);

        var idleFrame = new StatsSnapshot(0, 0, null, ZeroCum, [], []);
        var ctx = new DiagContext { StatsSnapshotProvider = () => idleFrame };
        Assert.Equal(DiagStatus.Skip, (await new DataPlaneHealthCheck().RunAsync(ctx, CancellationToken.None)).Status);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataPlaneHealth_Pass_YoungSession_WithoutSampling()
    {
        var ctx = StatsCtx(Snap(uptimeSec: 10, txBytes: 500, rxBytes: 0)); // frozen rx — but the session is too young to judge
        var result = await new DataPlaneHealthCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("window", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataPlaneHealth_Pass_OnGrowingRx()
    {
        var ctx = StatsCtx(Snap(120, txBytes: 1000, rxBytes: 800), Snap(122, txBytes: 4000, rxBytes: 3200));
        var result = await new DataPlaneHealthCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Null(result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataPlaneHealth_Warn_OnFrozenRxWhileTxGrows()
    {
        var ctx = StatsCtx(Snap(120, txBytes: 1000, rxBytes: 800), Snap(122, txBytes: 9000, rxBytes: 800));
        var result = await new DataPlaneHealthCheck(sampleSpacing: TimeSpan.FromSeconds(2)).RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status); // FM1 signature — warn, never fail (the plan's false-positive guard)
        Assert.Contains("FM1", result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataPlaneHealth_Pass_Idle_WhenBothCountersFlat()
    {
        var ctx = StatsCtx(Snap(120, txBytes: 5000, rxBytes: 4000), Snap(122, txBytes: 5000, rxBytes: 4000));
        var result = await new DataPlaneHealthCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status); // idle-but-healthy: flat rx with no tx growth is NOT the FM1 pattern
        Assert.Contains("idle", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task DataPlaneHealth_Skip_WhenSessionRestartsWhileSampling()
    {
        var restarted = Snap(5, txBytes: 9000, rxBytes: 800, startedUtc: BaseStart.AddSeconds(60));
        var ctx = StatsCtx(Snap(120, txBytes: 1000, rxBytes: 800), restarted);
        var result = await new DataPlaneHealthCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status); // counters from two different sessions are not comparable
    }

    // ---- suite assembly --------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void DiagSuite_AssemblesRegisteredChecksInLayerOrder()
    {
        var checks = DiagSuite.Create(DiagContext.Empty);

        Assert.Equal(["leak-guard", "internet-filter", "server-tcp", "control-session", "mesh-dns", "doh-reachability", "system-dns-path", "tun-routing", "exit-nat", "peer-path", "gateway-egress", "data-plane-health", "gateway-approval"], checks.Select(c => c.Id)); // plan leak-guard-desktop: the guard leads the walk — it must never hide behind a lower gate; plan internet-filter #161: the session filter reports right beside it; plan #171: system-dns-path closes the Dns layer; plan #181: exit-nat closes the TunRouting layer beside the host-routing facts; plan #213: gateway-approval appends after the twelve existing checks, whose positions stay byte-identical
        Assert.Equal([DiagLayer.LeakGuard, DiagLayer.LeakGuard, DiagLayer.Server, DiagLayer.ControlPlane, DiagLayer.Dns, DiagLayer.Dns, DiagLayer.Dns, DiagLayer.TunRouting, DiagLayer.TunRouting, DiagLayer.DataPlane, DiagLayer.GatewayEgress, DiagLayer.Health, DiagLayer.ControlPlane], checks.Select(c => c.Layer));
        Assert.Equal([false, false, true, true, true, false, false, true, false, false, false, false, false], checks.Select(c => c.Gate)); // the leak guard and the internet filter report without gating; mesh DNS gates everything above it; DoH egress does not; system-dns-path is the Dns layer's own verdict, not a gate; tun-routing gates what rides the iface; exit-nat (#181) names NAT drift without gating; peer-path/gateway-egress report without gating; gateway-approval (#213) is visibility, never a gate
    }
}
