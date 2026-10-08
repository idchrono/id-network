using System.Net;
using Xunit;
using IdNet.Core.Tun;

namespace IdNet.Tests;

public class StealthSoakTests
{
    private static readonly byte[] Psk = Convert.FromHexString("18c490e6087ef7288a44d672fbfe46574fadd86fd35ebaed6cbd6335bd768863");

    [Fact]
    public async Task Stealth_Node_Stays_Registered_For_30s()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var fx = MeshServerFixture.Create(Psk); // ephemeral — fixed ports collide with live instances/parallel runs
        var (tunA, _) = LoopbackTun.CreatePair();
        var diags = new List<string>(); int reconnects = 0; bool failedAuthSeen = false;
        await using var node = fx.Node(tunA, with: o => o with
        {
            Stealth = true,
            Diag = m => { lock (diags) { diags.Add(DateTime.Now.ToString("HH:mm:ss.fff ") + m); } if (m.Contains("FAILED")) { failedAuthSeen = true; } if (m.Contains("reconnect attempt")) { Interlocked.Increment(ref reconnects); } }
        });
        await node.StartAsync(cts.Token);
        var t0 = DateTime.UtcNow;
        while ((DateTime.UtcNow - t0).TotalSeconds < 32 && !cts.IsCancellationRequested)
        {
            try { await Task.Delay(500, cts.Token); } catch (OperationCanceledException) { break; }
        }

        Assert.True(!failedAuthSeen, $"soak diags:\n{string.Join("\n", diags)}");
        Assert.Equal(0, reconnects);
    }
}
