using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Logging;

namespace IdNet.Core.Dns;

/// <summary>Raw IPv4/UDP codec for DNS traffic that rides the tunnel fd (Android, plan dns-two-mode-unification,
/// resurrected from the archived android-dns-over-https design). When the phone's resolver is pointed at 127.0.0.1,
/// its queries reach us as ordinary IP packets on the tunnel file descriptor — the responder must recognise them, and
/// its replies must come back as IP packets with correct IPv4 + UDP checksums (the kernel validates them on the way
/// into the app's socket).</summary>
public static class TunIp
{
    private const int IpHeaderMin = 20;
    private const int UdpHeaderLen = 8;
    private const byte IpProtoUdp = 17;
    private const ushort DnsPort = 53;

    private static int _ipId;

    /// <summary>True when the packet is an IPv4 UDP datagram destined for 127.0.0.1:53 — i.e. the device's DNS
    /// query. <paramref name="source"/> is where the response goes back; <paramref name="dnsQuery"/> is the raw
    /// payload (the caller still parses it with <see cref="DnsWire.TryParseQuery"/> — a malformed payload is
    /// answered with FORMERR, not dropped).</summary>
    public static bool TryParseDnsQuery(ReadOnlySpan<byte> ipPacket, out IPEndPoint source, out byte[] dnsQuery)
        => TryParseDnsQuery(ipPacket, out source, out dnsQuery, null, out _);

    /// <summary>As above, additionally accepting queries aimed at <paramref name="alsoAcceptDestination"/> instead of
    /// loopback (task-05 spike finding: some OEM VpnService builds reject a loopback DNS server outright, so the
    /// resolver must be carried on another address the tunnel owns). <paramref name="serverAddress"/> reports which
    /// one a consumed query was aimed at — replies must come from exactly that address or the querier drops them.</summary>
    public static bool TryParseDnsQuery(ReadOnlySpan<byte> ipPacket, out IPEndPoint source, out byte[] dnsQuery,
        IPAddress? alsoAcceptDestination, out IPAddress serverAddress)
    {
        source = null!; dnsQuery = []; serverAddress = IPAddress.Loopback;
        if (ipPacket.Length < IpHeaderMin + UdpHeaderLen)
        {
            return false;
        }

        if ((ipPacket[0] >> 4) != 4)
        {
            return false; // IPv4 only — the on-fd resolver path is v4 (the phone's resolver points at a v4 address); the zone's AAAA records (spec #639) ride inside these v4 answers
        }

        var ihl = (ipPacket[0] & 0x0F) * 4;
        if (ihl < IpHeaderMin || ipPacket.Length < ihl + UdpHeaderLen)
        {
            return false;
        }

        if (ipPacket[9] != IpProtoUdp)
        {
            return false;
        }

        var destination = new IPAddress(ipPacket.Slice(16, 4));
        if (!destination.Equals(IPAddress.Loopback) && !(alsoAcceptDestination is not null && destination.Equals(alsoAcceptDestination)))
        {
            return false;
        }

        var sourceIp = new IPAddress(ipPacket.Slice(12, 4));
        var sport = (ipPacket[ihl] << 8) | ipPacket[ihl + 1];
        var dport = (ipPacket[ihl + 2] << 8) | ipPacket[ihl + 3];
        if (dport != DnsPort)
        {
            return false;
        }

        var payloadLen = ((ipPacket[ihl + 4] << 8) | ipPacket[ihl + 5]) - UdpHeaderLen;
        if (payloadLen <= 0 || payloadLen > ipPacket.Length - ihl - UdpHeaderLen)
        {
            return false;
        }

        source = new IPEndPoint(sourceIp, (ushort)sport);
        dnsQuery = ipPacket.Slice(ihl + UdpHeaderLen, payloadLen).ToArray();
        serverAddress = destination;
        return true;
    }

