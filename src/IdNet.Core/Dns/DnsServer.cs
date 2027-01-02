using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;
using IdNet.Core.Net;
using System.Text;

namespace IdNet.Core.Dns;

/// <summary>Minimal DNS wire codec — just enough for idnet's embedded resolver (plan T6): A/AAAA queries for the
/// <c>*.idnet</c> zone and their responses. No EDNS, no update, no compression in queries (resolvers don't compress
/// the question section); answer names may use compression-pointer chains up to <see cref="MaxPointerHops"/> hops.</summary>
public static class DnsWire
{
    public const ushort TypeA = 1;
    public const ushort TypeAAAA = 28;
    public const ushort TypeOPT = 41;

    public const int RcodeNoError = 0;
    public const int RcodeFormErr = 1;
    public const int RcodeNxDomain = 3;
    public const int RcodeServFail = 2;
    public const int RcodeRefused = 5;

    private const ushort FlagQR = 0x8000, FlagRD = 0x0100, FlagRA = 0x0080;
    private const int HeaderLen = 12, QuestionOffset = 12;
    private const ushort EdnsBufferSize = 4096;

    /// <summary>Loop guard for compression-pointer following in <see cref="TryReadName"/>: RFC 1035 lets a pointed-to
    /// name region contain further pointers (chains), so the only bound on following them is this hop limit.</summary>
    private const int MaxPointerHops = 4;

    /// <summary>Builds a standard A/AAAA query with EDNS(0) OPT record advertising a 4096-byte buffer: header + question + additional, RD set.</summary>
    public static byte[] BuildQuery(ushort id, string name, ushort qtype)
    {
        var nameBytes = EncodeName(name);
        // OPT pseudo-RR: NAME=root(1) TYPE=OPT(2) CLASS=UDP-size(2) TTL=ext-rcode+flags(4) RDLEN=0(2) = 11 bytes
        var pkt = new byte[HeaderLen + nameBytes.Length + 4 + 11];
        WriteU16(pkt, 0, id);
        WriteU16(pkt, 2, FlagRD);
        WriteU16(pkt, 4, 1); // qdcount
        WriteU16(pkt, 10, 1); // arcount (OPT record)
        nameBytes.CopyTo(pkt.AsSpan(HeaderLen));
        WriteU16(pkt, HeaderLen + nameBytes.Length, qtype);
        WriteU16(pkt, HeaderLen + nameBytes.Length + 2, 1); // IN class

        var optAt = HeaderLen + nameBytes.Length + 4;
        pkt[optAt] = 0; // root name
        WriteU16(pkt, optAt + 1, TypeOPT);
        WriteU16(pkt, optAt + 3, EdnsBufferSize); // UDP payload size as CLASS field
        WriteU32(pkt, optAt + 5, 0); // extended RCODE + flags (all zero)
        WriteU16(pkt, optAt + 9, 0); // RDLENGTH = 0
        return pkt;
    }

    /// <summary>Parses a query's header + first question. False on anything malformed (short packet, bad label,
    /// empty name) — callers drop such datagrams silently; there is no id to answer with.</summary>
    public static bool TryParseQuery(ReadOnlySpan<byte> data, out ushort id, out string name, out ushort qtype, out bool recursionDesired)
    {
        id = 0; name = ""; qtype = 0; recursionDesired = false;
        if (data.Length < HeaderLen + 1 + 2 + 2)
        {
            return false;
        }

        id = ReadU16(data[0..2]);
        recursionDesired = (ReadU16(data[2..4]) & FlagRD) != 0;
        if (ReadU16(data[4..6]) != 1)
        {
            return false; // exactly one question
        }

        if (!TryReadName(data, QuestionOffset, out name, out var afterName))
        {
            return false;
        }

        if (afterName + 4 > data.Length)
        {
            return false;
        }

        qtype = ReadU16(data.Slice(afterName, 2));
        return name.Length > 0;
    }

