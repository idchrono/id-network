using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using IdNet.Client.Diagnostics;
using IdNet.Client.Diagnostics.Checks;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Dns;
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
    /// functions surface as transport failures). Nothing ever reaches the network.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<string> RequestedUrls { get; } = [];

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestedUrls.Add(request.RequestUri!.ToString());
            try { return Task.FromResult(_respond(request)); }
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

    [Fact]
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

    [Fact]
    public async Task MeshDns_Fail_OnNxdomainForOwnName()
    {
        await using var resolver = new LoopbackCodecResponder(_ => (DnsWire.RcodeNxDomain, null));
        var ctx = DnsCtx(resolver, MeshDir(new DiagMeshPeer("bob.net.idnet", "10.99.0.7", Online: true)));

        var result = await new MeshDnsCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status); // our own name must resolve while registered
        Assert.Contains("NXDOMAIN", result.Detail);
        Assert.Contains("alice.net.idnet", result.Detail);
    }

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public async Task MeshDns_Skip_WithoutLiveDirectory()
    {
        var result = await new MeshDnsCheck().RunAsync(DiagContext.Empty, CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
    }

    // ---- doh-reachability ------------------------------------------------------------------------------------------

    private static DiagContext DohCtx(string configured, string effective, IReadOnlyList<string>? providers, StubHandler handler) => new()
    {
        DnsEgressProvider = () => new DiagDnsEgress(configured, effective, providers),
        ProbeHandler = handler,
    };

    [Fact]
    public async Task Doh_Skip_InSystemMode()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var result = await new DohReachabilityCheck().RunAsync(
            DohCtx(ClientDnsModes.System, ClientDnsModes.System, null, handler), CancellationToken.None);

        Assert.Equal(DiagStatus.Skip, result.Status);
        Assert.Empty(handler.RequestedUrls); // system mode must not probe at all
    }

    [Fact]
    public async Task Doh_Pass_ProbesResolvedProviderUrl()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var ctx = DohCtx(ClientDnsModes.DirectDoh, ClientDnsModes.DirectDoh, ["google"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status);
        Assert.Equal([DohProviders.GoogleUrl], handler.RequestedUrls); // preset name resolved to its canonical endpoint
        Assert.Contains("200", result.Detail);
    }

    [Fact]
    public async Task Doh_Fail_OnTransportFailure_HintsWithTunnelPath()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));
        var ctx = DohCtx(ClientDnsModes.DirectDoh, ClientDnsModes.DirectDoh, null, handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains(DohProviders.DefaultUrl, result.Detail); // unset provider probes the default endpoint
        Assert.Contains("connection", result.Hint);
    }

    [Fact]
    public async Task Doh_Pass_When_One_Of_Three_Providers_Answers_Naming_The_Failures() // plan dns-doh-failover-cache AC: the doctor's bar is the chain's own bar
    {
        var handler = new StubHandler(req => req.RequestUri!.Host.Contains("cloudflare")
            ? throw new HttpRequestException("blocked")
            : req.RequestUri!.Host.Contains("dns.google")
                ? throw new HttpRequestException("timeout")
                : new HttpResponseMessage(HttpStatusCode.NoContent));
        var ctx = DohCtx(ClientDnsModes.DirectDoh, ClientDnsModes.DirectDoh, ["cloudflare", "google", "https://unfiltered.adguard-dns.com/dns-query"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Pass, result.Status); // one answering provider IS the failover working
        Assert.Contains("2 of 3 configured providers failed", result.Detail); // the two dead ones are named in the verdict
        Assert.Contains(DohProviders.CloudflareUrl, result.Detail);
        Assert.Contains(DohProviders.GoogleUrl, result.Detail);
        Assert.Contains("answered", result.Detail);
        Assert.Equal(3, handler.RequestedUrls.Count); // every provider is probed, not just the first
    }

    [Fact]
    public async Task Doh_Fail_Only_When_The_Whole_Chain_Is_Dead()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("no route"));
        var ctx = DohCtx(ClientDnsModes.DirectDoh, ClientDnsModes.DirectDoh, ["cloudflare", "google"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Fail, result.Status);
        Assert.Contains("no configured DoH provider answered", result.Detail);
        Assert.Contains(DohProviders.CloudflareUrl, result.Detail); // both failures are named
        Assert.Contains(DohProviders.GoogleUrl, result.Detail);
    }

    [Fact]
    public async Task Doh_Warn_WhenSessionDegradedToSystem()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var ctx = DohCtx(ClientDnsModes.DirectDoh, ClientDnsModes.System, ["cloudflare"], handler);

        var result = await new DohReachabilityCheck().RunAsync(ctx, CancellationToken.None);

        Assert.Equal(DiagStatus.Warn, result.Status);
        Assert.Contains("degraded", result.Detail);
        Assert.Empty(handler.RequestedUrls); // a degraded session runs no DoH — probing would measure nothing real
    }

    [Fact]
    public async Task Doh_FallsBackToRoutingSettings_WithoutEgressProvider()
    {
        var path = RepoTmpFile($"diag-dns-{Guid.NewGuid():N}.json");
        DiagCheckResult result;
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        using (var routing = new RoutingSettings(path))
        {
            Assert.Null(routing.SetDns(ClientDnsModes.DirectDoh, null));
            result = await new DohReachabilityCheck().RunAsync(
                new DiagContext { Settings = routing, ProbeHandler = handler }, CancellationToken.None);
        }

        File.Delete(path); // leave no scratch behind beyond the dispose
        Assert.Equal(DiagStatus.Pass, result.Status);
        // never-configured routing.json = the default chain — every provider of it is probed (plan dns-doh-failover-cache)
        Assert.Equal([DohProviders.CloudflareUrl, DohProviders.GoogleUrl, DohProviders.AdGuardUnfilteredUrl], handler.RequestedUrls);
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