    /// <summary>Wraps a DNS response as the reply to <paramref name="source"/>: IPv4 (<paramref name="from"/> → source,
    /// DF, TTL 64) + UDP (<paramref name="from"/>:53 → source). Both checksums are computed — the kernel checks the UDP
    /// one when it delivers the packet to the app's socket. <paramref name="from"/> is the address the query was aimed
    /// at (loopback by default; a carrier IP on devices that reject loopback DNS servers).</summary>
    public static byte[] BuildResponse(IPEndPoint source, byte[] dnsResponse, IPAddress? from = null)
    {
        if (source.Address.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("only IPv4 sources are supported", nameof(source));
        }

        var src = (from ?? IPAddress.Loopback).GetAddressBytes();
        var dst = source.Address.GetAddressBytes();
        var udpLen = UdpHeaderLen + dnsResponse.Length;

        var pkt = new byte[IpHeaderMin + udpLen];
        pkt[0] = 0x45; // IPv4, IHL 5
        pkt[1] = 0;    // DSCP/ECN
        WriteU16(pkt, 2, (ushort)pkt.Length);
        WriteU16(pkt, 4, (ushort)Interlocked.Increment(ref _ipId));
        WriteU16(pkt, 6, 0x4000); // DF — a DNS reply is never worth fragmenting
        pkt[8] = 64;
        pkt[9] = IpProtoUdp;
        src.CopyTo(pkt.AsSpan(12));
        dst.CopyTo(pkt.AsSpan(16));
        pkt[20] = 0; pkt[21] = (byte)DnsPort;           // source port 53
        WriteU16(pkt, 22, (ushort)source.Port);         // destination port = the querier's
        WriteU16(pkt, 24, (ushort)udpLen);
        dnsResponse.CopyTo(pkt.AsSpan(IpHeaderMin + UdpHeaderLen));

        // UDP checksum: pseudo-header + segment; a computed zero is transmitted as 0xFFFF.
        var pseudo = new byte[12];
        src.CopyTo(pseudo); dst.CopyTo(pseudo.AsSpan(4));
        pseudo[9] = IpProtoUdp;
        WriteU16(pseudo, 10, (ushort)udpLen);
        var csum = Finalize(Sum(pseudo) + Sum(pkt.AsSpan(IpHeaderMin)));
        WriteU16(pkt, 26, csum == 0 ? (ushort)0xFFFF : csum);

        // IPv4 header checksum over the 20 header bytes (field zeroed while computed).
        WriteU16(pkt, 10, 0);
        WriteU16(pkt, 10, Finalize(Sum(pkt.AsSpan(0, IpHeaderMin))));
        return pkt;
    }

    private static uint Sum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        for (var i = 0; i + 1 < data.Length; i += 2)
        {
            sum += (uint)((data[i] << 8) | data[i + 1]);
        }

        if (data.Length % 2 == 1)
        {
            sum += (uint)data[^1] << 8;
        }

        return sum;
    }

    /// <summary>Folds carries and one's-complements — the Internet checksum.</summary>
    private static ushort Finalize(uint sum)
    {
        while (sum >> 16 != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)~sum;
    }

    private static void WriteU16(byte[] d, int at, ushort v) { d[at] = (byte)(v >> 8); d[at + 1] = (byte)v; }
}