    /// <summary>Skips <paramref name="count"/> whole resource records starting at <paramref name="at"/> — the
    /// authority and additional sections (SOA, glue, EDNS OPT…) when parsing responses; we only surface answers.
    /// Owner names go through <see cref="TrySkipName"/>, so labels followed by a compression pointer, the root name
    /// and pointer chains are all walked correctly (spec #321 item 7). False on a truncated record or a bad name.</summary>
    private static bool TrySkipRecords(ReadOnlySpan<byte> data, ref int at, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (!TrySkipName(data, at, out var afterName) || afterName + 10 > data.Length)
            {
                return false;
            }

            var rdlen = ReadU16(data.Slice(afterName + 8, 2));
            at = afterName + 10 + rdlen;
            if (at > data.Length)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Validates a (possibly pointer-compressed) name without decoding it — the root name and any label
    /// bytes are accepted, unlike <see cref="TryReadName"/>, because skipped records are never surfaced. Pointers are
    /// followed under the same <see cref="MaxPointerHops"/> guard, so a cyclic or dangling name is still rejected;
    /// <paramref name="newOffset"/> is just past the name as written (after its FIRST pointer pair).</summary>
    private static bool TrySkipName(ReadOnlySpan<byte> data, int offset, out int newOffset)
    {
        newOffset = offset;
        var at = offset;
        var end = -1;
        var hops = 0;
        while (true)
        {
            if (at >= data.Length)
            {
                return false;
            }

            var len = data[at];
            if (len == 0)
            {
                newOffset = end < 0 ? at + 1 : end;
                return true;
            }

            if ((len & 0xC0) == 0xC0)
            {
                if (at + 1 >= data.Length)
                {
                    return false; // truncated pointer pair
                }

                var ptr = ((len & 0x3F) << 8) | data[at + 1];
                if (end < 0)
                {
                    end = at + 2;
                }

                if (ptr >= data.Length || ++hops > MaxPointerHops)
                {
                    return false; // dangling, cyclic or absurdly deep
                }

                at = ptr;
                continue;
            }

            if (len > 63 || at + 1 + len > data.Length)
            {
                return false; // reserved label type (0x40/0x80) or a label running off the end
            }

            at += 1 + len;
        }
    }

    /// <summary>Builds the response for a query: echoes the question, optionally one address answer (name as a
    /// 0xC00C pointer to the question), RA set. The record's type follows the query's: an A query answers an A
    /// record, an AAAA query (spec #639) an AAAA record — the caller passes the address of that family. Rcode
    /// carries NOERROR/NXDOMAIN/REFUSED.</summary>
    public static byte[] BuildResponse(ushort id, string name, ushort qtype, int rcode, bool recursionDesired, int ttl, IPAddress? aRecord)
    {
        var nameBytes = EncodeName(name);
        var hasAnswer = aRecord is not null;
        var isV6 = hasAnswer && qtype == TypeAAAA; // spec #639: the answer record's type rides the query's
        var pkt = new byte[HeaderLen + nameBytes.Length + 4 + (hasAnswer ? (isV6 ? 28 : 16) : 0)];
        WriteU16(pkt, 0, id);
        WriteU16(pkt, 2, (ushort)(FlagQR | (recursionDesired ? FlagRD : 0) | FlagRA | (rcode & 0x000F)));
        WriteU16(pkt, 4, 1); // qdcount
        WriteU16(pkt, 6, (ushort)(hasAnswer ? 1 : 0)); // ancount
        nameBytes.CopyTo(pkt.AsSpan(HeaderLen));
        WriteU16(pkt, HeaderLen + nameBytes.Length, qtype);
        WriteU16(pkt, HeaderLen + nameBytes.Length + 2, 1);

        if (aRecord is not null)
        {
            var at = HeaderLen + nameBytes.Length + 4;
            pkt[at] = 0xC0; pkt[at + 1] = 0x0C; // pointer to the question name
            WriteU16(pkt, at + 2, isV6 ? TypeAAAA : TypeA);
            WriteU16(pkt, at + 4, 1);
            WriteU32(pkt, at + 6, (uint)ttl);
            WriteU16(pkt, at + 10, (ushort)(isV6 ? 16 : 4));
            aRecord.GetAddressBytes().CopyTo(pkt.AsSpan(at + 12, isV6 ? 16 : 4));
        }
        return pkt;
    }

    /// <summary>Full answer builder for forwarded/cached responses (plan dns-doh-failover-cache): echoes the
    /// querier's exact question bytes (taken verbatim from <paramref name="query"/> — case included), then renders
    /// the answer records — any number of A / AAAA (spec #639) records and a CNAME chain — each with its own TTL. The
    /// tuple list is exactly what <see cref="TryParseResponse"/> surfaces. Record owners are re-rendered, never patched
    /// in place: the first record points at the question (0xC00C), each further CNAME is owned by the previous CNAME
    /// target (fully encoded) and the address records follow the chain. Empty <paramref name="answers"/> renders a bare
    /// NOERROR/NXDOMAIN/SERVFAIL. RD is echoed from the query, RA set, as <see cref="BuildResponse"/> does.</summary>
    public static byte[] BuildAnswerResponse(ReadOnlySpan<byte> query, int rcode, IReadOnlyList<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> answers)
    {
        if (!TryParseQuery(query, out var id, out _, out _, out var recursionDesired) ||
            !TryReadName(query, QuestionOffset, out _, out var afterName) || afterName + 4 > query.Length)
        {
            throw new ArgumentException("not a parseable DNS query", nameof(query));
        }

        var question = query.Slice(QuestionOffset, afterName + 4 - QuestionOffset);
        var total = HeaderLen + question.Length;
        string? chainOwner = null; // last CNAME target; null = records are owned by the question pointer
        foreach (var a in answers)
        {
            var rdataLen = a.Type switch
            {
                TypeA when a.A is not null => 4,
                TypeAAAA when a.A is not null => 16, // spec #639: a forwarded AAAA answer re-renders like its A twin
                TypeCNAME when a.CnameTarget is { } t => EncodeName(t).Length,
                _ => throw new ArgumentException($"unsupported answer entry (type {a.Type} or missing data)", nameof(answers)),
            };
            total += (chainOwner is null ? 2 : EncodeName(chainOwner).Length) + 10 + rdataLen;
            if (a.Type == TypeCNAME)
            {
                chainOwner = a.CnameTarget;
            }
        }

        var pkt = new byte[total];
        WriteU16(pkt, 0, id);
        WriteU16(pkt, 2, (ushort)(FlagQR | (recursionDesired ? FlagRD : 0) | FlagRA | (rcode & 0x000F)));
        WriteU16(pkt, 4, 1); // qdcount
        WriteU16(pkt, 6, (ushort)answers.Count); // ancount
        question.CopyTo(pkt.AsSpan(HeaderLen));

        var at = HeaderLen + question.Length;
        chainOwner = null;
        foreach (var a in answers)
        {
            if (chainOwner is null)
            {
                pkt[at] = 0xC0; pkt[at + 1] = 0x0C; // pointer to the question name
                at += 2;
            }
            else
            {
                var owner = EncodeName(chainOwner);
                owner.CopyTo(pkt.AsSpan(at));
                at += owner.Length;
            }

            WriteU16(pkt, at, a.Type);
            WriteU16(pkt, at + 2, 1); // IN class
            WriteU32(pkt, at + 4, (uint)a.Ttl);
            if (a.Type is TypeA or TypeAAAA) // spec #639: both address families render the same way, each over its own rdata length
            {
                var rdata = a.A!.GetAddressBytes();
                WriteU16(pkt, at + 8, (ushort)rdata.Length);
                rdata.CopyTo(pkt.AsSpan(at + 10));
                at += 10 + rdata.Length;
            }
            else
            {
                var target = EncodeName(a.CnameTarget!);
                WriteU16(pkt, at + 8, (ushort)target.Length);
                target.CopyTo(pkt.AsSpan(at + 10));
                at += 10 + target.Length;
                chainOwner = a.CnameTarget;
            }
        }
        return pkt;
    }

    public const ushort TypeCNAME = 5;

    /// <summary>Parses a response header + answer section. A, AAAA (spec #639) and CNAME records are surfaced; other
    /// types are skipped. CNAME targets are returned as <see cref="CnameTarget"/> so callers can follow the chain to an
    /// A record. <paramref name="answers"/> is empty on NOERROR-without-data and on errors.
    /// <paramref name="questionName"/> is the name from the echoed question section — the domain the answers
    /// belong to (what the client's DNS observer maps to the answered IPs; empty when unparseable).</summary>
    public static bool TryParseResponse(ReadOnlySpan<byte> data, out ushort id, out int rcode, out string questionName, out List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> answers)
    {
        id = 0; rcode = -1; questionName = ""; answers = [];
        if (data.Length < HeaderLen)
        {
            return false;
        }

        id = ReadU16(data[0..2]);
        if ((ReadU16(data[2..4]) & FlagQR) == 0)
        {
            return false;
        }

        rcode = ReadU16(data[2..4]) & 0x000F;
        var ancount = ReadU16(data[6..8]);
        var nscount = ReadU16(data[8..10]);
        var arcount = ReadU16(data[10..12]);
        if (!TryReadName(data, QuestionOffset, out questionName, out var afterName))
        {
            return false;
        }

        var at = afterName + 4; // skip the question's type+class
        for (int i = 0; i < ancount; i++)
        {
            if (!TryReadName(data, at, out _, out var r))
            {
                return false;
            }

            if (r + 10 > data.Length)
            {
                return false; // RR header truncated (e.g. a trailing 0xC00C pointer with no fixed part) — the slice reads below would throw (spec #278; cf. the additional-section guard)
            }

            var type = ReadU16(data.Slice(r, 2));
            var ttl = (int)ReadU32(data.Slice(r + 4, 4));
            var rdlen = ReadU16(data.Slice(r + 8, 2));
            if (r + 10 + rdlen > data.Length)
            {
                return false;
            }

            if (type == TypeA && rdlen == 4)
            {
                var ip = new byte[4];
                data.Slice(r + 10, 4).CopyTo(ip);
                answers.Add((TypeA, ttl, new IPAddress(ip), null));
            }
            else if (type == TypeAAAA && rdlen == 16) // spec #639: AAAA answers surface beside A — the resolver's zone path and the tests read them off the same list
            {
                var ip = new byte[16];
                data.Slice(r + 10, 16).CopyTo(ip);
                answers.Add((TypeAAAA, ttl, new IPAddress(ip), null));
            }
            else if (type == TypeCNAME && rdlen > 0)
            {
                if (TryReadName(data, r + 10, out var cname, out _) && cname.Length > 0)
                {
                    answers.Add((TypeCNAME, ttl, null, cname));
                }
            }
            at = r + 10 + rdlen;
        }
        // The authority section sits between answers and additionals (RFC 1035 §4.1) — skip it first, then the
        // additionals: both are walked only to prove the message is whole.
        return TrySkipRecords(data, ref at, nscount) && TrySkipRecords(data, ref at, arcount);
    }

    // ---- name (de)serialization -----------------------------------------------------------

    private static byte[] EncodeName(string name)
    {
        name = name.TrimEnd('.');
        var labels = name.Split('.');
        var total = 1;
        foreach (var l in labels)
        {
            if (l.Length is 0 or > 63)
            {
                throw new ArgumentException($"bad DNS label in '{name}'");
            }

            total += 1 + l.Length;
        }
        var bytes = new byte[total];
        var at = 0;
        foreach (var l in labels)
        {
            bytes[at++] = (byte)l.Length;
            Encoding.ASCII.GetBytes(l, 0, l.Length, bytes, at);
            at += l.Length;
        }
        bytes[at] = 0; // root
        return bytes;
    }

    /// <summary>Reads a (possibly pointer-compressed) domain name. A label-length byte &gt;= 0xC0 is a compression
    /// pointer — followed, and chains of pointers are legal (RFC 1035 §4.1.4), bounded by the <see cref="MaxPointerHops"/>
    /// hop guard against cycles; on success <paramref name="newOffset"/> points just past the name as written (after
    /// the FIRST pointer pair, not into the pointed-to section), so callers can keep scanning.</summary>
    private static bool TryReadName(ReadOnlySpan<byte> data, int offset, out string name, out int newOffset)
    {
        name = "";
        newOffset = offset; // defensive: valid value even on failure paths
        var sb = new StringBuilder();
        var at = offset;
        var end = -1; // position just past the name as written; set when the first pointer is followed
        var hops = 0;
        while (true)
        {
            if (at >= data.Length)
            {
                return false;
            }

            var len = data[at];
            if (len == 0)
            {
                if (end < 0)
                {
                    end = at + 1;
                }

                break;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (at + 1 >= data.Length)
                {
                    return false; // truncated pointer pair
                }

                var ptr = ((len & 0x3F) << 8) | data[at + 1];
                if (ptr >= data.Length)
                {
                    return false;
                }

                if (end < 0)
                {
                    end = at + 2; // scan resumes after the FIRST pointer pair — further pointers in the chain don't move it
                }

                at = ptr;
                if (++hops > MaxPointerHops)
                {
                    return false; // cycle or absurdly deep chain
                }

                continue;
            }
            if (len > 63 || at + 1 + len > data.Length)
            {
                return false;
            }

            for (var i = 0; i < len; i++)
            {
                if (data[at + 1 + i] > 127)
                {
                    return false; // non-ASCII label — not a plain name we serve
                }
            }

            sb.Append(sb.Length > 0 ? "." : "").Append(Encoding.ASCII.GetString(data.Slice(at + 1, len)));
            at += 1 + len;
            if (sb.Length > 255)
            {
                return false;
            }
        }
        newOffset = end;
        name = sb.ToString();
        return name.Length > 0;
    }

    private static ushort ReadU16(ReadOnlySpan<byte> d) => (ushort)((d[0] << 8) | d[1]);
    private static uint ReadU32(ReadOnlySpan<byte> d) => (uint)((d[0] << 24) | (d[1] << 16) | (d[2] << 8) | d[3]);
    private static void WriteU16(byte[] d, int at, ushort v) { d[at] = (byte)(v >> 8); d[at + 1] = (byte)v; }
    private static void WriteU32(byte[] d, int at, uint v) { d[at] = (byte)(v >> 24); d[at + 1] = (byte)(v >> 16); d[at + 2] = (byte)(v >> 8); d[at + 3] = (byte)v; }
}

/// <summary>The embedded DNS resolver for the mesh (plan T6): answers <c>&lt;device&gt;.&lt;network&gt;.idnet</c>
/// A- and AAAA-queries (spec #639) from the live member directory, so mesh nodes reach each other by name in both
/// overlay families. With a DoH client attached
/// (plan dns-over-https) queries outside <c>*.idnet</c> are forwarded over HTTPS to the provider; without one the
/// old REFUSED behaviour is preserved — and a DoH failure is SERVFAIL, never plaintext :53 on the WAN
/// (plan dns-two-mode-unification: the plain-upstream forwarding paths died with the gateway modes). The desktop
/// client runs one bound to loopback per session. Device names are matched
/// through <see cref="NormalizeName"/>, the same normalization the server applies at registration, so a hostname
/// like "Alice Laptop" resolves as "alice-laptop". TTL is short on purpose: overlay IPs are leases and move on
/// re-registration.</summary>
public sealed class DnsServer : IAsyncDisposable
{
    /// <summary>The zone this server is authoritative for: <c>&lt;device&gt;.&lt;network&gt;.idnet</c>.</summary>
    public const string Zone = "idnet";

