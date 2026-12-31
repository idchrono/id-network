using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Dns;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>TunDnsResponder (Android, plan dns-two-mode-unification — resurrected from the archived
/// android-dns-over-https design, adapted to the no-fallback rules): the DNS packets that ride the tunnel fd are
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
        Action<string>? diag = null, IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>? extraPins = null,
        Action<string, IReadOnlyList<IPAddress>, int>? onForwardedAnswer = null)
    {
        var peers = new List<MeshPeer> { new("aa", "Alice PC", "100.64.0.10", false, "1.0") };
        var directory = new MeshDeviceDirectory(() => peers);
        var forwarder = doh is null ? null : new DnsForwarder([new DnsForwarder.Provider(DohUrl)], null, (p, d) => doh);
        Dictionary<string, IReadOnlyList<IPAddress>>? pins = null;
        if (pinned is not null || extraPins is not null)
        {
            pins = new Dictionary<string, IReadOnlyList<IPAddress>>();
            if (pinned is not null)
            {
                pins[pinned] = pinnedIps ?? [];
            }

            if (extraPins is not null)
            {
                foreach (var (host, ips) in extraPins)
                {
                    pins[host] = ips;
                }
            }
        }

        return new TunDnsResponder(directory, forwarder, sink.Write, pins, diag, null, onForwardedAnswer);
    }

    /// <summary>Consumes <paramref name="queries"/> one by one and waits until the responder wrote that many answers.
    /// Spec #617: the old Thread.Sleep sampling loop rides the shared <see cref="Wait"/> helper — the 10 s deadline
    /// becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; a miss throws rather than reaching
    /// the old assert (the test fails either way).</summary>
    private static async Task ConsumeAll(TunDnsResponder r, Sink sink, IEnumerable<byte[]> queries)
    {
        var expected = 0;
        foreach (var q in queries)
        {
            Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 4000 + expected), q)));
            expected++;
        }

        await Wait.UntilAsync(() => { lock (sink.All) { return sink.All.Count >= expected; } }, TimingBudget.Beat(500));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Query_Burst_Logs_No_Per_Query_Success_Lines()
    {
        // plan log-levels-serilog (task 08): successful answers (zone, DoH, pinned provider) are never logged per query.
        var sink = new Sink();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var doh = DohClient(AnswerIp, out _);
        using var r = Responder(sink, doh, pinned: "doh.test", pinnedIps: [IPAddress.Parse("198.51.100.53")], diag: diag.Enqueue);

        await ConsumeAll(r, sink, Enumerable.Range(0, 30).Select(i => (i % 3) switch
        {
            0 => DnsWire.BuildQuery((ushort)i, $"host{i}.example.com", DnsWire.TypeA),
            1 => DnsWire.BuildQuery((ushort)i, i % 2 == 0 ? "alice-pc.work.idnet" : "ghost.work.idnet", DnsWire.TypeA),
            _ => DnsWire.BuildQuery((ushort)i, "doh.test", DnsWire.TypeA),
        }));

        Assert.Empty(diag);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Failure_Burst_Logs_One_Throttled_Line()
    {
        var sink = new Sink();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var doh = DohClient(AnswerIp, out _, HttpStatusCode.InternalServerError);
        using var r = Responder(sink, doh, diag: diag.Enqueue);

        await ConsumeAll(r, sink, Enumerable.Range(0, 20).Select(i => DnsWire.BuildQuery((ushort)i, $"host{i}.example.com", DnsWire.TypeA)));

        var line = Assert.Single(diag); // 20 SERVFAILs inside one 30 s window -> one line; the rest wait for the next emission
        Assert.Contains("SERVFAIL (DoH failed", line);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135: a mixed list answers foreign names on the PLAIN transport, protect() and all
    public async Task Mixed_List_Plain_Entry_Answers_On_Protected_Sockets_And_Pins_Stay_Explicit()
    {
        using var server = new FakePlainDnsServer();
        server.UdpAct = (query, _) => DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out bool _)
            ? DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, true, 45, IPAddress.Parse("198.51.100.9"))
            : null;
        // Issue #628: the responder answers each query off the reader thread, and DnsForwarder builds its
        // PlainDnsClient ONCE (ctor) — stateless per query, one socket per dial through the protect() seam. The two
        // forwards below (foreign.example, then the plain address) therefore run CONCURRENTLY on that one client and
        // both call protectSocket; the collection rides a lock — a plain List lost one of the two Adds under the
        // full-suite storm (the count read 1, not 2, while both answers landed).
        var protectedSockets = new List<System.Net.Sockets.Socket>();
        var protectGate = new object();
        var plainEp = new IPEndPoint(IPAddress.Loopback, server.Port);
        var forwarder = new DnsForwarder(
            [new DnsForwarder.Provider($"127.0.0.1:{server.Port}", [IPAddress.Loopback], plainEp)],
            null,
            (p, d) => p.Endpoint is { } ep
                ? new PlainDnsClient(ep, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, d, protectSocket: s2 => { lock (protectGate) { protectedSockets.Add(s2); } return true; })
                : throw new InvalidOperationException("no DoH client in this shape"));

        var peers = new List<MeshPeer> { new("aa", "Alice PC", "100.64.0.10", false, "1.0") };
        var sink = new Sink();
        var pins = new Dictionary<string, IReadOnlyList<IPAddress>>
        {
            ["doh.test"] = [IPAddress.Parse("198.51.100.53")], // a real DoH host: guard name stands
            ["127.0.0.1:5353"] = [],                            // a plain entry mistakenly offered as a pin key — skipped explicitly
        };
        using var r = new TunDnsResponder(new MeshDeviceDirectory(() => peers), forwarder, sink.Write, pins);

        await ConsumeAll(r, sink, [
            DnsWire.BuildQuery(1, "foreign.example", DnsWire.TypeA),   // → plain transport
            DnsWire.BuildQuery(2, "doh.test", DnsWire.TypeA),          // → pin map, no dial
            DnsWire.BuildQuery(3, "127.0.0.1", DnsWire.TypeA),         // the plain address is NOT a guard name — forwarded
        ]);

        var answers = sink.All.Select(ReadFirstA).ToDictionary(x => x.Id, x => x.FirstA); // answers land in completion order — key by query id
        Assert.Equal("198.51.100.9", answers[1]); // forwarded over the plain socket…
        Assert.Equal(2, protectedSockets.Count);  // …one per forward, each created on the protect() seam — the DoH transport never ran
        Assert.All(protectedSockets, s2 => Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, s2.AddressFamily)); // UDP sockets, plain transport only
        Assert.Equal("198.51.100.53", answers[2]); // …while the DoH guard name still answers from the map
        Assert.Equal("198.51.100.9", answers[3]);  // and a query for the plain address itself rides the forwarder, not the map
        Assert.Equal(2, server.UdpExchanges);
    }

    private static (int Id, string FirstA) ReadFirstA(byte[] ipPacket)
    {
        // tun IP packet → UDP payload → DNS response → id + first A record.
        var ihl = (ipPacket[0] & 0x0f) * 4;
        var dns = new byte[ipPacket.Length - ihl - 8]; // IP header + UDP header, then the DNS message
        Array.Copy(ipPacket, ihl + 8, dns, 0, dns.Length);
        Assert.True(DnsWire.TryParseResponse(dns, out var id, out _, out _, out var answers2) && answers2.Count > 0);
        return (id, answers2[0].A!.ToString());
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseDnsQuery_Extracts_The_Source_And_The_Raw_Query()
    {
        var query = DnsWire.BuildQuery(0xABCD, "example.com", DnsWire.TypeA);
        var from = new IPEndPoint(IPAddress.Parse("192.168.1.50"), 41234);
        var pkt = QueryPacket(from, query);

        Assert.True(TunIp.TryParseDnsQuery(pkt, out var source, out var payload));
        Assert.Equal(from, source);
        Assert.Equal(query, payload);
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseDnsQuery_Rejects_Dns_Bound_For_Anywhere_Else()
    {
        var pkt = QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 5353), DnsWire.BuildQuery(1, "example.com", DnsWire.TypeA));
        pkt[16] = 1; pkt[17] = 1; pkt[18] = 1; pkt[19] = 1; // dst 1.1.1.1, not 127.0.0.1
        Assert.False(TunIp.TryParseDnsQuery(pkt, out _, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Zone_Aaaa_Query_Is_Answered_From_The_Directory_V6_Half() // spec #639: the phone's resolver gets the AAAA record beside the A
    {
        var sink = new Sink();
        var peers = new List<MeshPeer> { new("aa", "Alice PC", "100.64.0.10", false, "1.0", OverlayIpv6: "fd6a:f42c:9107::10") };
        using var r = new TunDnsResponder(new MeshDeviceDirectory(() => peers), null, sink.Write);
        var query = DnsWire.BuildQuery(0x13, "alice-pc.work.idnet", DnsWire.TypeAAAA);
        var from = new IPEndPoint(IPAddress.Parse("192.168.1.50"), 41235);

        Assert.True(r.Consume(QueryPacket(from, query)));

        var (_, rcode, _, answers) = ParseDnsResponse(sink.WaitFor(TimeSpan.FromSeconds(5)));
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        var aaaa = Assert.Single(answers);
        Assert.Equal(DnsWire.TypeAAAA, aaaa.Type);
        Assert.Equal(IPAddress.Parse("fd6a:f42c:9107::10"), aaaa.A); // the AAAA matches the directory
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Zone_Match_Needs_A_Label_Boundary_Foreign_Lookalikes_Go_Over_Doh()
    {
        var sink = new Sink();
        using var doh = DohClient(AnswerIp, out var requests);
        using var r = Responder(sink, doh);

        await ConsumeAll(r, sink, [
            DnsWire.BuildQuery(1, "foo.rapidnet", DnsWire.TypeA),       // ends in the zone's letters — a foreign label
            DnsWire.BuildQuery(2, "corpidnet", DnsWire.TypeA),
            DnsWire.BuildQuery(3, "alice-pc.net.idnet", DnsWire.TypeA), // a member in the zone
            DnsWire.BuildQuery(4, "idnet", DnsWire.TypeA),              // the bare zone apex
        ]);

        var byId = sink.All.Select(ParseDnsResponse).ToDictionary(x => x.Id); // answers land in completion order
        Assert.Equal(AnswerIp, Assert.Single(byId[1].Answers).A);
        Assert.Equal(AnswerIp, Assert.Single(byId[2].Answers).A);
        Assert.Equal(IPAddress.Parse("100.64.0.10"), Assert.Single(byId[3].Answers).A);
        Assert.Equal(DnsWire.RcodeNxDomain, byId[4].Rcode);
        Assert.Equal(2, requests.Count); // only the two lookalikes reached the provider
    }

    /// <summary>A provider whose answers wait on <paramref name="release"/> — a hung upstream.</summary>
    private sealed class BlockingHandler(Task release, Action onEnter) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            onEnter();
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            await release;
            Assert.True(DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out var rd));
            var r = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 45, AnswerIp);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(r) { Headers = { ContentType = new MediaTypeHeaderValue("application/dns-message") } },
            };
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Query_Storm_Keeps_At_Most_32_Resolutions_In_Flight_And_Counts_The_Drops()
    {
        // spec #321 item 8: a random-subdomain storm from a local app must not spawn one task + one DoH request per
        // name — the responder shares DnsServer's 32-slot in-flight cap and drops (and counts) the rest.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var sink = new Sink();
        using var doh = new DohClient(DohUrl, TimeSpan.FromSeconds(30), retries: 0, useSocketMark: false, diag: null,
            new BlockingHandler(release.Task, () => Interlocked.Increment(ref entered)));
        using var r = Responder(sink, doh);

        for (var i = 0; i < 100; i++)
        {
            var q = DnsWire.BuildQuery((ushort)i, $"storm{i}.example.com", DnsWire.TypeA);
            Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 4000 + i), q))); // ours either way — never mesh traffic
        }

        await ControlClient.WaitUntilAsync(() => Volatile.Read(ref entered) >= 32, CancellationToken.None, timeoutMs: 10_000);
        await Task.Delay(200); // margin beat — a 33rd resolution would have reached the provider by now
        Assert.Equal(32, Volatile.Read(ref entered));
        Assert.Equal(68, r.DroppedQueries);

        release.SetResult();
        await ControlClient.WaitUntilAsync(() => { lock (sink.All) { return sink.All.Count >= 32; } }, CancellationToken.None, timeoutMs: 10_000);
        await Task.Delay(100);
        lock (sink.All)
        {
            Assert.Equal(32, sink.All.Count); // the admitted ones are answered; the dropped ones never are (the stub retries)
        }

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 5000), DnsWire.BuildQuery(500, "after.example.com", DnsWire.TypeA))));
        await ControlClient.WaitUntilAsync(() => { lock (sink.All) { return sink.All.Count >= 33; } }, CancellationToken.None, timeoutMs: 10_000); // the slots came back
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Pin_Map_Answers_Every_Provider_Host_Not_Just_One()
    {
        // AC (#131): with an ordered multi-provider list the recursion guard must cover EVERY provider host, not
        // just the first one — each answers from its own pin, none of them touches DoH.
        var sink = new Sink();
        using var doh = DohClient(AnswerIp, out var requests);
        var pin1 = IPAddress.Parse("198.51.100.5");
        var pin2 = IPAddress.Parse("198.51.100.9");
        using var r = Responder(sink, doh, extraPins: new Dictionary<string, IReadOnlyList<IPAddress>>
        {
            ["dns.test"] = [pin1],
            ["adguard.test"] = [pin2],
            ["broken.test"] = [], // this provider failed its pre-resolve
        });

        // One sink collects everything — read answers BY INDEX (WaitFor returns the last write, which races with
        // the next answer when one responder handles several queries).
        async Task<byte[]> Await(int n)
        {
            // Spec #617: the old Thread.Sleep sampling loop rides the shared typed Wait helper — the 5 s deadline
            // becomes a TimingBudget.Beat ratio of the 20 ms sampling beat; a miss throws rather than reaching the
            // old assert (the test fails either way).
            return await Wait.UntilAsync<byte[]>(() => { lock (sink.All) { return sink.All.Count >= n ? sink.All[n - 1] : null; } }, _ => true, TimingBudget.Beat(250));
        }

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 5), DnsWire.BuildQuery(0x16, "dns.test", DnsWire.TypeA))));
        var (_, rcode, name, answers) = ParseDnsResponse(await Await(1));
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("dns.test", name);
        Assert.Equal(pin1, Assert.Single(answers).A);
        Assert.Equal(300, Assert.Single(answers).Ttl);

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 6), DnsWire.BuildQuery(0x17, "adguard.test", DnsWire.TypeA))));
        (_, rcode, name, answers) = ParseDnsResponse(await Await(2));
        Assert.Equal(pin2, Assert.Single(answers).A); // the SECOND provider host — the whole point of the map

        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 7), DnsWire.BuildQuery(0x18, "broken.test", DnsWire.TypeA))));
        (_, rcode, _, _) = ParseDnsResponse(await Await(3));
        Assert.Equal(DnsWire.RcodeServFail, rcode); // known host, empty pin: fail fast, never recurse

        Assert.Empty(requests); // none of the pin answers went over DoH — and unknown names still would
        Assert.True(r.Consume(QueryPacket(new IPEndPoint(IPAddress.Parse("192.168.1.50"), 8), DnsWire.BuildQuery(0x19, "www.example.com", DnsWire.TypeA))));
        (_, rcode, _, answers) = ParseDnsResponse(await Await(4));
        Assert.Equal(AnswerIp, Assert.Single(answers).A); // foreign names keep flowing through the forwarder
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    // ---- the onForwardedAnswer observation hook (plan android-dns-observation #160) -------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Forwarded_Answer_Feeds_The_Observer_With_Name_Ips_And_The_Longest_Ttl()
    {
        var sink = new Sink();
        var seen = new List<(string Name, IReadOnlyList<IPAddress> Ips, int Ttl)>();
        var handler = new ScriptedHandler(req =>
        {
            var body = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            var ans = DnsWire.BuildAnswerResponse(body, DnsWire.RcodeNoError,
            [
                (DnsWire.TypeA, 10, IPAddress.Parse("198.51.100.1"), null),
                (DnsWire.TypeA, 99, IPAddress.Parse("198.51.100.2"), null), // the mapping lives as long as its longest-lived answer
            ]);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ans) };
        });
        using var doh = new DohClient(DohUrl, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag: null, handler);
        using var r = Responder(sink, doh, onForwardedAnswer: (n, ips, ttl) => { lock (seen) { seen.Add((n, ips, ttl)); } });

        await ConsumeAll(r, sink, [DnsWire.BuildQuery(1, "forwarded.example", DnsWire.TypeA)]);

        var rec = Assert.Single(seen);
        Assert.Equal("forwarded.example", rec.Name);
        Assert.Equal(["198.51.100.1", "198.51.100.2"], rec.Ips.Select(i => i.ToString()).ToArray());
        Assert.Equal(99, rec.Ttl);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Zone_And_Pinned_Host_Answers_Never_Feed_The_Observer()
    {
        var sink = new Sink();
        var seen = new List<string>();
        using var doh = DohClient(AnswerIp, out _);
        using var r = Responder(sink, doh, pinned: "doh.test", pinnedIps: [IPAddress.Parse("198.51.100.53")],
            onForwardedAnswer: (n, _, _) => { lock (seen) { seen.Add(n); } });

        await ConsumeAll(r, sink, [
            DnsWire.BuildQuery(1, "alice-pc.work.idnet", DnsWire.TypeA), // zone answer — the mesh is not an observation
            DnsWire.BuildQuery(2, "doh.test", DnsWire.TypeA),            // the recursion-guard answer is not a forward either
        ]);

        lock (seen)
        {
            Assert.Empty(seen);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Servfail_And_No_A_Answers_Never_Feed_The_Observer()
    {
        var sink = new Sink();
        var seen = new List<string>();
        var handler = new ScriptedHandler(req =>
        {
            var body = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            Assert.True(DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out _));
            if (name.StartsWith("noanswer", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(DnsWire.BuildAnswerResponse(body, DnsWire.RcodeNoError, [])) }; // NOERROR, zero records
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new ByteArrayContent([]) }; // failed chain → SERVFAIL
        });
        using var doh = new DohClient(DohUrl, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag: null, handler);
        using var r = Responder(sink, doh, onForwardedAnswer: (n, _, _) => { lock (seen) { seen.Add(n); } });

        await ConsumeAll(r, sink, [
            DnsWire.BuildQuery(1, "noanswer.example", DnsWire.TypeA),
            DnsWire.BuildQuery(2, "dead.example", DnsWire.TypeA),
        ]);

        lock (seen)
        {
            Assert.Empty(seen);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Observer_Fault_Still_Delivers_The_Reply()
    {
        var sink = new Sink();
        using var doh = DohClient(AnswerIp, out _);
        using var r = Responder(sink, doh, onForwardedAnswer: (_, _, _) => throw new InvalidOperationException("observer blew up"));

        await ConsumeAll(r, sink, [DnsWire.BuildQuery(1, "host.example", DnsWire.TypeA)]);

        Assert.Equal(AnswerIp.ToString(), ReadFirstA(sink.All[0]).FirstA); // observation is a side channel — the phone's reply is what matters
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Spoofed_Transaction_Id_Never_Reaches_The_Stub()
    {
        // spec #278: the provider answers with a foreign transaction id — the forwarder drops the answer before any
        // hand-off, and what the tunnel stub gets is the failure posture (SERVFAIL), never the spoofed address.
        var sink = new Sink();
        var handler = new ScriptedHandler(req =>
        {
            var body = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            Assert.True(DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out var rd));
            var r = DnsWire.BuildResponse((ushort)(id ^ 0xFF), name, qtype, DnsWire.RcodeNoError, rd, 45, AnswerIp);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(r) { Headers = { ContentType = new MediaTypeHeaderValue("application/dns-message") } } };
        });
        using var doh = new DohClient(DohUrl, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag: null, handler);
        using var r = Responder(sink, doh);

        await ConsumeAll(r, sink, [DnsWire.BuildQuery(1, "host.example", DnsWire.TypeA)]);

        var ipPacket = sink.All[0];
        var ihl = (ipPacket[0] & 0x0f) * 4;
        var dns = new byte[ipPacket.Length - ihl - 8];
        Array.Copy(ipPacket, ihl + 8, dns, 0, dns.Length);
        Assert.True(DnsWire.TryParseResponse(dns, out var replyId, out var rcode, out _, out var answers));
        Assert.Equal(1, replyId); // the stub still gets ITS id…
        Assert.Equal(DnsWire.RcodeServFail, rcode); // …as a failure — the spoofed answer was never served on
        Assert.Empty(answers);
    }
}
