using System.Net;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #379 defect 1: a dead control endpoint that black-holes SYNs (a firewall DROP, a VM gone with a stale
/// IP) used to hang every redial on kernel retries — ~2 min per attempt (tcp_syn_retries=6) — and log the failure at
/// debug only, so the client looked frozen while recovery crawled. The control TCP connect is now bounded
/// (<see cref="MeshNode.Options.ControlDialTimeout"/>, 10 s in production): the attempt fails fast with a
/// TimeoutException naming the endpoint and the timeout, and the redial loop keeps climbing its ladder.
///
/// The hang itself rides the <c>ControlDialOverride</c> test hook: an unprivileged sandbox cannot black-hole SYNs on
/// loopback — a listener whose accept queue is full still completes the CLIENT-side handshake (verified on Linux:
/// connect() returns success), which is the connected-but-silent class, not a dial hang — and no fixture here may
/// firewalls or need root. Everything after the connect call is the real production path: the linked deadline CTS,
/// the OCE→TimeoutException conversion, the plane undo, the per-attempt catch and the loop itself. The
/// connected-but-silent server class (accepts, never answers m1) is a different path — the handshake's own response
/// timeout — pinned by EngineConnectFailureTests.Silent_Server_Register_Timeout_Fires_Transient_With_MeshNodes_Message.</summary>
public sealed class ControlDialTimeoutTests
{
    /// <summary>AC1: knob shrunk to 1 s, every redial's connect never completes. The black-holed attempt fails within
    /// timeout + margin naming the endpoint and the timeout — and the loop proceeds to the next attempt instead of
    /// parking on the failed one. The first dial is the real connect, so the node registers and the redial loop arms;
    /// after that the fixture server dies inside the live session, exactly the #379 incident shape.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Never_Completing_Dial_Fails_Within_The_Deadline_Naming_Endpoint_And_Timeout_And_The_Loop_Keeps_Redialling()
    {
        var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        var diags = new List<(DateTime AtUtc, string Line)>();
        int dials = 0;
        await using var node = fx.Node(tun, with: o => o with
        {
            ControlDialTimeout = TimeSpan.FromSeconds(1), // the test knob — production keeps 10 s
            Diag = d => { lock (diags) { diags.Add((DateTime.UtcNow, d)); } },
        });
        node.ControlDialOverride = (client, ep, ct) =>
            Interlocked.Increment(ref dials) == 1
                ? client.ConnectAsync(ep, ct).AsTask() // the first dial: the real thing — registers against the fixture server
                : Task.Delay(Timeout.InfiniteTimeSpan, ct); // every redial: the black hole the sandbox cannot produce
        int attempts = 0;
        node.ControlLinkReconnectAttempt += _ => Interlocked.Increment(ref attempts);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await node.StartAsync(cts.Token); // registered — the redial loop is armed, every later dial hangs
            int port = fx.Server.TcpPort;
            await fx.DisposeAsync(); // the server dies inside the live session: the client sees EOF, the loop's first redial lands ~1 s later

            // AC1a: the black-holed attempt fails within timeout + margin, naming the endpoint and the timeout.
            await ControlClient.WaitUntilAsync(() =>
            {
                lock (diags) { return diags.Any(d => DialTimeoutLine(d.Line, port)); }
            }, cts.Token, 30_000);

            (DateTime AtUtc, string Line) failed = default;
            int n = 0;
            lock (diags)
            {
                failed = diags.First(d => DialTimeoutLine(d.Line, port));
                n = AttemptNumber(failed.Line);
            }

            Assert.Contains("timed out after 1 s", failed.Line); // the timeout itself is named…
            Assert.Contains($"127.0.0.1:{port}", failed.Line);   // …together with the endpoint it belongs to

            // "Within timeout + margin": the attempt's own start line (raised right before the dial) to its failure
            // line brackets the hang — ~1 s of deadline plus scheduling slop; the unbounded dial hung ~2 min.
            bool startFound = false;
            TimeSpan took = default;
            lock (diags)
            {
                foreach (var d in diags)
                {
                    if (d.AtUtc <= failed.AtUtc && d.Line.Contains($"reconnect attempt #{n} to "))
                    {
                        took = failed.AtUtc - d.AtUtc;
                        startFound = true;
                        break;
                    }
                }
            }

            Assert.True(startFound, $"no \"reconnect attempt #{n} to\" line precedes the failure");
            Assert.True(took < TimeSpan.FromSeconds(8),
                $"the never-completing dial took {took} — the 1 s deadline plus margin must bound it");

            // AC1b: the loop proceeds — attempt N+1 starts (the ladder keeps climbing; it never parks on the failed one).
            await ControlClient.WaitUntilAsync(() =>
            {
                lock (diags) { return diags.Any(d => d.Line.Contains($"reconnect attempt #{n + 1} to ")); }
            }, cts.Token, 30_000);
            Assert.True(Volatile.Read(ref attempts) >= n + 1); // the host-visible announcement counts it too
        }
        finally
        {
            await fx.DisposeAsync(); // idempotent — CoordinationServer.DisposeAsync tolerates the second call
        }
    }

    /// <summary>The deadline's filter: a SHUTDOWN cancel during the dial must stay a cancel (the per-attempt catch
    /// narrates it and the loop returns) — never the descriptive timeout. Pins the
    /// <c>when (!ct.IsCancellationRequested)</c> filter against a regression that would turn every shutdown mid-dial
    /// into a "the endpoint never accepted the connection" failure.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Shutdown_Cancel_During_The_Dial_Stays_A_Cancel_Not_A_Timeout()
    {
        var fx = MeshServerFixture.Create();
        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun, with: o => o with { ControlDialTimeout = TimeSpan.FromSeconds(30) }); // the deadline is far away; only the shutdown can end this dial
        node.ControlDialOverride = (_, _, ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct); // the dial never completes on its own

        using var cts = new CancellationTokenSource();
        try
        {
            var start = node.StartAsync(cts.Token);
            await Task.Delay(100); // let the dial park on the deadline
            cts.Cancel();          // shutdown mid-dial
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        }
        finally
        {
            await fx.DisposeAsync();
        }
    }

    /// <summary>Is this the redial loop's failure line for a dial that timed out on <paramref name="port"/> — the
    /// line that names BOTH the endpoint and the timeout (AC1's "fails … naming the endpoint and the timeout").</summary>
    private static bool DialTimeoutLine(string line, int port) =>
        line.Contains("reconnect attempt #") && line.Contains("failed —")
        && line.Contains("timed out") && line.Contains($"127.0.0.1:{port}");

    /// <summary>The attempt number of a <c>tcp: reconnect attempt #N …</c> line.</summary>
    private static int AttemptNumber(string line)
    {
        const string marker = "reconnect attempt #";
        int at = line.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
        return int.Parse(line[at..line.IndexOf(' ', at)]);
    }
}
