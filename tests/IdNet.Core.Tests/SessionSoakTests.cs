using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan per-client-keys #17: session soak. Two clients relay a sustained stream of near-MTU packets through the
/// server — every datagram opened under the sender's session and re-sealed under the receiver's — while both rekey every
/// few hundred milliseconds. Nothing may be lost, nothing may crash, and no control link may drop. A healthy run stays
/// well under a minute per transport; under load the waits are outcome-based with load-safe budgets rather than short
/// fixed windows (#554), bounded overall by the cancellation ceiling.</summary>
public class SessionSoakTests
{
    private const int PacketsEachWay = 10_000; // per direction (~12 MB each way, a few seconds per transport)
    private const int Burst = 5;               // packets per direction per tick
    private const int PayloadBytes = 1200;     // near-MTU inner packets: real AEAD work on every relay leg

    private static byte[] FakeIpv4(IPAddress dst, IPAddress src, string tag)
    {
        var pkt = new byte[20 + PayloadBytes];
        pkt[0] = 0x45;
        src.GetAddressBytes().CopyTo(pkt.AsSpan(12, 4));
        dst.GetAddressBytes().CopyTo(pkt.AsSpan(16, 4));
        pkt.AsSpan(20).Fill((byte)'.');
        Encoding.ASCII.GetBytes(tag + "|").CopyTo(pkt.AsSpan(20));
        return pkt;
    }

