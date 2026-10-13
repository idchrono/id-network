using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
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

    /// <summary>Skips the additional section (EDNS OPT records etc.) when parsing responses — we only care about answers.</summary>
    private static bool TrySkipAdditionalRecords(ReadOnlySpan<byte> data, int offset, int count)
    {
        var at = offset;
        for (var i = 0; i < count; i++)
        {
            if (at >= data.Length)
            {
                return false;
            }

            if ((data[at] & 0xC0) == 0xC0) { at += 2; }
            else
            {
                while (at < data.Length && data[at] != 0) { at += 1 + data[at]; }
                if (at >= data.Length)
                {
                    return false;
                }

                at++; // skip root label
            }
            if (at + 10 > data.Length)
            {
                return false;
            }

            var rdlen = ReadU16(data.Slice(at + 8, 2));
            at += 10 + rdlen;
            if (at > data.Length)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Builds the response for a query: echoes the question, optionally one A answer (name as a 0xC00C
    /// pointer to the question), RA set. Rcode carries NOERROR/NXDOMAIN/REFUSED.</summary>
    public static byte[] BuildResponse(ushort id, string name, ushort qtype, int rcode, bool recursionDesired, int ttl, IPAddress? aRecord)
    {
        var nameBytes = EncodeName(name);
        var hasAnswer = aRecord is not null;
        var pkt = new byte[HeaderLen + nameBytes.Length + 4 + (hasAnswer ? 16 : 0)];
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
            WriteU16(pkt, at + 2, TypeA);
            WriteU16(pkt, at + 4, 1);
            WriteU32(pkt, at + 6, (uint)ttl);
            WriteU16(pkt, at + 10, 4);
            aRecord.GetAddressBytes().CopyTo(pkt.AsSpan(at + 12, 4));
        }
        return pkt;
    }

    public const ushort TypeCNAME = 5;

    /// <summary>Parses a response header + answer section. A and CNAME records are surfaced; other types are skipped.
    /// CNAME targets are returned as <see cref="CnameTarget"/> so callers can follow the chain to an A record.
    /// <paramref name="answers"/> is empty on NOERROR-without-data and on errors.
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
            else if (type == TypeCNAME && rdlen > 0)
            {
                if (TryReadName(data, r + 10, out var cname, out _) && cname.Length > 0)
                {
                    answers.Add((TypeCNAME, ttl, null, cname));
                }
            }
            at = r + 10 + rdlen;
        }
        if (arcount > 0 && !TrySkipAdditionalRecords(data, at, arcount))
        {
            return false;
        }

        return true;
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
/// A-queries from the live member directory, so mesh nodes reach each other by name. When upstream resolvers are
/// configured, queries outside <c>*.idnet</c> are forwarded instead of REFUSED — three modes: <c>direct</c> sends
/// UDP straight to the upstream (needs SO_MARK to escape a full-tunnel), <c>tunnel</c> hands the query to the
/// local MeshNode which ships it through an exit gateway (DNS stays inside the encrypted mesh), and <c>doh</c>
/// (plan dns-over-https) posts the query to a DoH provider over HTTPS first and falls back to the direct-UDP
/// path. The desktop client runs one bound to loopback per session; without upstreams
/// the old REFUSED behaviour is preserved. Device names are matched through <see cref="NormalizeName"/>, the same
/// normalization the server applies at registration, so a hostname like "Alice Laptop" resolves as "alice-laptop".
/// TTL is short on purpose: overlay IPs are leases and move on re-registration.</summary>
public sealed class DnsServer : IAsyncDisposable
{
    /// <summary>The zone this server is authoritative for: <c>&lt;device&gt;.&lt;network&gt;.idnet</c>.</summary>
    public const string Zone = "idnet";

    /// <summary>Answer TTL in seconds. Short because a member's overlay IP can be re-allocated to someone else
    /// right after it leaves; long because re-resolving on every lookup is pointless.</summary>
    public const int TtlSeconds = 5;

    /// <summary>How foreign-name queries are forwarded to upstream resolvers. <see cref="Doh"/> tries the
    /// <see cref="DohClient"/> first and falls back to plain UDP (the Direct path) before giving up with SERVFAIL.</summary>
    public enum ForwardMode { Direct, Tunnel, Doh }

    private readonly IDeviceDirectory _directory;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cts = new();
    private readonly Action<string>? _diag;
    private int _started;

    private readonly IReadOnlyList<IPEndPoint> _upstreams;
    private readonly ForwardMode _forwardMode;
    private readonly Func<byte[], Task<byte[]?>>? _tunnelForwarder;
    private readonly int _socketMark; // stamped on each direct-mode upstream socket (one per query — see NewUpstreamClient)
    private readonly IPAddress? _upstreamBind; // dedicated source for the same sockets where SO_MARK is unavailable (see UpstreamSource)
    private readonly TimeSpan _forwardTimeout;
    private readonly DohClient? _doh;
    private readonly Action<string, IReadOnlyList<IPAddress>, int>? _onForwardedAnswer;

    // Query accounting for the admin status block (plan server-controlled-dns): the hot path increments, the
    // management plane samples via <see cref="Counters"/>. REFUSED (no upstreams configured) is an intentional
    // policy answer, not a failure — only SERVFAIL counts toward Failed.
    private long _queries, _answeredLocal, _forwarded, _failed;

    /// <summary>Actual bound port (the real value when constructed with port 0 — tests use that).</summary>
    public int Port { get; }

    /// <summary>The dedicated loopback source address for direct-mode upstream sockets on platforms WITHOUT SO_MARK
    /// (macOS): the system-DNS redirection there is a pf rule, and it excludes exactly this sender so our own forwards
    /// to the stub resolver are never re-redirected into us. Apps' queries arrive from 127.0.0.1 — distinct by design.</summary>
    public static readonly IPAddress UpstreamSource = IPAddress.Parse("127.0.0.2");

    /// <summary>Query counters since start: <see cref="Queries"/> = parsed queries received,
    /// <see cref="AnsweredLocal"/> = answered from the <c>*.idnet</c> zone (hits and NXDOMAIN alike),
    /// <see cref="Forwarded"/> = successfully forwarded to an upstream, <see cref="Failed"/> = answered SERVFAIL
    /// (every forward attempt failed). Read any time; written from the resolver thread.</summary>
    public (long Queries, long AnsweredLocal, long Forwarded, long Failed) Counters =>
        (Interlocked.Read(ref _queries), Interlocked.Read(ref _answeredLocal), Interlocked.Read(ref _forwarded), Interlocked.Read(ref _failed));

    /// <param name="directory">Live name→IP source: the CoordinationServer itself (or InMemoryNetworkRegistry in tests).</param>
    /// <param name="port">UDP port to bind (0 = ephemeral). Port 53 needs root — a non-privileged serve picks a
    /// high port and the client points its resolver at host:port.</param>
    /// <param name="upstreams">Upstream DNS resolvers for foreign-name forwarding. Empty/null = REFUSED (legacy).</param>
    /// <param name="forwardMode">Direct: plain UDP to upstreams (stamp SO_MARK yourself). Tunnel: hand to the mesh.</param>
    /// <param name="tunnelForwarder">Required when <paramref name="forwardMode"/> is Tunnel. Sends a raw DNS query
    /// through the mesh and returns the response (null on timeout/failure). The caller owns retry/failover policy.</param>
    /// <param name="socketMark">SO_MARK stamped on the direct-mode upstream socket so ip rules route it out the
    /// real gateway instead of looping back into the TUN. Ignored in tunnel mode and on non-Linux.</param>
    /// <param name="forwardTimeout">Per-upstream timeout for direct-mode queries (default 5s).</param>
    /// <param name="doh">The DNS-over-HTTPS client (plan dns-over-https) — required for <see cref="ForwardMode.Doh"/>;
    /// this server disposes it on <see cref="DisposeAsync"/>.</param>
    /// <param name="bind">Interface to listen on (null = any). Clients pass loopback so the local resolver is not
    /// reachable from the LAN; the server keeps the default.</param>
    /// <param name="onForwardedAnswer">Optional observer for successful forwards that carry A records: question name,
    /// answered IPs and their TTL in seconds (plan exit-node-domain-rules — feeds the host's IP→domain map). Zone answers
    /// and NXDOMAIN/SERVFAIL never fire it. Null = no observation.</param>
    /// <param name="upstreamBind">Source address for direct-mode upstream sockets (null = let the OS pick, as before).
    /// macOS passes <see cref="UpstreamSource"/>: without SO_MARK its pf redirection can only tell our forwards apart by sender.</param>
    /// <param name="reuseAddress">Bind the listening socket with SO_REUSEADDR (plan windows-exit-rules-dns-observation):
    /// lets the resolver share a port with a wildcard holder that did not exclude reuse (ICS' svchost on 0.0.0.0:53) —
    /// Windows delivers each datagram to the most specific match, so our loopback bind wins. Must only be set when
    /// <see cref="WinResolverBind.Select"/> picked the reuse step: the option changes bind-conflict semantics, and
    /// every other caller keeps the default exclusive-of-conflicts shape.</param>
    public DnsServer(IDeviceDirectory directory, int port = 53, Action<string>? diag = null,
        IReadOnlyList<IPEndPoint>? upstreams = null, ForwardMode forwardMode = ForwardMode.Direct,
        Func<byte[], Task<byte[]?>>? tunnelForwarder = null, int socketMark = 0,
        TimeSpan? forwardTimeout = null, DohClient? doh = null, IPAddress? bind = null,
        Action<string, IReadOnlyList<IPAddress>, int>? onForwardedAnswer = null, IPAddress? upstreamBind = null,
        bool reuseAddress = false)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _diag = diag;
        _upstreams = upstreams ?? [];
        _forwardMode = forwardMode;
        _tunnelForwarder = tunnelForwarder;
        _doh = doh;
        _onForwardedAnswer = onForwardedAnswer;
        if (forwardMode == ForwardMode.Doh && doh is null)
        {
            throw new ArgumentNullException(nameof(doh), "ForwardMode.Doh needs a DohClient");
        }

        _forwardTimeout = forwardTimeout ?? TimeSpan.FromSeconds(5);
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

        if (forwardMode is ForwardMode.Direct or ForwardMode.Doh)
        {
            _socketMark = socketMark; // stamped per query in NewUpstreamClient — a shared upstream socket would let concurrent forwards steal each other's responses
            _upstreamBind = upstreamBind; // same sockets, dedicated source where SO_MARK cannot be (macOS pf exclusion — see UpstreamSource)
        }
    }

    /// <summary>A fresh, marked UDP client for one direct-mode forward. One socket PER QUERY: with several queries in flight at once (the receive loop handles them concurrently), a single shared socket's receive queue would hand any arriving answer to whichever waiter happened to be registered — pairing answers to the wrong question.</summary>
    private UdpClient NewUpstreamClient()
    {
        var client = new UdpClient(AddressFamily.InterNetwork);
        client.Client.Bind(new IPEndPoint(_upstreamBind ?? IPAddress.Any, 0));
        if (_socketMark != 0 && OperatingSystem.IsLinux())
        {
            SocketMarking.TryMark(client.Client, _socketMark, _diag); // escapes the full-tunnel table AND the IDNETDNS redirect (-m mark RETURN)
        }

        return client;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return;
        }

        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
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

    /// <summary>Bounded concurrency for query handling (plan exit-node-domain-rules): the loop must NOT serialize every
    /// packet behind one slow forward — with a 5 s upstream timeout, serial handling starves even instant local zone
    /// answers once app traffic keeps arriving. A bound of 32 in-flight handlers is plenty for any real DNS rate and caps
    /// socket/timeout churn; beyond it the kernel's UDP buffer applies backpressure.</summary>
    private const int MaxInFlightQueries = 32;

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var gate = new SemaphoreSlim(MaxInFlightQueries);
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }

            bool admitted;
            try { admitted = await gate.WaitAsync(0, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; } // shutting down mid-admission — the loop is done anyway
            if (!admitted)
            {
                continue; // at the bound: drop rather than queue unboundedly — DNS clients retry
            }

            _ = Task.Run(async () =>
            {
                try { await HandleAsync(r).ConfigureAwait(false); }
                catch { _diag?.Invoke("dns: failed to handle a query"); }
                finally { gate.Release(); }
            });
        }
    }

    private async Task HandleAsync(UdpReceiveResult r)
    {
        if (!DnsWire.TryParseQuery(r.Buffer, out var id, out var name, out var qtype, out var rd))
        {
            _diag?.Invoke($"dns: dropped malformed query from {r.RemoteEndPoint}");
            return;
        }
        Interlocked.Increment(ref _queries);

        byte[] reply;
        // Parsed names carry no trailing dot, so the zone match is on the bare zone label.
        if (!name.EndsWith(Zone, StringComparison.OrdinalIgnoreCase))
        {
            // Doh mode counts as having an upstream: the provider is one even when no plain-UDP upstreams are configured.
            if (_upstreams.Count > 0 || _forwardMode == ForwardMode.Doh)
            {
                var forwarded = await ForwardQueryAsync(r.Buffer).ConfigureAwait(false);
                if (forwarded is not null)
                {
                    Interlocked.Increment(ref _forwarded);
                    NoteForwardedAnswer(name, forwarded); // plan exit-node-domain-rules: feed the host's IP→domain map
                    _diag?.Invoke($"dns: {name} -> upstream ({_forwardMode})");
                    try { await _udp.SendAsync(forwarded, r.RemoteEndPoint).ConfigureAwait(false); }
                    catch (SocketException) { /* responder vanished */ }
                    return;
                }
                if (_cts.IsCancellationRequested) // a resolver restart is not an upstream failure — don't poison the counters (or log noise) mid-teardown
                {
                    reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeServFail, rd, 0, null);
                }
                else
                {
                    Interlocked.Increment(ref _failed);
                    _diag?.Invoke($"dns: {name} -> upstream failed, SERVFAIL");
                    reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeServFail, rd, 0, null);
                }
            }
            else
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeRefused, rd, 0, null);
            }
        }
        else
        {
            // "<name…>.<network>.idnet" — the last label before the zone is the network id, everything before it
            // is the (possibly dotted) device name. Both are case-insensitive per DNS.
            var rest = name[..^Zone.Length].TrimEnd('.').ToLowerInvariant(); // the slice leaves the separator dot behind
            var dot = rest.LastIndexOf('.');
            var networkId = dot >= 0 ? rest[(dot + 1)..] : rest;
            var namePart = dot > 0 ? rest[..dot] : "";
            var norm = NormalizeName(namePart);

            IPAddress? ip = null;
            if (norm.Length > 0)
            {
                TryResolveIt(networkId, norm, out ip);
            }

            Interlocked.Increment(ref _answeredLocal); // a zone answer either way — the operator wants to see the zone is being used
            if (ip is null)
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNxDomain, rd, 0, null);
            }
            else if (qtype == DnsWire.TypeA)
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, TtlSeconds, ip);
            }
            else
            {
                reply = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 0, null); // AAAA/anything else: NODATA — the overlay is IPv4
            }

            _diag?.Invoke($"dns: {name} -> {(ip is null ? "NXDOMAIN" : ip)}");
        }

        try { await _udp.SendAsync(reply, r.RemoteEndPoint).ConfigureAwait(false); }
        catch (SocketException) { /* responder vanished between receive and send — nothing to do */ }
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

    /// <summary>Forward a raw DNS query to an upstream resolver. Direct mode: round-robin over configured
    /// endpoints with a per-query timeout and bounded retry for transient failures. Tunnel mode: hand the bytes
    /// to the mesh forwarder (which ships them through an exit gateway). Doh mode: the <see cref="DohClient"/>
    /// first, falling back to the direct-UDP path before giving up. Returns null when every attempt fails —
    /// caller maps that to SERVFAIL.</summary>
    private async Task<byte[]?> ForwardQueryAsync(byte[] query)
    {
        if (_forwardMode == ForwardMode.Tunnel && _tunnelForwarder is not null)
        {
            try { return await _tunnelForwarder(query).ConfigureAwait(false); }
            catch (Exception ex) { _diag?.Invoke($"dns: tunnel forward failed: {ex.Message}"); return null; }
        }

        if (_forwardMode == ForwardMode.Doh && _doh is not null)
        {
            try
            {
                var viaDoh = await _doh.ResolveAsync(query, CancellationToken.None).ConfigureAwait(false);
                if (viaDoh is not null)
                {
                    return viaDoh;
                }
            }
            catch (Exception ex) { _diag?.Invoke($"dns: DoH forward failed: {ex.Message}"); }
            // No plain upstreams (GatewayDns, a client's doh modes — plan client-dns-modes): SERVFAIL, never a plaintext leak.
            _diag?.Invoke(_upstreams.Count > 0 ? "dns: DoH failed — falling back to direct UDP" : "dns: DoH failed — no plain upstreams configured, answering SERVFAIL");
        }

        if (_upstreams.Count == 0)
        {
            return null;
        }

        const int maxRetries = 2;
        using var timeout = new CancellationTokenSource(_forwardTimeout);
        using var upstreamClient = NewUpstreamClient(); // one socket per query — concurrent forwards can't steal each other's answers (see method docs)
        foreach (var upstream in _upstreams)
        {
            for (var attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (attempt > 0)
                {
                    var backoff = TimeSpan.FromMilliseconds(100 * (1 << (attempt - 1)));
                    try { await Task.Delay(backoff, timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return null; }
                }
                try
                {
                    await upstreamClient.SendAsync(query, upstream, timeout.Token).ConfigureAwait(false);
                    var receiveTask = upstreamClient.ReceiveAsync(timeout.Token).AsTask();
                    var completed = await Task.WhenAny(receiveTask, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);
                    if (completed == receiveTask)
                    {
                        var buf = receiveTask.Result.Buffer;
                        if (DnsWire.TryParseResponse(buf, out _, out var rcode, out _, out _) && rcode == DnsWire.RcodeServFail && attempt < maxRetries)
                        {
                            continue;
                        }

                        return buf;
                    }
                }
                catch (OperationCanceledException) { return null; }
                catch (SocketException) when (attempt < maxRetries) { continue; }
                catch (Exception ex) { _diag?.Invoke($"dns: upstream {upstream} error: {ex.Message}"); break; }
            }
        }
        return null;
    }

    private bool TryResolveIt(string networkId, string normalizedDeviceName, out IPAddress? ip)
    {
        ip = null;
        try
        {
            if (_directory.TryResolve(networkId, normalizedDeviceName, out var s) && s is not null
                && IPAddress.TryParse(s, out var parsed))
            {
                ip = parsed;
                return true;
            }
        }
        catch { /* a broken directory must not take the resolver down */ }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { _udp.Dispose(); } catch { /* already gone */ } // per-query upstream sockets are disposed by their own forward (using) or die with the process
        try { _doh?.Dispose(); } catch { /* already gone — DohClient.Dispose is idempotent */ }
    }
}