    /// <summary>Answer TTL in seconds. Short because a member's overlay IP can be re-allocated to someone else
    /// right after it leaves; long because re-resolving on every lookup is pointless.</summary>
    public const int TtlSeconds = 5;

    /// <summary>What foreign-name queries get: <see cref="Doh"/> forwards them through the attached
    /// <see cref="DnsForwarder"/> (ordered providers + breaker + cache — plan dns-doh-failover-cache),
    /// <see cref="Direct"/> (the default) answers the zone only and REFUSES everything else.</summary>
    public enum ForwardMode { Direct, Doh }

    private readonly IDeviceDirectory _directory;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string>? _diag;
    private readonly DiagThrottle _diagThrottle = new(); // repeatable failure lines: 1 per 30 s per kind, `(+N suppressed)`
    private int _started;

    // Spec #725: the dedicated receive thread Start() spawns — kept in a field so DisposeAsync can wake the loop
    // and join it on a bounded wait before disposing the socket (a blocked synchronous receive is not interrupted
    // by cancellation or by socket disposal on every host — macOS parks it and UdpClient.Dispose spins on it).
    private Thread? _receiveThread;

    // Spec #725: DisposeAsync runs at most once — a second call is a no-op, so the wake-up datagram and the
    // bounded join never repeat against an already-disposed socket (idempotency stays).
    private int _disposed;

