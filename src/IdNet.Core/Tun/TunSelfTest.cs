using System.Net;
using IdNet.Core.Protocol;

namespace IdNet.Core.Tun;

/// <summary>An ITun wrapper that proves the read loop is actually alive, not just started. The pump-death watch can only
/// see a reader task EXITING — a reader that never reads (observed on an Android 15 emulator build: fd open, no thread in
/// read(), tunnel "up" with tx=0 forever) would otherwise be invisible and unrecoverable. <see cref="ProbeAsync"/> injects
/// an ICMP echo request addressed to the node's own overlay IP; the local stack answers it and routes that reply out via
/// the tunnel route (100.64/16 dev tun), so only a live reader can see it — this wrapper recognizes such replies by their
/// magic id/seq (<see cref="IcmpProbe"/>) and swallows them before mesh routing ever does.</summary>
public sealed class TunSelfTest : ITun
{
    private readonly ITun _inner;
    private TaskCompletionSource<bool>? _probeWait; // completed by the read loop when it sees our probe's echo reply

    public string Name => _inner.Name;

    public TunSelfTest(ITun inner) { _inner = inner ?? throw new ArgumentNullException(nameof(inner)); }

    /// <summary>Injects a self-test packet and waits for its kernel-generated echo reply to come back through the read
    /// loop. False when no reply arrives within <paramref name="timeout"/> — i.e., nothing is reading this device (or the
    /// write itself failed). Cancellation propagates from <paramref name="ct"/>.</summary>
    public async ValueTask<bool> ProbeAsync(IPAddress localIp, TimeSpan timeout, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _probeWait, tcs); // a reply from an earlier probe can only make one wait return early — the caller's two-strikes policy absorbs that
        try { _inner.Write(IcmpProbe.BuildEchoRequest(localIp)); } catch (Exception) { return false; } // dead fd: nothing will ever answer
        try { await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false); return true; }
        catch (TimeoutException) { return false; }
    }

    public Task RunAsync(Func<byte[], int, CancellationToken, ValueTask> onPacket, CancellationToken ct) =>
        _inner.RunAsync(async (pkt, len, c) =>
        {
            if (IcmpProbe.IsEchoReply(pkt.AsSpan(0, len))) { Volatile.Read(ref _probeWait)?.TrySetResult(true); return; } // swallow our own probe traffic — never forward it into the mesh
            await onPacket(pkt, len, c);
        }, ct);

    public void Write(ReadOnlySpan<byte> ipPacket) => _inner.Write(ipPacket);

    public void Dispose() => _inner.Dispose();
}
