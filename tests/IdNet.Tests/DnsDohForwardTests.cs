using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using System.Net.Sockets;
using Xunit;

namespace IdNet.Tests;

/// <summary>DnsServer's <c>ForwardMode.Doh</c> branch (plan dns-over-https) against a scripted DoH provider
/// and a real loopback UDP upstream: foreign names go over DoH first, fall back to plain UDP when DoH fails,
/// and SERVFAIL only when both do. The <c>*.idnet</c> zone keeps answering from the directory untouched.</summary>
public class DnsDohForwardTests
{
    private const string DohUrl = "https://doh.test/dns-query";
    private static readonly IPAddress AnswerIp = IPAddress.Parse("93.184.216.34");

    /// <summary>A loopback UDP "upstream resolver": answers every parseable query with a NOERROR/A for
    /// <paramref name="answerIp"/>. Counts the queries it saw (the fallback evidence).</summary>
    private sealed class FakeUpstream : IAsyncDisposable
    {
        private readonly UdpClient _udp;
        private readonly Task _loop;
        private int _queries;

        public FakeUpstream(IPAddress answerIp)
        {
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            Port = ((IPEndPoint)_udp.Client.LocalEndPoint!)!.Port;
            _loop = Task.Run(() => ListenAsync(answerIp));
        }

        public int Port { get; }
        public int Queries => Interlocked.CompareExchange(ref _queries, 0, 0);

        private async Task ListenAsync(IPAddress answerIp)
        {
            while (true)
            {
                UdpReceiveResult r;
                try { r = await _udp.ReceiveAsync(); }
                catch { return; } // disposed
                Interlocked.Increment(ref _queries);
                if (DnsWire.TryParseQuery(r.Buffer, out var id, out var name, out var qtype, out var rd))
                {
                    try { await _udp.SendAsync(DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, answerIp), r.RemoteEndPoint); }
                    catch { /* listener going away */ }
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            try { _udp.Dispose(); } catch { /* already gone */ }
            return ValueTask.CompletedTask;
        }
    }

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

    private static InMemoryNetworkRegistry Registry()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.AddNetwork(new NetworkInfo("work", "Work", "100.65.1.0/24"));
        reg.UpsertDevice("work", new DeviceStatus("aa11", "alice", "100.65.1.10", true, DateTime.UtcNow, null));
        return reg;
    }

    [Fact]
    public async Task Doh_Mode_Forwards_Foreign_Names_Over_Doh()
    {
        var reg = Registry();
        var doh = DohClient(out var handler);
        var dns = new DnsServer(reg, 0, null, upstreams: [], forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
        dns.Start();
        await using var _dns = dns;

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

    [Fact]
    public async Task Doh_Mode_Falls_Back_To_Direct_Udp_When_Doh_Fails()
    {
        var reg = Registry();
        var doh = DohClient(out var handler, HttpStatusCode.InternalServerError);
        await using var upstream = new FakeUpstream(IPAddress.Parse("203.0.113.7"));
        var dns = new DnsServer(reg, 0, null,
            upstreams: [new IPEndPoint(IPAddress.Loopback, upstream.Port)],
            forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
        dns.Start();
        await using var _dns = dns;

        var (rcode, answers) = ControlClient.DnsQuery(dns, "www.example.com");

        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), Assert.Single(answers).A); // the UDP upstream's answer, not the provider's
        Assert.Single(handler.Requests);   // DoH was tried first…
        Assert.Equal(1, upstream.Queries); // …then the fallback answered
    }

    [Fact]
    public async Task Doh_Mode_Servfails_When_Doh_Fails_And_There_Are_No_Upstreams()
    {
        // Doh mode is a real resolver: it TRIED the provider and it failed, so the honest answer is SERVFAIL
        // (REFUSED would mean "not my job" and mislead a resolver stack into trying its next nameserver).
        var reg = Registry();
        var doh = DohClient(out _, HttpStatusCode.InternalServerError);
        var dns = new DnsServer(reg, 0, null, upstreams: [], forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
        dns.Start();
        await using var _dns = dns;

        var (rcode, answers) = ControlClient.DnsQuery(dns, "www.example.com");

        Assert.Equal(DnsWire.RcodeServFail, rcode);
        Assert.Empty(answers);
    }

    [Fact]
    public async Task Doh_Mode_Still_Answers_The_Zone_Without_Touching_The_Provider()
    {
        var reg = Registry();
        var doh = DohClient(out var handler);
        var dns = new DnsServer(reg, 0, null, upstreams: [], forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
        dns.Start();
        await using var _dns = dns;

        var (rcode, answers) = ControlClient.DnsQuery(dns, "alice.work.idnet");

        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("100.65.1.10"), Assert.Single(answers).A);
        Assert.Empty(handler.Requests); // the zone is local — the provider is never consulted for it
    }

    [Fact]
    public async Task Direct_Mode_Still_Forwards_Plain_Udp()
    {
        var reg = Registry();
        await using var upstream = new FakeUpstream(IPAddress.Parse("203.0.113.7"));
        var dns = new DnsServer(reg, 0, null,
            upstreams: [new IPEndPoint(IPAddress.Loopback, upstream.Port)],
            forwardMode: DnsServer.ForwardMode.Direct, bind: IPAddress.Loopback);
        dns.Start();
        await using var _dns = dns;

        var (rcode, answers) = ControlClient.DnsQuery(dns, "www.example.com");

        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), Assert.Single(answers).A);
        Assert.Equal(1, upstream.Queries);
    }

    [Fact]
    public void Doh_Mode_Requires_A_Client()
    {
        var reg = Registry();
        Assert.Throws<ArgumentNullException>(() =>
            new DnsServer(reg, 0, null, upstreams: [], forwardMode: DnsServer.ForwardMode.Doh));
    }
}
