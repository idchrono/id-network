using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Spec #249: a known-type control frame whose body fails to decode (a missing required member, a wrong
/// field type) is skipped as <see cref="ControlUnknown"/> by the framing — never fatal, on both readers — with a
/// one-in-N throttled diagnostic. The live session survives and later frames flow; the deserializer ITSELF still
/// throws (that shape is pinned by ProtocolVectorsTests and stays).</summary>
public class UndecodableControlFrameTests
{
    /// <summary>A wire frame as the wire writes it — [4-byte big-endian length][UTF-8 JSON] — for a payload no
    /// typed sender can produce (required members must be set), i.e. a buggy or mixed-version peer.</summary>
    private static byte[] RawFrame(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame.AsSpan(4));
        return frame;
    }

    /// <summary>The next control message, skipping directory broadcasts (other members joining / leaving).</summary>
    private static async Task<T> ReadSkippingDirectoryAsync<T>(Stream session, CancellationToken ct) where T : ControlMessage
    {
        while (true)
        {
            var msg = await ControlFraming.ReadAsync(session, ct);
            if (msg is PeerJoined or PeerLeft)
            {
                continue;
            }

            return Assert.IsType<T>(msg);
        }
    }

    /// <summary>A live sealed session receives a burst of one undecodable known-type frame, then asks the server to
    /// ping-pong: the session must still answer. The burst is 64 frames so the one-in-N diagnostic is guaranteed to
    /// fire at least once whatever the throttle's phase (every 64th skip logs); 64 frames must not log more than
    /// twice — the throttle, not the count, is the promise. And the burst must not touch the reader's per-frame
    /// unknown-type line: a KNOWN type that failed to decode is reported by the throttled notice only (#249).</summary>
    private static async Task LiveSessionSurvivesUndecodableFrameAsync(string json)
    {
        var diag = new ConcurrentQueue<string>();
        await using var fx = MeshServerFixture.Create(serverDiag: diag.Enqueue);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = cts.Token;

        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx, "undec", ct);
        using var member = conn;
        Assert.Null(rej);
        Assert.NotNull(reg); // admitted: the session we are about to poison is authenticated
        var session = conn.GetStream();
        var remotePort = ((IPEndPoint)conn.Client.LocalEndPoint!).Port; // the peer endpoint the server prints as this frame's sender

        for (var i = 0; i < 64; i++)
        {
            await session.WriteAsync(RawFrame(json), ct); // one transport write = one sealed frame (ControlSession)
        }

        await ControlFraming.WriteAsync(session, new ControlPing(), ct);
        await ReadSkippingDirectoryAsync<ControlPong>(session, ct); // session survived the poison: the ping is answered

        var notices = diag.Count(l => l.Contains("failed to decode") && l.Contains("rekey-init"));
        Assert.InRange(notices, 1, 2); // logged — and one-in-64 throttled, not once per frame
        Assert.Contains(diag, l => l.Contains($":{remotePort}: ") && l.Contains("failed to decode")); // and the notice names its sender: this connection's endpoint leads the line
        Assert.DoesNotContain(diag, l => l.Contains("skipping unknown control message type")); // the 64-frame burst floods the old "(newer client?)" line with nothing
    }

    [Fact]
    public Task Live_Session_Survives_A_Known_Type_Missing_A_Required_Member()
        => LiveSessionSurvivesUndecodableFrameAsync("""{"t":"rekey-init"}""");

    [Fact]
    public Task Live_Session_Survives_A_Known_Type_With_An_Invalid_Field_Type()
        => LiveSessionSurvivesUndecodableFrameAsync("""{"t":"rekey-init","M1":42}"""); // M1 must be a string

    [Fact]
    public async Task Undecodable_Known_Type_Reads_As_ControlUnknown_And_The_Stream_Keeps_Flowing()
    {
        var diag = new ConcurrentQueue<string>();
        var ms = new MemoryStream();
        ms.Write(RawFrame("""{"t":"rekey-init"}"""));          // known type, missing required M1 — undecodable
        ms.Write(RawFrame("""{"t":"totally-future-type"}""")); // genuinely unknown discriminator
        ms.Write(ControlFraming.Frame(new ControlPong()));     // and the very next frame still parses
        ms.Position = 0;

        var undecodable = await ControlFraming.ReadAsync(ms, CancellationToken.None, diag.Enqueue);
        var poison = Assert.IsType<ControlUnknown>(undecodable);
        Assert.Equal("rekey-init", poison.Type); // skipped AS unknown, carrying the type
        Assert.True(poison.Undecodable); // the #249 marker: the readers keep their per-frame "newer peer?" line off this class

        var future = await ControlFraming.ReadAsync(ms, CancellationToken.None, diag.Enqueue);
        var unknown = Assert.IsType<ControlUnknown>(future);
        Assert.Equal("totally-future-type", unknown.Type);
        Assert.False(unknown.Undecodable); // a genuinely unknown discriminator reads as before — same type, same skip line on both readers

        Assert.IsType<ControlPong>(await ControlFraming.ReadAsync(ms, CancellationToken.None, diag.Enqueue));

        Assert.DoesNotContain(diag, l => l.Contains("totally-future-type")); // unknown types stay silent — only the undecodable known ones get the #249 notice
    }
}
