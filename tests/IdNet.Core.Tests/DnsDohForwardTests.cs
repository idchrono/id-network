using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>DnsServer's <c>ForwardMode.Doh</c> branch (plan dns-over-https) against a scripted DoH provider
/// wrapped in the shared <see cref="DnsForwarder"/> (plan dns-doh-failover-cache): foreign names go over DoH and
/// a whole-list failure is SERVFAIL — never plaintext :53 (plan dns-two-mode-unification removed every plain-UDP
/// forwarding path). The <c>*.idnet</c> zone keeps answering from the directory untouched — and never enters the
/// forwarder (or its cache).</summary>
public class DnsDohForwardTests
{
    private const string DohUrl = "https://doh.test/dns-query";
    private static readonly IPAddress AnswerIp = IPAddress.Parse("93.184.216.34");

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _next;
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<byte[]> Bodies { get; } = [];

        public ScriptedHandler(Func<HttpRequestMessage, HttpResponseMessage> next) => _next = next;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            lock (Requests) { Requests.Add(request); Bodies.Add(body); }
            return _next(request);
        }
    }

    /// <summary>A DoH client whose provider answers every query with a NOERROR/A for <paramref name="answerIp"/>
    /// (a real response, so DohClient's parse check passes) — or fails with <paramref name="failStatus"/>.</summary>
    private static DohClient DohClient(out ScriptedHandler handler, HttpStatusCode? failStatus = null)
    {
        handler = new ScriptedHandler(req =>
        {
            if (failStatus is { } code)
            {
                return new HttpResponseMessage(code) { Content = new ByteArrayContent([]) };
            }

            var body = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out _))
            {
                var r = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, true, 45, AnswerIp);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(r) { Headers = { ContentType = new MediaTypeHeaderValue("application/dns-message") } },
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        });
        return new DohClient(DohUrl, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, diag: null, handler);
    }

    /// <summary>One-provider forwarder around a pre-built client — the factory ignores the URL and hands out the
    /// scripted client; the forwarder (hence the server) owns and disposes it.</summary>
    private static DnsForwarder Forwarder(DohClient client) =>
        new([new DnsForwarder.Provider(DohUrl)], null, (p, d) => client);

    private static InMemoryNetworkRegistry Registry()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.10", true, DateTime.UtcNow));
        return reg;
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Mode_Forwards_Foreign_Names_Over_Doh()
    {
        var reg = Registry();
        var doh = DohClient(out var handler);
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Forwarder(doh), bind: IPAddress.Loopback);
        dns.Start();
        try
        {
            var (rcode, answers) = ControlClient.DnsQuery(dns, "www.example.com");

            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(AnswerIp, Assert.Single(answers).A);
            // And it really went over HTTPS to the provider with the query's wire format in the body.
            Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, handler.Requests[0].Method);
            var sent = Assert.Single(handler.Bodies);
            Assert.True(DnsWire.TryParseQuery(sent, out _, out var name, out _, out _));
            Assert.Equal("www.example.com", name);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Mode_Servfails_When_The_Provider_Fails()
    {
        // Doh mode is a real resolver: it TRIED the provider and it failed, so the honest answer is SERVFAIL
        // (REFUSED would mean "not my job" and mislead a resolver stack into trying its next nameserver).
        var reg = Registry();
        var doh = DohClient(out _, HttpStatusCode.InternalServerError);
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Forwarder(doh), bind: IPAddress.Loopback);
        dns.Start();
        try
        {
            var (rcode, answers) = ControlClient.DnsQuery(dns, "www.example.com");

            Assert.Equal(DnsWire.RcodeServFail, rcode);
            Assert.Empty(answers);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Mode_Still_Answers_The_Zone_Without_Touching_The_Provider()
    {
        var reg = Registry();
        var doh = DohClient(out var handler);
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Forwarder(doh), bind: IPAddress.Loopback);
        dns.Start();
        try
        {
            var (rcode, answers) = ControlClient.DnsQuery(dns, "alice.work.idnet");

            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(IPAddress.Parse("100.64.0.10"), Assert.Single(answers).A);
            Assert.Empty(handler.Requests); // the zone is local — the provider is never consulted for it
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Zone_Names_Never_Enter_The_Forwarder_And_The_Cache()
    {
        // AC (#131): a zone query is answered from the LIVE directory every time — a device re-registration
        // between two identical queries must be visible on the second one, and the forwarder (cache included)
        // must see zero forwards.
        var reg = Registry();
        var doh = DohClient(out var handler);
        var fwd = Forwarder(doh);
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, forwarder: fwd, bind: IPAddress.Loopback);
        dns.Start();
        try
        {
            var (rcode, answers) = ControlClient.DnsQuery(dns, "alice.work.idnet");
            Assert.Equal(IPAddress.Parse("100.64.0.10"), Assert.Single(answers).A);
            reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.11", true, DateTime.UtcNow)); // re-registered elsewhere
            var (_, answers2) = ControlClient.DnsQuery(dns, "alice.work.idnet");
            Assert.Equal(IPAddress.Parse("100.64.0.11"), Assert.Single(answers2).A); // fresh directory read — not a cached answer
            Assert.Empty(handler.Requests);
            Assert.Equal(0L, fwd.ProviderForwards[0].Forwards);
            Assert.Equal(0L, fwd.CacheHits);
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Cache_Hits_Feed_The_Observer_With_Remaining_Ttl_And_Nxdomain_Never_Does()
    {
        // AC (#131): the IP→domain observer records must stay fresh through the cache — a cache hit re-fires the
        // observer with the REMAINING ttl (the clock-rewritten answer), an NXDOMAIN answer never fires it.
        var reg = Registry();
        var clock = new MutatableClock();
        var handler = new ScriptedHandler(req =>
        {
            var body = req.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            if (DnsWire.TryParseQuery(body, out var id, out var name, out var qtype, out _))
            {
                var rcode = name == "gone.test" ? DnsWire.RcodeNxDomain : DnsWire.RcodeNoError;
                var r = DnsWire.BuildResponse(id, name, qtype, rcode, true, 60, rcode == DnsWire.RcodeNoError ? AnswerIp : null!);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(r) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        });
        var observed = new List<(string Name, int Ttl)>();
        using var fwd = new DnsForwarder([new DnsForwarder.Provider(DohUrl)], null,
            (p, d) => new DohClient(DohUrl, TimeSpan.FromSeconds(2), retries: 0, useSocketMark: false, null, handler),
            clock.Now);
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, forwarder: fwd, bind: IPAddress.Loopback,
            onForwardedAnswer: (name, ips, ttl) => observed.Add((name, ttl)));
        dns.Start();
        try
        {
            ControlClient.DnsQuery(dns, "live.test");
            clock.Advance(TimeSpan.FromSeconds(20));
            ControlClient.DnsQuery(dns, "live.test"); // served from the cache — still feeds the observer, at ttl 40
            ControlClient.DnsQuery(dns, "gone.test");
            ControlClient.DnsQuery(dns, "gone.test"); // negative cache hit — the observer stays silent either way

            Assert.Equal(2, handler.Requests.Count); // live.test once + gone.test once — BOTH repeats were served from cache
            Assert.Equal(2, observed.Count);
            Assert.Equal(("live.test", 60), observed[0]);
            Assert.Equal(("live.test", 40), observed[1]); // remaining TTL, straight from the rewritten answer bytes
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Doh_Mode_Requires_A_Client()
    {
        var reg = Registry();
        Assert.Throws<ArgumentNullException>(() =>
            new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh));
    }
}