    // Spec #725: how long DisposeAsync waits for the receive loop to exit after cancel + wake-up datagram before
    // disposing the socket under it — bounded, so dispose can never hang again (AC: ~2 s).
    private static readonly TimeSpan ReceiveJoinBudget = TimeSpan.FromSeconds(2);

    // Bounded concurrency (plan exit-node-domain-rules): over the bound a datagram is dropped rather than queued.
    // A FIELD, not a loop-local (spec #619 item 1): the receive loop runs on its own dedicated thread now, and the
    // drop tally below is observable from there — the management plane and the hang watchdog read it without a pool
    // thread ever having to run.
    private readonly DnsInFlightLimiter _inFlight = new();

    private readonly ForwardMode _forwardMode;
    private readonly DnsForwarder? _forwarder;
    private readonly Action<string, IReadOnlyList<IPAddress>, int>? _onForwardedAnswer;

    // Query accounting for the admin status block (plan server-controlled-dns): the hot path increments, the
    // management plane samples via <see cref="Counters"/>. REFUSED (no upstreams configured) is an intentional
    // policy answer, not a failure — only SERVFAIL counts toward Failed.
    private long _queries, _answeredLocal, _forwarded, _failed;

    // Faults of the receive loop that are NOT cancellation/disposal (plan #171): canonically Windows raising
    // SocketException 10054 on the socket after an ICMP port-unreachable answered a vanished client port. The loop
    // survives them now — this counter makes surviving them visible (stats frame + diagnostic report).
    private long _receiveErrors;

    // Spec #619 item 1: datagrams READ from the socket — the receive loop's own progress counter, incremented on
    // the dedicated receive thread before any handler is dispatched. Under thread-pool starvation it keeps growing
    // while the handler-side counters below are frozen: the drain-vs-serve distinction the starvation acceptance
    // and the hang watchdog need.
    private long _received;

    /// <summary>Test seam (plan #171): when set, each receive-loop iteration runs this instead of the real
    /// <see cref="UdpClient.ReceiveAsync"/> — a test throws once, nulls it out, and proves the loop kept listening.
    /// The loop runs on its dedicated thread and blocks on the returned task (spec #619 item 1), so the seam's task
    /// must complete or throw promptly — a test that parks it parks the loop.</summary>
    internal Func<CancellationToken, Task<UdpReceiveResult>>? ReceiveSeam { get; set; }

    /// <summary>Actual bound port (the real value when constructed with port 0 — tests use that).</summary>
    public int Port { get; }

    /// <summary>Query counters since start: <see cref="Queries"/> = parsed queries received,
    /// <see cref="AnsweredLocal"/> = answered from the <c>*.idnet</c> zone (hits and NXDOMAIN alike),
    /// <see cref="Forwarded"/> = successfully forwarded to an upstream, <see cref="Failed"/> = answered SERVFAIL
    /// (every forward attempt failed), <see cref="ReceiveErrors"/> = receive-loop faults the loop swallowed
    /// (plan #171 — non-zero + a live session means the loop kept listening through them).
    /// Read any time; written from the resolver thread.</summary>
    public (long Queries, long AnsweredLocal, long Forwarded, long Failed, long CacheHits, long StaleHits, long ReceiveErrors) Counters =>
        (Interlocked.Read(ref _queries), Interlocked.Read(ref _answeredLocal), Interlocked.Read(ref _forwarded), Interlocked.Read(ref _failed),
         _forwarder?.CacheHits ?? 0, _forwarder?.StaleHits ?? 0, Interlocked.Read(ref _receiveErrors)); // plan dns-doh-failover-cache: cache hits never reach Forwarded — they ride these

    /// <summary>Datagrams read from the socket (spec #619 item 1) — the dedicated receive thread's own progress:
    /// grows even when the thread pool is starved and not one handler runs, which is exactly how "the socket keeps
    /// draining" is told apart from "the resolver is answering". Read any time.</summary>
    public long Received => Interlocked.Read(ref _received);

    /// <summary>Queries dropped at the in-flight bound (spec #619 item 1): datagrams discarded WITHOUT a handler —
    /// the cheap, counted drop every querier's retry covers — while all <see cref="DnsInFlightLimiter.DefaultMax"/>
    /// slots are taken. Read any time; written from the receive thread.</summary>
    public long DroppedAtBound => _inFlight.Dropped;

