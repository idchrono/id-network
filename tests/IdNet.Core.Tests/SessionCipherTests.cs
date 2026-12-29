using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using IdNet.Core.Crypto;

namespace IdNet.Tests;

/// <summary>Session-layer primitives of plan #17: the per-plane key schedule, the sealed datagram / control frame
/// format with its replay policies, and TAI64N stamps.</summary>
public class SessionCipherTests
{
    private static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    private static (SessionCipher tx, SessionCipher rx) Pair(SessionReplayMode mode, int maxPad = 32)
    {
        var key = NewKey();
        return (new SessionCipher(key, maxPad, mode), new SessionCipher(key, maxPad, mode));
    }

    private static List<byte[]> SealMany(SessionCipher tx, int count)
        => Enumerable.Range(0, count).Select(i => tx.Seal(Encoding.ASCII.GetBytes($"msg-{i}"))).ToList();

    // ---- SessionCipher: format and integrity ----------------------------------------------------

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(SessionReplayMode.Window)]
    [InlineData(SessionReplayMode.Strict)]
    public void Seal_Then_Open_Round_Trips_The_Payload(SessionReplayMode mode)
    {
        var (tx, rx) = Pair(mode);
        foreach (var len in new[] { 0, 1, 37, 1400 })
        {
            var payload = RandomNumberGenerator.GetBytes(len);
            Assert.True(rx.TryOpen(tx.Seal(payload), out var opened));
            Assert.Equal(payload, opened);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Open_Reports_The_Authenticated_Sequence_Numbers_In_Send_Order()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window);
        for (ulong i = 0; i < 5; i++)
        {
            Assert.True(rx.TryOpen(tx.Seal([1, 2, 3]), out _, out var seq));
            Assert.Equal(i, seq);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Flipping_Any_Byte_Of_Nonce_Ciphertext_Or_Tag_Fails_To_Open()
    {
        var key = NewKey();
        using var tx = new SessionCipher(key, 0, SessionReplayMode.Window);
        var sealedMsg = tx.Seal(Encoding.ASCII.GetBytes("tamper me"));
        for (var i = 0; i < sealedMsg.Length; i++)
        {
            var bad = (byte[])sealedMsg.Clone();
            bad[i] ^= 0x01;
            using var rx = new SessionCipher(key, 0, SessionReplayMode.Window);
            Assert.False(rx.TryOpen(bad, out _), $"byte {i} flipped but the message still opened");
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Truncated_Or_Empty_Input_Fails_To_Open()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window, maxPad: 0);
        var sealedMsg = tx.Seal([]);
        Assert.Equal(SessionCipher.Overhead, sealedMsg.Length);
        Assert.False(rx.TryOpen(sealedMsg.AsSpan(0, sealedMsg.Length - 1), out _));
        Assert.False(rx.TryOpen([], out _));
        Assert.True(rx.TryOpen(sealedMsg, out var opened));
        Assert.Empty(opened);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Different_Key_Fails_To_Open()
    {
        using var tx = new SessionCipher(NewKey(), 32, SessionReplayMode.Window);
        using var rx = new SessionCipher(NewKey(), 32, SessionReplayMode.Window);
        Assert.False(rx.TryOpen(tx.Seal(Encoding.ASCII.GetBytes("secret")), out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Same_Payload_Seals_To_Different_Bytes_Every_Time()
    {
        var (tx, _) = Pair(SessionReplayMode.Window, maxPad: 0);
        var a = tx.Seal(new byte[16]);
        var b = tx.Seal(new byte[16]);
        Assert.NotEqual(a.AsSpan(0, SessionCipher.NonceLen).ToArray(), b.AsSpan(0, SessionCipher.NonceLen).ToArray());
        Assert.NotEqual(a, b);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(SessionCipher.UdpMaxPad)]
    [InlineData(SessionCipher.ControlMaxPad)]
    public void Padding_Stays_Within_MaxPad_And_Lengths_Vary(int maxPad)
    {
        var (tx, rx) = Pair(SessionReplayMode.Window, maxPad);
        var payload = new byte[100];
        var lengths = new HashSet<int>();
        for (var i = 0; i < 1000; i++)
        {
            var sealedMsg = tx.Seal(payload);
            var pad = sealedMsg.Length - SessionCipher.Overhead - payload.Length;
            Assert.InRange(pad, 0, maxPad);
            lengths.Add(sealedMsg.Length);
            Assert.True(rx.TryOpen(sealedMsg, out var opened));
            Assert.Equal(payload, opened);
        }

        // 1000 draws over maxPad+1 values: missing either end or most of the range would mean a broken draw.
        Assert.Contains(SessionCipher.Overhead + payload.Length, lengths);
        Assert.Contains(SessionCipher.Overhead + payload.Length + maxPad, lengths);
        Assert.True(lengths.Count > maxPad / 2, $"only {lengths.Count} distinct lengths for maxPad {maxPad}");
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void MaxPad_Zero_Gives_A_Fixed_Length()
    {
        var (tx, _) = Pair(SessionReplayMode.Window, maxPad: 0);
        Assert.All(Enumerable.Range(0, 50), _ => Assert.Equal(SessionCipher.Overhead + 10, tx.Seal(new byte[10]).Length));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Constructor_Rejects_Bad_Key_Length_And_Out_Of_Range_MaxPad()
    {
        Assert.Throws<ArgumentException>(() => new SessionCipher(new byte[31], 0, SessionReplayMode.Window));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SessionCipher(NewKey(), -1, SessionReplayMode.Window));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SessionCipher(NewKey(), 256, SessionReplayMode.Window));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Factories_Apply_The_Plan_Policies()
    {
        using var udp = SessionCipher.ForDatagrams(NewKey());
        using var control = SessionCipher.ForControl(NewKey());
        Assert.Equal((32, SessionReplayMode.Window), (udp.MaxPad, udp.Mode));
        Assert.Equal((64, SessionReplayMode.Strict), (control.MaxPad, control.Mode));
    }

    // ---- SessionCipher: replay window (UDP / data-link) -----------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Window_Rejects_A_Repeated_Datagram()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window);
        var msg = tx.Seal(Encoding.ASCII.GetBytes("once"));
        Assert.True(rx.TryOpen(msg, out _));
        Assert.False(rx.TryOpen(msg, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Window_Accepts_Out_Of_Order_Inside_The_Window_Once_Each()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window);
        var msgs = SealMany(tx, 64);
        // Newest first, then every older one down to seq 0 (diff 63, still inside the 64-entry window).
        for (var i = 63; i >= 0; i--)
        {
            Assert.True(rx.TryOpen(msgs[i], out var opened), $"seq {i} rejected");
            Assert.Equal($"msg-{i}", Encoding.ASCII.GetString(opened));
        }

        Assert.All(msgs, m => Assert.False(rx.TryOpen(m, out _)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Window_Accepts_Seq_63_Behind_And_Rejects_64_Behind_The_Highest()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window);
        var msgs = SealMany(tx, 71);
        Assert.True(rx.TryOpen(msgs[70], out _));
        Assert.False(rx.TryOpen(msgs[6], out _));  // 70 - 6 = 64: older than the window
        Assert.False(rx.TryOpen(msgs[0], out _));
        Assert.True(rx.TryOpen(msgs[7], out _));   // 70 - 7 = 63: last tracked slot
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Window_Accepts_A_Large_Forward_Jump_And_Forgets_Everything_Before_It()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window);
        var msgs = SealMany(tx, 200);
        Assert.True(rx.TryOpen(msgs[0], out _));
        Assert.True(rx.TryOpen(msgs[199], out _));
        Assert.False(rx.TryOpen(msgs[1], out _));
        Assert.True(rx.TryOpen(msgs[150], out _));
        Assert.False(rx.TryOpen(msgs[150], out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Failed_Open_Does_Not_Burn_The_Sequence_Number()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window);
        var msg = tx.Seal([9]);
        var bad = (byte[])msg.Clone();
        bad[^1] ^= 0xFF;
        Assert.False(rx.TryOpen(bad, out _));
        Assert.True(rx.TryOpen(msg, out _));
    }

    // ---- SessionCipher: strict mode (control TCP) -----------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strict_Accepts_Exactly_The_Sent_Sequence()
    {
        var (tx, rx) = Pair(SessionReplayMode.Strict, SessionCipher.ControlMaxPad);
        foreach (var msg in SealMany(tx, 100))
        {
            Assert.True(rx.TryOpen(msg, out _));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strict_Rejects_A_Gap()
    {
        var (tx, rx) = Pair(SessionReplayMode.Strict);
        var msgs = SealMany(tx, 3);
        Assert.True(rx.TryOpen(msgs[0], out _));
        Assert.False(rx.TryOpen(msgs[2], out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strict_Rejects_A_Repeat()
    {
        var (tx, rx) = Pair(SessionReplayMode.Strict);
        var msgs = SealMany(tx, 2);
        Assert.True(rx.TryOpen(msgs[0], out _));
        Assert.False(rx.TryOpen(msgs[0], out _));
        Assert.True(rx.TryOpen(msgs[1], out _));
        Assert.False(rx.TryOpen(msgs[1], out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Strict_Rejects_A_First_Frame_Other_Than_Seq_Zero()
    {
        var (tx, rx) = Pair(SessionReplayMode.Strict);
        var msgs = SealMany(tx, 2);
        Assert.False(rx.TryOpen(msgs[1], out _));
        Assert.True(rx.TryOpen(msgs[0], out _));
    }

    // ---- SessionCipher: thread safety -------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Concurrent_Seals_Reserve_Distinct_Sequence_Numbers_And_All_Open()
    {
        var key = NewKey();
        using var tx = new SessionCipher(key, 32, SessionReplayMode.Window);
        const int count = 2000;
        var sealedMsgs = new ConcurrentBag<byte[]>();
        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => sealedMsgs.Add(tx.Seal(BitConverter.GetBytes(i))));

        var seqs = new List<ulong>();
        var payloads = new HashSet<int>();
        foreach (var msg in sealedMsgs)
        {
            using var rx = new SessionCipher(key, 32, SessionReplayMode.Window); // fresh window: read each seq
            Assert.True(rx.TryOpen(msg, out var opened, out var seq));
            seqs.Add(seq);
            payloads.Add(BitConverter.ToInt32(opened));
        }

        Assert.Equal(Enumerable.Range(0, count).Select(i => (ulong)i), seqs.Order());
        Assert.Equal(count, payloads.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Concurrent_Opens_Of_The_Same_Datagram_Accept_It_Exactly_Once()
    {
        var (tx, rx) = Pair(SessionReplayMode.Window);
        for (var round = 0; round < 50; round++)
        {
            var msg = tx.Seal(BitConverter.GetBytes(round));
            var accepted = 0;
            Parallel.For(0, 8, attempt =>
            {
                if (rx.TryOpen(msg, out _))
                {
                    Interlocked.Increment(ref accepted);
                }
            });
            Assert.Equal(1, accepted);
        }
    }

    // ---- SessionKeys ----------------------------------------------------------------------------

    private static (byte[] k1, byte[] k2, byte[] h) SplitMaterial()
        => (RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));

    private static byte[][] All(SessionKeys k) => [k.TcpC2S, k.TcpS2C, k.UdpC2S, k.UdpS2C, k.LinkC2S, k.LinkS2C];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Derive_Is_Deterministic_And_Matches_Hkdf_Over_K1_K2_With_The_Handshake_Hash_As_Salt()
    {
        var (k1, k2, h) = SplitMaterial();
        var a = SessionKeys.Derive(k1, k2, h);
        var b = SessionKeys.Derive(k1, k2, h);
        Assert.Equal(All(a), All(b));

        var labels = new[] { "idnet-tcp-c2s", "idnet-tcp-s2c", "idnet-udp-c2s", "idnet-udp-s2c", "idnet-link-c2s", "idnet-link-s2c" };
        var expected = labels.Select(l => HKDF.DeriveKey(HashAlgorithmName.SHA256, k1.Concat(k2).ToArray(), 32, h, Encoding.ASCII.GetBytes(l))).ToArray();
        Assert.Equal(expected, All(a));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Derive_Gives_Six_Distinct_Keys_Unequal_To_K1_And_K2()
    {
        var (k1, k2, h) = SplitMaterial();
        var keys = All(SessionKeys.Derive(k1, k2, h));
        Assert.All(keys, k => Assert.Equal(32, k.Length));
        Assert.Equal(6, keys.Select(Convert.ToHexString).Distinct().Count());
        Assert.DoesNotContain(keys, k => k.SequenceEqual(k1) || k.SequenceEqual(k2));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Derive_Changes_With_Any_Input()
    {
        var (k1, k2, h) = SplitMaterial();
        var baseKey = SessionKeys.Derive(k1, k2, h).UdpC2S;
        var other = RandomNumberGenerator.GetBytes(32);
        Assert.NotEqual(baseKey, SessionKeys.Derive(other, k2, h).UdpC2S);
        Assert.NotEqual(baseKey, SessionKeys.Derive(k1, other, h).UdpC2S);
        Assert.NotEqual(baseKey, SessionKeys.Derive(k1, k2, other).UdpC2S);
        Assert.NotEqual(baseKey, SessionKeys.Derive(k2, k1, h).UdpC2S); // order of the split halves matters
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Derive_Rejects_Malformed_Inputs()
    {
        var (k1, k2, h) = SplitMaterial();
        Assert.Throws<ArgumentException>(() => SessionKeys.Derive(k1.AsSpan(0, 31), k2, h));
        Assert.Throws<ArgumentException>(() => SessionKeys.Derive(k1, k2, []));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Initiator_And_Responder_Views_Mirror_Each_Other_And_Interoperate()
    {
        var (k1, k2, h) = SplitMaterial();
        var keys = SessionKeys.Derive(k1, k2, h);
        var client = keys.ForInitiator();
        var server = keys.ForResponder();

        Assert.Same(keys.TcpC2S, client.Tcp.Send);
        Assert.Same(keys.UdpS2C, client.Udp.Recv);
        Assert.Same(keys.LinkC2S, server.Link.Recv);
        foreach (var (c, s) in new[] { (client.Tcp, server.Tcp), (client.Udp, server.Udp), (client.Link, server.Link) })
        {
            Assert.Same(c.Send, s.Recv);
            Assert.Same(c.Recv, s.Send);
        }

        using var clientUdpTx = SessionCipher.ForDatagrams(client.Udp.Send);
        using var serverUdpRx = SessionCipher.ForDatagrams(server.Udp.Recv);
        using var serverUdpTx = SessionCipher.ForDatagrams(server.Udp.Send);
        using var clientUdpRx = SessionCipher.ForDatagrams(client.Udp.Recv);
        Assert.True(serverUdpRx.TryOpen(clientUdpTx.Seal([1]), out var up));
        Assert.True(clientUdpRx.TryOpen(serverUdpTx.Seal([2]), out var down));
        Assert.Equal(new byte[] { 1 }, up);
        Assert.Equal(new byte[] { 2 }, down);

        // A frame for one plane never opens on another, nor reflected back to its sender's direction.
        using var serverLinkRx = SessionCipher.ForDatagrams(server.Link.Recv);
        using var clientUdpRxReflect = SessionCipher.ForDatagrams(client.Udp.Recv);
        var fromClient = clientUdpTx.Seal([3]);
        Assert.False(serverLinkRx.TryOpen(fromClient, out _));
        Assert.False(clientUdpRxReflect.TryOpen(fromClient, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Derive_Works_On_Real_Noise_IK_Split_Output()
    {
        var clientStatic = Crypto.GeneratePrivateKey();
        var serverStatic = Crypto.GeneratePrivateKey();
        var prologue = "idnet-session-v1"u8.ToArray();
        var initiator = new NoiseIK.Initiator(clientStatic, Crypto.PublicKeyFromPrivate(serverStatic), prologue, Elligator2Codec.Instance);
        var responder = new NoiseIK.Responder(serverStatic, prologue, Elligator2Codec.Instance);

        responder.ReadMessage1(initiator.WriteMessage1([]));
        initiator.ReadMessage2(responder.WriteMessage2([]));

        var clientAll = SessionKeys.FromHandshake(initiator);
        var serverAll = SessionKeys.FromHandshake(responder);
        Assert.Equal(All(clientAll), All(serverAll)); // the responder's swapped Split pair is normalised
        Assert.Throws<InvalidOperationException>(() => SessionKeys.FromHandshake(initiator)); // Split is one-shot

        var clientKeys = clientAll.ForInitiator();
        var serverKeys = serverAll.ForResponder();
        using var tx = SessionCipher.ForControl(clientKeys.Tcp.Send);
        using var rx = SessionCipher.ForControl(serverKeys.Tcp.Recv);
        Assert.True(rx.TryOpen(tx.Seal("{\"t\":\"ping\"}"u8), out var frame));
        Assert.Equal("{\"t\":\"ping\"}", Encoding.UTF8.GetString(frame));
        using var back = SessionCipher.ForControl(serverKeys.Tcp.Send);
        using var backRx = SessionCipher.ForControl(clientKeys.Tcp.Recv);
        Assert.True(backRx.TryOpen(back.Seal("{\"t\":\"pong\"}"u8), out var reply));
        Assert.Equal("{\"t\":\"pong\"}", Encoding.UTF8.GetString(reply));
    }

    // ---- Tai64N -----------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Round_Trips_A_Given_Time_At_Tick_Precision()
    {
        foreach (var t in new[]
        {
            DateTime.UnixEpoch,
            new DateTime(2026, 11, 1, 12, 34, 56, DateTimeKind.Utc).AddTicks(1234567),
            new DateTime(2106, 2, 7, 6, 28, 16, DateTimeKind.Utc).AddTicks(9_999_999),
        })
        {
            var stamp = Tai64N.Encode(t);
            Assert.Equal(Tai64N.Length, stamp.Length);
            Assert.True(Tai64N.TryDecode(stamp, out var back));
            Assert.Equal(t, back);
            Assert.Equal(DateTimeKind.Utc, back.Kind);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Uses_The_WireGuard_Label_And_Big_Endian_Nanoseconds()
    {
        var stamp = Tai64N.Encode(DateTime.UnixEpoch.AddSeconds(1).AddTicks(5)); // +1 s, +500 ns
        Assert.Equal("400000000000000B000001F4", Convert.ToHexString(stamp));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Now_Is_Strictly_Increasing_And_Near_The_Clock()
    {
        var before = DateTime.UtcNow.AddSeconds(-1);
        var stamps = Enumerable.Range(0, 1000).Select(_ => Tai64N.Now()).ToList();
        for (var i = 1; i < stamps.Count; i++)
        {
            Assert.True(Tai64N.IsAfter(stamps[i], stamps[i - 1]), $"stamp {i} not after stamp {i - 1}");
        }

        Assert.True(Tai64N.TryDecode(stamps[^1], out var last));
        Assert.InRange(last, before, DateTime.UtcNow.AddSeconds(1));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Compare_Orders_Chronologically_Across_Second_Boundaries()
    {
        var t = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var a = Tai64N.Encode(t.AddTicks(9_999_999)); // .9999999 s
        var b = Tai64N.Encode(t.AddSeconds(1));       // next second, 0 ns
        Assert.True(Tai64N.Compare(a, b) < 0);
        Assert.True(Tai64N.Compare(b, a) > 0);
        Assert.Equal(0, Tai64N.Compare(a, Tai64N.Encode(t.AddTicks(9_999_999))));
        Assert.False(Tai64N.IsAfter(a, a)); // equal is a replay
        Assert.True(Tai64N.IsAfter(b, a));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Windowed_Floor_Admits_The_Past_Window_And_Keeps_The_Edges_Refused()
    {
        // #269: the replay floor admits a stamp strictly inside (floor − window, floor) — a clock that stepped
        // backwards recovers — while an equal stamp stays a replay and a stamp at or past the window edge stays refused.
        var floor = Tai64N.Encode(new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc));
        var window = Tai64N.MaxFutureSkew; // 5 min
        Assert.True(Tai64N.IsAfterWithWindow(Tai64N.Encode(new DateTime(2026, 11, 19, 12, 0, 1, DateTimeKind.Utc)), floor, window)); // strictly newer: the plain replay rule
        Assert.True(Tai64N.IsAfterWithWindow(Tai64N.Encode(new DateTime(2026, 11, 19, 11, 56, 0, DateTimeKind.Utc)), floor, window)); // in the window: a 4-min backward step
        Assert.False(Tai64N.IsAfterWithWindow(floor, floor, window)); // equal to the floor is still a replay
        Assert.False(Tai64N.IsAfterWithWindow(Tai64N.Encode(new DateTime(2026, 11, 19, 11, 55, 0, DateTimeKind.Utc)), floor, window)); // exactly the window edge (floor − 5 min): refused
        Assert.False(Tai64N.IsAfterWithWindow(Tai64N.Encode(new DateTime(2026, 11, 19, 11, 50, 0, DateTimeKind.Utc)), floor, window)); // older than the window edge: refused
        Assert.False(Tai64N.IsAfterWithWindow(Tai64N.Encode(new DateTime(2026, 11, 19, 11, 40, 0, DateTimeKind.Utc)), floor, window)); // older than the window: refused
    }

    private static byte[] At(int hour, int minute, int second = 0) => Tai64N.Encode(new DateTime(2026, 11, 19, hour, minute, second, DateTimeKind.Utc));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Replay_Floor_Admits_Each_Newer_Or_Unseen_In_Window_Stamp_Once_And_Never_Rewinds()
    {
        // #313: the #269 window still lets a clock that stepped backwards recover with a fresh stamp, but a stamp the
        // table accepted before — the floor or any in-window one — is a replay, and the floor only moves forward.
        var window = Tai64N.MaxFutureSkew; // 5 min
        var table = new Tai64NReplayFloor(At(12, 0));

        Assert.True(table.TryAdmit(At(12, 0, 1), window)); // strictly newer: becomes the floor
        Assert.Equal(At(12, 0, 1), table.Floor.ToArray());
        Assert.True(table.TryAdmit(At(11, 57), window));   // unseen, strictly inside the window: a 3-min backward step
        Assert.Equal(At(12, 0, 1), table.Floor.ToArray()); // …admitted without rewinding the floor

        Assert.False(table.TryAdmit(At(11, 57), window));    // the in-window stamp again: a replay
        Assert.False(table.TryAdmit(At(12, 0), window));     // the earlier floor, now inside the window: a replay
        Assert.False(table.TryAdmit(At(12, 0, 1), window));  // the floor itself: a replay
        Assert.False(table.TryAdmit(At(11, 55, 1), window)); // exactly floor − window: refused
        Assert.False(table.TryAdmit(At(11, 50), window));    // older than the window: refused
        Assert.True(table.TryAdmit(At(11, 55, 2), window));  // unseen, just inside the window edge
        Assert.Equal(At(12, 0, 1), table.Floor.ToArray());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Replay_Floor_Prunes_Only_Stamps_That_Left_The_Window()
    {
        var window = Tai64N.MaxFutureSkew;
        var table = new Tai64NReplayFloor(At(12, 0));
        Assert.True(table.TryAdmit(At(11, 56), window));
        Assert.True(table.TryAdmit(At(11, 58), window));
        Assert.Equal(3, table.SeenCount);

        Assert.True(table.TryAdmit(At(12, 1), window)); // floor − window = 11:56: that stamp is pruned, 11:58 and 12:00 stay
        Assert.Equal(3, table.SeenCount);
        Assert.False(table.TryAdmit(At(11, 58), window)); // a kept stamp is still a replay
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Replay_Floor_At_Its_Cap_Refuses_Older_Stamps_But_Admits_Newer_Ones()
    {
        // An honest node accepts a few handshakes per window; 64 remembered stamps is an abusive key holder. The table
        // stays bounded: further below-floor stamps wait for the window to move on, a newer stamp is always admitted.
        var window = Tai64N.MaxFutureSkew;
        var table = new Tai64NReplayFloor(At(12, 0));
        for (var i = 1; i < Tai64NReplayFloor.MaxSeen; i++)
        {
            Assert.True(table.TryAdmit(Tai64N.Encode(new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc).AddSeconds(-i)), window)); // 11:59:59 down to 11:58:57
        }

        Assert.Equal(Tai64NReplayFloor.MaxSeen, table.SeenCount);
        Assert.False(table.TryAdmit(At(11, 57), window));  // unseen and in the window, but the table is full

        Assert.True(table.TryAdmit(At(12, 0, 1), window)); // strictly newer: still admitted
        Assert.Equal(At(12, 0, 1), table.Floor.ToArray());
        Assert.Equal(Tai64NReplayFloor.MaxSeen, table.SeenCount); // bounded: the oldest stamp made room
        Assert.False(table.TryAdmit(At(11, 58, 57), window)); // …and that evicted stamp is not readmitted: the in-window path stays closed
        Assert.False(table.TryAdmit(At(11, 57), window));

        Assert.True(table.TryAdmit(At(12, 5, 0), window)); // the window moves past every remembered stamp but 12:00:01
        Assert.Equal(2, table.SeenCount);
        Assert.True(table.TryAdmit(At(12, 4), window));    // room again: an unseen in-window stamp recovers
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tai64N_Rejects_Malformed_Stamps_And_Pre_Epoch_Times()
    {
        Assert.False(Tai64N.TryDecode(new byte[11], out _));
        Assert.False(Tai64N.TryDecode(new byte[12], out _)); // label below 2^62 + 10
        var badNanos = Tai64N.Encode(DateTime.UnixEpoch);
        badNanos[8] = 0xFF; // nanoseconds >= 10^9
        Assert.False(Tai64N.TryDecode(badNanos, out _));
        var farFuture = Convert.FromHexString("7FFFFFFFFFFFFFFF00000000");
        Assert.False(Tai64N.TryDecode(farFuture, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => Tai64N.Encode(DateTime.UnixEpoch.AddTicks(-1)));
        Assert.Throws<ArgumentException>(() => Tai64N.Compare(new byte[12], new byte[11]));
    }
}
