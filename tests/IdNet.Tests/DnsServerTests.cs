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
}