/// <summary>Answers the device's DNS on raw IP packets read from the tunnel fd (Android, plan
/// dns-two-mode-unification, resurrected from the archived android-dns-over-https design): the platform points the
/// phone's resolver at 127.0.0.1, so every DNS query arrives as a UDP/53-to-127.0.0.1 packet on the tunnel descriptor
/// instead of leaking out of the tunnel. <see cref="Consume"/> runs in the tunnel's read loop — true means "that was
/// ours, the reply is on its way" and the packet must NOT be forwarded to the mesh; false means ordinary tunnel
/// traffic. Resolution: <c>&lt;device&gt;.&lt;network&gt;.idnet</c> from the live member directory (the same rules as
/// <see cref="DnsServer"/>), the pinned DoH provider hosts from a pre-resolved pin map (recursion guard), and foreign
/// names over the <see cref="DnsForwarder"/> — protected sockets, pinned addresses, <b>no plain-UDP fallback</b> (a
/// full provider-list failure answers SERVFAIL, the same posture as the desktop resolver; plan dns-two-mode-unification).
/// Each query is answered off the reader thread so a slow provider never stalls the tunnel — at most
/// <see cref="DnsInFlightLimiter.DefaultMax"/> at a time, the same bound as <see cref="DnsServer"/>.</summary>
public sealed class TunDnsResponder : IDisposable
{
    private readonly IDeviceDirectory _directory;
    private readonly DnsForwarder? _forwarder;
    private readonly Action<byte[]> _write;
    private readonly Action<string>? _diag;
    private readonly DiagThrottle _diagThrottle = new(); // repeatable failure lines: 1 per 30 s per kind, `(+N suppressed)`
    private readonly IPAddress? _carrier; // resolver-carrier address for loopback-rejecting devices (null = 127.0.0.1 only)
    private readonly Dictionary<string, IReadOnlyList<IPAddress>>? _pins; // normalized provider host → pre-resolved ips
    private readonly Action<string, IReadOnlyList<IPAddress>, int>? _onForwardedAnswer; // plan android-dns-observation #160: the IP→domain observer fed with forwarded answers (the desktop DnsServer's hook, same shape)
    private readonly DnsInFlightLimiter _inFlight = new(); // spec #321 item 8: the same 32-slot bound as DnsServer's receive loop

