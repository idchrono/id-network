using System.Collections.Concurrent;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Logging;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #329 item 1: the member send gate in the registration path. A registration that must QUEUE behind an
/// in-flight write (the gate a broadcast or a replaced connection's write holds) waits on <c>SendGate.WaitAsync</c>;
/// when that wait is cancelled it must surface the cancellation itself — never a <see cref="SemaphoreFullException"/>
/// from a <c>Release()</c> on a gate it never acquired — and leave the semaphore un-acquired, so a later legitimate
/// acquire still succeeds.</summary>
public class CoordinationSendGateTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cancelled_Gate_Wait_In_Register_Propagates_And_Leaves_The_Gate_Unacquired()
    {
        var lines = new ConcurrentQueue<string>(); // the server's always-on channel: its last-resort handler catch logs any fault that escapes a connection task
        await using var fx = MeshServerFixture.Create(serverLog: (_, line) => lines.Enqueue(line));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var (cfg, kp) = fx.Mint("gatehold");
        var serverPub = Convert.FromHexString(cfg.ServerPubHex);

        var first = await ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "gatehold", cts.Token);
        Assert.Null(first.Rej); // admitted: the member exists with its send gate

        var gate = fx.Server.MemberSendGate(Identity.Display(kp.Id)); // seam for the member's gate
        Assert.NotNull(gate);
        Assert.True(await gate!.WaitAsync(TimeSpan.FromSeconds(15), cts.Token),
            "the first registration's send gate was never released"); // stand in for the in-flight write to the replaced connection: the re-registration's WaitAsync must queue behind this

        var reRegister = Task.Run(() => ControlClient.RawRegisterAsync(fx.Server, kp, serverPub, cfg.Network, "gatehold", cts.Token));
        Assert.Equal(0, await ControlClient.ReadUntilClosedAsync(first.Conn.Tcp, 15_000)); // OnRegister closed the superseded connection and wrote m2's bytes nowhere yet — it is parked at the gate wait right after that

        await fx.DisposeAsync(); // server shutdown cancels the token the parked WaitAsync waits on

        try // the cancelled registration unwinds toward the handler's OCE catch; the client side just sees the socket die without an m2
        {
            var second = await reRegister;
            Assert.Null(second.Reg);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or EndOfStreamException) { /* the same unwinding, surfacing from the handshake read */ }

        // Wait for the server handler to finish unwinding (its finally has run and logged the close lines) before reading the
        // gate state — otherwise an unconditional Release in that finally can land after the assertions below.
        await ControlClient.WaitUntilAsync(
            () => lines.Any(line => line.Contains("closed (never registered)", StringComparison.Ordinal)),
            cts.Token, 15_000);

        // Only our own acquisition is outstanding — the cancelled WaitAsync neither acquired nor released. Had it
        // released a gate it never took, the count would sit at the max already and THIS release would throw SemaphoreFullException.
        Assert.Equal(0, gate.CurrentCount);
        gate.Release();
        Assert.True(gate.Wait(0)); // the gate stayed in its un-acquired state: a later legitimate acquire succeeds
        gate.Release();

        Assert.DoesNotContain(lines, line => line.Contains("SemaphoreFullException", StringComparison.Ordinal)); // a masked SemaphoreFullException reaching the handler would land in the last-resort "handler faulted" line
    }
}
