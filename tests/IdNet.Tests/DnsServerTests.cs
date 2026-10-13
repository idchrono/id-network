using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>Embedded DNS server (plan T6) against the fake directory — InMemoryNetworkRegistry is the executable
/// semantics of IDeviceDirectory, so no coordination server is needed here. The server is exercised over real UDP
/// (port 0 = ephemeral) with the same codec both sides use.</summary>
public class DnsServerTests
{
    private static (InMemoryNetworkRegistry Reg, DnsServer Dns) StartFixture()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.AddNetwork(new NetworkInfo("work", "Work", "100.65.1.0/24"));
        reg.AddNetwork(new NetworkInfo("default", "Default", NetworkStore.DefaultSubnet));
        reg.UpsertDevice("work", new DeviceStatus("aa11", "alice", "100.65.1.10", true, DateTime.UtcNow, null));
        reg.UpsertDevice("default", new DeviceStatus("bb22", "legacy", "100.64.0.5", true, DateTime.UtcNow, null));
        var dns = new DnsServer(reg, 0);
        dns.Start();
        return (reg, dns);
    }

    private static (int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers) Query(DnsServer dns, string name, ushort qtype = DnsWire.TypeA) =>
        ControlClient.DnsQuery(dns, name, qtype);

    [Fact]
    public async Task A_Query_Resolves_The_Member_Ip()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, "alice.work.idnet");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        var a = Assert.Single(answers);
        Assert.Equal(DnsWire.TypeA, a.Type);
        Assert.Equal(IPAddress.Parse("100.65.1.10"), a.A);
        Assert.Equal(DnsServer.TtlSeconds, a.Ttl);
    }

    [Fact]
    public async Task Lookup_Is_Case_Insensitive_On_Device_And_Network()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, "ALICE.WORK.IDNET.");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("100.65.1.10"), Assert.Single(answers).A);
    }

    [Fact]
    public async Task Dotted_Name_Part_Normalizes_To_The_Stored_Label()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        reg.UpsertDevice("work", new DeviceStatus("cc33", "alice-pc", "100.65.1.20", true, DateTime.UtcNow, null));
        // "alice.pc" normalizes to "alice-pc" — the same normalization the server applied at registration.
        var (rcode, answers) = Query(dns, "alice.pc.work.idnet");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("100.65.1.20"), Assert.Single(answers).A);
    }

    [Theory]
    [InlineData("ghost.work.idnet")]
    [InlineData("alice.nosuchnet.idnet")]
    [InlineData("work.idnet")]      // bare network label — no device name part
    [InlineData("idnet")]           // the zone apex itself
    public async Task Unknown_Thing_In_Zone_Is_NxDomain(string name)
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, name);
        Assert.Equal(DnsWire.RcodeNxDomain, rcode);
        Assert.Empty(answers);
    }

    [Fact]
    public async Task Foreign_Zone_Is_Refused_Not_NxDomain()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        // REFUSED (not NXDOMAIN) so a resolver stack that lists us first falls back to the next nameserver.
        var (rcode, _) = Query(dns, "www.example.com");
        Assert.Equal(DnsWire.RcodeRefused, rcode);
    }

    [Fact]
    public async Task Aaaa_In_Zone_Is_NoError_Without_Answer()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        var (rcode, answers) = Query(dns, "alice.work.idnet", DnsWire.TypeAAAA);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Empty(answers); // the overlay is IPv4-only
    }

    [Fact]
    public async Task Evicted_Member_Stops_Resolving()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;
        Assert.Equal(DnsWire.RcodeNoError, Query(dns, "alice.work.idnet").Rcode);
        Assert.True(reg.RemoveDevice("work", "aa11"));
        // Offline == NXDOMAIN by construction: the lease may already be handed to someone else.
        Assert.Equal(DnsWire.RcodeNxDomain, Query(dns, "alice.work.idnet").Rcode);
    }

    [Fact]
    public async Task Counters_Separate_Local_Forwarded_And_Failed()
    {
        var (reg, dns) = StartFixture();
        await using var _dns = dns;

        Assert.Equal((0L, 0L, 0L, 0L), dns.Counters);
        Query(dns, "alice.work.idnet"); // zone hit
        Query(dns, "ghost.work.idnet"); // zone NXDOMAIN — still an ANSWERED LOCAL (the operator wants the zone usage)
        Query(dns, "example.com");      // no upstream configured -> REFUSED: a policy answer, NOT a failure
        var c = dns.Counters;
        Assert.Equal(3, c.Queries);
        Assert.Equal(2, c.AnsweredLocal);
        Assert.Equal(0, c.Forwarded);
        Assert.Equal(0, c.Failed);

        // A foreign name with a LIVE upstream is a successful forward (the upstream's REFUSED still counts — it IS a response).
        var (upReg, upstream) = StartFixture();
        await using var _up = upstream;
        var withUp = new DnsServer(reg, 0, upstreams: [new IPEndPoint(IPAddress.Loopback, upstream.Port)]);
        withUp.Start();
        await using var _withUp = withUp;
        Query(withUp, "example.com");
        var c2 = withUp.Counters;
        Assert.Equal(1, c2.Forwarded);
        Assert.Equal(0, c2.Failed);

        // A DEAD upstream SERVFAILS after its retries — that IS a failure (the admin block's red number).
        var dead = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var deadPort = ((IPEndPoint)dead.Client.LocalEndPoint!).Port;
        dead.Dispose();
        var toDead = new DnsServer(reg, 0, upstreams: [new IPEndPoint(IPAddress.Loopback, deadPort)], forwardTimeout: TimeSpan.FromMilliseconds(100));
        toDead.Start();
        await using var _toDead = toDead;
        Query(toDead, "example.com");
        var c3 = toDead.Counters;
        Assert.Equal(0, c3.Forwarded);
        Assert.Equal(1, c3.Failed);
    }

    [Theory]
    [InlineData("Alice Laptop", "alice-laptop")]
    [InlineData("my_host!!", "my-host")]
    [InlineData("  spaced  out  ", "spaced-out")]
    [InlineData("a.b.c", "a-b-c")]
    [InlineData("!!!", "")]
    public void NormalizeName_Maps_Raw_Names_To_Dns_Labels(string raw, string expected) =>
        Assert.Equal(expected, DnsServer.NormalizeName(raw));

    [Fact]
    public void NormalizeName_Caps_At_One_Dns_Label()
    {
        var s = DnsServer.NormalizeName(new string('x', 64));
        Assert.Equal(63, s.Length);
    }

    // ---- forwarded-answer observation (plan exit-node-domain-rules) ------------------------------

    /// <summary>A minimal fake upstream: answers every A query with one record derived from the question name — enough to
    /// exercise the forwarding path and its observer without a real resolver. The per-name answer is what makes response
    /// PAIRING observable in tests (a stolen answer carries another question's IP).</summary>
    private sealed class FakeUpstream : IAsyncDisposable
    {
        public readonly UdpClient Client = new(new IPEndPoint(IPAddress.Loopback, 0));
        public int Port => ((IPEndPoint)Client.Client.LocalEndPoint!).Port;

        /// <summary>The sender endpoint of the last datagram received — lets a test assert WHICH source address the server's forward went out from.</summary>
        public IPEndPoint? LastSender { get; private set; }

        /// <param name="answerFor">Maps the question name to its A record (default: one fixed address).</param>
        public FakeUpstream(Func<string, IPAddress>? answerFor = null)
        {
            _answerFor = answerFor ?? (_ => IPAddress.Parse("93.184.216.34"));
            _ = Task.Run(Loop);
        }

        private readonly Func<string, IPAddress> _answerFor;

        private async Task Loop()
        {
            while (true)
            {
                try
                {
                    var recv = await Client.ReceiveAsync();
                    LastSender = recv.RemoteEndPoint; // the forward's source address — what a pf `from not` clause would key on
                    if (!DnsWire.TryParseQuery(recv.Buffer, out var id, out var name, out var qtype, out _))
                    {
                        continue;
                    }

                    if (qtype != DnsWire.TypeA)
                    {
                        continue; // the observer only cares about A answers anyway
                    }

                    var resp = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, true, 42, _answerFor(name));
                    await Client.SendAsync(resp, resp.Length, recv.RemoteEndPoint);
                }
                catch { return; } // the client went away — dispose is on us
            }
        }

        public ValueTask DisposeAsync() { Client.Dispose(); return ValueTask.CompletedTask; }
    }

    [Fact]
    public async Task Concurrent_Forwards_Each_Get_Their_Own_Answer()
    {
        var (reg, _) = StartFixture();
        // Each question gets a distinct A record — so "client X received Y's answer" is detectable.
        static IPAddress IpFor(string name) => new([10, 0, (byte)(name.Sum(c => c) % 250), 7]);
        await using var upstream = new FakeUpstream(IpFor);

        var dns = new DnsServer(reg, 0, upstreams: [new IPEndPoint(IPAddress.Loopback, upstream.Port)]);
        dns.Start();
        await using var _dns = dns;

        // Several foreign queries in flight at once. With a single shared upstream socket their answers could be consumed by
        // whichever ReceiveAsync happened to wait first — pairing them to the wrong question (the pre-fix failure mode).
        var names = Enumerable.Range(0, 8).Select(i => $"concurrent{i}.example.com").ToList();
        var results = await Task.WhenAll(names.Select(n => Task.Run(() => Query(dns, n))));

        for (var i = 0; i < names.Count; i++)
        {
            Assert.Equal(DnsWire.RcodeNoError, results[i].Rcode); // every query answered...
            var a = Assert.Single(results[i].Answers);             // ...with exactly its OWN record — no stolen answers
            Assert.Equal(IpFor(names[i]), a.A);
        }

        await ControlClient.WaitUntilAsync(() => dns.Counters.Forwarded == names.Count, CancellationToken.None, timeoutMs: 5_000);
        var c = dns.Counters;
        Assert.Equal(8, c.Forwarded); // all eight forwards succeeded — none lost to a wrong-socket race
        Assert.Equal(0, c.Failed);
    }

    [Fact]
    public async Task Direct_Forwards_Send_From_The_Dedicated_Source_When_Bound()
    {
        var (reg, _) = StartFixture();
        await using var upstream = new FakeUpstream();

        // macOS passes this bind: Darwin has no SO_MARK, so the pf redirection rule excludes exactly THIS sender to keep our own forwards from looping back in.
        var dns = new DnsServer(reg, 0, upstreams: [new IPEndPoint(IPAddress.Loopback, upstream.Port)],
            forwardMode: DnsServer.ForwardMode.Direct, bind: IPAddress.Loopback, upstreamBind: DnsServer.UpstreamSource);
        dns.Start();
        await using var _dns = dns;

        var (rcode, answers) = Query(dns, "bound.example.com");
        Assert.Equal(DnsWire.RcodeNoError, rcode); // the forward still works from a dedicated source...
        Assert.Single(answers);
        Assert.NotNull(upstream.LastSender);       // ...and it went out exactly FROM there — what pf's `from not` clause keys on.
        Assert.Equal(DnsServer.UpstreamSource, upstream.LastSender!.Address);
    }

    [Fact]
    public async Task Forwarded_A_Answers_Fire_The_Observer_Zone_Hits_Never_Do()
    {
        var (reg, _) = StartFixture();
        await using var upstream = new FakeUpstream();

        object gate = new(); // the observer fires from the resolver thread; readers below take this lock too
        List<(string Name, IPAddress[] Ips, int Ttl)>? seen = null; // the observer's view — what feeds an IpDomainMap
        var dns = new DnsServer(reg, 0, upstreams: [new IPEndPoint(IPAddress.Loopback, upstream.Port)],
            onForwardedAnswer: (name, ips, ttl) => { lock (gate) { seen ??= []; seen.Add((name, [.. ips], ttl)); } });
        dns.Start();
        await using var _dns = dns;

        // A foreign name is forwarded — and the observer sees exactly what was answered.
        var (rcode, answers) = Query(dns, "www.example.com");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("93.184.216.34"), Assert.Single(answers).A);

        await ControlClient.WaitUntilAsync(() => { lock (gate) { return seen is { Count: > 0 }; } }, CancellationToken.None, timeoutMs: 5_000);
        var hit = Assert.Single(seen!); // safe to read after the wait settled it — no further appends are in flight for this name
        Assert.Equal("www.example.com", hit.Name); // the question name as asked (the map normalizes it)
        Assert.Equal(new[] { IPAddress.Parse("93.184.216.34") }, hit.Ips);
        Assert.Equal(42, hit.Ttl);

        // Zone answers and zone NXDOMAIN are LOCAL — they must never fire the observer (no mesh name enters the map).
        Query(dns, "alice.work.idnet");
        Query(dns, "ghost.work.idnet");
        await Task.Delay(300); // give a spurious callback time to arrive before we count
        lock (gate)
        {
            Assert.Single(seen!);
        }

        var c = dns.Counters;
        Assert.Equal(1, c.Forwarded); // the observation rides on successful forwards only
    }

    // ---- response codec: compression-pointer chains (plan dns-pointer-chain-parse-failure) -------------------

    /// <summary>Captured dns.google snapshots from 2026-10-13 — never fetched live by tests. Every record owner / CNAME target
    /// below that uses message compression goes through a CHAIN of two pointers, which the pre-fix TryReadName rejected at its
    /// "second pointer" check (old DnsServer.cs line 273), reporting these legal responses as unparseable.</summary>

    // us.i.posthog.com: CNAME whose target ends in a pointer to .com + 8 A records with two-pointer owner names.
    private const string PosthogFixtureHex = "1234818000010009" +
        "00000000027573016907706f7374686f6703636f6d0000010001c00c000500010000003c003c21706f7374686f672d696e" +
        "67726573732d70726f642d75732d3235363435353437370975732d656173742d3103656c6209616d617a6f6e617773c019" +
        "c02e000100010000002f00040329ca9ec02e000100010000002f00040329ca91c02e000100010000002f00040329caabc0" +
        "2e000100010000002f00040329ca9ac02e000100010000002f00040329caa2c02e000100010000002f00040329caacc02e" +
        "000100010000002f00040329caa0c02e000100010000002f00040329ca9f";

    // mtalk.google.com: CNAME target = labels + pointer to .google.com, then one A record with a two-pointer owner name.
    private const string MtalkFixtureHex = "1234818000010002" +
        "00000000056d74616c6b06676f6f676c6503636f6d0000010001c00c000500010000012c00110c6d6f62696c652d6774616c6b016cc012" +
        "c02e000100010000012c0004d155e9bc";

    // clients1.google.com: CNAME target = labels + pointer, then six A records with two-pointer owner names.
    private const string Clients1FixtureHex = "1234818000010007" +
        "0000000008636c69656e74733106676f6f676c6503636f6d0000010001c00c000500010000012c000c07636c69656e7473016cc015" +
        "c031000100010000012c00044a7dcd65c031000100010000012c00044a7dcd64c031000100010000012c00044a7dcd8a" +
        "c031000100010000012c00044a7dcd66c031000100010000012c00044a7dcd8bc031000100010000012c00044a7dcd71";

    [Fact]
    public void TryParseResponse_Posthog_Pointer_Chain_Parses_Every_Answer()
    {
        Assert.True(DnsWire.TryParseResponse(Convert.FromHexString(PosthogFixtureHex), out var id, out var rcode, out var questionName, out var answers),
            "unparseable DNS response for 'us.i.posthog.com'");
        Assert.Equal(0x1234, id);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("us.i.posthog.com", questionName);

        var cname = Assert.Single(answers, a => a.Type == DnsWire.TypeCNAME); // target's trailing ".com" arrives via pointer c019
        Assert.Equal("posthog-ingress-prod-us-256455477.us-east-1.elb.amazonaws.com", cname.CnameTarget);

        // Every A owner name is a two-pointer chain (c02e -> labels inside the CNAME rdata -> c019): all eight must decode AND
        // every record after each chained owner must still scan — that only holds when newOffset stops at the FIRST pointer pair.
        var ips = answers.Where(a => a.Type == DnsWire.TypeA).Select(a => a.A!.ToString()).ToArray();
        Assert.Equal(new[] { "3.41.202.158", "3.41.202.145", "3.41.202.171", "3.41.202.154", "3.41.202.162", "3.41.202.172", "3.41.202.160", "3.41.202.159" }, ips);
    }

    [Fact]
    public void TryParseResponse_Mtalk_Chained_Owner_Name_Parses()
    {
        Assert.True(DnsWire.TryParseResponse(Convert.FromHexString(MtalkFixtureHex), out _, out var rcode, out var questionName, out var answers),
            "unparseable DNS response for 'mtalk.google.com'");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("mtalk.google.com", questionName);

        var (cnameType, cnameTtl, _, cnameTarget) = Assert.Single(answers, a => a.Type == DnsWire.TypeCNAME);
        Assert.Equal(DnsWire.TypeCNAME, cnameType);
        Assert.Equal(300, cnameTtl);
        Assert.Equal("mobile-gtalk.l.google.com", cnameTarget); // "mobile-gtalk" + "l" labels, then pointer c012 -> ".google.com"

        var a = Assert.Single(answers, x => x.Type == DnsWire.TypeA); // owner name is the two-pointer chain through the CNAME rdata
        Assert.Equal(IPAddress.Parse("209.85.233.188"), a.A);
    }

    [Fact]
    public void TryParseResponse_Clients1_Six_Chained_A_Record_Owners_Parse()
    {
        Assert.True(DnsWire.TryParseResponse(Convert.FromHexString(Clients1FixtureHex), out _, out var rcode, out var questionName, out var answers),
            "unparseable DNS response for 'clients1.google.com'");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("clients1.google.com", questionName);

        Assert.Equal("clients.l.google.com", Assert.Single(answers, a => a.Type == DnsWire.TypeCNAME).CnameTarget);
        var ips = answers.Where(a => a.Type == DnsWire.TypeA).Select(a => a.A!.ToString()).ToArray();
        Assert.Equal(new[] { "74.125.205.101", "74.125.205.100", "74.125.205.138", "74.125.205.102", "74.125.205.139", "74.125.205.113" }, ips);
    }

    [Fact]
    public void TryParseResponse_Double_Pointer_Owner_Keeps_Next_Record_Aligned()
    {
        // Synthetic: question example.com; answer[0]'s owner is a DOUBLE pointer (c03d -> the pair at 61 -> c00c -> labels @12),
        // answer[1] uses a plain single pointer. Extracting both A records in order proves newOffset after a chained name lands
        // right past its first pointer pair — with any other end position record two would scan into garbage (pre-fix: parse fails).
        var pkt = Convert.FromHexString(
            "1234818000010002" + "00000000076578616d706c6503636f6d0000010001" +
            "c03d000100010000003c0004c0000207" + // A 192.0.2.7, owner = chained double pointer
            "c00c000100010000003c0004c0000209" + // A 192.0.2.9, owner = single pointer c00c
            "c00c");                             // the second hop of answer[0]'s chain lives past every record
        Assert.True(DnsWire.TryParseResponse(pkt, out _, out var rcode, out var questionName, out var answers), "chained-owner response rejected");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("example.com", questionName);

        var ips = answers.Select(a => a.A!.ToString()).ToArray(); // order-sensitive: answer[1] only decodes if the scan stayed aligned
        Assert.Equal(new[] { "192.0.2.7", "192.0.2.9" }, ips);
    }

    [Fact]
    public void TryParseResponse_Double_Pointer_Cname_Target_Decodes_Fully()
    {
        // Synthetic: CNAME whose target is written as two chained pointers (c02b -> pair at 43 -> c00c -> "example.com" @12).
        var pkt = Convert.FromHexString(
            "1234818000010001" + "00000000076578616d706c6503636f6d0000010001" +
            "c00c000500010000003c0002c02bc00c"); // CNAME, rdata = pointer pair -> another pointer pair -> labels
        Assert.True(DnsWire.TryParseResponse(pkt, out _, out var rcode, out var questionName, out var answers), "double-pointer target rejected");
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("example.com", questionName);

        // Pre-fix the record parsed but its CNAME silently vanished (target read failed at the second pointer) — assert it is present.
        var cname = Assert.Single(answers);
        Assert.Equal(DnsWire.TypeCNAME, cname.Type);
        Assert.Equal("example.com", cname.CnameTarget);
    }

    [Fact]
    public void TryParseResponse_Pointer_Cycle_Returns_False_Without_Hanging()
    {
        // Synthetic: answer owner is pointer pair A -> B where B points back to A. The MaxPointerHops guard bounds the walk at a
        // handful of iterations, so this terminates immediately rather than spinning (the test itself would time out otherwise).
        var pkt = Convert.FromHexString(
            "1234818000010001" + "00000000017804746573740000010001" + // question x.test, one answer follows
            "c01ac018");                                              // pair @24 -> 26 ; pair @26 -> 24 : cycle A <-> B
        Assert.False(DnsWire.TryParseResponse(pkt, out _, out _, out _, out _));
    }

    [Fact]
    public void TryParseResponse_Chain_Beyond_Max_Hops_Returns_False()
    {
        // Synthetic: six forward-pointing pointer pairs as the answer owner — past MaxPointerHops (4), so it must fail safely.
        var pkt = Convert.FromHexString(
            "1234818000010001" + "00000000017804746573740000010001" + // question x.test, one answer follows
            "c01ac01cc01ec020c022c024" +                              // P@24->26->28->30->32->34 : five hops then the guard trips
            "00");                                                    // root label (never reached)
        Assert.False(DnsWire.TryParseResponse(pkt, out _, out _, out _, out _));
    }
}
