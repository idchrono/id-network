using System.Net;
using System.Net.Sockets;

namespace IdNet.Core;

/// <summary>Raw IPv4/UDP codec for DNS traffic that rides the VPN tunnel fd (Android, plan dns-over-https).
/// When the phone's resolver is pointed at 127.0.0.1, its queries reach us as ordinary IP packets on the tunnel
/// file descriptor — the responder must recognise them, and its replies must come back as IP packets with correct
/// IPv4 + UDP checksums (the kernel validates them on the way into the app's socket).</summary>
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
    {
        source = null!; dnsQuery = [];
        if (ipPacket.Length < IpHeaderMin + UdpHeaderLen) return false;
        if ((ipPacket[0] >> 4) != 4) return false; // IPv4 only — the overlay is IPv4, so is our answer
        var ihl = (ipPacket[0] & 0x0F) * 4;
        if (ihl < IpHeaderMin || ipPacket.Length < ihl + UdpHeaderLen) return false;
        if (ipPacket[9] != IpProtoUdp) return false;
        if (!new IPAddress(ipPacket.Slice(16, 4)).Equals(IPAddress.Loopback)) return false;
        var sourceIp = new IPAddress(ipPacket.Slice(12, 4));
        var sport = (ipPacket[ihl] << 8) | ipPacket[ihl + 1];
        var dport = (ipPacket[ihl + 2] << 8) | ipPacket[ihl + 3];
        if (dport != DnsPort) return false;
        var payloadLen = ((ipPacket[ihl + 4] << 8) | ipPacket[ihl + 5]) - UdpHeaderLen;
        if (payloadLen <= 0 || payloadLen > ipPacket.Length - ihl - UdpHeaderLen) return false;
        source = new IPEndPoint(sourceIp, (ushort)sport);
        dnsQuery = ipPacket.Slice(ihl + UdpHeaderLen, payloadLen).ToArray();
        return true;
    }

    /// <summary>Wraps a DNS response as the reply to <paramref name="source"/>: IPv4 (127.0.0.1 → source, DF,
    /// TTL 64) + UDP (127.0.0.1:53 → source). Both checksums are computed — the kernel checks the UDP one when it
    /// delivers the packet to the app's socket.</summary>
    public static byte[] BuildResponse(IPEndPoint source, byte[] dnsResponse)
    {
        if (source.Address.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("only IPv4 sources are supported", nameof(source));
        var src = IPAddress.Loopback.GetAddressBytes();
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
        for (var i = 0; i + 1 < data.Length; i += 2) sum += (uint)((data[i] << 8) | data[i + 1]);
        if (data.Length % 2 == 1) sum += (uint)data[^1] << 8;
        return sum;
    }

    /// <summary>Folds carries and one's-complements — the Internet checksum.</summary>
    private static ushort Finalize(uint sum)
    {
        while (sum >> 16 != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    private static void WriteU16(byte[] d, int at, ushort v) { d[at] = (byte)(v >> 8); d[at + 1] = (byte)v; }
}

/// <summary>Answers the device's DNS on raw IP packets read from the VPN tunnel fd (Android, plan
/// dns-over-https): the platform points the phone's resolver at 127.0.0.1, so every DNS query arrives as a
/// UDP/53-to-127.0.0.1 packet on the tunnel descriptor instead of leaking out of the VPN. <see cref="Consume"/>
/// runs in the tunnel's read loop — true means "that was ours, the reply is on its way" and the packet must NOT
/// be forwarded to the mesh; false means ordinary tunnel traffic. Resolution: <c>&lt;device&gt;.&lt;network&gt;.idnet</c>
/// from the live member directory, the pinned DoH provider host from a pre-resolved cache (see below), foreign
/// names over the <see cref="DohClient"/> with a plain-UDP fallback to the upstreams, SERVFAIL when everything
/// fails. Each query is answered off the reader thread so a slow provider never stalls the tunnel.</summary>
public sealed class TunDnsResponder : IDisposable
{
    private readonly IDeviceDirectory _directory;
    private readonly DohClient? _doh;
    private readonly IReadOnlyList<IPEndPoint> _upstreams;
    private readonly Action<byte[]> _write;
    private readonly Action<string>? _diag;
    private readonly string? _pinnedName;
    private readonly string _pinnedNameNorm;
    private readonly IPAddress[]? _pinnedIps;
    private readonly TimeSpan _fallbackTimeout;

    /// <param name="directory">Live name→IP source (the client's mesh peer list).</param>
    /// <param name="doh">The DNS-over-HTTPS client for foreign names; null = plain-UDP forwarding only. This
    /// responder owns it and disposes it.</param>
    /// <param name="fallbackUpstreams">Plain-UDP resolvers tried when DoH fails (empty = SERVFAIL).</param>
    /// <param name="write">Where responses go — the tunnel fd. May be called from worker threads, possibly
    /// concurrently (one in-flight answer per query).</param>
    /// <param name="pinnedProviderName">The DoH provider's host. Once the phone's resolver points at us, that
    /// host would otherwise resolve through this very responder (full tunnel: ALL DNS is ours) and recurse into
    /// the DoH request it serves — so it is answered from <paramref name="pinnedProviderIps"/> instead.</param>
    /// <param name="pinnedProviderIps">The provider host resolved BEFORE the platform DNS switched (at connect
    /// time, over the ordinary network). Empty/missing = the pre-resolve failed; the host then answers SERVFAIL
    /// so the DoH attempt fails fast instead of storming.</param>
    public TunDnsResponder(IDeviceDirectory directory, DohClient? doh, IReadOnlyList<IPEndPoint>? fallbackUpstreams,
        Action<byte[]> write, string? pinnedProviderName = null, IPAddress[]? pinnedProviderIps = null,
        Action<string>? diag = null, TimeSpan? fallbackTimeout = null)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _doh = doh;
        _upstreams = fallbackUpstreams ?? [];
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _diag = diag;
        _pinnedName = string.IsNullOrWhiteSpace(pinnedProviderName) ? null : pinnedProviderName.Trim();
        _pinnedNameNorm = _pinnedName is null ? "" : DnsServer.NormalizeName(_pinnedName);
        _pinnedIps = pinnedProviderIps;
        _fallbackTimeout = fallbackTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>True when the packet is the device's DNS query (IPv4 UDP → 127.0.0.1:53): it is consumed and the
    /// reply will be written through the write callback. False for everything else — forward it to the mesh.</summary>
    public bool Consume(ReadOnlySpan<byte> ipPacket)
    {
        if (!TunIp.TryParseDnsQuery(ipPacket, out var source, out var query)) return false;
        _ = Task.Run(() => AnswerAsync(source, query)); // off the reader thread: a 5 s provider timeout is not a tunnel stall
        return true;
    }

    private async Task AnswerAsync(IPEndPoint source, byte[] query)
    {
        byte[] response;
        if (DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out var rd))
        {
            response = name.EndsWith(DnsServer.Zone, StringComparison.OrdinalIgnoreCase)
                ? ZoneResponse(id, name, qtype, rd)
                : await ForwardAsync(query, id, name, qtype, rd).ConfigureAwait(false);
        }
        else
        {
            _diag?.Invoke("dns: dropped malformed query (answered FORMERR)");
            response = FormErr(query.Length >= 2 ? (ushort)((query[0] << 8) | query[1]) : (ushort)0);
        }
        try { _write(TunIp.BuildResponse(source, response)); }
        catch { /* the tunnel went away mid-answer — nobody left to receive */ }
    }

    /// <summary>The <c>&lt;device&gt;.&lt;network&gt;.idnet</c> zone, answered from the live directory (the same
    /// rules as <see cref="DnsServer"/>): NXDOMAIN for unknown devices, NODATA for non-A types (the overlay is
    /// IPv4), a short TTL for hits (overlay IPs are leases).</summary>
    private byte[] ZoneResponse(ushort id, string name, ushort qtype, bool rd)
    {
        var rest = name[..^DnsServer.Zone.Length].TrimEnd('.').ToLowerInvariant();
        var dot = rest.LastIndexOf('.');
        var networkId = dot >= 0 ? rest[(dot + 1)..] : rest;
        var namePart = dot > 0 ? rest[..dot] : "";
        var norm = DnsServer.NormalizeName(namePart);

        IPAddress? ip = null;
        if (norm.Length > 0)
            try
            {
                if (_directory.TryResolve(networkId, norm, out var s) && s is not null
                    && IPAddress.TryParse(s, out var parsed)) ip = parsed;
            }
            catch { /* a broken directory must not take the resolver down */ }

        if (ip is null)
            return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNxDomain, rd, 0, null);
        if (qtype != DnsWire.TypeA)
            return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 0, null);
        return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, DnsServer.TtlSeconds, ip);
    }

    /// <summary>Foreign names: the pinned DoH provider host first (recursion guard), then the DoH client, then
    /// the plain-UDP fallbacks, SERVFAIL when all fail.</summary>
    private async Task<byte[]> ForwardAsync(byte[] query, ushort id, string name, ushort qtype, bool rd)
    {
        if (_pinnedName is not null && DnsServer.NormalizeName(name) == _pinnedNameNorm)
        {
            if (_pinnedIps is { Length: > 0 } ips)
            {
                _diag?.Invoke($"dns: {name} -> {ips[0]} (pre-resolved DoH provider)");
                return qtype == DnsWire.TypeA
                    ? DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 300, ips[0])
                    : DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 0, null);
            }
            _diag?.Invoke($"dns: {name} -> SERVFAIL (DoH provider was not pre-resolved at connect time)");
            return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeServFail, rd, 0, null);
        }

        if (_doh is not null)
        {
            try
            {
                var viaDoh = await _doh.ResolveAsync(query, CancellationToken.None).ConfigureAwait(false);
                if (viaDoh is not null)
                {
                    _diag?.Invoke($"dns: {name} -> DoH");
                    return viaDoh;
                }
            }
            catch (Exception ex) { _diag?.Invoke($"dns: DoH forward failed: {ex.Message}"); }
            _diag?.Invoke($"dns: {name}: DoH failed — falling back to direct UDP");
        }

        if (_upstreams.Count > 0)
        {
            var viaUdp = await FallbackAsync(query).ConfigureAwait(false);
            if (viaUdp is not null) return viaUdp;
        }

        _diag?.Invoke($"dns: {name} -> SERVFAIL (all upstreams failed)");
        return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeServFail, rd, 0, null);
    }

    /// <summary>Plain-UDP fallback, one fresh socket per upstream (a shared socket would mix the replies of
    /// concurrently answered queries). Same retry/fail-over policy as <see cref="DnsServer"/>: two extra attempts
    /// per upstream for transient failures, per-query overall deadline.</summary>
    private async Task<byte[]?> FallbackAsync(byte[] query)
    {
        const int maxRetries = 2;
        using var timeout = new CancellationTokenSource(_fallbackTimeout);
        foreach (var upstream in _upstreams)
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            for (var attempt = 0; attempt <= maxRetries; attempt++)
            {
                if (attempt > 0)
                {
                    try { await Task.Delay(TimeSpan.FromMilliseconds(100 * (1 << (attempt - 1))), timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return null; }
                }
                try
                {
                    await udp.SendAsync(query, upstream, timeout.Token).ConfigureAwait(false);
                    var receiveTask = udp.ReceiveAsync(timeout.Token).AsTask();
                    var completed = await Task.WhenAny(receiveTask, Task.Delay(Timeout.Infinite, timeout.Token)).ConfigureAwait(false);
                    if (completed == receiveTask)
                    {
                        var buf = receiveTask.Result.Buffer;
                        if (DnsWire.TryParseResponse(buf, out _, out var rcode, out _, out _) && rcode == DnsWire.RcodeServFail && attempt < maxRetries)
                            continue; // transient upstream failure — retry, then fail over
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

    /// <summary>Disposes the DoH client this responder was given (it owns it). In-flight answers finish on their
    /// own; a late write into a dead tunnel is swallowed.</summary>
    public void Dispose()
    {
        try { _doh?.Dispose(); } catch { /* already gone — DohClient.Dispose is idempotent */ }
    }
}
