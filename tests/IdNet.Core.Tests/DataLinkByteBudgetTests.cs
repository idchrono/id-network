using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>The data-link send-queue BYTE budget (plan server-admission-hardening #213 AC 5): a link member whose reader
/// stalls may pin at most <see cref="CoordinationServer.LinkQueueByteBudget"/> bytes plus one frame of slack — the drop-oldest
/// policy now bites on BYTES long before the 1024-frame cap (8 MiB / 60 KiB ≈ 140 frames), every loss is counted, and the
/// NEWEST frames are the ones that survive.</summary>
public class DataLinkByteBudgetTests
{
    // Flood sizing follows the HOST's loopback ceiling: Linux's lo carries 65536 B, so max-size-ish 60 KB frames
    // (well under DataLinkFraming.MaxDatagram) ride there — and in the Linux CI. macOS reports lo0 MTU 16384 but
    // caps loopback UDP sends lower (observed on macOS 27.3: 9216 B rides, 9217 B fails the send with EMSGSIZE),
    // so elsewhere the flood takes a sub-ceiling body with a proportionally larger frame count — the same ~12 MB
    // total (≫ the 8 MiB budget), per-frame semantics intact. A sealed datagram is at most body + 106 B (37 B Wire
    // envelope + 12 nonce + 8 seq + 1 padLen + ≤32 pad + 16 tag): 8,106 B fits the observed 9216 B ceiling.
    private static readonly int BodyBytes = OperatingSystem.IsLinux() ? 60_000 : 8_000;
    private static readonly int Frames = OperatingSystem.IsLinux() ? 200 : 1_500; // 200 × 60 KB or 1500 × 8 KB ≈ 12 MB ≫ the 8 MiB budget

    private sealed class Raw(RawControlConn conn, Registered reg, KeyPair kp) : IDisposable
    {
        public RawControlConn Conn { get; } = conn;
        public Registered Reg { get; } = reg;
        public KeyPair Kp { get; } = kp;
        public string Id => Identity.Display(Kp.Id);

        public void Dispose() => Conn.Dispose();
    }

    private static async Task<Raw> RegisterAsync(MeshServerFixture fx, string name, CancellationToken ct)
    {
        var (conn, reg, rej, kp) = await ControlClient.RegisterAsync(fx, name, ct);
        Assert.Null(rej);
        Assert.NotNull(reg);
        return new Raw(conn, reg!, kp);
    }

    private static async Task<TcpClient> OpenLinkAsync(MeshServerFixture fx, Raw m, CancellationToken ct)
    {
        var c = new TcpClient();
        await c.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), ct);
        await c.GetStream().WriteAsync(DataLinkFraming.SealOpening(m.Conn.LinkTx, new DataLinkHello { NodeIdHex = m.Id, Token = m.Reg.DataToken! }), ct);
        var reply = await DataLinkFraming.ReadOpeningAsync(c.GetStream(), ct).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.IsType<DataLinkAccepted>(DataLinkFraming.OpenOpening(m.Conn.LinkRx, reply));
        return c;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Stalled_Reader_Pins_At_Most_The_Byte_Budget_And_The_Newest_Frames_Survive()
    {
        await using var fx = MeshServerFixture.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150)); // #628: the flood below is now paced per-datagram (each wait rides the server's relay counter) and the drain follows — the ceiling must outlast both on a loaded run
        var member = await RegisterAsync(fx, "stalled-link", cts.Token);
        var link = await OpenLinkAsync(fx, member, cts.Token); // OUR reader: opened, then deliberately never read
        var sender = await RegisterAsync(fx, "sender", cts.Token);
        using var sock = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var serverEp = new IPEndPoint(IPAddress.Loopback, fx.Server.UdpPort);

        var budget = CoordinationServer.LinkQueueByteBudget;
        var droppedBefore = fx.Server.LinkDroppedCount;

        // Flood max-size relay frames while the link's reader stalls: the queue must stop AT the byte budget (plus at most
        // one frame of overshoot), never at the 1024-frame × 64 KiB ≈ 66 MB of the old bound.
        for (var i = 0; i < Frames; i++)
        {
            byte[] body = new byte[BodyBytes];
            BinaryPrimitives.WriteInt32BigEndian(body, i); // a marker so the surviving frames can be identified after the drain
            // Issue #628: closed-loop pacing — wait until the server has RELAYED this datagram before pushing the next.
            // The old 5 ms open loop pushed ~12 MB/s into the server's UDP receive buffer, which holds ~3 of the 60 KB
            // frames (rmem_default 212992 B): a full-suite storm starves the read loop past ~15 ms and the kernel
            // tail-drops the excess SILENTLY — losses no counter sees, breaking "every loss counted" below (observed).
            // With the sender waiting per datagram the buffer holds ≤1 frame and cannot overflow, so the byte-budget
            // queue is the ONLY loss channel — and it counts every one of its drops. The flood still fills the queue
            // (the member never reads; the writer blocks on TCP), so every claim below is unchanged; a budget-dropped
            // frame still relays (TryEnqueue is true — the drop is counted), so the counter stays a faithful signal.
            var relayedBefore = fx.Server.UdpRelayedCount;
            await sock.SendAsync(sender.Conn.SealDatagram(UdpType.Data, sender.Kp.Id, member.Kp.Id, body), serverEp, cts.Token);
            await ControlClient.WaitUntilAsync(() => fx.Server.UdpRelayedCount > relayedBefore, cts.Token, 15_000); // 17 s ceiling: one datagram's relay is thread-pool work — only a pathological stall outlasts it

            if (i % 10 == 9)
            {
                var queued = fx.Server.DataLinkQueuedBytes(member.Id);
                Assert.NotNull(queued); // the link is bound
                Assert.True(queued <= budget + DataLinkFraming.MaxDatagram, $"queued {queued} exceeded budget {budget} + one frame");
            }

            await Task.Delay(5, cts.Token); // let the server's writer block on the full socket buffer so the queue is what grows
        }

        await ControlClient.WaitUntilAsync(() => fx.Server.LinkDroppedCount > droppedBefore, cts.Token); // drops accounted

        var drained = fx.Server.DataLinkQueuedBytes(member.Id);
        Assert.True(drained <= budget + DataLinkFraming.MaxDatagram, $"final queued {drained} must sit within the byte budget + one frame of slack");
        Assert.True(fx.Server.LinkDroppedCount - droppedBefore >= 1);

        // Now read: what arrives is the kernel buffer's head (some earliest frames, already written) plus the SURVIVING queue
        // tail — drop-oldest means the newest frame of the flood must be there, and a visible gap proves frames were dropped.
        // Issue #628: drain to EXHAUSTION, not to a quiet wall-clock window — under a loaded suite the server's writer can
        // lag the reader past the old 2 s quiet bound, and a surviving frame still in flight then reads as "unseen but not
        // dropped", breaking "every loss counted". A read that times out while the server's queue is NOT empty means the
        // frames are late, not lost — keep draining; only a timeout against an empty queue (or a closed link / the test's
        // own ceiling) ends the drain, so the arrival set the loss count is compared against is complete.
        var seen = new SortedSet<int>();
        var stream = link.GetStream();
        while (true)
        {
            byte[]? frame;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                readCts.CancelAfter(TimeSpan.FromSeconds(2));
                try { frame = await DataLinkFraming.ReadAsync(stream, readCts.Token); }
                catch (IOException) { break; } // the link closed (EOF or reset — EndOfStreamException is an IOException) — nothing more can arrive
                catch (OperationCanceledException)
                {
                    if (cts.IsCancellationRequested) { break; } // the test's own ceiling
                    if (fx.Server.DataLinkQueuedBytes(member.Id) is not 0) { continue; } // late, not lost — keep draining
                    break; // a read timed out against an empty queue: everything the product had has been delivered
                }
            }

            Assert.True(member.Conn.TryOpenLinkDatagram(frame, out var env));
            seen.Add(BinaryPrimitives.ReadInt32BigEndian(env.Body.Span));
        }

        Assert.Contains(Frames - 1, seen); // the newest frame survived the drop — drop-OLDEST
        Assert.True(seen.Count < Frames, "some frames must have been dropped (the budget bit)");
        Assert.True(fx.Server.LinkDroppedCount - droppedBefore >= Frames - seen.Count); // every loss counted

        link.Dispose();
        sender.Dispose();
        member.Dispose();
    }
}
