using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>The DNS-layer doctor checks (plan diagnostics-doctor-page task 03): mesh-dns against a real in-process codec
/// responder speaking the same <see cref="DnsWire"/> format as <see cref="DnsServer"/> on a loopback port (pass / NXDOMAIN
/// fail / refused-port fail / warn paths), and doh-reachability through stub HttpMessageHandlers only — hermetic, never any
/// real internet or system resolver traffic.</summary>
public class DiagChecksDnsTests
{
    // ---- harness -------------------------------------------------------------------------------------------------

    /// <summary>A minimal codec-driven DNS responder on an ephemeral loopback port: parses queries with the production
    /// <see cref="DnsWire"/> decoder and answers per scripted function — the exact wire contract MeshDnsCheck expects.</summary>
    private sealed class LoopbackCodecResponder : IAsyncDisposable
    {
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly Func<string, (int Rcode, IPAddress? Ip)> _answer;

        public LoopbackCodecResponder(Func<string, (int Rcode, IPAddress? Ip)> answer)
        {
            _answer = answer;
            _ = Task.Run(RunAsync);
        }

        public IPEndPoint Endpoint => (IPEndPoint)_udp.Client.LocalEndPoint!;

        private async Task RunAsync()
        {
            while (true)
            {
                UdpReceiveResult query;
                try { query = await _udp.ReceiveAsync(); } catch { return; } // disposed — test over
                if (!DnsWire.TryParseQuery(query.Buffer, out var id, out var name, out var qtype, out var rd))
                {
                    continue;
                }

                var (rcode, ip) = _answer(name);
                try
                {
                    await _udp.SendAsync(DnsWire.BuildResponse(id, name, qtype, rcode, rd, DnsServer.TtlSeconds, ip), query.RemoteEndPoint);
                }
                catch { /* responder vanished */ }
            }
        }

        public ValueTask DisposeAsync()
        {
            _udp.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Handler stub for the DoH probe: records every requested URL and answers per scripted function (throwing
    /// functions surface as transport failures; async scripts can hang on the probe token). Nothing ever reaches the
    /// network. Recording is lock-guarded — since #139 concurrent probes share one handler.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : this((req, _) => Task.FromResult(respond(req)))
        {
        }

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (RequestedUrls)
            {
                RequestedUrls.Add(request.RequestUri!.ToString());
            }

            try { return _respond(request, ct); }
            catch (Exception e) { return Task.FromException<HttpResponseMessage>(e); }
        }
    }

    private static DiagMeshDirectory MeshDir(params DiagMeshPeer[] peers)
        => new("alice.net.idnet", "10.99.0.2", [.. peers]);

    private static DiagContext DnsCtx(LoopbackCodecResponder resolver, DiagMeshDirectory dir) => new()
    {
        MeshDirectoryProvider = () => dir,
        MeshResolverEndpointProvider = () => resolver.Endpoint,
    };

    // ---- mesh-dns --------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task MeshDns_Pass_OnCorrectAnswersForSelfAndOnlinePeer()
    {
        var expected = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase)
        {
            ["alice.net.idnet"] = IPAddress.Parse("10.99.0.2"),
            ["bob.net.idnet"] = IPAddress.Parse("10.99.0.7"),
        };
        await using var resolver = new LoopbackCodecResponder(n =>
            expected.TryGetValue(n, out var ip) ? (DnsWire.RcodeNoError, ip) : (DnsWire.RcodeNxDomain, null));
        var ctx = DnsCtx(resolver, MeshDir(new DiagMeshPeer("bob.net.idnet", "10.99.0.7", Online: true)));