    /// <param name="directory">Live name→IP source: the CoordinationServer itself (or InMemoryNetworkRegistry in tests).</param>
    /// <param name="port">UDP port to bind (0 = ephemeral). Port 53 needs root — a non-privileged serve picks a
    /// high port and the client points its resolver at host:port.</param>
    /// <param name="forwardMode">Doh forwards foreign names over the attached client; Direct (default) is zone-only.</param>
    /// <param name="forwarder">The shared DoH forwarder (plan dns-doh-failover-cache) — required for
    /// <see cref="ForwardMode.Doh"/>; this server disposes it on <see cref="DisposeAsync"/>. Cache hits
    /// short-circuit inside the forwarder, and they feed <paramref name="onForwardedAnswer"/> too.</param>
    /// <param name="bind">Interface to listen on (null = any). Clients pass loopback so the local resolver is not
    /// reachable from the LAN; the server keeps the default.</param>
    /// <param name="onForwardedAnswer">Optional observer for successful DoH forwards that carry A records: question name,
    /// answered IPs and their TTL in seconds (plan exit-node-domain-rules — feeds the host's IP→domain map). Zone answers
    /// and NXDOMAIN/SERVFAIL never fire it. Null = no observation.</param>
    /// <param name="reuseAddress">Bind the listening socket with SO_REUSEADDR (plan windows-exit-rules-dns-observation):
    /// lets the resolver share a port with a wildcard holder that did not exclude reuse (ICS' svchost on 0.0.0.0:53) —
    /// Windows delivers each datagram to the most specific match, so our loopback bind wins. Must only be set when
    /// <see cref="WinResolverBind.Select"/> picked the reuse step: the option changes bind-conflict semantics, and
    /// every other caller keeps the default exclusive-of-conflicts shape.</param>
    /// <param name="socketTuner">Test seam (plan #171): invoked with the bound listening socket in both construction
    /// shapes, before the platform tuning — pins that every bind goes through it.</param>
    public DnsServer(IDeviceDirectory directory, int port = 53, Action<string>? diag = null,
        ForwardMode forwardMode = ForwardMode.Direct, DnsForwarder? forwarder = null, IPAddress? bind = null,
        Action<string, IReadOnlyList<IPAddress>, int>? onForwardedAnswer = null, bool reuseAddress = false,
        Action<Socket>? socketTuner = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _diag = diag;
        _forwardMode = forwardMode;
        _forwarder = forwarder;
        _onForwardedAnswer = onForwardedAnswer;
        if (forwardMode == ForwardMode.Doh && forwarder is null)
        {
            throw new ArgumentNullException(nameof(forwarder), "ForwardMode.Doh needs a DnsForwarder");
        }

        if (reuseAddress)
        {
            // SO_REUSEADDR must be set BEFORE the bind — the UdpClient(IPEndPoint) ctor binds immediately, so the reuse
            // shape goes through the unbound ctor + an explicit Bind (ExclusiveAddressUse defaults to false, so no
            // option conflict). WinResolverBind's reuse probe binds exactly this way — same recipe, faithful answer.
            var udp = new UdpClient((bind ?? IPAddress.Any).AddressFamily);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(bind ?? IPAddress.Any, port));
            _udp = udp;
        }
        else
        {
            _udp = new UdpClient(new IPEndPoint(bind ?? IPAddress.Any, port));
        }

        Port = ((IPEndPoint)_udp.Client.LocalEndPoint!)!.Port;

        // Both branches converge here: hand the bound socket to the seam, then apply the platform tuning.
        socketTuner?.Invoke(_udp.Client);
        if (OperatingSystem.IsWindows())
        {
            // Plan #171 root cause: by default Windows delivers an ICMP port-unreachable (raised when our reply
            // lands on an already-closed client port — routine once a forward is slower than the client's retry) as
            // WSAECONNRESET on the socket's NEXT operation. SIO_UDP_CONNRESET off makes the socket ignore them
            // instead — the loop's catch-all stays the safety net, not the mechanism. .NET exposes no enum member for
            // the control code (the runtime never disables it itself), so it goes raw. Best effort: a tuning failure
            // must never fail the bind.
            try { _udp.Client.IOControl(SioUdpConnReset, [0, 0, 0, 0], null); }
            catch (Exception e)
            {
                // Spec #434: the pre-fix shape swallowed the failure behind an empty catch, so a refused tuning was
                // invisible — one line makes it visible; the bind still never fails because of tuning (the #171 loop
                // survives the faults anyway, they just stop being prevented).
                _diag?.Invoke($"dns: could not disable SIO_UDP_CONNRESET on the resolver socket: {e.Message} — receive faults stay possible");
            }
        }
    }

