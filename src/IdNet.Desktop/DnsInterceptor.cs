using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using IdNet.Core;

namespace IdNet.Desktop;

public sealed class DnsInterceptor : IDisposable
{
    private readonly int _port;
    private readonly DomainRuleEngine _engine;
    private readonly IReadOnlyList<IPEndPoint> _meshDns;
    private readonly IReadOnlyList<IPEndPoint> _systemDns;
    private readonly Action<string>? _diag;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;
    private Task? _task;
    private readonly ConcurrentDictionary<string, DnsCacheEntry> _cache = new();

    public const int DefaultPort = 1053;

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
        _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, _port));
        _task = Task.Run(() => Loop(_cts.Token));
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

    private async Task HandleQuery(byte[] query, IPEndPoint client)
    {
        if (_udp is null) return;
        try
        {
            var domain = ParseDnsName(query);
            if (domain is null) return;

            var (shouldRoute, _) = _engine.Match(domain);
            var upstreams = shouldRoute ? _meshDns : _systemDns;

            byte[]? response = null;
            using var client2 = new UdpClient();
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

            if (shouldRoute && response.Length > 12)
            {
                var ips = ParseAResponse(response);
                foreach (var ip in ips)
                {
                    _cache[ip] = new DnsCacheEntry(ip, domain, DateTime.UtcNow.AddSeconds(300));
                    try { AppRouting.AddDomainIp(ip, 300); } catch { }
                }
            }

            try { await _udp.SendAsync(response, client); } catch { }
        }
        catch (Exception ex) { _diag?.Invoke($"dns interceptor handle: {ex.Message}"); }
    }

    private static string? ParseDnsName(byte[] packet)
    {
        if (packet.Length < 12) return null;
        int offset = 12;
        var parts = new List<string>();
        while (offset < packet.Length)
        {
            int len = packet[offset];
            if (len == 0) break;
            if ((len & 0xC0) == 0xC0) break; // compression pointer
            offset++;
            if (offset + len > packet.Length) return null;
            parts.Add(System.Text.Encoding.ASCII.GetString(packet, offset, len));
            offset += len;
        }
        return parts.Count > 0 ? string.Join(".", parts) : null;
    }

    private static List<string> ParseAResponse(byte[] packet)
    {
        var ips = new List<string>();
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
            int rdlength = (packet[offset + 8] << 8) | packet[offset + 9];
            offset += 10;
            if (rtype == 1 && rdlength == 4 && offset + 4 <= packet.Length)
            {
                ips.Add($"{packet[offset]}.{packet[offset + 1]}.{packet[offset + 2]}.{packet[offset + 3]}");
            }
            offset += rdlength;
        }
        return ips;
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
