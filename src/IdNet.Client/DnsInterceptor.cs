using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core;

namespace IdNet.Client;

/// <summary>The extended-mode DNS proxy (127.0.0.1:<see cref="DefaultPort"/>): marked applications' :53 queries are
/// redirected here by the <c>IDNET_EXT_DNS</c> nat chain (<see cref="AppRouting.InstallDnsRedirect"/>). Per query:
/// include match → resolve via mesh DNS (the server's policy endpoint, reachable through the TUN in every mode);
/// exclude or no match → resolve via the real system resolver. Resolved IPs of INCLUDED domains are added to the
/// nftables <c>idnet_domain_ips</c> set with their DNS TTL, so subsequent connections to them ride the mesh; A
/// records only (the mesh is IPv4-only). The interceptor's own upstream sockets carry
/// <see cref="AppRouting.InternalMark"/> so they are exempt from the system-DNS redirection — excluded domains
/// must resolve off-mesh.</summary>
public sealed class DnsInterceptor : IDisposable
{
    private readonly DomainRuleEngine _engine;
    private IReadOnlyList<IPEndPoint> _meshDns; // swapped at runtime by SetMeshUpstreams (DNS policy hot-swap)
    private readonly IReadOnlyList<IPEndPoint> _systemDns;
    private readonly Action<string>? _diag;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _task;
    private readonly ConcurrentDictionary<string, DnsCacheEntry> _cache = new();
    private readonly int _port;

    public const int DefaultPort = 1053;
    internal const int MinTtlSeconds = 30;   // floor: keep a usable record alive at least this long
    internal const int MaxTtlSeconds = 86_400; // cap: never pin an IP in the routing set for more than a day

