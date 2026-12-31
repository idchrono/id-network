using System.Buffers.Binary;
using System.Net;
using IdNet.Core.Crypto;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;
using IdNet.Tests.Vectors;

namespace IdNet.Tests;

/// <summary>Spec #643's committed seed corpus and per-target contract definitions for the wire-facing parsers.
/// Every seed is a valid sample drawn from the existing goldens/vectors or the product's own builders — the
/// handshake from <see cref="HandshakeVectors"/>' house golden identity, the control frames from the same message
/// shapes <c>ControlFrameGoldenTests</c> pins, the wire/UDP/DNS samples from <see cref="Wire"/>,
/// <see cref="ControlFraming"/>, <see cref="UdpOverIpv4"/> and <see cref="DnsWire"/> — while the data-link frames
/// and the two IPv4 flow packets come from this file's <c>Frame</c>/<c>OpeningFrame</c>/<c>FlowPacket</c> helpers,
/// which replicate those wire shapes (the <see cref="DataLinkFraming"/> and <see cref="UdpOverIpv4"/> parsers read)
/// rather than call a product builder — so a failure reproduces exactly from the seed alone. The contract per target
/// is the allowed-exception set: the Try-parse parsers (Wire, UdpOverIpv4, IpV4, DnsWire)
/// and ControlFraming.Deserialize never throw; ControlFraming.ReadAsync throws
/// only <see cref="InvalidDataException"/> (the bad-length refusal); DataLinkFraming throws
/// <see cref="InvalidDataException"/> on ReadAsync and <see cref="ArgumentOutOfRangeException"/> on WriteAsync's
/// length gate, never on ReadOpeningAsync; the handshake throws only <see cref="CryptographicFailure"/> (#212's
/// one-failure discipline — the forged-input contract <c>HandshakeTests</c> pins). Linked into IdNet.Core.Tests as
/// a plain source (the tests/Testing pattern, #621) — never a compiled helper assembly.</summary>
internal static class FuzzWireTargets
{
    // ---- the house golden identity (HandshakeVectors.All[0]) and the golden handshake exchange ----------------

    private const string NodeHex = "2397429a87d7d9ba0bbcf46f399ec017";
    private const string PubKeyHex = "7a1a4e709bf085ac494aba0469b9b1eda0ab1f78b16aabb79ffeda90623e8522";
    private const string DataTokenHex = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff";

    private static readonly byte[] ServerStaticPriv = Convert.FromHexString(HandshakeVectors.All[0].StaticR);
    private static readonly byte[] GoldenStaticA = Convert.FromHexString(HandshakeVectors.All[0].StaticA);
    private static readonly byte[] GoldenEphemeralA = Convert.FromHexString(HandshakeVectors.All[0].EphemeralA);
    private static readonly byte[] GoldenEphemeralB = Convert.FromHexString(HandshakeVectors.All[0].EphemeralB);

    /// <summary>The golden handshake driven through the real API with the vector's fixed ephemerals — the
    /// pending initiator and the m1/m2 bytes every handshake mutant derives from. Deterministic: the vector's
    /// keys pin every byte (HandshakeVectorsTests pins m1 against the golden).</summary>
    private static readonly (Handshake.PendingInitiator Pending, byte[] M1, byte[] M2) GoldenExchange = RunGoldenExchange();

    private static (Handshake.PendingInitiator Pending, byte[] M1, byte[] M2) RunGoldenExchange()
    {
        var pubR = Crypto.PublicKeyFromPrivate(ServerStaticPriv);
        var (pending, m1) = Handshake.Initiate(GoldenStaticA, pubR, GoldenEphemeralA);
        var (_, m2) = Handshake.Respond(m1, ServerStaticPriv, GoldenEphemeralB);
        return (pending, m1, m2);
    }

    // ---- the committed seed corpus -----------------------------------------------------------------------------

    private static byte[] Id(byte start) => Enumerable.Range(0, 16).Select(i => (byte)(start + i)).ToArray();

