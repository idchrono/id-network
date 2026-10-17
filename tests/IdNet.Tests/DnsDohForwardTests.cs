using System.Net;
using System.Net.Http.Headers;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>DnsServer's <c>ForwardMode.Doh</c> branch (plan dns-over-https) against a scripted DoH provider:
/// foreign names go over DoH and a provider failure is SERVFAIL — never plaintext :53 (plan
/// dns-two-mode-unification removed every plain-UDP forwarding path). The <c>*.idnet</c> zone keeps answering
/// from the directory untouched.</summary>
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

    private static InMemoryNetworkRegistry Registry()
    {
        var reg = new InMemoryNetworkRegistry();
        reg.UpsertDevice(new DeviceStatus("aa11", "alice", "100.64.0.10", true, DateTime.UtcNow, null));
        return reg;
    }

    [Fact]
    public async Task Doh_Mode_Forwards_Foreign_Names_Over_Doh()
    {
        var reg = Registry();
        var doh = DohClient(out var handler);
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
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
    public async Task Doh_Mode_Servfails_When_The_Provider_Fails()
    {
        // Doh mode is a real resolver: it TRIED the provider and it failed, so the honest answer is SERVFAIL
        // (REFUSED would mean "not my job" and mislead a resolver stack into trying its next nameserver).
        var reg = Registry();
        var doh = DohClient(out _, HttpStatusCode.InternalServerError);
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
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
        var dns = new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
        dns.Start();
        await using var _dns = dns;

        var (rcode, answers) = ControlClient.DnsQuery(dns, "alice.work.idnet");

        Assert.Equal(DnsWire.RcodeNoError, rcode);
        Assert.Equal(IPAddress.Parse("100.64.0.10"), Assert.Single(answers).A);
        Assert.Empty(handler.Requests); // the zone is local — the provider is never consulted for it
    }

    [Fact]
    public void Doh_Mode_Requires_A_Client()
    {
        var reg = Registry();
        Assert.Throws<ArgumentNullException>(() =>
            new DnsServer(reg, 0, null, forwardMode: DnsServer.ForwardMode.Doh));
    }
}