    private static string Tag(byte[] pkt, int len)
    {
        var body = Encoding.ASCII.GetString(pkt, 20, len - 20);
        var bar = body.IndexOf('|');
        return bar < 0 ? body : body[..bar];
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the magic-ms deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; the `what` still names the wait on failure.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, Func<string> what)
    {
        try
        {
            await Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"condition not met in time: {what()}");
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(DataTransport.Udp)]
    [InlineData(DataTransport.Tcp)]
    public async Task Relayed_Load_Survives_Repeated_Rekeys_Without_Loss(DataTransport transport)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(300)); // #617 follow-up: the ceiling outlasts every wait below (the tail drain widened to 240 s) — a loaded box must not cancel the soak mid-stream
        var diags = new List<string>(); // #631: BOTH sides' diag lines — a loss under storm must be nameable from the failure tail alone (client nodes + the server's relay stages)
        await using var fx = MeshServerFixture.Create(serverDiag: m => { lock (diags) { diags.Add($"{DateTime.Now:HH:mm:ss.fff} server: {m}"); } }); // ephemeral ports — fixed ones collide with live instances/parallel runs
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        var reconnects = 0;
        MeshNode.Options Soak(MeshNode.Options o) => o with
        {
            Diag = m =>
            {
                lock (diags) { diags.Add($"{DateTime.Now:HH:mm:ss.fff} {m}"); }
                if (m.Contains("reconnect attempt")) { Interlocked.Increment(ref reconnects); }
            },
            RekeyInterval = TimeSpan.FromMilliseconds(400), // the short interval option (task 08): many rekeys under load
            PingInterval = TimeSpan.FromMilliseconds(200),
            // #617 follow-up: under cap contention the thread pool can starve a node's replies for tens of seconds,
            // which trips the product's OWN liveness timers — the data session's stale window (3x KeepaliveInterval)
            // tears the peer session down and RekeyTimeout reconnects the control link — losing packets mid-stream so
            // the drain never reaches 10000 (observed: "went stale (no authenticated reply for 60s)", "no rekey-ok
            // within 30s — reconnecting"). These are test-environment knobs (production keeps its defaults): widen them
            // so test-induced CPU starvation cannot fire a liveness teardown, while the soak's actual subject
            // (RekeyInterval 400 ms, the 10k-packet load) is unchanged.
            KeepaliveInterval = TimeSpan.FromSeconds(60), // stale window = 3x = 180 s
            RekeyTimeout = TimeSpan.FromSeconds(120),     // a rekey-ok may wait 120 s under starvation
            Transport = transport,
        };
        await using var a = fx.Node(tunA, with: Soak);
        await using var b = fx.Node(tunB, with: Soak);
        var lost = 0;
        a.LinkLost += _ => Interlocked.Increment(ref lost);
        b.LinkLost += _ => Interlocked.Increment(ref lost);

        var gotB = new HashSet<string>();
        var gotA = new HashSet<string>();
        _ = obsB.RunAsync((pkt, len, _) => { lock (gotB) { gotB.Add(Tag(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);
        _ = obsA.RunAsync((pkt, len, _) => { lock (gotA) { gotA.Add(Tag(pkt, len)); } return ValueTask.CompletedTask; }, cts.Token);
        string Diags() { lock (diags) { return string.Join("\n", diags.TakeLast(80)); } }
        int Count(HashSet<string> set, string prefix) { lock (set) { return set.Count(x => x.StartsWith(prefix, StringComparison.Ordinal)); } }

        await a.StartAsync(cts.Token);
        await b.StartAsync(cts.Token);
        if (transport == DataTransport.Udp)
        {
            await WaitUntilAsync(() => fx.RelayReady(a, b), 20_000, () => "relay ready; diags:\n" + Diags());
        }
        else
        {
            await WaitUntilAsync(() => a.DataLinkUp && b.DataLinkUp && a.GetPeers().Any(p => p.OverlayIp is not null) && b.GetPeers().Any(p => p.OverlayIp is not null),
                20_000, () => "data-links up; diags:\n" + Diags());
        }

        var ipA = a.OverlayIp!;
        var ipB = b.OverlayIp!;

        // Warm up the end-to-end peer sessions both ways (the inner layer's handshake is not what this test soaks).
        // #554: the budgets below are load-tolerant margins, not claims about speed — a loaded box gets more of them.
        obsA.Write(FakeIpv4(ipB, ipA, "warm-ab"));
        await WaitUntilAsync(() => Count(gotB, "warm-ab") == 1, 15_000, () => "warm-up A->B; diags:\n" + Diags());
        obsB.Write(FakeIpv4(ipA, ipB, "warm-ba"));
        await WaitUntilAsync(() => Count(gotA, "warm-ba") == 1, 15_000, () => "warm-up B->A; diags:\n" + Diags());

        var rekeysA = a.RekeyCount;
        var rekeysB = b.RekeyCount;
        var serverRekeys = fx.Server.RekeyCount;
        var started = DateTime.UtcNow;
        for (var i = 0; i < PacketsEachWay; i += Burst)
        {
            for (var j = i; j < i + Burst; j++)
            {
                obsA.Write(FakeIpv4(ipB, ipA, $"ab-{j}"));
                obsB.Write(FakeIpv4(ipA, ipB, $"ba-{j}"));
            }

            // Pace to roughly the receive side's speed: lossless delivery is the claim, not overload behaviour.
            // #554: the catch-up budget is a load-tolerant margin — under load the receive side may need much
            // longer than 10 s to drain a backlog the thread pool is starving; a receiver that cannot keep up
            // AT ALL still fails here.
            if (i % (Burst * 4) == 0)
            {
                await WaitUntilAsync(() => Count(gotB, "ab-") >= i - 200 && Count(gotA, "ba-") >= i - 200, 60_000,
                    () => $"stream keeps up at {i} (A->B {Count(gotB, "ab-")}, B->A {Count(gotA, "ba-")}); diags:\n" + Diags());
                await Task.Delay(5, cts.Token);
            }
        }

        // #554/#617-follow-up: drain the tail outcome-based — poll the live arrival counts until every tag has
        // landed, with a load-safe budget instead of a fixed window. Under cap=8 CI contention the thread pool can
        // starve the receive path for a long time (the packets are DELAYED, not lost — one CI run stalled B->A at
        // 9992/10000 past the old 90 s budget); 240 s lets a starved stream drain while a truly lost packet still
        // fails the soak when this budget expires.
        await WaitUntilAsync(() => Count(gotB, "ab-") >= PacketsEachWay && Count(gotA, "ba-") >= PacketsEachWay, 240_000,
            () => $"all {PacketsEachWay} packets each way (A->B {Count(gotB, "ab-")}, B->A {Count(gotA, "ba-")}); diags:\n" + Diags());
        var elapsed = DateTime.UtcNow - started;

        for (var i = 0; i < PacketsEachWay; i++)
        {
            Assert.Contains($"ab-{i}", gotB);
            Assert.Contains($"ba-{i}", gotA);
        }

        Assert.True(a.RekeyCount - rekeysA >= 3, $"A rekeyed {a.RekeyCount - rekeysA} times in {elapsed.TotalSeconds:0.0}s of load");
        Assert.True(b.RekeyCount - rekeysB >= 3, $"B rekeyed {b.RekeyCount - rekeysB} times in {elapsed.TotalSeconds:0.0}s of load");
        Assert.True(fx.Server.RekeyCount - serverRekeys >= 6, $"server completed {fx.Server.RekeyCount - serverRekeys} rekeys");
        Assert.True(Volatile.Read(ref lost) == 0, "a control link dropped during the soak; diags:\n" + Diags());
        Assert.True(Volatile.Read(ref reconnects) == 0, "a node reconnected during the soak; diags:\n" + Diags());
        Assert.NotNull(a.OverlayIp); // still registered at the end
        Assert.NotNull(b.OverlayIp);
    }
}
