using IdNet.Core.Coordination;
using Xunit;

namespace IdNet.Tests;

/// <summary>The per-source bound on the always-on unauthenticated-connection lines (plan server-admission-hardening #213 AC 6):
/// a flood from one source emits at most one line per kind per window, and the next line after the window folds in the
/// <c>(+N suppressed)</c> count. An authenticated session's lifecycle lines are NOT throttled (the incident-2026-10-20 forensic
/// trail must survive), and a zero <c>LogThrottleWindow</c> restores fully-unthrottled logging (the gate itself has been
/// unconditional since spec #236 dropped <c>--flood-guard</c>).</summary>
public class CoordinationLogThrottleTests
{
    private static FloodGuardOptions Admit(FloodGuardOptions? settings = null)
    {
        settings ??= new FloodGuardOptions();
        return new FloodGuardOptions
        {
            LogThrottleWindow = settings.LogThrottleWindow,
            NewConnectionsPerSecondPerSource = 10000,
            NewConnectionsBurstPerSource = 10000,
            NewConnectionsPerSecondGlobal = 100000,
            NewConnectionsBurstGlobal = 100000,
        };
    }

    private static async Task OpenAndCloseAsync(CoordinationServer server, CancellationToken ct)
    {
        var conn = await ControlClient.SendRawAsync(server, Array.Empty<byte>(), ct);
        conn.Dispose(); // clean EOF: the handler logs the connect / malformed-first-frame / never-registered triple, then returns
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unauthenticated_Flood_Volume_Is_Bounded_Per_Source_Per_Window()
    {
        var lines = new List<string>();
        var gate = new object();
        // #279: was 500 ms — a full-suite-loaded ThreadPool can push one of the twelve connections across the window
        // boundary mid-flood (the (+11) fold then never appears). 5 s + the fixed wait costs seconds and cannot be crossed.
        var window = TimeSpan.FromSeconds(5);
        await using var fx = MeshServerFixture.Create(
            serverLog: (_, msg) => { lock (gate) { lines.Add(msg); } },
            floodGuard: Admit(new FloodGuardOptions { LogThrottleWindow = window }));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        int Count(string needle)
        {
            lock (gate)
            {
                return lines.Count(l => l.Contains(needle));
            }
        }

        // Twelve unauthenticated connections from one source: the flood all lands inside the 500 ms window.
        for (var i = 0; i < 12; i++)
        {
            await OpenAndCloseAsync(fx.Server, cts.Token);
        }

        // Wait for the flood to be processed (first close emitted) and for the window to expire, so the NEXT line folds it in.
        await ControlClient.WaitUntilAsync(() => Count("never registered") >= 1, cts.Token);
        await Task.Delay(window + TimeSpan.FromMilliseconds(150), cts.Token);

        // The next connection of the same source is the first of a new window → it carries the twelve suppressions.
        await OpenAndCloseAsync(fx.Server, cts.Token);
        // #279: wait for ALL THREE folded kinds — the handler emits them sequentially, and a single kind's arrival used
        // to release the volume asserts while the other two were still in flight (observed: "never registered" at 1 ≠ 2).
        await ControlClient.WaitUntilAsync(() =>
        {
            lock (gate)
            {
                return new[] { "connection from", "closed or sent a malformed first frame", "never registered" }
                    .All(kind => lines.Any(l => l.Contains(kind) && l.Contains("(+11 suppressed)")));
            }
        }, cts.Token);

        // Volume: 13 connections from one source → exactly two lines of each kind (one per window), never thirteen.
        Assert.Equal(2, Count("connection from"));
        Assert.Equal(2, Count("closed or sent a malformed first frame"));
        Assert.Equal(2, Count("never registered"));
        Assert.Contains(lines, l => l.Contains("never registered") && l.Contains("(+11 suppressed)"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Authenticated_Close_Lines_Are_Never_Throttled()
    {
        var lines = new List<string>();
        var gate = new object();
        await using var fx = MeshServerFixture.Create(
            serverLog: (_, msg) => { lock (gate) { lines.Add(msg); } },
            floodGuard: Admit(new FloodGuardOptions { LogThrottleWindow = TimeSpan.FromMinutes(10) })); // huge window: throttled kinds emit once
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // Five honest members register and leave from the same source. Their connect lines share one throttled key (→ one),
        // but each authenticated close (node id carried) must emit, unthrottled.
        for (var i = 0; i < 5; i++)
        {
            var (conn, reg, _, _) = await ControlClient.RegisterAsync(fx, $"member-{i}", cts.Token);
            Assert.NotNull(reg);
            conn.Dispose(); // the server observes EOF → the authenticated close line
        }

        await ControlClient.WaitUntilAsync(() => lines.Count(l => l.Contains(" node=") && l.Contains("closed")) >= 5, cts.Token);

        // Five authenticated closes...
        Assert.Equal(5, lines.Count(l => l.Contains(" node=") && l.Contains("closed")));
        // ...while the shared connect line for that source collapsed to a single emission inside the huge window.
        Assert.Equal(1, lines.Count(l => l.Contains("connection from")));
        Assert.DoesNotContain(lines, l => l.Contains("never registered")); // none were unauthenticated
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Zero_Log_Window_Logs_Every_Line_Verbatim()
    {
        var lines = new List<string>();
        var gate = new object();
        await using var fx = MeshServerFixture.Create(
            serverLog: (_, msg) => { lock (gate) { lines.Add(msg); } },
            floodGuard: new FloodGuardOptions { LogThrottleWindow = TimeSpan.Zero }); // a zero window emits every line (gates stay on — spec #236)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        for (var i = 0; i < 12; i++)
        {
            await OpenAndCloseAsync(fx.Server, cts.Token);
        }

        await ControlClient.WaitUntilAsync(() => lines.Count(l => l.Contains("connection from")) == 12, cts.Token);
        Assert.DoesNotContain(lines, l => l.Contains("suppressed")); // pre-#213 behaviour restored exactly
    }
}
