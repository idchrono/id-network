using System.Net;
using System.Text;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan per-client-keys #17: session soak. Two clients relay a sustained stream of near-MTU packets through the
/// server — every datagram opened under the sender's session and re-sealed under the receiver's — while both rekey every
/// few hundred milliseconds. Nothing may be lost, nothing may crash, and no control link may drop. Bounded well under a
/// minute per transport.</summary>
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

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs, Func<string> what)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"condition not met in time: {what()}");
            }

            await Task.Delay(20);
        }
    }

    [Theory]
    [InlineData(DataTransport.Udp)]
    [InlineData(DataTransport.Tcp)]
    public async Task Relayed_Load_Survives_Repeated_Rekeys_Without_Loss(DataTransport transport)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        await using var fx = MeshServerFixture.Create(); // ephemeral ports — fixed ones collide with live instances/parallel runs
        var (tunA, obsA) = LoopbackTun.CreatePair();
        var (tunB, obsB) = LoopbackTun.CreatePair();
        var diags = new List<string>();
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
            await WaitUntilAsync(() => fx.RelayReady(a, b), 8_000, () => "relay ready; diags:\n" + Diags());
        }
        else
        {
            await WaitUntilAsync(() => a.DataLinkUp && b.DataLinkUp && a.GetPeers().Any(p => p.OverlayIp is not null) && b.GetPeers().Any(p => p.OverlayIp is not null),
                8_000, () => "data-links up; diags:\n" + Diags());
        }

        var ipA = a.OverlayIp!;
        var ipB = b.OverlayIp!;

        // Warm up the end-to-end peer sessions both ways (the inner layer's handshake is not what this test soaks).
        obsA.Write(FakeIpv4(ipB, ipA, "warm-ab"));
        await WaitUntilAsync(() => Count(gotB, "warm-ab") == 1, 8_000, () => "warm-up A->B; diags:\n" + Diags());
        obsB.Write(FakeIpv4(ipA, ipB, "warm-ba"));
        await WaitUntilAsync(() => Count(gotA, "warm-ba") == 1, 8_000, () => "warm-up B->A; diags:\n" + Diags());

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
            if (i % (Burst * 4) == 0)
            {
                await WaitUntilAsync(() => Count(gotB, "ab-") >= i - 200 && Count(gotA, "ba-") >= i - 200, 10_000,
                    () => $"stream keeps up at {i} (A->B {Count(gotB, "ab-")}, B->A {Count(gotA, "ba-")}); diags:\n" + Diags());
                await Task.Delay(5, cts.Token);
            }
        }

        await WaitUntilAsync(() => Count(gotB, "ab-") >= PacketsEachWay && Count(gotA, "ba-") >= PacketsEachWay, 15_000,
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
