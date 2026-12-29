using System.Buffers.Binary;
using System.Diagnostics;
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
    private const int BodyBytes = 60_000; // max-size-ish relay frames: 60 KB payloads, well under DataLinkFraming.MaxDatagram
    private const int Frames = 200;       // 200 × 60 KB ≈ 12 MB ≫ the 8 MiB budget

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
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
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
            await sock.SendAsync(sender.Conn.SealDatagram(UdpType.Data, sender.Kp.Id, member.Kp.Id, body), serverEp, cts.Token);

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
        var seen = new SortedSet<int>();
        var stream = link.GetStream();
        var idle = Stopwatch.StartNew();
        while (idle.Elapsed < TimeSpan.FromSeconds(5))
        {
            byte[]? frame;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                readCts.CancelAfter(TimeSpan.FromSeconds(2));
                try { frame = await DataLinkFraming.ReadAsync(stream, readCts.Token); }
                catch (Exception e) when (e is EndOfStreamException or IOException or OperationCanceledException) { break; }
            }

            Assert.True(member.Conn.TryOpenLinkDatagram(frame, out var env));
            seen.Add(BinaryPrimitives.ReadInt32BigEndian(env.Body.Span));
            idle.Restart();
        }

        Assert.Contains(Frames - 1, seen); // the newest frame survived the drop — drop-OLDEST
        Assert.True(seen.Count < Frames, "some frames must have been dropped (the budget bit)");
        Assert.True(fx.Server.LinkDroppedCount - droppedBefore >= Frames - seen.Count); // every loss counted

        link.Dispose();
        sender.Dispose();
        member.Dispose();
    }
}