    internal static readonly FuzzSeed[] WireSeeds =
    [
        new("data-envelope", 101, Wire.Encode(UdpType.Data, Id(0xA0), Id(0x00), [1, 2, 3, 4])),
        new("hs-init-envelope", 102, Wire.Encode(UdpType.HsInit, Id(0xA0), Id(0x00), GoldenExchange.M1)),
        new("whoami-resp-envelope", 103, Wire.Encode(UdpType.WhoAmIResp, Id(0xA0), Id(0x00), Wire.EncodeEndpoint(new IPEndPoint(IPAddress.Parse("203.0.113.9"), 7443)))),
        new("empty-body-envelope", 104, Wire.Encode(UdpType.WhoAmI, Id(0xA0), Id(0x00), [])),
    ];

    internal static readonly FuzzSeed[] ControlSeeds =
    [
        new("ping-frame", 201, ControlFraming.Frame(new ControlPing())),
        new("peer-left-frame", 202, ControlFraming.Frame(new PeerLeft { NodeIdHex = NodeHex })),
        new("register-frame", 203, ControlFraming.Frame(new Register { NodeIdHex = NodeHex, PubKeyHex = PubKeyHex, Hostname = "phone", Gateway = true, Network = "default" })),
        new("registered-frame", 204, ControlFraming.Frame(new Registered { AssignedIp = "100.64.0.2", Peers = [], DataToken = DataTokenHex })),
    ];

    internal static readonly FuzzSeed[] DataLinkSeeds =
    [
        new("short-datagram-frame", 301, Frame(Datagram(1, 0x2A))),
        new("mtu-datagram-frame", 302, Frame(Datagram(1500, 0x5A))),
        new("max-datagram-frame", 303, Frame(Datagram(DataLinkFraming.MaxDatagram, 0xA5))),
        new("opening-frame", 304, OpeningFrame([1, 2, 3, 4, 5])),
    ];

    private static readonly byte[] UdpPayload = Enumerable.Range(0, 48).Select(i => (byte)(i * 7)).ToArray();

    internal static readonly FuzzSeed[] Ipv4Seeds =
    [
        new("udp-packet", 401, UdpOverIpv4.Build(IPAddress.Parse("10.0.0.1"), IPAddress.Parse("10.0.0.9"), 5353, 53, UdpPayload)),
        new("tcp-flow-packet", 402, FlowPacket(proto: 6, srcPort: 443, dstPort: 51820, optionWords: 0)),
        new("optioned-udp-packet", 403, FlowPacket(proto: 17, srcPort: 40000, dstPort: 53, optionWords: 2)),
    ];

    /// <summary>A flow packet with <paramref name="optionWords"/> 4-byte option words behind the base header
    /// (IHL &gt; 5) — the shape <c>IpPacketTests.FlowPacket</c> pins: a parser that ignores IHL reads the option
    /// bytes as transport ports.</summary>
    private static byte[] FlowPacket(int proto, int srcPort, int dstPort, int optionWords)
    {
        var ihl = 20 + optionWords * 4;
        var pkt = new byte[ihl + 8];
        pkt[0] = (byte)(0x40 | (ihl / 4));
        pkt[2] = (byte)(pkt.Length >> 8); pkt[3] = (byte)pkt.Length; // total length
        pkt[6] = 0x40; // DF — not a fragment
        pkt[8] = 64;   // TTL
        pkt[9] = (byte)proto;
        pkt[12] = 192; pkt[13] = 0; pkt[14] = 2; pkt[15] = 10;
        pkt[16] = 198; pkt[17] = 51; pkt[18] = 100; pkt[19] = 20;
        pkt.AsSpan(20, ihl - 20).Fill(0x01); // NOP options
        pkt[ihl] = (byte)(srcPort >> 8); pkt[ihl + 1] = (byte)srcPort;
        pkt[ihl + 2] = (byte)(dstPort >> 8); pkt[ihl + 3] = (byte)dstPort;
        return pkt;
    }