    /// <param name="directory">Live name→IP source (the client's mesh peer list, plus the own-name seam).</param>
    /// <param name="forwarder">The shared DoH forwarder for foreign names (ordered providers, breaker, cache — plan
    /// dns-doh-failover-cache; protected-socket egress on Android, pinned provider addresses); null answers every
    /// foreign name SERVFAIL (this responder serves only in dns-forwarding mode — a caller without a provider builds no
    /// responder at all). This responder owns it and disposes it.</param>
    /// <param name="write">Where responses go — the tunnel fd. May be called from worker threads, possibly
    /// concurrently (one in-flight answer per query).</param>
    /// <param name="providerPins">Recursion guard, one entry per configured DoH provider HOSTNAME — plain DNS forwarders
    /// (plan dns-forwarding #135) are numeric destinations, never guard names, and entries shaped like one are skipped
    /// here explicitly so a future guard-name widening can never catch a plain entry (a pinned "192.168.1.1" would
    /// otherwise answer its own name from the map instead of riding the forwarder).
    /// resolver points at us, those hosts would otherwise resolve through this very responder (full tunnel: ALL DNS
    /// is ours) and recurse into the DoH request they serve — so each is answered from its pre-resolved IPs
    /// instead. Keys are matched like zone names (<see cref="DnsServer.NormalizeName"/>). An empty IP list = the
    /// pre-resolve failed; that host answers SERVFAIL so the DoH attempt fails fast instead of storming.</param>
    /// <param name="carrierAddress">Queries aimed at this address are answered like loopback ones (and replied from
    /// it) — for devices whose VpnService refuses a loopback DNS server, where the platform carries the resolver on
    /// an address of its own instead (task-05 spike). Null keeps the canonical 127.0.0.1-only behavior.</param>
    /// <param name="onForwardedAnswer">Optional observer for successful forwards that carry A records (plan
    /// android-dns-observation #160): question name, the A ips, the longest A TTL — fed exactly like the desktop
    /// <see cref="DnsServer"/>'s hook so the phone's resolver answers reach the session's IP→domain map. Zone
    /// answers, the pinned provider-host guard and NXDOMAIN/SERVFAIL never fire it; an observer fault is swallowed.</param>
    public TunDnsResponder(IDeviceDirectory directory, DnsForwarder? forwarder, Action<byte[]> write,
        IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>? providerPins = null, Action<string>? diag = null,
        IPAddress? carrierAddress = null, Action<string, IReadOnlyList<IPAddress>, int>? onForwardedAnswer = null)
    {
        _carrier = carrierAddress;
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _forwarder = forwarder;
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _diag = diag;
        _onForwardedAnswer = onForwardedAnswer;
        if (providerPins is not null)
        {
            _pins = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.Ordinal);
            foreach (var (host, ips) in providerPins)
            {
                if (string.IsNullOrWhiteSpace(host) || DnsForwarderGrammar.IsEntry(host))
                {
                    continue; // whitespace, or a plain forwarder entry (numeric/URL/preset text) — never a recursion-guard name
                }

                _pins[DnsServer.NormalizeName(host.Trim())] = ips;
            }
        }
    }

    /// <summary>Queries consumed but dropped unanswered because <see cref="DnsInFlightLimiter.DefaultMax"/> answers
    /// were already in flight (spec #321 item 8) — the querier's stub retries.</summary>
    public long DroppedQueries => _inFlight.Dropped;

    /// <summary>True when the packet is the device's DNS query (IPv4 UDP → 127.0.0.1:53): it is consumed and the
    /// reply will be written through the write callback — or, at the in-flight bound, dropped and counted in
    /// <see cref="DroppedQueries"/> (still consumed: it never belongs to the mesh). False for everything else —
    /// forward it to the mesh.</summary>
    public bool Consume(ReadOnlySpan<byte> ipPacket)
    {
        if (!TunIp.TryParseDnsQuery(ipPacket, out var source, out var query, _carrier, out var serverAddress))
        {
            return false;
        }

        // Off the reader thread (a 5 s provider timeout is not a tunnel stall), bounded like DnsServer's loop: a
        // random-subdomain storm must not become one task and one DoH request per name.
        if (!_inFlight.TryRun(() => AnswerAsync(source, query, serverAddress),
            _ => _diagThrottle.Log(_diag, "dns-handle", "dns: failed to answer a query")))
        {
            _diagThrottle.Log(_diag, "dns-inflight-cap", $"dns: {DnsInFlightLimiter.DefaultMax} answers in flight, dropped a query ({DroppedQueries} dropped so far)");
        }

        return true;
    }

    private async Task AnswerAsync(IPEndPoint source, byte[] query, IPAddress serverAddress)
    {
        byte[] response;
        if (DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out var rd))
        {
            response = DnsServer.IsInZone(name)
                ? ZoneResponse(id, name, qtype, rd)
                : await ForwardAsync(query, id, name, qtype, rd).ConfigureAwait(false);
        }
        else
        {
            _diagThrottle.Log(_diag, "dns-malformed", "dns: dropped malformed query (answered FORMERR)");
            response = FormErr(query.Length >= 2 ? (ushort)((query[0] << 8) | query[1]) : (ushort)0);
        }
        try { _write(TunIp.BuildResponse(source, response, serverAddress)); } // reply from the address the query was aimed at
        catch { /* the tunnel went away mid-answer — nobody left to receive */ }
    }

    /// <summary>The <c>&lt;device&gt;.&lt;network&gt;.idnet</c> zone, answered from the live directory (the same
    /// rules as <see cref="DnsServer"/>: the last label before the zone is the network id, everything before it is
    /// the device name — matched normalized, network-agnostic): NXDOMAIN for unknown devices, the A or AAAA record
    /// (spec #639) for the query's family when the member carries one, NODATA when it does not, a short TTL for hits
    /// (overlay IPs are leases).</summary>
    private byte[] ZoneResponse(ushort id, string name, ushort qtype, bool rd)
    {
        var rest = name[..^DnsServer.Zone.Length].TrimEnd('.').ToLowerInvariant();
        var dot = rest.LastIndexOf('.');
        var namePart = dot > 0 ? rest[..dot] : "";
        var norm = DnsServer.NormalizeName(namePart);

        IPAddress? ip = null;
        IPAddress? ip6 = null; // spec #639: the member's /128 overlay IPv6 — the AAAA half of the same walk
        if (norm.Length > 0)
        {
            try
            {
                if (_directory.TryResolve(norm, out var s) && s is not null
                    && IPAddress.TryParse(s, out var parsed))
                {
                    ip = parsed;
                }

                if (_directory.TryResolveIpv6(norm, out var s6) && s6 is not null
                    && IPAddress.TryParse(s6, out var parsed6))
                {
                    ip6 = parsed6;
                }
            }
            catch { /* a broken directory must not take the resolver down */ }
        }

        if (ip is null && ip6 is null)
        {
            return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNxDomain, rd, 0, null);
        }

        if (qtype == DnsWire.TypeA && ip is not null)
        {
            return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, DnsServer.TtlSeconds, ip);
        }

        if (qtype == DnsWire.TypeAAAA && ip6 is not null)
        {
            return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, DnsServer.TtlSeconds, ip6); // spec #639: the AAAA record rides the directory's v6 half
        }

        return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 0, null); // the name resolves in the other family, or is neither A nor AAAA: NODATA
    }

    /// <summary>Foreign names: the pinned DoH provider hosts first (recursion guard — every configured provider,
    /// not just one), then the shared forwarder — and when the whole list fails, SERVFAIL. No plain-UDP fallback
    /// anywhere (plan dns-two-mode-unification): the phone's :53 must never leak out as plaintext via this responder.</summary>
    private async Task<byte[]> ForwardAsync(byte[] query, ushort id, string name, ushort qtype, bool rd)
    {
        if (_pins is not null && _pins.TryGetValue(DnsServer.NormalizeName(name), out var ips))
        {
            if (ips.Count > 0)
            {
                return qtype == DnsWire.TypeA
                    ? DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 300, ips[0])
                    : DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 0, null);
            }
            _diagThrottle.Log(_diag, "dns-pinned-unresolved", $"dns: {name} -> SERVFAIL (DoH provider was not pre-resolved at connect time)");
            return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeServFail, rd, 0, null);
        }

        if (_forwarder is not null)
        {
            try
            {
                var viaDoh = await _forwarder.ForwardAsync(query).ConfigureAwait(false);
                if (viaDoh is not null)
                {
                    NoteForwardedAnswer(name, viaDoh);
                    return viaDoh;
                }
            }
            catch (Exception ex) { _diagThrottle.Log(_diag, "dns-doh-forward", $"dns: DoH forward failed: {ex.Message}"); }
        }

        _diagThrottle.Log(_diag, "dns-doh-servfail", $"dns: {name} -> SERVFAIL (DoH failed — no plain-UDP fallback, plan dns-two-mode-unification)");
        return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeServFail, rd, 0, null);
    }

    /// <summary>Fires the host's IP→domain observer with one successful forward that carries A records — the exact
    /// semantics of the desktop <see cref="DnsServer"/> hook (plan android-dns-observation #160): NOERROR only, the
    /// A records, the TTL longest of them ("the mapping lives as long as its longest-lived answer"). Best effort:
    /// an observer fault must not break reply delivery.</summary>
    private void NoteForwardedAnswer(string name, byte[] response)
    {
        if (_onForwardedAnswer is null)
        {
            return;
        }

        try
        {
            if (!DnsWire.TryParseResponse(response, out _, out var rcode, out _, out var answers) || rcode != DnsWire.RcodeNoError)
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
                    ttl = Math.Max(ttl, a.Ttl);
                }
            }

            if (ips is not null)
            {
                _onForwardedAnswer(name, [.. ips], ttl);
            }
        }
        catch { /* observation is a side channel — the phone's reply is what matters */ }
    }

    /// <summary>A 12-byte FORMERR response (no question section to echo — the query was unparseable); the id is
    /// echoed when the first two bytes were salvageable, zero otherwise (RFC 1035).</summary>
    private static byte[] FormErr(ushort id)
    {
        var pkt = new byte[12];
        pkt[0] = (byte)(id >> 8); pkt[1] = (byte)id;
        pkt[2] = 0x81; // QR + RD
        pkt[3] = 0x01; // rcode FORMERR
        return pkt;
    }

    /// <summary>Disposes the forwarder this responder was given (it owns it). In-flight answers finish on their
    /// own; a late write into a dead tunnel is swallowed.</summary>
    public void Dispose()
    {
        try { _forwarder?.Dispose(); } catch { /* already gone — DnsForwarder.Dispose is idempotent */ }
    }
}
