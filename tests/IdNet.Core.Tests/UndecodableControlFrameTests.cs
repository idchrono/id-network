using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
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
    private static async Task LiveSessionSurvivesUndecodableFrameAsync(string json, string type = "rekey-init")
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

        var notices = diag.Count(l => l.Contains("failed to decode") && l.Contains($"'{type}'"));
        Assert.InRange(notices, 1, 2); // logged — and one-in-64 throttled, not once per frame
        Assert.Contains(diag, l => l.Contains($":{remotePort}: ") && l.Contains("failed to decode")); // and the notice names its sender: this connection's endpoint leads the line
        Assert.DoesNotContain(diag, l => l.Contains("skipping unknown control message type")); // the 64-frame burst floods the old "(newer client?)" line with nothing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public Task Live_Session_Survives_A_Known_Type_Missing_A_Required_Member() // meaningfulness: asserts via LiveSessionSurvivesUndecodableFrameAsync (the session keeps answering after the undecodable frame)
        => LiveSessionSurvivesUndecodableFrameAsync("""{"t":"rekey-init"}""");

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public Task Live_Session_Survives_A_Known_Type_With_An_Invalid_Field_Type() // meaningfulness: asserts via LiveSessionSurvivesUndecodableFrameAsync (the session keeps answering after the undecodable frame)
        => LiveSessionSurvivesUndecodableFrameAsync("""{"t":"rekey-init","M1":42}"""); // M1 must be a string

    /// <summary>#313: STJ reads the "t" discriminator only as the FIRST property and throws NotSupportedException otherwise.
    /// A member's frame with "t" second is the undecodable-known-type class: skipped as ControlUnknown(Undecodable),
    /// the session keeps answering pings — never torn down.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public Task Live_Session_Survives_A_Known_Type_Whose_Discriminator_Is_Not_The_First_Property() // meaningfulness: asserts via LiveSessionSurvivesUndecodableFrameAsync (the session keeps answering after the undecodable frame)
        => LiveSessionSurvivesUndecodableFrameAsync("""{"x":0,"t":"ping"}""", "ping");

    /// <summary>#313: pre-auth, any self-generated key can authenticate an m1 whose payload is a Register with "t" second.
    /// The decode must fail as "not a register frame" — the ordinary silent refusal, 0 bytes back — and never reach the
    /// handler's unthrottled "handler faulted" net, which would bypass the #213 per-source log throttle.</summary>
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Out_Of_Order_Register_In_M1_Is_Refused_Silently_Not_A_Handler_Fault()
    {
        var log = new ConcurrentQueue<string>();
        await using var fx = MeshServerFixture.Create(serverLog: (_, m) => log.Enqueue(m));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var kp = KeyPair.Generate(); // no record needed: the payload decode runs before any record check
        var payload = Encoding.UTF8.GetBytes(
            $$"""{"x":0,"t":"register","NodeIdHex":"{{Identity.Display(kp.Id)}}","PubKeyHex":"{{kp.Public.ToHex()}}","Hostname":"h","Network":"{{NetworkInfo.DefaultNetworkId}}"}""");

        using var conn = new System.Net.Sockets.TcpClient();
        await conn.ConnectAsync(new IPEndPoint(IPAddress.Loopback, fx.Server.TcpPort), cts.Token);
        var counted = new ReadCountingStream(conn.GetStream());
        await Assert.ThrowsAsync<EndOfStreamException>(() => ControlSession.ConnectAsync(counted, kp.Private, fx.ServerKey.Public, payload, cts.Token));
        Assert.Equal(0, counted.BytesRead); // silent: not one byte before the close

        await ControlClient.WaitUntilAsync(() => log.Any(l => l.Contains("refused silently — m1 payload is not a register frame")), cts.Token);
        Assert.DoesNotContain(log, l => l.Contains("handler faulted"));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    /// <summary>#270: the bare-bytes <see cref="ControlFraming.Deserialize"/> promise "never throws on malformed input" is now
    /// total over the #249 twin pair — its guards catch <c>JsonException OR InvalidOperationException</c>, the pair the codebase
    /// treats as the expected decode-failure classes (probing this type graph under .NET 10 shows JsonException as what STJ
    /// actually throws; the twin is the repo-wide contract). And the data-link hello path sits unguarded on top of that
    /// promise: <see cref="DataLinkFraming.OpenOpening"/> must return null — never an exception — for every shape, so the
    /// server's trial-open loop and the client's accept wait cannot be crashed by one openable-but-undecodable opening frame.</summary>
    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("""{"t":"rekey-init"}""")]                                                        // missing required member — the #249 incident shape
    [InlineData("""{"t":"rekey-init","M1":42}""")]                                                // wrong field type on a known type
    [InlineData("""{"t":"register","NodeIdHex":{"x":1},"PubKeyHex":"p","Hostname":"h","Network":"n"}""")] // an object where a string belongs
    [InlineData("""{"t":"registered","AssignedIp":"1","Peers":{"a":1},"DataToken":"d"}""")]       // an object where a list belongs
    [InlineData("""{"t":"peer-joined","Peer":"notanobject"}""")]                                  // a string where an object belongs
    [InlineData("""{"t":"data-link","NodeIdHex":"a","Token":true}""")]                            // the hello type itself, undecodable body
    [InlineData("null")]                                                                          // valid JSON, not an object root
    [InlineData("[1,2,3]")]                                                                       // array root
    [InlineData("true")]                                                                          // bare literal
    [InlineData("""{"x":0,"t":"register"}""")]                                                    // #313: "t" not first — STJ throws NotSupportedException
    [InlineData("""{"NodeIdHex":"a","t":"ping"}""")]                                              // #313: same, behind a real member name
    public void Deserialize_Is_Total_And_The_Hello_Path_Survives_Every_Malformed_Shape(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);

        var ex = Record.Exception(() => ControlFraming.Deserialize(bytes)); // the total contract: no exception type escapes…
        Assert.Null(ex);
        Assert.Null(ControlFraming.Deserialize(bytes));                     // …and the answer for every shape is null

        var key = new byte[32];
        System.Security.Cryptography.RandomNumberGenerator.Fill(key);
        using var rx = SessionCipher.ForDatagrams(key);
        Assert.Null(DataLinkFraming.OpenOpening(rx, rx.Seal(bytes)));        // the unguarded hello path over the same promise: a frame the key OPENS but the decoder cannot read is null, not fatal
    }
}