    private static readonly byte[] DnsQuerySeed = DnsWire.BuildQuery(0x1234, "phone.default.idnet", DnsWire.TypeA);

    internal static readonly FuzzSeed[] DnsSeeds =
    [
        new("a-query", 501, DnsQuerySeed),
        new("aaaa-query", 502, DnsWire.BuildQuery(0x4242, "phone.default.idnet", DnsWire.TypeAAAA)),
        new("a-answer", 503, DnsWire.BuildAnswerResponse(DnsQuerySeed, DnsWire.RcodeNoError, [(DnsWire.TypeA, 60, IPAddress.Parse("100.64.0.5"), null)])),
        new("cname-chain-answer", 504, DnsWire.BuildAnswerResponse(DnsQuerySeed, DnsWire.RcodeNoError,
        [
            (DnsWire.TypeCNAME, 60, null, "phone.default.idnet"),
            (DnsWire.TypeA, 60, IPAddress.Parse("100.64.0.5"), null),
        ])),
    ];

    internal static readonly FuzzSeed[] HandshakeSeeds =
    [
        new("golden-m1", 601, GoldenExchange.M1),
        new("golden-m2", 602, GoldenExchange.M2),
    ];

    private static byte[] Datagram(int len, byte fill)
    {
        var d = new byte[len];
        Array.Fill(d, fill);
        return d;
    }

    /// <summary>A valid data-link datagram frame: [len u16 BE][datagram].</summary>
    private static byte[] Frame(byte[] datagram)
    {
        var f = new byte[DataLinkFraming.HeaderSize + datagram.Length];
        BinaryPrimitives.WriteUInt16BigEndian(f, (ushort)datagram.Length);
        datagram.CopyTo(f, DataLinkFraming.HeaderSize);
        return f;
    }

    /// <summary>A valid data-link opening frame body prefix: [len i32 BE][body] — the shape ReadOpeningAsync reads.</summary>
    private static byte[] OpeningFrame(byte[] body)
    {
        var f = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(f, body.Length);
        body.CopyTo(f, 4);
        return f;
    }

    // ---- the per-target contract checks --------------------------------------------------------------------------

    private static readonly FuzzCheck WireTryParse = new("Wire.TryParse", input =>
    {
        if (Wire.TryParse(input, out var parsed) && !Enum.IsDefined(parsed.Type))
        {
            // The envelope contract: an unknown/retired type byte (4/5 included) must never surface a bogus
            // enum value to the switch — a true here with an undefined type IS the crash this pins.
            throw new FuzzInvariantViolation($"TryParse surfaced the undefined UdpType value for type byte {input[4]}");
        }

        return Task.CompletedTask;
    }, []);

    private static readonly FuzzCheck ControlRead = new("ControlFraming.ReadAsync",
        input => ControlFraming.ReadAsync(new MemoryStream(input), CancellationToken.None),
        [typeof(InvalidDataException)]); // the bad-length refusal is the contract; a malformed body is a skip, never a throw

    private static readonly FuzzCheck ControlDeserialize = new("ControlFraming.Deserialize", input =>
    {
        ControlFraming.Deserialize(input);
        return Task.CompletedTask;
    }, []); // the inverse of Serialize: null on garbage, never throws

    private static readonly FuzzCheck DataLinkRead = new("DataLinkFraming.ReadAsync",
        input => DataLinkFraming.ReadAsync(new MemoryStream(input), CancellationToken.None),
        [typeof(InvalidDataException)]); // zero length / truncated frame / bad length — the documented refusals

    private static readonly FuzzCheck DataLinkReadOpening = new("DataLinkFraming.ReadOpeningAsync",
        input => DataLinkFraming.ReadOpeningAsync(new MemoryStream(input), CancellationToken.None),
        []); // null on EOF or a length outside 1..MaxOpening — never throws

