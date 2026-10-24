using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>TunDnsResponder (Android, plan dns-two-mode-unification — resurrected from the archived
/// android-dns-over-https design, adapted to the no-fallback rules): the DNS packets that ride the VPN tunnel fd are
/// recognised (TunIp), answered from the directory / the DoH client in that order, and the replies come back as IP
/// packets with valid checksums. A pinned DoH provider host is answered from a pre-resolved cache so the provider's
/// own name never recurses through the responder that serves its requests. There is NO plain-UDP fallback: a DoH
/// failure (or a missing provider) answers SERVFAIL, the same posture as the desktop resolver.</summary>
public class TunDnsResponderTests
{
    private const string DohUrl = "https://doh.test/dns-query";
    private static readonly IPAddress AnswerIp = IPAddress.Parse("93.184.216.34");

    /// <summary>Collects the response packets the responder writes (the tunnel-fd stand-in).</summary>
    private sealed class Sink
    {
        private readonly ManualResetEventSlim _set = new(false);
        private byte[]? _last;
        public List<byte[]> All { get; } = [];
        public void Write(byte[] pkt)
        {
            lock (All)
            {
                All.Add(pkt);
            }

            _last = pkt;
            _set.Set();
        }
        public byte[] WaitFor(TimeSpan timeout)
        {
            if (!_set.Wait(timeout))
            {
                throw new TimeoutException("the responder wrote no response in time");
            }

            return _last!;
        }
    }

    /// <summary>A DoH client whose scripted provider either answers every query with a NOERROR/A for
    /// <paramref name="answerIp"/> or fails with <paramref name="failStatus"/>.</summary>
    private static DohClient DohClient(IPAddress answerIp, out List<HttpRequestMessage> requests, HttpStatusCode? failStatus = null)
    {
        var seen = new List<HttpRequestMessage>();
        var handler = new ScriptedHandler(req =>
        {
            lock (seen)
            {
                seen.Add(req);
            }

            if (failStatus is { } code)
            {
                return new HttpResponseMessage(code) { Content = new ByteArrayContent([]) };
            }

            var body = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out _))
            {
                var r = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, true, 45, answerIp);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(r) { Headers = { ContentType = new MediaTypeHeaderValue("application/dns-message") } },
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        });
        requests = seen;
        return new DohClient(DohUrl, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag: null, handler);
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _next;
        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> next) => _next = next;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(_next(request));
    }

    private static TunDnsResponder Responder(Sink sink, DohClient? doh, string? pinned = null, IPAddress[]? pinnedIps = null,
        Action<string>? diag = null)
    {
        var peers = new List<MeshPeer> { new("aa", "Alice PC", "100.64.0.10", false, "1.0") };
        var directory = new MeshDeviceDirectory(() => peers);
        return new TunDnsResponder(directory, doh, sink.Write, pinned, pinnedIps, diag);
    }

    /// <summary>Consumes <paramref name="queries"/> one by one and waits until the responder wrote that many answers.</summary>
    private static void ConsumeAll(TunDnsResponder r, Sink sink, IEnumerable<byte[]> queries)
    {
        var expected = 0;
        foreach (var q in queries)
        {
            Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 4000 + expected), q)));
            expected++;
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            lock (sink.All)
            {
                if (sink.All.Count >= expected)
                {
                    return;
                }
            }

            Assert.True(DateTime.UtcNow < deadline, "the responder did not answer every query in time");
            Thread.Sleep(10);
        }
    }

    [Fact]
    public void A_Query_Burst_Logs_No_Per_Query_Success_Lines()
    {
        // plan log-levels-serilog (task 08): successful answers (zone, DoH, pinned provider) are never logged per query.
        var sink = new Sink();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var doh = DohClient(AnswerIp, out _);
        using var r = Responder(sink, doh, pinned: "doh.test", pinnedIps: [IPAddress.Parse("198.51.100.53")], diag: diag.Enqueue);

        ConsumeAll(r, sink, Enumerable.Range(0, 30).Select(i => (i % 3) switch
        {
            0 => DnsWire.BuildQuery((ushort)i, $"host{i}.example.com", DnsWire.TypeA),
            1 => DnsWire.BuildQuery((ushort)i, i % 2 == 0 ? "alice-pc.work.idnet" : "ghost.work.idnet", DnsWire.TypeA),
            _ => DnsWire.BuildQuery((ushort)i, "doh.test", DnsWire.TypeA),
        }));

        Assert.Empty(diag);
    }

    [Fact]
    public void A_Failure_Burst_Logs_One_Throttled_Line()
    {
        var sink = new Sink();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var doh = DohClient(AnswerIp, out _, HttpStatusCode.InternalServerError);
        using var r = Responder(sink, doh, diag: diag.Enqueue);

        ConsumeAll(r, sink, Enumerable.Range(0, 20).Select(i => DnsWire.BuildQuery((ushort)i, $"host{i}.example.com", DnsWire.TypeA)));

        var line = Assert.Single(diag); // 20 SERVFAILs inside one 30 s window -> one line; the rest wait for the next emission
        Assert.Contains("SERVFAIL (DoH failed", line);
    }

    // ---- TunIp codec ---------------------------------------------------------------

    private static byte[] QueryPacket(IPEndPoint from, byte[] dnsQuery)
    {
        var src = from.Address.GetAddressBytes();
        var dst = IPAddress.Loopback.GetAddressBytes();
        var udpLen = 8 + dnsQuery.Length;
        var pkt = new byte[20 + udpLen];
        pkt[0] = 0x45; // IPv4, IHL 5
        pkt[3] = (byte)pkt.Length;
        pkt[8] = 64;
        pkt[9] = 17; // UDP
        src.CopyTo(pkt.AsSpan(12));
        dst.CopyTo(pkt.AsSpan(16));
        pkt[20] = (byte)(from.Port >> 8); pkt[21] = (byte)from.Port;
        pkt[22] = 0; pkt[23] = 53;
        pkt[24] = 0; pkt[25] = (byte)udpLen;
        dnsQuery.CopyTo(pkt.AsSpan(28));
        return pkt;
    }

    private static (IPEndPoint Src, IPEndPoint Dst, byte[] Payload) ParseUdp(byte[] pkt)
    {
        var ihl = (pkt[0] & 0x0F) * 4;
        var src = new IPEndPoint(new IPAddress(pkt.AsSpan(12, 4).ToArray()), (pkt[ihl] << 8) | pkt[ihl + 1]);
        var dst = new IPEndPoint(new IPAddress(pkt.AsSpan(16, 4).ToArray()), (pkt[ihl + 2] << 8) | pkt[ihl + 3]);
        var len = ((pkt[ihl + 4] << 8) | pkt[ihl + 5]) - 8;
        return (src, dst, pkt.AsSpan(ihl + 8, len).ToArray());
    }

    [Fact]
    public void TryParseDnsQuery_Extracts_The_Source_And_The_Raw_Query()
    {
        var query = DnsWire.BuildQuery(0xABCD, "example.com", DnsWire.TypeA);
        var from = new IPEndPoint(IPAddress.Parse("192.168.1.50"), 41234);
        var pkt = QueryPacket(from, query);

        Assert.True(TunIp.TryParseDnsQuery(pkt, out var source, out var payload));
        Assert.Equal(from, source);
        Assert.Equal(query, payload);
    }

    [Theory]
    [InlineData(6, 0)]   // TCP (the mesh's own traffic)
    [InlineData(17, 80)] // UDP, but not the DNS port
    public void TryParseDnsQuery_Rejects_Non_Dns_Packets(int ipProto, int dport)
    {
        var from = new IPEndPoint(IPAddress.Parse("192.168.1.50"), 41234);
        var pkt = QueryPacket(from, DnsWire.BuildQuery(1, "example.com", DnsWire.TypeA));
        pkt[9] = (byte)ipProto;
        if (ipProto == 17) { pkt[23] = (byte)dport; }
        Assert.False(TunIp.TryParseDnsQuery(pkt, out _, out _));
    }

    [Fact]
    public void TryParseDnsQuery_Rejects_Dns_Bound_For_Anywhere_Else()
    {
        var pkt = QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 5353), DnsWire.BuildQuery(1, "example.com", DnsWire.TypeA));
        pkt[16] = 1; pkt[17] = 1; pkt[18] = 1; pkt[19] = 1; // dst 1.1.1.1, not 127.0.0.1
        Assert.False(TunIp.TryParseDnsQuery(pkt, out _, out _));
    }

    [Fact]
    public void BuildResponse_Ip_And_Udp_Checksums_Verify()
    {
        var r = DnsWire.BuildResponse(1, "example.com", DnsWire.TypeA, DnsWire.RcodeNoError, true, 60, AnswerIp);
        var pkt = TunIp.BuildResponse(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 41234), r);

        // With a correct checksum embedded, the one's-complement sum over the covered bytes is 0xFFFF.
        Assert.Equal((ushort)0xFFFF, Sum16(pkt.AsSpan(0, 20))); // IP header
        var (src, dst, _) = ParseUdp(pkt);
        var pseudo = new byte[12];
        src.Address.GetAddressBytes().CopyTo(pseudo);
        dst.Address.GetAddressBytes().CopyTo(pseudo.AsSpan(4));
        pseudo[9] = 17;
        var udpLen = pkt.Length - 20;
        pseudo[10] = (byte)(udpLen >> 8); pseudo[11] = (byte)udpLen;
        Assert.Equal((ushort)0xFFFF, Fold((uint)Sum16(pseudo) + Sum16(pkt.AsSpan(20)))); // pseudo-header + UDP segment
    }

    private static ushort Sum16(ReadOnlySpan<byte> data)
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

        while (sum >> 16 != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)sum;
    }

    private static ushort Fold(uint sum)
    {
        while (sum >> 16 != 0)
        {
            sum = (sum & 0xFFFF) + (sum >> 16);
        }

        return (ushort)sum;
    }

    // ---- the responder --------------------------------------------------------------

    private static (ushort Id, int Rcode, string Name, List<(ushort Type, int Ttl, IPAddress? A, string? Cname)> Answers) ParseDnsResponse(byte[] pkt)
    {
        var (src, dst, payload) = ParseUdp(pkt);
        Assert.Equal(IPAddress.Loopback, src.Address);
        Assert.Equal(53, src.Port);
        Assert.True(DnsWire.TryParseResponse(payload, out var id, out var rcode, out var name, out var answers));
        return (id, rcode, name, answers);
    }

    [Fact]
    public void Zone_Query_Is_Answered_From_The_Directory()
    {
        var sink = new Sink();
        using var r = Responder(sink, doh: null);
        var query = DnsWire.BuildQuery(0x11, "alice-pc.work.idnet", DnsWire.TypeA);
        var from = new IPEndPoint(IPAddress.Parse("192.168.1.50"), 41234);

        Assert.True(r.Consume(QueryPacket(from, query)));

        var (id, rcode, _, answers) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(0x11, id);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("100.64.0.10"), Assert.Single(answers).A);
    }

    [Fact]
    public void An_Unknown_Zone_Device_Is_Nxdomain()
    {
        var sink = new Sink();
        using var r = Responder(sink, doh: null);
        var query = DnsWire.BuildQuery(0x12, "ghost.work.idnet", DnsWire.TypeA);

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 1), query)));

        var (_, rcode, _, answers) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(DnsWire.RcodeNxDomain, rcode);
        Assert.Empty(answers);
    }

    [Fact]
    public void A_Foreign_Name_Goes_Over_Doh()
    {
        var sink = new Sink();
        using var doh = DohClient(AnswerIp, out var requests);
        using var r = Responder(sink, doh);
        var query = DnsWire.BuildQuery(0x13, "www.example.com", DnsWire.TypeA);

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 2), query)));

        var (id, rcode, name, answers) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(0x13, id);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("www.example.com", name);
        Assert.Equal(AnswerIp, Assert.Single(answers).A);
        Assert.Single(requests); // the provider really was consulted
    }

    [Fact]
    public void DoH_Failure_Is_Servfail_With_No_Udp_Fallback()
    {
        // plan dns-two-mode-unification: no plain-UDP upstream machinery exists at all — a provider failure is a
        // SERVFAIL (the phone retries), exactly like the desktop resolver, never a plaintext :53 leak.
        var sink = new Sink();
        using var doh = DohClient(AnswerIp, out _, HttpStatusCode.InternalServerError);
        using var r = Responder(sink, doh);
        var query = DnsWire.BuildQuery(0x15, "www.example.com", DnsWire.TypeA);

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 4), query)));

        var (_, rcode, _, answers) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(10)));
        Assert.Equal(DnsWire.RcodeServFail, rcode);
        Assert.Empty(answers);
    }

    [Fact]
    public void A_Missing_Provider_Is_Servfail_Too()
    {
        var sink = new Sink();
        using var r = Responder(sink, doh: null);
        var query = DnsWire.BuildQuery(0x15a, "www.example.com", DnsWire.TypeA);

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 4), query)));

        var (_, rcode, _, answers) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(DnsWire.RcodeServFail, rcode);
        Assert.Empty(answers);
    }

    [Fact]
    public void The_Pinned_Provider_Host_Is_Answered_From_The_Cache_Without_Touching_Doh()
    {
        var sink = new Sink();
        using var doh = DohClient(AnswerIp, out var requests);
        var pinned = IPAddress.Parse("198.51.100.53");
        using var r = Responder(sink, doh, pinned: "doh.test", pinnedIps: [pinned]);
        var query = DnsWire.BuildQuery(0x16, "doh.test", DnsWire.TypeA);

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 5), query)));

        var (_, rcode, name, answers) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("doh.test", name);
        Assert.Equal(pinned, Assert.Single(answers).A);
        Assert.Empty(requests); // the recursion guard: the provider's own name never goes over DoH
    }

    [Fact]
    public void A_Pinned_Host_Without_A_Cache_Is_Servfail_And_Doh_Is_Skipped()
    {
        // The pre-resolve failed at connect time: fail fast instead of letting the provider's name recurse
        // (DoH request -> resolve provider -> this responder -> DoH request -> …).
        var sink = new Sink();
        using var doh = DohClient(AnswerIp, out var requests);
        using var r = Responder(sink, doh, pinned: "doh.test", pinnedIps: []);
        var query = DnsWire.BuildQuery(0x17, "doh.test", DnsWire.TypeA);

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 6), query)));

        var (_, rcode, _, _) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(DnsWire.RcodeServFail, rcode);
        Assert.Empty(requests);
    }

    [Fact]
    public void A_Malformed_Dns_Payload_Is_Answered_Formerr()
    {
        var sink = new Sink();
        using var r = Responder(sink, doh: null);
        var from = new IPEndPoint(IPAddress.Parse("192.168.1.50"), 7);
        var pkt = QueryPacket(from, [0x18, 0x19, 0, 0, 1, 2, 3, 4, 5]); // starts like a header, is not a query

        Assert.True(r.Consume(pkt)); // it IS bound for 127.0.0.1:53 — we own the reply, malformed or not

        var (_, dst, payload) = ParseUdp(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(from, dst); // the reply goes back to the querier
        Assert.Equal(12, payload.Length);
        Assert.Equal(0x18, payload[0]); // the id is echoed when salvageable
        Assert.Equal(DnsWire.RcodeFormErr, payload[3] & 0x0F);
    }

    [Fact]
    public void Mesh_Traffic_Is_Not_Consumed()
    {
        var sink = new Sink();
        using var r = Responder(sink, doh: null);
        var from = new IPEndPoint(IPAddress.Parse("100.64.0.2"), 443);

        var mesh = QueryPacket(from, DnsWire.BuildQuery(1, "example.com", DnsWire.TypeA));
        mesh[16] = 100; mesh[17] = 64; mesh[18] = 0; mesh[19] = 2; // dst 100.64.0.2, not 127.0.0.1 — mesh traffic
        Assert.False(r.Consume(mesh));
        var tcp = mesh;
        tcp[9] = 6; // and the same as TCP (the mesh's own protocol)
        Assert.False(r.Consume(tcp));
        Assert.Empty(sink.All);
    }
}