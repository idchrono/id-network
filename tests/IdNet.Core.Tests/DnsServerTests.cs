using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>Embedded DNS server (plan T6) against the fake directory — InMemoryNetworkRegistry is the executable
/// semantics of IDeviceDirectory, so no coordination server is needed here. The server is exercised over real UDP
/// (port 0 = ephemeral) with the same codec both sides use.</summary>
public class DnsServerTests
{
    private const string DohUrl = "https://doh.test/dns-query";

    /// <summary>One-provider forwarder around a pre-built client (plan dns-doh-failover-cache): the factory hands
    /// out the scripted client; the forwarder (and through it the DnsServer) owns and disposes it.</summary>
    private static DnsForwarder Single(string url, DohClient client) =>
        new([new DnsForwarder.Provider(url)], null, (p, d) => client);

    private static (InMemoryNetworkRegistry Reg, DnsServer Dns) StartFixture()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.10", true, DateTime.UtcNow));
        reg.UpsertDevice(new DeviceStatus("bb22", "other", "100.64.0.5", true, DateTime.UtcNow));
        var dns = new DnsServer(reg, 0);
        dns.Start();
        return (reg, dns);
    }

    private static (int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers) Query(DnsServer dns, string name, ushort qtype = DnsWire.TypeA) =>
        ControlClient.DnsQuery(dns, name, qtype);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Query_Resolves_The_Member_Ip()
    {
        var (reg, dns) = StartFixture();
        try
        {
            var (rcode, answers) = Query(dns, "alice.work.idnet");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            var a = Assert.Single(answers);
            Assert.Equal(DnsWire.TypeA, a.Type);
            Assert.Equal(IPAddress.Parse("100.64.0.10"), a.A);
            Assert.Equal(DnsServer.TtlSeconds, a.Ttl);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Lookup_Is_Case_Insensitive_On_Device_And_Network()
    {
        var (reg, dns) = StartFixture();
        try
        {
            var (rcode, answers) = Query(dns, "ALICE.WORK.IDNET.");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(IPAddress.Parse("100.64.0.10"), Assert.Single(answers).A);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dotted_Name_Part_Normalizes_To_The_Stored_Label()
    {
        var (reg, dns) = StartFixture();
        try
        {
            reg.UpsertDevice(new DeviceStatus("cc33", "alice-pc", "100.64.0.20", true, DateTime.UtcNow));
            // "alice.pc" normalizes to "alice-pc" — the same normalization the server applied at registration.
            var (rcode, answers) = Query(dns, "alice.pc.work.idnet");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(IPAddress.Parse("100.64.0.20"), Assert.Single(answers).A);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("ghost.work.idnet")]
    [InlineData("nosuchnet.idnet")] // bare unknown network label — no device name part
    [InlineData("work.idnet")]     // bare network label — no device name part
    [InlineData("idnet")]           // the zone apex itself
    public async Task Unknown_Thing_In_Zone_Is_NxDomain(string name)
    {
        var (reg, dns) = StartFixture();
        try
        {
            var (rcode, answers) = Query(dns, name);
            Assert.Equal(DnsWire.RcodeNxDomain, rcode);
            Assert.Empty(answers);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Foreign_Zone_Is_Refused_Not_NxDomain()
    {
        var (reg, dns) = StartFixture();
        try
        {
            // REFUSED (not NXDOMAIN) so a resolver stack that lists us first falls back to the next nameserver.
            var (rcode, _) = Query(dns, "www.example.com");
            Assert.Equal(DnsWire.RcodeRefused, rcode);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("foo.rapidnet")] // ends in the zone's letters, but "rapidnet" is a foreign label
    [InlineData("corpidnet")]
    public async Task A_Name_Ending_In_The_Zone_Letters_Without_A_Dot_Is_Foreign(string name)
    {
        // Zone-only resolver: a foreign name is REFUSED (the OS resolver takes over) — never a local NXDOMAIN.
        var (_, dns) = StartFixture();
        try
        {
            var resolved = await dns.ResolveAsync(name, CancellationToken.None);
            Assert.Equal(DnsResolution.None, resolved.Resolver);
            Assert.Equal(DnsWire.RcodeRefused, Query(dns, name).Rcode);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Zone_Match_Needs_A_Label_Boundary_Foreign_Lookalikes_Reach_The_Forwarder()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.10", true, DateTime.UtcNow));
        var doh = new DohClient(DohUrl, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag: null, handler: new ScriptedDohAnswer());
        var dns = new DnsServer(reg, 0, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Single(DohUrl, doh));
        try
        {
            var foreign = await dns.ResolveAsync("foo.rapidnet", CancellationToken.None);
            Assert.Equal(DnsResolution.Forwarder, foreign.Resolver);
            Assert.Equal(IPAddress.Parse("93.184.216.34"), Assert.Single(foreign.Addresses));

            var member = await dns.ResolveAsync("alice.net.idnet", CancellationToken.None);
            Assert.Equal(DnsResolution.MeshDirectory, member.Resolver);
            Assert.Equal(IPAddress.Parse("100.64.0.10"), Assert.Single(member.Addresses));

            var apex = await dns.ResolveAsync("idnet", CancellationToken.None); // the bare zone is still ours
            Assert.Equal(DnsResolution.MeshDirectory, apex.Resolver);
            Assert.Empty(apex.Addresses);
            Assert.Equal(1, dns.Counters.Forwarded);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Aaaa_In_Zone_Is_NoError_Without_Answer()
    {
        var (reg, dns) = StartFixture();
        try
        {
            var (rcode, answers) = Query(dns, "alice.work.idnet", DnsWire.TypeAAAA);
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Empty(answers); // the member carries no v6 half (spec #639): the name resolves over v4, so NODATA — never NXDOMAIN
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    // ---- spec #639: the zone answers AAAA beside A from the directory's v6 half ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Aaaa_Resolves_The_Members_Overlay_Ipv6()
    {
        var (reg, dns) = StartFixture();
        try
        {
            reg.UpsertDevice(new DeviceStatus("dd44", "dual", "100.64.0.30", true, DateTime.UtcNow, OverlayIpv6: "fd6a:f42c:9107::30"));
            var (rcode, answers) = Query(dns, "dual.work.idnet", DnsWire.TypeAAAA);
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            var aaaa = Assert.Single(answers);
            Assert.Equal(DnsWire.TypeAAAA, aaaa.Type);
            Assert.Equal(IPAddress.Parse("fd6a:f42c:9107::30"), aaaa.A); // the AAAA matches the directory
            Assert.Equal(DnsServer.TtlSeconds, aaaa.Ttl);

            // …and the SAME name still answers its A record: both families, one directory walk.
            var (rcodeA, answersA) = Query(dns, "dual.work.idnet", DnsWire.TypeA);
            Assert.Equal(DnsWire.RcodeNoError, rcodeA);
            Assert.Equal(IPAddress.Parse("100.64.0.30"), Assert.Single(answersA).A);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Aaaa_For_An_Unknown_Name_Is_NxDomain()
    {
        var (reg, dns) = StartFixture();
        try
        {
            var (rcode, answers) = Query(dns, "ghost.work.idnet", DnsWire.TypeAAAA);
            Assert.Equal(DnsWire.RcodeNxDomain, rcode);
            Assert.Empty(answers);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Evicted_Member_Stops_Resolving()
    {
        var (reg, dns) = StartFixture();
        try
        {
            Assert.Equal(DnsWire.RcodeNoError, Query(dns, "alice.work.idnet").Rcode);
            Assert.True(reg.RemoveDevice("aa11"));
            // Offline == NXDOMAIN by construction: the lease may already be handed to someone else.
            Assert.Equal(DnsWire.RcodeNxDomain, Query(dns, "alice.work.idnet").Rcode);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Counters_Separate_Local_Forwarded_And_Failed()
    {
        var (reg, dns) = StartFixture();
        try
        {
            Assert.Equal((0L, 0L, 0L, 0L, 0L, 0L, 0L), dns.Counters); // the cache counters ride along (plan dns-doh-failover-cache); the seventh is plan #171's receive-error tally
            Query(dns, "alice.work.idnet"); // zone hit
            Query(dns, "ghost.work.idnet"); // zone NXDOMAIN — still an ANSWERED LOCAL (the operator wants the zone usage)
            Query(dns, "example.com");      // no DoH client -> REFUSED: a policy answer, NOT a failure
            var c = dns.Counters;
            Assert.Equal(3, c.Queries);
            Assert.Equal(2, c.AnsweredLocal);
            Assert.Equal(0, c.Forwarded);
            Assert.Equal(0, c.Failed);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Receive_Fault_Is_Swallowed_And_The_Loop_Keeps_Answering()
    {
        // Plan #171: an unexpected receive fault — canonically the Windows SocketException 10054 raised on a socket
        // after an ICMP port-unreachable answered a vanished client port — used to escape the loop into the
        // unobserved Task.Run: the socket kept its bind and nothing ever answered again, silently, until a restart.
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.10", true, DateTime.UtcNow));
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue);
        dns.ReceiveSeam = _ =>
        {
            dns.ReceiveSeam = null; // the loop re-reads the seam every iteration — later iterations hit the real socket
            throw new System.Net.Sockets.SocketException(10054); // "existing connection was forcibly closed" — the Windows raise
        };
        dns.Start();
        try
        {
            await Task.Delay(50); // margin beat — let the loop fault and fall back to the real socket
            Assert.Equal(DnsWire.RcodeNoError, Query(dns, "alice.work.idnet").Rcode); // alive — the pre-#171 build went permanently silent here

            Assert.Equal(1, dns.Counters.ReceiveErrors);
            Assert.Contains(diag, line => line.Contains("resolver receive error", StringComparison.Ordinal));
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Receive_Loop_Runs_On_A_Dedicated_Thread_Not_The_Pool()
    {
        // Spec #619 item 1, the mechanism half: the drain loop is no longer a pool continuation — the seam runs on
        // the loop's OWN thread, and that thread must not be a pool worker. (The behavioural half — the socket
        // keeps draining while the pool is wall-to-wall blocked work — is Pool_Load_Keeps_The_Resolver_Socket_Draining.)
        // The seam is armed BEFORE Start (the #171 test's pattern): a started loop is already blocked on the real
        // socket and only re-reads the seam between datagrams.
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.10", true, DateTime.UtcNow));
        var dns = new DnsServer(reg, 0);
        var seen = new System.Threading.ManualResetEventSlim(false);
        var ranOnPool = true;
        dns.ReceiveSeam = _ =>
        {
            ranOnPool = Thread.CurrentThread.IsThreadPoolThread;
            seen.Set();
            dns.ReceiveSeam = null; // disarm — later iterations hit the real socket (the #171 posture)
            return Task.FromResult(new System.Net.Sockets.UdpReceiveResult([1, 2, 3], new IPEndPoint(IPAddress.Loopback, 0)));
        };
        dns.Start();
        try
        {
            Assert.True(seen.Wait(5_000), "the receive loop never reached the seam");
            Assert.False(ranOnPool, "the receive loop ran on a pool thread — the drain must survive pool starvation");
            Assert.Equal(DnsWire.RcodeNoError, Query(dns, "alice.work.idnet").Rcode); // still answering on the real socket
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Pool_Load_Keeps_The_Resolver_Socket_Draining_And_Every_Datagram_Answered_Or_Dropped()
    {
        // Spec #619 item 1 acceptance: under simulated pool starvation, the resolver socket keeps draining —
        // datagrams are answered or cheaply dropped (counted), the kernel backlog does not grow, and queriers get
        // answers/drops, never silence.
        //
        // The simulation is HERMETIC on purpose: a global ThreadPool.SetMaxThreads cap proved unreliable inside the
        // test host (host machinery occupies pool workers unpredictably — the capped run measured workers parked on
        // framework work, so neither the saturation nor the post-release drain could be told apart from interference).
        // Instead the pool is loaded wall-to-wall: a core-scaled backlog of blocked tasks (4× cores — every worker
        // gets one and the backlog keeps the pool mustering all of them) while the burst lands. The count scales
        // because a fixed 200 made the pool muster ~200 blocked threads, and on a core-bound runner that balloon
        // stalled the whole pool-based test host (xunit schedules on the pool) for the storm's duration — every
        // pending budget across the suite expired with it. Scaled, the saturation is wall-to-wall on any runner
        // and the balloon stays bounded. What the test then pins is exactly what must survive ANY pool state: the
        // dedicated receive thread drains all 100 datagrams (Received — the backlog cannot grow), and every one of
        // them ends ANSWERED or CHEAPLY DROPPED AT THE BOUND (counted) — answered + dropped == received, never
        // silence. The regression pin for the dedicated-thread design itself is Receive_Loop_Runs_On_A_Dedicated_Thread_Not_The_Pool.
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.10", true, DateTime.UtcNow));
        var dns = new DnsServer(reg, 0);
        dns.Start();
        try
        {
            // Load the pool: tasks that hold every worker they get until the release below — enough of a backlog that
            // the pool musters every worker it has onto them, on any core count (see the header comment for the scaling).
            using var gate = new System.Threading.ManualResetEventSlim(false);
            var blockers = Enumerable.Range(0, Environment.ProcessorCount * 4).Select(_ => Task.Run(() => gate.Wait())).ToArray();
            await Task.Delay(500); // let the pool muster its workers onto the blockers

            // The burst: 100 queries, each with its own id, fire-and-forget from one client.
            const int burst = 100;
            using var client = new System.Net.Sockets.UdpClient();
            var resolverEp = new IPEndPoint(IPAddress.Loopback, dns.Port);
            for (var i = 1; i <= burst; i++)
            {
                var pkt = DnsWire.BuildQuery((ushort)i, "alice.work.idnet", DnsWire.TypeA);
                client.Send(pkt, pkt.Length, resolverEp);
            }

            // The dedicated receive thread drains all 100 even though the pool is wall-to-wall blocked work: the
            // socket keeps being read — the kernel backlog cannot grow.
            await ControlClient.WaitUntilAsync(() => dns.Received == burst, CancellationToken.None, 10_000);

            // The release: every queued handler runs. Each datagram ends answered or dropped at the bound — the
            // dichotomy IS the contract (a dropped one stays silent by design; DNS clients retry).
            gate.Set();
            await ControlClient.WaitUntilAsync(() => dns.Counters.AnsweredLocal + dns.DroppedAtBound == burst, CancellationToken.None, 10_000);
            Assert.Equal(burst, dns.Received); // every datagram was read — the backlog never grew
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Bound_Socket_Reaches_The_Tuning_Seam_In_Both_Construction_Shapes()
    {
        // Plan #171: the Windows bind turns SIO_UDP_CONNRESET off on the listening socket (SIO_UDP_CONNRESET semantics
        // mean nothing off-Windows; the seam pins that BOTH construction shapes hand the bound socket over, and the
        // guarded IOControl keeps the ctor total — a tuning failure must never fail the bind).
        var reg = new InMemoryNetworkRegistry();
        var plain = new List<System.Net.Sockets.Socket>();
        var dns1 = new DnsServer(reg, 0, socketTuner: plain.Add);
        var reuse = new List<System.Net.Sockets.Socket>();
        var dns2 = new DnsServer(reg, 0, reuseAddress: true, socketTuner: reuse.Add);

        try
        {
            foreach (var seen in new[] { plain, reuse })
            {
                var socket = Assert.Single(seen);
                Assert.NotNull(socket.LocalEndPoint);
                Assert.True(((IPEndPoint)socket.LocalEndPoint!).Port > 0); // bound — port 0 resolved to an ephemeral one
                Assert.True(socket.LocalEndPoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
            }
        }
        finally
        {
            await dns1.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
            await dns2.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Sio_Udp_ConnReset_Is_The_Windows_Control_Code()
    {
        // Spec #434: SIO_UDP_CONNRESET is _WSAIOW(IOC_VENDOR, 12) = IOC_IN | IOC_VENDOR | 12 = 0x9800000C. The
        // pre-fix 0x98000018 (_WSAIOW(IOC_VENDOR, 24)) is a DIFFERENT code — Windows rejected the IOControl and the
        // empty catch swallowed it, so the tuning never applied. Pinned on every runner: the constant itself is
        // platform-independent (only its effect is Windows-gated, in the test below).
        Assert.Equal(unchecked((int)0x9800000C), DnsServer.SioUdpConnReset); // unchecked: the literal exceeds int.MaxValue
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Windows_Resolver_Socket_Ignores_Icmp_Port_Unreachable()
    {
        // Spec #434 regression: pre-fix (f4a65376) the resolver socket's send to a closed port made its NEXT receive
        // fail with ConnectionReset (WSAECONNRESET) — the tuning used the wrong control code, so Windows refused it.
        // With SIO_UDP_CONNRESET (0x9800000C, 4-byte FALSE) the socket ignores the ICMP port-unreachable and the
        // receive simply times out. Windows-gated like the rest of the platform pinning: off Windows datagram
        // sockets never surface ICMP errors this way, so the test returns early.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var reg = new InMemoryNetworkRegistry();
        int deadPort;
        using (var probe = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            deadPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        } // disposed — the port has no listener: a send to it draws an ICMP port-unreachable

        var captured = new List<System.Net.Sockets.Socket>();
        var dns = new DnsServer(reg, 0, socketTuner: captured.Add); // NOT started — no receive loop competes for the socket
        try
        {
            var socket = Assert.Single(captured);

            socket.SendTo([1], new IPEndPoint(IPAddress.Loopback, deadPort)); // draws the ICMP port-unreachable at this socket
            socket.ReceiveTimeout = 500;
            EndPoint remote = new IPEndPoint(IPAddress.Any, 0); // ReceiveFrom only takes ref EndPoint
            var ex = Assert.Throws<System.Net.Sockets.SocketException>(() => socket.ReceiveFrom(new byte[64], ref remote));
            Assert.Equal(System.Net.Sockets.SocketError.TimedOut, ex.SocketErrorCode); // ConnectionReset here == the tuning is still wrong
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Windows_Tuning_Failure_Is_Diagnosed_And_Never_Fails_The_Bind()
    {
        // Spec #434: the pre-fix shape swallowed a refused SIO_UDP_CONNRESET tuning behind an empty catch, so the
        // failure was invisible. The ctor's catch now emits one diag line instead — and the bind still never fails
        // because of tuning (#171's loop survives the receive faults anyway, they just stop being prevented). Pinned
        // by closing the socket in the seam before the tuning runs: the Windows IOControl then throws
        // ObjectDisposedException and the ctor must complete with the line in the diag sink. Windows-gated like the
        // rest of the platform pinning — off Windows the tuning block never runs, so the test returns early.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var reg = new InMemoryNetworkRegistry();
        var diag = new List<string>();
        var dns = new DnsServer(reg, 0,
            diag: diag.Add,
            socketTuner: socket => socket.Close()); // closed before the tuning — IOControl then throws
        try
        {
            Assert.True(dns.Port > 0); // the bind survived the refused tuning — port 0 resolved to an ephemeral one
            Assert.Contains(diag, line => line.Contains("could not disable SIO_UDP_CONNRESET on the resolver socket", StringComparison.Ordinal));
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("Alice Laptop", "alice-laptop")]
    [InlineData("my_host!!", "my-host")]
    [InlineData("  spaced  out  ", "spaced-out")]
    [InlineData("a.b.c", "a-b-c")]
    [InlineData("!!!", "")]
    public void NormalizeName_Maps_Raw_Names_To_Dns_Labels(string raw, string expected) =>
        Assert.Equal(expected, DnsServer.NormalizeName(raw));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void NormalizeName_Caps_At_One_Dns_Label()
    {
        var s = DnsServer.NormalizeName(new string('x', 64));
        Assert.Equal(63, s.Length);
    }

    // ---- forwarded-answer observation (plan exit-node-domain-rules) ------------------------------

    /// <summary>A scripted DoH provider (plan dns-two-mode-unification: the only forwarding path left): answers every
    /// parseable A query with one record derived from the question name — enough to exercise the forwarding path and
    /// its observer without a real provider. The per-name answer is what makes response PAIRING observable in tests.</summary>
    private sealed class ScriptedDohAnswer : HttpMessageHandler
    {
        private readonly Func<string, IPAddress> _answerFor;

        public ScriptedDohAnswer(Func<string, IPAddress>? answerFor = null) =>
            _answerFor = answerFor ?? (_ => IPAddress.Parse("93.184.216.34"));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            if (DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out var rd))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 42, _answerFor(name)))
                    {
                        Headers = { ContentType = new MediaTypeHeaderValue("application/dns-message") },
                    },
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Forwarded_A_Answers_Fire_The_Observer_Zone_Hits_Never_Do()
    {
        var (reg, _) = StartFixture();

        object gate = new(); // the observer fires from the resolver thread; readers below take this lock too
        List<(string Name, IPAddress[] Ips, int Ttl)>? seen = null; // the observer's view — what feeds an IpDomainMap
        var doh = new DohClient("https://doh.test/dns-query", TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false,
            diag: null, handler: new ScriptedDohAnswer());
        var dns = new DnsServer(reg, 0, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Single(DohUrl, doh),
            onForwardedAnswer: (name, ips, ttl) => { lock (gate) { seen ??= []; seen.Add((name, [.. ips], ttl)); } });
        dns.Start();
        try
        {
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
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Query_Burst_Logs_No_Per_Query_Lines_And_Malformed_Drops_Are_Throttled()
    {
        // plan log-levels-serilog (task 08): answers (zone hit, NXDOMAIN, forwarded) are never logged per query; a burst of
        // malformed datagrams logs one line per 30 s window.
        var (reg, _) = StartFixture();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var doh = new DohClient("https://doh.test/dns-query", TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false,
            diag: null, handler: new ScriptedDohAnswer());
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Single(DohUrl, doh));
        dns.Start();
        try
        {
            for (var i = 0; i < 10; i++)
            {
                Query(dns, "alice.work.idnet");
                Query(dns, "ghost.work.idnet");
                Query(dns, "www.example.com");
            }

            Assert.Equal(30, dns.Counters.Queries);
            Assert.Empty(diag);

            using (var raw = new System.Net.Sockets.UdpClient())
            {
                for (var i = 0; i < 20; i++)
                {
                    raw.Send([1, 2, 3], 3, new IPEndPoint(IPAddress.Loopback, dns.Port)); // too short to be a DNS query
                }
            }

            await ControlClient.WaitUntilAsync(() => !diag.IsEmpty, CancellationToken.None, timeoutMs: 5_000);
            Query(dns, "alice.work.idnet"); // let the rest of the garbage settle — the throttle holds them back whatever the order
            var line = Assert.Single(diag);
            Assert.StartsWith("dns: dropped malformed query", line);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Wake_Up_Datagram_Is_Dropped_Silently_After_Cancellation()
    {
        // Spec #725 (AC): the wake-up datagram DisposeAsync sends to unblock a receive parked in ReceiveSync must
        // leave no trace — no Received increment, no handler dispatch, no "dropped malformed query" log, no counter
        // change. The loop's post-receive token check drops it before parsing; after the bounded dispose the loop
        // has exited, so the post-dispose state below is deterministic on every host.
        var reg = new InMemoryNetworkRegistry();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue);
        dns.Start();
        await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget); // live server, no traffic — the AC's exact shape

        Assert.Equal(0, dns.Received);
        Assert.Equal((0L, 0L, 0L, 0L, 0L, 0L, 0L), dns.Counters);
        Assert.Empty(diag); // no malformed-query line, no wake/join complaint — the wake was silent and the join made it
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Receive_Loop_That_Outlives_The_Join_Budget_Does_Not_Hang_Dispose()
    {
        // Spec #725 (AC): if the loop thread does not exit within the join budget, DisposeAsync STILL completes —
        // one diag line names the timeout and dispose proceeds under it (the thread is background; the socket
        // close ends it shortly after). Simulated by parking the loop on a seam that ignores cancellation — the
        // one shape a bounded join can outlive: cancel + wake-up datagram cannot free a loop parked on a task.
        var reg = new InMemoryNetworkRegistry();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var parked = new TaskCompletionSource<System.Net.Sockets.UdpReceiveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var atSeam = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue);
        dns.ReceiveSeam = _ => { atSeam.TrySetResult(); return parked.Task; }; // armed before Start (#171 pattern)
        dns.Start();
        // Wait until the loop is INSIDE the seam before cancelling: a cancel racing the thread's start would let the
        // loop's while-guard exit before iteration 1 — the join would then legitimately succeed and no timeout line
        // would be emitted (observed flake). Once inside, the seam's task is the loop's only way out, and it ignores ct.
        await atSeam.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8),
                $"dispose took {sw.Elapsed.TotalSeconds:F1} s — it must stay bounded by the join budget, never hang");
            Assert.Contains(diag, line => line.Contains("receive loop did not exit within", StringComparison.Ordinal));
        }
        finally
        {
            parked.SetResult(new System.Net.Sockets.UdpReceiveResult([0], new IPEndPoint(IPAddress.Loopback, 0))); // release the parked loop — the post-receive check drops it
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Failed_Wake_Leaves_The_Bounded_Join_As_The_Backstop()
    {
        // Spec #725: the wake-up datagram is best effort — a socket already gone when dispose runs turns the wake
        // into ONE diag line and dispose proceeds to the bounded join backstop; dispose still completes.
        var reg = new InMemoryNetworkRegistry();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue, socketTuner: socket => socket.Close()); // gone before dispose
        await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        Assert.Contains(diag, line => line.Contains("could not send the wake-up datagram", StringComparison.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Second_Dispose_Is_A_No_Op()
    {
        // Spec #725: idempotency stays — a second DisposeAsync is a no-op: no wake-up datagram against the gone
        // socket (which would otherwise log a failed-wake line), no join, no fault.
        var reg = new InMemoryNetworkRegistry();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue);
        dns.Start();
        await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget); // the second dispose — must be silent and safe
        Assert.Empty(diag);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Concurrent_Disposes_Both_Complete_Within_Budget_And_The_Server_Ends_Disposed()
    {
        // Spec #725: DisposeAsync is idempotent — Interlocked.Exchange admits exactly ONE caller to the dispose,
        // the other takes the early return (no second wake/join against a gone socket). The two disposes are issued
        // back-to-back through Task.WhenAll but run serialized, not concurrently: _cts carries no registrations, so
        // the first CancelAsync completes synchronously and the first dispose runs to completion before WhenAll
        // evaluates its second argument — the second deterministically hits the Interlocked early return. Both
        // complete within the watchdog budget, and the end state is disposed: a third dispose is still a silent
        // no-op, and no dispose logged a wake/join complaint — exactly one dispose ever ran against the socket.
        // (The name keeps the race-safe intent; what this pins is the deterministic double dispose.)
        var reg = new InMemoryNetworkRegistry();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue);
        dns.Start();

        await Task.WhenAll(
            dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget),
            dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget)); // two disposes back-to-back — the second deterministically hits the early return
        await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget); // end state: still disposed — a third dispose is a silent no-op
        Assert.Empty(diag); // no wake/join complaint from any of the three disposes
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dispose_From_The_Receive_Loops_Own_Thread_Skips_The_Join_And_Proceeds()
    {
        // Spec #725: JoinReceiveLoop must never join the loop's own thread — the thread waiting for itself would
        // deadlock; the guard skips the self-join and dispose proceeds. Exercised through the receive seam, which
        // runs on the loop's OWN thread (the #171/#619 seam pattern): the seam calls DisposeAsync there, so the
        // join is skipped, dispose completes (cancel → wake → socket close) with the loop thread as the caller,
        // and the post-receive token check ends the loop on the next iteration. If the guard regressed the
        // self-join would block the join budget and log the "did not exit" line (or fault out of the dispose) —
        // the two asserts below fail either way.
        var reg = new InMemoryNetworkRegistry();
        var diag = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dns = new DnsServer(reg, 0, diag: diag.Enqueue);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeThreadName = "";
        dns.ReceiveSeam = _ =>
        {
            disposeThreadName = Thread.CurrentThread.Name ?? ""; // the seam runs on the loop's own thread
            dns.DisposeAsync().AsTask().GetAwaiter().GetResult(); // dispose ON that thread — the join must skip the self-join
            done.TrySetResult();
            dns.ReceiveSeam = null; // disarm — later iterations (if any) hit the real socket
            return Task.FromResult(new System.Net.Sockets.UdpReceiveResult([1, 2, 3], new IPEndPoint(IPAddress.Loopback, 0)));
        };
        dns.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10)); // dispose ran to completion on the loop thread — no self-join deadlock

        Assert.Equal("idnet-dns-receive", disposeThreadName); // the dispose really ran on the loop's own thread
        Assert.Empty(diag); // the join was skipped — no "did not exit within 2000 ms" complaint, no failed-wake line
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseResponse_Pointer_Cycle_Returns_False_Without_Hanging()
    {
        // Synthetic: answer owner is pointer pair A -> B where B points back to A. The MaxPointerHops guard bounds the walk at a
        // handful of iterations, so this terminates immediately rather than spinning (the test itself would time out otherwise).
        var pkt = Convert.FromHexString(
            "1234818000010001" + "00000000017804746573740000010001" + // question x.test, one answer follows
            "c01ac018");                                              // pair @24 -> 26 ; pair @26 -> 24 : cycle A <-> B
        Assert.False(DnsWire.TryParseResponse(pkt, out _, out _, out _, out _));
    }

    // ---- response codec: authority + additional sections (spec #321 item 7) ---------------------------------

    /// <summary>A typical recursive answer: one A record, the zone's SOA in the authority section (nscount=1), then
    /// an A glue record whose owner is "ns1" + a pointer to the question name, and an EDNS OPT record.</summary>
    private const string AuthorityAndGlueHex =
        "123481800001000100010002" +                                   // header: qd=1 an=1 ns=1 ar=2
        "076578616d706c6503636f6d0000010001" +                         // @12 question example.com A IN
        "c00c000100010000003c0004c0000207" +                           // @29 answer: A 192.0.2.7
        "c00c0006000100000e100027" +                                   // @45 authority: SOA, rdlen 39
        "036e7331c00c" + "0a686f73746d6173746572c00c" +                // @57 mname ns1.<ptr>, rname hostmaster.<ptr>
        "78a3b2c100000e100000038400093a800000003c" +                   // serial refresh retry expire minimum
        "036e7331c00c0001000100000e100004c0000235" +                   // @96 additional: ns1.<ptr> A 192.0.2.53
        "0000291000000000000000";                                      // @116 additional: OPT, 4096-byte buffer

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseResponse_Skips_The_Authority_Section_And_Labels_Before_A_Pointer()
    {
        // Pre-fix the authority section was never skipped and "ns1" + pointer was read as a 192-byte label, so this
        // well-formed upstream answer was rejected — failover, then SERVFAIL.
        Assert.True(DnsWire.TryParseResponse(Convert.FromHexString(AuthorityAndGlueHex), out var id, out var rcode, out var questionName, out var answers),
            "a response with an authority SOA and a labels+pointer glue owner was rejected");
        Assert.Equal(0x1234, id);
        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal("example.com", questionName);
        var a = Assert.Single(answers); // only the answer section is surfaced — the glue A is not an answer
        Assert.Equal(IPAddress.Parse("192.0.2.7"), a.A);
        Assert.Equal(60, a.Ttl);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TryParseResponse_Truncated_Or_Cyclic_Trailing_Sections_Return_False()
    {
        var pkt = Convert.FromHexString(AuthorityAndGlueHex);
        Assert.False(DnsWire.TryParseResponse(pkt.AsSpan(0, 122), out _, out _, out _, out _)); // cut inside the OPT record
        Assert.False(DnsWire.TryParseResponse(pkt.AsSpan(0, 70), out _, out _, out _, out _));  // cut inside the SOA rdata

        var cyclic = (byte[])pkt.Clone();
        cyclic[100] = 0xC0; cyclic[101] = 100; // the glue owner's pointer now points at itself
        Assert.False(DnsWire.TryParseResponse(cyclic, out _, out _, out _, out _));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