        var result = await new MeshDnsCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Contains("'alice.net.idnet' -> 10.99.0.2", result.Detail);
        Assert.Contains("'bob.net.idnet' -> 10.99.0.7", result.Detail);
        Assert.Null(result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task MeshDns_Fail_OnNxdomainForOwnName()
    {
        await using var resolver = new LoopbackCodecResponder(_ => (DnsWire.RcodeNxDomain, null));
        var ctx = DnsCtx(resolver, MeshDir(new DiagMeshPeer("bob.net.idnet", "10.99.0.7", Online: true)));

        var result = await new MeshDnsCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status); // our own name must resolve while registered
        Assert.Contains("NXDOMAIN", result.Detail);
        Assert.Contains("alice.net.idnet", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task MeshDns_Fail_OnRefusedResolverPort()
    {
        int deadPort;
        {
            var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            deadPort = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
            probe.Dispose(); // nothing listening → ICMP unreachable → deterministic ConnectionRefused on loopback
        }

        var ctx = new DiagContext
        {
            MeshDirectoryProvider = () => MeshDir(),
            MeshResolverEndpointProvider = () => new IPEndPoint(IPAddress.Loopback, deadPort),
        };
        var result = await new MeshDnsCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("no answer", result.Detail);
        Assert.Contains("resolver", result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task MeshDns_Warn_WhenNoOnlinePeerInDirectory()
    {
        await using var resolver = new LoopbackCodecResponder(n => n.Equals("alice.net.idnet", StringComparison.OrdinalIgnoreCase)
            ? (DnsWire.RcodeNoError, IPAddress.Parse("10.99.0.2"))
            : (DnsWire.RcodeNxDomain, null));
        var ctx = DnsCtx(resolver, MeshDir(new DiagMeshPeer("carol.net.idnet", "10.99.0.9", Online: false)));

        var result = await new MeshDnsCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status); // self resolves fine, but only half the mesh path could be verified
        Assert.Contains("peer", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task MeshDns_Warn_OnAnswerMismatchWithDirectory()
    {
        await using var resolver = new LoopbackCodecResponder(n => n.Equals("bob.net.idnet", StringComparison.OrdinalIgnoreCase)
            ? (DnsWire.RcodeNoError, IPAddress.Parse("10.99.0.66")) // directory says 10.99.0.7 — stale lease signature
            : (DnsWire.RcodeNoError, IPAddress.Parse("10.99.0.2")));
        var ctx = DnsCtx(resolver, MeshDir(new DiagMeshPeer("bob.net.idnet", "10.99.0.7", Online: true)));

        var result = await new MeshDnsCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status);
        Assert.Contains("expected 10.99.0.7", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task MeshDns_Skip_WithoutLiveDirectory()
    {
        var result = await new MeshDnsCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    // ---- doh-reachability ------------------------------------------------------------------------------------------

    private static DiagContext DohCtx(string configured, string effective, IReadOnlyList<string>? providers, StubHandler handler,
        Func<System.Net.IPEndPoint, CancellationToken, Task<bool>>? plainProbe = null, object? platform = null) => new()
        {
            DnsEgressProvider = () => new DiagDnsEgress(configured, effective, providers),
            ProbeHandler = handler,
            PlainProbeHandler = plainProbe,
            Platform = platform,
        };

    /// <summary>Plan system-dns #167: the platform whose only interesting answer is what the `system` alias expands to —
    /// everything kernel-facing refuses by name, the check must never reach it.</summary>
    private sealed class SystemDnsPlatform(IReadOnlyList<SystemDnsServer> servers) : IClientPlatform
    {
        public string Name => "system-dns-fake";
        public string? ExitNodeUnsupported => "not dialed in these tests";
        public string? LocalExitUnsupported => null;
        public IReadOnlyList<SystemDnsServer> DetectSystemDns() => servers;
        public ITun CreateTun() => throw new NotSupportedException();
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => throw new NotSupportedException();
        public void SetupFullTunnel(TunnelRouting routing) => throw new NotSupportedException();
        public void TeardownFullTunnel(TunnelRouting routing) { }
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => throw new NotSupportedException();
        public void TeardownDnsRedirect() { }
        public void SetupLocalExitBase(TunnelRouting routing) => throw new NotSupportedException();
        public void InstallGlobalTunnelDefault() => throw new NotSupportedException();
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress destination) => throw new NotSupportedException();
        public void AddTunnelRoute(IPAddress destination) => throw new NotSupportedException();
        public void RemoveDirectRoute(IPAddress destination) { }
        public void RemoveTunnelRoute(IPAddress destination) { }
        public void AddTunnelPrefixRoute(string cidr) => throw new NotSupportedException();
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Skip_InSystemMode()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var result = await new DohReachabilityCheck().RunAsync(
            DohCtx(ClientDnsModes.System, ClientDnsModes.System, null, handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
        Assert.Empty(handler.RequestedUrls); // system mode must not probe at all
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Pass_ProbesResolvedProviderUrl()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["google"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Equal([DohProviders.GoogleUrl], handler.RequestedUrls); // preset name resolved to its canonical endpoint
        Assert.Contains("200", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Fail_OnTransportFailure_HintsWithTunnelPath()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, null, handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains(DohProviders.DefaultUrl, result.Detail); // unset provider probes the default endpoint
        Assert.Contains("connection", result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Pass_When_One_Of_Three_Providers_Answers_Naming_The_Failures() // plan dns-doh-failover-cache AC: the doctor's bar is the chain's own bar
    {
        var handler = new StubHandler(req => req.RequestUri!.Host.Contains("cloudflare")
            ? throw new HttpRequestException("blocked")
            : req.RequestUri!.Host.Contains("dns.google")
                ? throw new HttpRequestException("timeout")
                : new HttpResponseMessage(HttpStatusCode.NoContent));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["cloudflare", "google", "https://unfiltered.adguard-dns.com/dns-query"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status); // one answering provider IS the failover working
        Assert.Contains("2 of 3 configured forwarders failed", result.Detail); // the two dead ones are named in the verdict
        Assert.Contains(DohProviders.CloudflareUrl, result.Detail);
        Assert.Contains(DohProviders.GoogleUrl, result.Detail);
        Assert.Contains("answered", result.Detail);
        Assert.Equal(3, handler.RequestedUrls.Count); // every provider is probed, not just the first
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Fail_Only_When_The_Whole_Chain_Is_Dead()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["cloudflare", "google"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("no configured DNS forwarder answered", result.Detail);
        Assert.Contains(DohProviders.CloudflareUrl, result.Detail); // both failures are named
        Assert.Contains(DohProviders.GoogleUrl, result.Detail);
    }

    // ---- the `system` alias (plan system-dns #167) -------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_System_Alias_Probes_Detected_Servers_On_The_Plain_Seam()
    {
        // The alias is probed as what it MEANS NOW: each detected address pinged on the plain seam at :53 — the first
        // answer is the alias working (it expands to all of them at connect); no HTTP is ever dialed for it.
        var probed = new List<System.Net.IPEndPoint>();
        var handler = new StubHandler(_ => throw new HttpRequestException("the alias must not probe DoH"));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["system"], handler,
            plainProbe: (ep, ct) => { lock (probed) { probed.Add(ep); } return Task.FromResult(true); },
            platform: new SystemDnsPlatform([new SystemDnsServer("192.168.1.1", "Wi-Fi"), new SystemDnsServer("8.8.8.8", "Wi-Fi")]));

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Equal([new System.Net.IPEndPoint(IPAddress.Parse("192.168.1.1"), 53)], probed); // answers on the first — no reason to burn a second
        Assert.Contains("192.168.1.1:53 answered", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_System_Alias_Fails_When_No_Detected_Server_Answers()
    {
        var probed = new List<System.Net.IPEndPoint>();
        var handler = new StubHandler(_ => throw new HttpRequestException());
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["system"], handler,
            plainProbe: (ep, ct) => { lock (probed) { probed.Add(ep); } return Task.FromResult(false); },
            platform: new SystemDnsPlatform([new SystemDnsServer("192.168.1.1", "Wi-Fi"), new SystemDnsServer("8.8.8.8", "Wi-Fi")]));

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status); // every server the alias expands to is dead — that IS the chain being dead
        Assert.Equal(2, probed.Count); // no short-circuit on failure — each one gets pinged and named
        Assert.Contains("192.168.1.1: no DNS answer", result.Detail);
        Assert.Contains("8.8.8.8: no DNS answer", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_System_Alias_Without_Detection_Says_So()
    {
        // Nothing detected (the honest empty list): the true sentence, not the old "set it again" insult —
        // the entry is valid, this machine just cannot answer what it means right now.
        var probedPlain = 0;
        var handler = new StubHandler(_ => throw new HttpRequestException());
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["system"], handler,
            plainProbe: (ep, ct) => { Interlocked.Increment(ref probedPlain); return Task.FromResult(true); },
            platform: new SystemDnsPlatform([]));

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("system: this machine's system DNS could not be detected", result.Detail);
        Assert.Equal(0, probedPlain); // nothing was probed because there is nothing to probe
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // spec #619 item 6 (F3): the detected entries carry their OWN port — the probe dials each endpoint on its
    // own port (the engine's expansion shape, never a hardcoded :53), and the label carries every non-default port
    public async Task Doh_System_Alias_Dials_Each_Detected_Endpoints_Own_Port()
    {
        // The https-dns-proxy pair: two upstreams on ONE loopback address, non-default ports. The probe throws on the
        // first endpoint (after recording it) — the slot's detail then rides the LABEL, the one place the label
        // surfaces when nothing answers, so one run pins both halves: the endpoint dialed on its OWN port, and the
        // label carrying both ports.
        var probed = new List<System.Net.IPEndPoint>();
        var handler = new StubHandler(_ => throw new HttpRequestException("the alias must not probe DoH"));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["system"], handler,
            plainProbe: (ep, ct) => { lock (probed) { probed.Add(ep); } throw new InvalidOperationException("the probe seam refused"); },
            platform: new SystemDnsPlatform([new SystemDnsServer("127.0.0.1", "dnsmasq (uci)", 5053), new SystemDnsServer("127.0.0.1", "dnsmasq (uci)", 5054)]));

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Equal([new System.Net.IPEndPoint(IPAddress.Loopback, 5053)], probed); // the throw ends the slot at the first endpoint — dialed on 5053, never :53
        Assert.Contains("system (127.0.0.1:5053, 127.0.0.1:5054): the probe seam refused", result.Detail); // the label carries both ports
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135: mixed list — the plain entry rides a REAL udp exchange, the dead DoH entry is named
    public async Task Doh_Mixed_List_PlainEntryPassesAndDeadDohIsNamed()
    {
        using var server = new FakePlainDnsServer();
        server.UdpAct = (query, _) => DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out bool _)
            ? DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, true, 30, System.Net.IPAddress.Loopback)
            : null;
        var plainEp = new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, server.Port);
        // The seam rides a real UDP exchange against the live fake — the entry's own address is what production dials.
        async Task<bool> LiveProbe(System.Net.IPEndPoint ep, CancellationToken ct)
        {
            using var client = new PlainDnsClient(plainEp, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag: null);
            return await client.ResolveAsync(DnsWire.BuildQuery(7, "idnet-doctor-probe.invalid", DnsWire.TypeA), ct) is not null;
        }

        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["192.168.1.1:5353", "cloudflare"], handler, LiveProbe);
        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status); // one forwarder answering IS the failover working
        Assert.Contains("192.168.1.1:5353 answered", result.Detail);
        Assert.Contains("(udp)", result.Detail);
        Assert.Contains("1 of 2 configured forwarders failed", result.Detail);
        Assert.Contains(DohProviders.CloudflareUrl, result.Detail); // the dead DoH entry is named in the verdict
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // plan dns-forwarding #135: all dead = Fail listing EVERY entry on both transports
    public async Task Doh_Mixed_List_AllDead_FailsListingEachEntry()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["192.168.1.1:5353", "cloudflare"], handler,
            (_, _) => Task.FromResult(false));
        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("192.168.1.1:5353: no DNS answer", result.Detail);
        Assert.Contains(DohProviders.CloudflareUrl, result.Detail);
        Assert.Contains("UDP/TCP DNS", result.Hint);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #139 AC1: a hanging provider must not swallow the verdict a later provider earns
    public async Task Doh_Pass_HangingProviderDoesNotMaskAnsweringOne()
    {
        var handler = new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.Host.Contains("adguard"))
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct); // hangs until the check ends it — must never decide the verdict
                throw new InvalidOperationException("unreachable");
            }

            await Task.Delay(50, ct);
            return new HttpResponseMessage(HttpStatusCode.BadRequest); // a provider-side 4xx still means reachable
        });
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5)); // the runner's per-check budget
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding,
            ["https://unfiltered.adguard-dns.com/dns-query", "cloudflare"], handler);

        var started = Stopwatch.StartNew();
        var result = await new DohReachabilityCheck().RunAsync(ctx, budget.Token);
        var elapsed = started.Elapsed;

        Assert.Equal(DiagStatus.Pass, result.Status); // the verdict lands when the 400 answers, not when the hang's budget expires
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"pass took {elapsed.TotalSeconds:F1} s");
        Assert.Contains($"{DohProviders.AdGuardUnfilteredUrl}: timed out", result.Detail); // the hanging provider named, with its outcome
        Assert.Contains("answered HTTP 400", result.Detail); // …and the answering one with its
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #139 AC2: all hang → Fail only after the budget, every provider's timeout named (not a bare generic timeout)
    public async Task Doh_Fail_AllProvidersHang_PerProviderTimeoutsInDetail()
    {
        var handler = new StubHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            throw new InvalidOperationException("unreachable");
        });
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding, ["cloudflare", "google"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, budget.Token);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("no configured DNS forwarder answered", result.Detail);
        Assert.Contains($"{DohProviders.CloudflareUrl}: timed out", result.Detail);
        Assert.Contains($"{DohProviders.GoogleUrl}: timed out", result.Detail);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)] // #139 AC3: the first answer passes without waiting for the rest — pending probes are cancelled, not leaked
    public async Task Doh_Pass_FirstAnswerCancelsPendingProbes()
    {
        var hangToken = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (req, ct) =>
        {
            if (req.RequestUri!.Host.Contains("adguard"))
            {
                hangToken.SetResult(ct);
                await Task.Delay(TimeSpan.FromSeconds(30), ct);
                throw new InvalidOperationException("unreachable");
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.DnsForwarding,
            ["https://unfiltered.adguard-dns.com/dns-query", "cloudflare"], handler);

        var started = Stopwatch.StartNew();
        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None); // no budget — the check itself must end the probe
        var elapsed = started.Elapsed;

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"pass took {elapsed.TotalSeconds:F1} s");
        var token = await hangToken.Task;
        Assert.True(token.IsCancellationRequested); // the pending probe was cancelled before the check returned
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Warn_WhenSessionDegradedToSystem()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var ctx = DohCtx(ClientDnsModes.DnsForwarding, ClientDnsModes.System, ["cloudflare"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status);
        Assert.Contains("degraded", result.Detail);
        Assert.Empty(handler.RequestedUrls); // a degraded session runs no DoH — probing would measure nothing real
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_FallsBackToRoutingSettings_WithoutEgressProvider()
    {
        // #352: with no EgressProvider the check falls back to routing.json — and the settings now answer the FIXED
        // egress: dns-forwarding over the system-only chain, so the alias is probed as what it MEANS: the machine's
        // detected servers on the plain seam (the same shape the engine expands at connect). No DoH is ever dialled.
        var path = RepoTmpFile($"diag-dns-{Guid.NewGuid():N}.json");
        DiagCheckResult result;
        var probed = new List<System.Net.IPEndPoint>();
        var handler = new StubHandler(_ => throw new HttpRequestException("the system chain must not probe DoH"));
        using (var routing = new RoutingSettings(path))
        {
            result = await new DohReachabilityCheck().RunAsync(
                new DiagContext
                {
                    Settings = routing,
                    ProbeHandler = handler,
                    PlainProbeHandler = (ep, ct) => { lock (probed) { probed.Add(ep); } return Task.FromResult(true); },
                    Platform = new SystemDnsPlatform([new SystemDnsServer("192.168.1.1", "Wi-Fi")]),
                }, CancellationToken.None);
        }

        File.Delete(path); // leave no scratch behind beyond the dispose
        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Equal([new System.Net.IPEndPoint(IPAddress.Parse("192.168.1.1"), 53)], probed); // the detected server, dialled by number
        Assert.Empty(handler.RequestedUrls); // no DoH dial for the alias
    }

    /// <summary>A scratch path under the repo's gitignored <c>.tmp/</c> (AGENTS.md convention), located by walking up to the
    /// solution file from the test binaries.</summary>
    private static string RepoTmpFile(string name)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "IdNet.slnx")))
        {
            dir = Directory.GetParent(dir)?.FullName;
        }

        var tmp = Path.Combine(dir ?? AppContext.BaseDirectory, ".tmp");
        Directory.CreateDirectory(tmp);
        return Path.Combine(tmp, name);
    }
}