    /// <summary><c>SIO_UDP_CONNRESET</c> — <c>_WSAIOW(IOC_VENDOR, 12)</c> = <c>IOC_IN (0x80000000) | IOC_VENDOR
    /// (0x18000000) | 12</c> = <c>0x9800000C</c> (spec #434: the pre-fix <c>0x98000018</c> is <c>_WSAIOW(IOC_VENDOR,
    /// 24)</c>, a different code — Windows rejected the call and the catch swallowed it, so the tuning never applied).
    /// <see cref="IOControlCode"/> has no member for it; the 4-byte BOOL input <c>FALSE</c> (<c>[0, 0, 0, 0]</c>)
    /// disables the ConnectionReset surfacing of ICMP port-unreachables on Windows datagram sockets.</summary>
    internal const int SioUdpConnReset = unchecked((int)0x9800000C);

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        // Spec #619 item 1: the receive loop runs on a DEDICATED background thread, not a pool continuation — the
        // process-wide thread-pool starvation this hardens against freezes pool continuations, and a frozen loop
        // lets the kernel backlog grow until LAN DNS dies (the field evidence: a 213 KB Recv-Q on the resolver
        // socket). This thread blocks on the socket itself and keeps draining/dropping (counted) under ANY pool
        // state; the handlers stay on the pool under the in-flight limiter, where the bound already drops over it.
        var thread = new Thread(() => ReceiveLoop(_cts.Token))
        {
            IsBackground = true,
            Name = "idnet-dns-receive",
        };
        _receiveThread = thread; // spec #725: DisposeAsync wakes and joins it — a local would leave it unjoinable
        thread.Start();
    }

    /// <summary>Turns a raw device name (hostname, invite name, query label) into the canonical directory form:
    /// lowercase, runs of non-alphanumerics collapsed to single hyphens, trimmed, capped at a DNS label (63).
    /// Empty result = nothing usable (the server then falls back to a node-id derived name at registration).</summary>
    public static string NormalizeName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "";
        }

        var sb = new StringBuilder(name.Length);
        foreach (var c in name.ToLowerInvariant())
        {
            if ((c is >= 'a' and <= 'z') || (c is >= '0' and <= '9'))
            {
                sb.Append(c);
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }
        }
        var s = sb.ToString().Trim('-');
        if (s.Length > 63)
        {
            s = s[..63].Trim('-');
        }

        return s;
    }

    /// <summary>True when <paramref name="name"/> (as parsed: no trailing dot) is the zone apex or a name under it —
    /// on a label boundary, so <c>foo.rapidnet</c> and <c>corpidnet</c> are foreign names (spec #321 item 6).
    /// Case-insensitive per DNS. Shared with <see cref="TunDnsResponder"/>.</summary>
    internal static bool IsInZone(string name) =>
        name.Equals(Zone, StringComparison.OrdinalIgnoreCase)
        || (name.Length > Zone.Length && name[^(Zone.Length + 1)] == '.' && name.EndsWith(Zone, StringComparison.OrdinalIgnoreCase));

    /// <summary>The receive loop — runs on the DEDICATED thread <see cref="Start"/> spawns (spec #619 item 1), so
    /// no thread-pool thread is ever in the drain path: each iteration blocks THIS thread on the socket with a
    /// SYNCHRONOUS receive (<see cref="ReceiveSync"/> — an async receive's completion needs a pool thread to be
    /// delivered, which is exactly what starvation removes), counts the datagram, and hands the handler to the
    /// in-flight limiter, which dispatches it on the pool and drops it (counted) when all slots are taken. A fault
    /// in the loop is swallowed loudly and the loop keeps listening (plan #171); cancellation/disposal ends it.</summary>
    private void ReceiveLoop(CancellationToken ct)
    {
        var consecutiveFaults = 0;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try
            {
                // The seam is re-read every iteration: a test arms it, throws once, clears it — the loop falls back
                // to the real socket as if nothing had happened (plan #171).
                var seam = ReceiveSeam;
                r = seam is not null
                    ? seam(ct).GetAwaiter().GetResult()
                    : ReceiveSync();
                consecutiveFaults = 0;
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception) when (ct.IsCancellationRequested) { break; } // shutdown surfacing as a socket error — not a fault
            catch (Exception e)
            {
                // Plan #171: an unexpected receive fault (Windows 10054 on ICMP-rejected sockets is the canonical one)
                // used to escape into the unobserved Task.Run and silently END the loop — the socket kept its bind,
                // nothing ever answered again. Swallow loudly, keep listening; back off 50 ms while faults repeat so a
                // fatally ill socket cannot hot-spin the core.
                Interlocked.Increment(ref _receiveErrors);
                consecutiveFaults++;
                _diagThrottle.Log(_diag, "dns-receive", $"dns: resolver receive error: {e.Message} (loop continues, #{consecutiveFaults} in a row)");
                if (consecutiveFaults > 1)
                {
                    Thread.Sleep(50); // the dedicated receive thread — a backoff sleep here costs the pool nothing
                }

                continue;
            }

            // Spec #725: a datagram received AFTER cancellation — the wake-up datagram DisposeAsync sends to unblock
            // this thread, or one that raced the cancel — is dropped silently: no counter, no handler, no log. The
            // check sits BEFORE the _received increment and the dispatch for exactly that reason.
            if (ct.IsCancellationRequested)
            {
                break;
            }

            // Spec #619 item 1: the loop's own progress — counted HERE, on this thread, before any handler: a
            // starved pool freezes the counters below but never this one, so the backlog cannot grow unseen.
            Interlocked.Increment(ref _received);

            // At the bound the datagram is dropped rather than queued unboundedly — DNS clients retry.
            _inFlight.TryRun(() => HandleAsync(r), _ => _diagThrottle.Log(_diag, "dns-handle", "dns: failed to handle a query"));
        }
    }

    /// <summary>One SYNCHRONOUS blocking receive — the drain that must survive pool starvation (spec #619 item 1):
    /// an async <see cref="UdpClient.ReceiveAsync"/> completion needs a thread-pool thread to be DELIVERED (verified
    /// empirically: with every worker blocked, the async receive never completed — the dedicated thread woke only
    /// when a worker was released), so the loop blocks the kernel call itself instead: a datagram wakes this thread
    /// under ANY pool state. Cancellation does NOT reach this blocked call on its own, and disposing the socket is
    /// NOT a reliable wake either: Linux/Windows end a blocked <c>recvfrom</c> with an error when the socket closes,
    /// but macOS leaves it parked and <c>UdpClient.Dispose</c> spins on it (spec #725). <see cref="DisposeAsync"/>
    /// therefore cancels, sends ONE wake-up datagram to the server's own bound endpoint (this receive returns on
    /// it), and joins the loop thread on a bounded wait before disposing the socket; the loop's post-receive token
    /// check drops that datagram silently.</summary>
    private UdpReceiveResult ReceiveSync()
    {
        var remote = _udp.Client.AddressFamily == AddressFamily.InterNetwork
            ? new IPEndPoint(IPAddress.Any, 0)   // any-address endpoint of the socket's family — filled with the sender
            : new IPEndPoint(IPAddress.IPv6Any, 0);
        var bytes = _udp.Receive(ref remote);
        return new UdpReceiveResult(bytes, remote);
    }

    private async Task HandleAsync(UdpReceiveResult r)
    {
        if (!DnsWire.TryParseQuery(r.Buffer, out var id, out var name, out var qtype, out var rd))
        {
            _diagThrottle.Log(_diag, "dns-malformed", $"dns: dropped malformed query from {r.RemoteEndPoint}");
            return;
        }

        var answered = await AnswerAsync(r.Buffer, id, name, qtype, rd).ConfigureAwait(false);
        try { await _udp.SendAsync(answered.Reply, r.RemoteEndPoint).ConfigureAwait(false); }
        catch (SocketException) { /* responder vanished between receive and send — nothing to do */ }
    }

    /// <summary>The in-process twin of a UDP query (spec #300 route trace): builds an A query for
    /// <paramref name="name"/> and runs it through the very path <see cref="HandleAsync"/> runs — zone first, then
    /// the forwarder, then the observation sink (<c>onForwardedAnswer</c>), counters included — so the name→IP
    /// mapping is recorded exactly as for a browser's lookup, and reports who answered. A zone-only resolver (no
    /// forwarder) answers a foreign name with <see cref="DnsResolution.None"/> and an explanatory error: the caller
    /// resolves through the OS instead. SERVFAIL (exhausted chain), NXDOMAIN and an unqueryable name come back with
    /// <see cref="DnsResolution.Error"/> set and no addresses. Cancelling <paramref name="ct"/> abandons the wait
    /// (<see cref="OperationCanceledException"/>); the forward itself runs to completion and still fills the cache.</summary>
    public async Task<DnsResolution> ResolveAsync(string name, CancellationToken ct)
    {
        byte[] query;
        try
        {
            query = DnsWire.BuildQuery((ushort)Random.Shared.Next(ushort.MaxValue + 1), name, DnsWire.TypeA);
        }
        catch (ArgumentException e)
        {
            return new DnsResolution(DnsResolution.None, null, false, [], $"'{name}' is not a resolvable name: {e.Message}");
        }

        if (!DnsWire.TryParseQuery(query, out var id, out var parsed, out var qtype, out var rd))
        {
            return new DnsResolution(DnsResolution.None, null, false, [], $"'{name}' is not a resolvable name");
        }

        var answered = await AnswerAsync(query, id, parsed, qtype, rd).WaitAsync(ct).ConfigureAwait(false);
        if (answered.Failure is { } failure)
        {
            return new DnsResolution(answered.Resolver, null, false, [], failure);
        }

        if (!DnsWire.TryParseResponse(answered.Reply, out _, out var rcode, out _, out var answers))
        {
            return new DnsResolution(answered.Resolver, answered.AnsweredBy, answered.FromCache, [], "the answer could not be parsed");
        }

        if (rcode != DnsWire.RcodeNoError)
        {
            var why = rcode switch
            {
                DnsWire.RcodeNxDomain => "no such name (NXDOMAIN)",
                DnsWire.RcodeServFail => "the resolver failed (SERVFAIL)",
                DnsWire.RcodeRefused => "the resolver refused the query (REFUSED)",
                _ => $"the resolver answered rcode {rcode}",
            };
            return new DnsResolution(answered.Resolver, answered.AnsweredBy, answered.FromCache, [], why);
        }

        var addresses = new List<IPAddress>();
        foreach (var a in answers)
        {
            if (a.Type == DnsWire.TypeA && a.A is { } ip)
            {
                addresses.Add(ip);
            }
        }

        return new DnsResolution(answered.Resolver, answered.AnsweredBy, answered.FromCache, addresses, null);
    }

    /// <summary>One answered query and where it came from: the reply bytes to send, the source
    /// (<see cref="DnsResolution.Resolver"/> vocabulary), the forwarder entry and cache flag, and — when no upstream
    /// answer exists — why (the reply is then the SERVFAIL/REFUSED the querier gets).</summary>
    private readonly record struct Answered(byte[] Reply, string Resolver, string? AnsweredBy, bool FromCache, string? Failure);

    /// <summary>The query path shared by the UDP handler and <see cref="ResolveAsync"/>: count the query, answer
    /// <c>*.idnet</c> from the directory, forward everything else (feeding the observation sink on success) or
    /// REFUSE it when zone-only. One path, so a trace's lookup is indistinguishable from a client's.</summary>
    private async Task<Answered> AnswerAsync(byte[] query, ushort id, string name, ushort qtype, bool rd)
    {
        Interlocked.Increment(ref _queries);

        byte[] reply;
        if (!IsInZone(name))
        {
            if (_forwardMode == ForwardMode.Doh)
            {
                var (forwarded, answeredBy, fromCache) = await ForwardQueryAsync(query).ConfigureAwait(false);
                if (forwarded is not null)
                {
                    Interlocked.Increment(ref _forwarded);
                    NoteForwardedAnswer(name, forwarded); // plan exit-node-domain-rules: feed the host's IP→domain map
                    return new Answered(forwarded, DnsResolution.Forwarder, answeredBy, fromCache, null);
                }
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeServFail, rd, 0, null);
                if (_cts.IsCancellationRequested) // a resolver restart is not an upstream failure — don't poison the counters (or log noise) mid-teardown
                {
                    return new Answered(reply, DnsResolution.Forwarder, null, false, "the resolver is stopping (SERVFAIL)");
                }

                Interlocked.Increment(ref _failed);
                _diagThrottle.Log(_diag, "dns-upstream-failed", $"dns: {name} -> upstream failed, SERVFAIL");
                return new Answered(reply, DnsResolution.Forwarder, null, false, "every forwarder entry failed (SERVFAIL)");
            }

            reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeRefused, rd, 0, null);
            return new Answered(reply, DnsResolution.None, null, false,
                "this resolver answers *.idnet only (no forwarder) — the name resolves through the OS resolver");
        }
        else
        {
            // "<name…>.<network>.idnet" — the last label before the zone is the (single) network id, everything
            // before it is the (possibly dotted) device name. Both are case-insensitive per DNS.
            var rest = name[..^Zone.Length].TrimEnd('.').ToLowerInvariant(); // the slice leaves the separator dot behind
            var dot = rest.LastIndexOf('.');
            var namePart = dot > 0 ? rest[..dot] : "";
            var norm = NormalizeName(namePart);

            IPAddress? ip = null;
            IPAddress? ip6 = null; // spec #639: the member's /128 overlay IPv6 — the AAAA half of the same directory walk
            if (norm.Length > 0)
            {
                TryResolveIt(norm, out ip);
                TryResolveItV6(norm, out ip6);
            }

            Interlocked.Increment(ref _answeredLocal); // a zone answer either way — the operator wants to see the zone is being used
            if (ip is null && ip6 is null)
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNxDomain, rd, 0, null);
            }
            else if (qtype == DnsWire.TypeA && ip is not null)
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, TtlSeconds, ip);
            }
            else if (qtype == DnsWire.TypeAAAA && ip6 is not null)
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, TtlSeconds, ip6); // spec #639: the AAAA record rides the directory's v6 half
            }
            else
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 0, null); // the name resolves in the other family, or is neither A nor AAAA: NODATA
            }

            return new Answered(reply, DnsResolution.MeshDirectory, null, false, null);
        }
    }

    /// <summary>Fires the host's IP→domain observer with one successful forward that carries A records — zone answers and
    /// NXDOMAIN/SERVFAIL never fire it (plan exit-node-domain-rules). The TTL is the longest of the answered A records.
    /// Best effort: an observer fault must not break reply delivery.</summary>
    private void NoteForwardedAnswer(string name, byte[] response)
    {
        if (_onForwardedAnswer is null)
        {
            return;
        }

        try
        {
            if (!DnsWire.TryParseResponse(response, out _, out var rcode, out _, out var answers))
            {
                return;
            }

            if (rcode != DnsWire.RcodeNoError)
            {
                return; // NXDOMAIN/SERVFAIL carry no usable A data
            }

            List<IPAddress>? ips = null;
            var ttl = 0;
            foreach (var a in answers)
            {
                if (a.Type == DnsWire.TypeA && a.A is { } ip)
                {
                    (ips ??= []).Add(ip);
                    ttl = Math.Max(ttl, a.Ttl); // the mapping lives as long as its longest-lived answer
                }
            }

            if (ips is not null)
            {
                _onForwardedAnswer(name, [.. ips], ttl);
            }
        }
        catch { /* observer fault — reply delivery goes on */ }
    }

    /// <summary>Forward a raw DNS query to the shared forwarder (the only forwarding path — plan
    /// dns-two-mode-unification + dns-doh-failover-cache). Returns null when the whole provider list fails —
    /// caller maps that to SERVFAIL, never a plaintext :53 fallback. Carries the forwarder's provenance (answering
    /// entry, cache hit) for <see cref="ResolveAsync"/>; the UDP handler ignores it.</summary>
    private async Task<(byte[]? Answer, string? AnsweredBy, bool FromCache)> ForwardQueryAsync(byte[] query)
    {
        if (_forwardMode == ForwardMode.Doh && _forwarder is not null)
        {
            try
            {
                var viaDoh = await _forwarder.ForwardTracedAsync(query).ConfigureAwait(false);
                if (viaDoh.Answer is not null)
                {
                    return viaDoh;
                }
            }
            catch (Exception ex) { _diagThrottle.Log(_diag, "dns-doh-forward", $"dns: DoH forward failed: {ex.Message}"); }
            // No plain upstreams anywhere since the gateway modes died (plan dns-two-mode-unification):
            // a provider failure is a SERVFAIL, never a plaintext leak.
            _diagThrottle.Log(_diag, "dns-doh-servfail", "dns: DoH failed — no plain upstreams configured, answering SERVFAIL");
        }

        return (null, null, false);
    }

    private bool TryResolveIt(string normalizedDeviceName, out IPAddress? ip)
    {
        ip = null;
        try
        {
            if (_directory.TryResolve(normalizedDeviceName, out var s) && s is not null
                && IPAddress.TryParse(s, out var parsed))
            {
                ip = parsed;
                return true;
            }
        }
        catch { /* a broken directory must not take the resolver down */ }
        return false;
    }

    /// <summary>Spec #639: the v6 twin of <see cref="TryResolveIt"/> — the directory's /128 overlay IPv6 for the
    /// zone's AAAA answers. Same fault tolerance: a broken directory answers nothing, never takes the resolver down.</summary>
    private bool TryResolveItV6(string normalizedDeviceName, out IPAddress? ip6)
    {
        ip6 = null;
        try
        {
            if (_directory.TryResolveIpv6(normalizedDeviceName, out var s) && s is not null
                && IPAddress.TryParse(s, out var parsed))
            {
                ip6 = parsed;
                return true;
            }
        }
        catch { /* a broken directory must not take the resolver down */ }
        return false;
    }

    /// <summary>Disposes the server: cancels, wakes the receive loop, joins it on a bounded wait, then disposes the
    /// socket and the forwarder. Spec #725: the dedicated receive thread blocks on the synchronous
    /// <see cref="ReceiveSync"/> call, which cancellation does not reach and socket disposal does not reliably
    /// interrupt (macOS parks it — dispose used to hang there forever). <see cref="WakeReceiveLoop"/> sends ONE
    /// wake-up datagram to the server's own bound endpoint so the blocked receive returns; the loop's post-receive
    /// token check drops it silently. <see cref="JoinReceiveLoop"/> then bounds the wait: if the loop somehow does
    /// not exit in time, ONE diag line names it and dispose proceeds under it — dispose can never hang again.
    /// Idempotent: a second call is a no-op.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return; // spec #725: already disposed — the wake and the join must not repeat against a gone socket
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        WakeReceiveLoop();
        JoinReceiveLoop();
        try { _udp.Dispose(); } catch { /* already gone */ }
        try { _forwarder?.Dispose(); } catch { /* already gone — DnsForwarder.Dispose is idempotent */ }
    }

    /// <summary>Spec #725: ONE short datagram to the server's own bound endpoint — the wake that unblocks a receive
    /// parked in <see cref="ReceiveSync"/> on hosts where socket close does not (macOS). The loop's post-receive
    /// token check drops it silently (no counter, no handler, no log). Best effort: a failed wake leaves the
    /// bounded join as the backstop, so dispose stays bounded either way.</summary>
    private void WakeReceiveLoop()
    {
        try
        {
            var local = (IPEndPoint)_udp.Client.LocalEndPoint!;
            // The socket's own bound address; a wildcard bind (the test/ephemeral shape) is reached through the
            // loopback address of its family — a datagram addressed to 127.0.0.1/[::1] is delivered to it.
            var target = local.Address.Equals(IPAddress.Any) || local.Address.Equals(IPAddress.IPv6Any)
                ? (local.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Loopback : IPAddress.IPv6Loopback)
                : local.Address;
            using var waker = new UdpClient(local.AddressFamily);
            waker.Send([0, 0, 0, 0], 4, new IPEndPoint(target, local.Port)); // a few zero bytes suffice — the loop drops it unread
        }
        catch (Exception e)
        {
            _diag?.Invoke($"dns: could not send the wake-up datagram: {e.Message} — dispose relies on the bounded join");
        }
    }

    /// <summary>Spec #725: the bounded join — waits for the receive loop to exit after cancel + wake; on timeout ONE
    /// line through the ctor's diag sink names it and dispose proceeds under the thread (it is a background thread,
    /// the socket close ends it shortly after). Never throws, never waits longer than <see cref="ReceiveJoinBudget"/>.</summary>
    private void JoinReceiveLoop()
    {
        var thread = _receiveThread;
        if (thread is null || thread == Thread.CurrentThread)
        {
            return; // never started — nothing to join; disposing on the loop's own thread would deadlock the join
        }

        if (!thread.Join(ReceiveJoinBudget))
        {
            _diag?.Invoke($"dns: receive loop did not exit within {ReceiveJoinBudget.TotalMilliseconds:F0} ms — disposing under it");
        }
    }
}