    // The write seam needs an EXPANDABLE stream: WriteAsync writes the u16 header + the datagram, so a
    // MemoryStream pinned at the datagram's length would throw NotSupportedException on its own capacity —
    // a seam artifact, not the product's contract (the real write target is a socket stream).
    private static readonly FuzzCheck DataLinkWrite = new("DataLinkFraming.WriteAsync",
        input => DataLinkFraming.WriteAsync(new MemoryStream(input.Length + DataLinkFraming.HeaderSize), input, CancellationToken.None),
        [typeof(ArgumentOutOfRangeException)]); // the 1..MaxDatagram length gate is the contract

    private static readonly FuzzCheck UdpOverIpv4TryParse = new("UdpOverIpv4.TryParse", input =>
    {
        UdpOverIpv4.TryParse(input, out _, out _, out _, out _);
        return Task.CompletedTask;
    }, []); // false on anything that is not IPv4/UDP; a lying length clamps, never throws

    private static readonly FuzzCheck IpV4TryFlow = new("IpV4.TryFlow", input =>
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        IpV4.TryFlow(input, out _);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated != 0)
        {
            throw new FuzzInvariantViolation($"TryFlow allocated {allocated} bytes — the per-packet path is documented allocation-free");
        }

        return Task.CompletedTask;
    }, []);

    private static readonly FuzzCheck DnsQuery = new("DnsWire.TryParseQuery", input =>
    {
        DnsWire.TryParseQuery(input, out _, out _, out _, out _);
        return Task.CompletedTask;
    }, []); // false on anything malformed — the caller drops such datagrams silently

    private static readonly FuzzCheck DnsResponse = new("DnsWire.TryParseResponse", input =>
    {
        DnsWire.TryParseResponse(input, out _, out _, out _, out _);
        return Task.CompletedTask;
    }, []);

    private static readonly FuzzCheck HandshakeRespond = new("Handshake.Respond", input =>
    {
        Handshake.Respond(input, ServerStaticPriv, GoldenEphemeralB);
        return Task.CompletedTask;
    }, [typeof(CryptographicFailure)]); // #212: the forged-input contract — one failure type, no raw CLR fault

    private static readonly FuzzCheck HandshakeComplete = new("Handshake.Complete", input =>
    {
        GoldenExchange.Pending.Complete(input);
        return Task.CompletedTask;
    }, [typeof(CryptographicFailure)]);

    // ---- the targets and the whole set ---------------------------------------------------------------------------

    internal static readonly FuzzTarget WireTarget = new("wire", [WireTryParse]);
    internal static readonly FuzzTarget ControlTarget = new("control-framing", [ControlRead, ControlDeserialize]);
    internal static readonly FuzzTarget DataLinkTarget = new("data-link-framing", [DataLinkRead, DataLinkReadOpening, DataLinkWrite]);
    internal static readonly FuzzTarget Ipv4Target = new("ipv4", [UdpOverIpv4TryParse, IpV4TryFlow]);
    internal static readonly FuzzTarget DnsTarget = new("dns", [DnsQuery, DnsResponse]);
    internal static readonly FuzzTarget HandshakeTarget = new("handshake", [HandshakeRespond, HandshakeComplete]);

    /// <summary>The parser-totality target: every false-returning entry point of the suite under one contract
    /// (no throw outside the contract) — the totality theory feeds it crafted junk shapes.</summary>
    internal static readonly FuzzTarget TotalityTarget = new("totality",
    [
        WireTryParse,
        ControlDeserialize,
        UdpOverIpv4TryParse,
        IpV4TryFlow,
        DnsQuery,
        DnsResponse,
        HandshakeRespond,
        HandshakeComplete,
    ]);

    /// <summary>Every (target, seeds) pair the suite sweeps — the determinism test walks this whole set.</summary>
    internal static readonly (FuzzTarget Target, IReadOnlyList<FuzzSeed> Seeds)[] All =
    [
        (WireTarget, WireSeeds),
        (ControlTarget, ControlSeeds),
        (DataLinkTarget, DataLinkSeeds),
        (Ipv4Target, Ipv4Seeds),
        (DnsTarget, DnsSeeds),
        (HandshakeTarget, HandshakeSeeds),
    ];
}