    public DnsInterceptor(int port, DomainRuleEngine engine, IReadOnlyList<IPEndPoint> meshDns,
        IReadOnlyList<IPEndPoint>? systemDns = null, Action<string>? diag = null)
    {
        _port = port;
        _engine = engine;
        _meshDns = meshDns;
        _systemDns = systemDns ?? [new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53)];
        _diag = diag;
    }

    public void Start()
    {
        _cts = new CancellationTokenSource();
        _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, _port)); // throws when the port is taken — caller decides
        _task = Task.Run(() => Loop(_cts.Token), _cts.Token);
        _ = Task.Run(() => EvictLoop(_cts.Token), _cts.Token);
        _diag?.Invoke($"dns interceptor: listening on 127.0.0.1:{_port}");
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _udp?.Dispose(); } catch { }
        try { _task?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts?.Dispose();
        _cts = null;
        _udp = null;
        _task = null;
    }

    public void Dispose() => Stop();

    /// <summary>Re-points the mesh-DNS upstream (the server's DNS policy changed at runtime). A no-op when empty.</summary>
    public void SetMeshUpstreams(IReadOnlyList<IPEndPoint> endpoints)
    {
        if (endpoints.Count == 0) return;
        _meshDns = endpoints;
        _diag?.Invoke("dns interceptor: mesh upstream updated");
    }

    /// <summary>The TTL-tracked cache of resolved include-domain IPs — the /api/dns-cache debug surface.</summary>
    public IReadOnlyDictionary<string, DnsCacheEntry> GetCache() => _cache;

    private async Task Loop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            try
            {
                var result = await _udp.ReceiveAsync(ct);
                _ = Task.Run(() => HandleQuery(result.Buffer, result.RemoteEndPoint), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex) { _diag?.Invoke($"dns interceptor recv: {ex.Message}"); }
        }
    }

    /// <summary>Drops cache entries past their DNS TTL so the debug view reflects what is still routable.</summary>
    private async Task EvictLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), ct); } catch (OperationCanceledException) { break; }
            var now = DateTime.UtcNow;
            foreach (var kv in _cache)
                if (kv.Value.ExpiresUtc <= now) _cache.TryRemove(kv.Key, out _);
        }
    }

    private async Task HandleQuery(byte[] query, IPEndPoint client)
    {
        if (_udp is null) return;
        try
        {
            var domain = ParseDnsName(query);
            if (domain is null) return;

            var (shouldRoute, _) = _engine.Match(domain);
            // snapshot: SetMeshUpstreams may swap the list while we are resolving
            var upstreams = shouldRoute ? _meshDns : _systemDns;

            byte[]? response = null;
            using var client2 = new UdpClient();
            SocketMarking.TryMark(client2.Client, AppRouting.InternalMark); // exempt from the system-DNS redirect (see class docs)
            foreach (var up in upstreams)
            {
                try
                {
                    await client2.SendAsync(query, up);
                    var res = await client2.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    response = res.Buffer;
                    break;
                }
                catch { continue; }
            }
            if (response is null) response = BuildNxDomain(query);

            // Only INCLUDED domains feed the routing set: their IPs must ride the mesh, everything else stays untouched.
            if (shouldRoute && response.Length > 12)
            {
                foreach (var (ip, ttl) in ParseAResponse(response))
                {
                    var t = Math.Clamp(ttl, MinTtlSeconds, MaxTtlSeconds);
                    _cache[ip] = new DnsCacheEntry(ip, domain, DateTime.UtcNow.AddSeconds(t));
                    try { AppRouting.AddDomainIp(ip, t); } catch { /* nft gone mid-session — teardown flushes anyway */ }
                }
            }

            try { await _udp.SendAsync(response, client); } catch { }
        }
        catch (Exception ex) { _diag?.Invoke($"dns interceptor handle: {ex.Message}"); }
    }

    /// <summary>The first question's qname from a DNS packet (lowercased, trailing dot stripped), or null when unparseable.</summary>
    internal static string? ParseDnsName(byte[] packet)
    {
        if (packet.Length < 12) return null;
        int offset = 12;
        var parts = new List<string>();
        while (offset < packet.Length)
        {
            int len = packet[offset];
            if (len == 0) break;
            if ((len & 0xC0) == 0xC0) break; // compression pointer — not expected in a question section
            offset++;
            if (offset + len > packet.Length) return null;
            parts.Add(System.Text.Encoding.ASCII.GetString(packet, offset, len));
            offset += len;
        }
        return parts.Count > 0 ? string.Join(".", parts).ToLowerInvariant() : null;
    }

    /// <summary>The A records of a DNS response as (ip, ttlSeconds) pairs. Tolerates compression pointers in the
    /// answer names and skips non-A / malformed RRs.</summary>
    internal static List<(string Ip, int Ttl)> ParseAResponse(byte[] packet)
    {
        var ips = new List<(string, int)>();
        if (packet.Length < 12) return ips;
        int ancount = (packet[6] << 8) | packet[7];
        int offset = 12;
        // skip question
        while (offset < packet.Length)
        {
            int len = packet[offset];
            if (len == 0) { offset++; break; }
            if ((len & 0xC0) == 0xC0) { offset += 2; break; }
            offset += 1 + len;
        }
        offset += 4; // QTYPE + QCLASS
        for (int i = 0; i < ancount && offset + 12 <= packet.Length; i++)
        {
            int nameLen = packet[offset];
            if ((nameLen & 0xC0) == 0xC0) offset += 2; else { while (offset < packet.Length && packet[offset] != 0) offset += packet[offset] + 1; offset++; }
            if (offset + 10 > packet.Length) break;
            int rtype = (packet[offset] << 8) | packet[offset + 1];
            int ttl = (int)(((uint)packet[offset + 4] << 24) | ((uint)packet[offset + 5] << 16) | ((uint)packet[offset + 6] << 8) | packet[offset + 7]);
            int rdlength = (packet[offset + 8] << 8) | packet[offset + 9];
            offset += 10;
            if (rtype == 1 && rdlength == 4 && offset + 4 <= packet.Length)
            {
                var ip = $"{packet[offset]}.{packet[offset + 1]}.{packet[offset + 2]}.{packet[offset + 3]}";
                ips.Add((ip, ttl));
            }
            offset += rdlength;
        }
        return [.. ips];
    }

    private static byte[] BuildNxDomain(byte[] query)
    {
        var resp = new byte[query.Length];
        Array.Copy(query, resp, query.Length);
        if (resp.Length >= 4) { resp[2] |= 0x80; resp[3] = 0x03; } // QR=1, RCODE=NXDOMAIN
        return resp;
    }
}

public sealed record DnsCacheEntry(string Ip, string Domain, DateTime ExpiresUtc);
