using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using Xunit;

namespace IdNet.Tests;

/// <summary>The DnsServer no-plaintext-fallback contract (plan dns-two-mode-unification): a DoH provider outage answers
/// SERVFAIL — never a plaintext :53 fallback on the WAN — and the failure is visible in the client's error stats.
/// Spec #624: every piece here is <c>IdNet.Core</c> code (<see cref="DohClient"/>, <see cref="DnsForwarder"/>,
/// <see cref="DnsServer"/>), so the test moved here from ClientDnsModesTests (ownership by where the code lives) —
/// the Engine-level DNS-mode matrix it was carved out of stays in IdNet.Client.Core.Tests.</summary>
public class DohFailureServfailTests
{
    private const string DohUrl = "https://doh.test/dns-query";

    /// <summary>One-provider forwarder around a pre-built client (plan dns-doh-failover-cache): the factory hands
    /// out the scripted client; the forwarder (and through it the DnsServer) owns and disposes it.</summary>
    private static DnsForwarder Single(string url, DohClient client) =>
        new([new DnsForwarder.Provider(url)], null, (p, d) => client);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Failure_Is_Servfail()
    {
        var handler = new Scripted(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var doh = new DohClient(DohUrl, TimeSpan.FromSeconds(1), retries: 0, useSocketMark: false, diag: null, handler);
        var dns = new DnsServer(new InMemoryNetworkRegistry(), port: 0, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Single(DohUrl, doh), bind: IPAddress.Loopback);
        dns.Start();
        try
        {
            var (rcode, _) = await QueryAsync(dns.Port, "example.com");
            Assert.Equal(DnsWire.RcodeServFail, rcode);
            Assert.Equal(1, dns.Counters.Failed);
            Assert.Equal(1, doh.Stats.ErrorCount); // visible in the UI error stats
        }
        finally
        {
            await dns.DisposeWithWatchdogAsync(DnsDisposeWatchdog.Budget);
        }
    }

    private static async Task<(int Rcode, List<(ushort Type, int Ttl, IPAddress? A, string? CnameTarget)> Answers)> QueryAsync(int port, string name)
    {
        using var udp = new UdpClient();
        var id = (ushort)(Environment.TickCount & 0xFFFF);
        await udp.SendAsync(DnsWire.BuildQuery(id, name, DnsWire.TypeA), new IPEndPoint(IPAddress.Loopback, port));
        var recv = await udp.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(DnsWire.TryParseResponse(recv.Buffer, out _, out var rcode, out _, out var answers));
        return (rcode, answers);
    }

    private sealed class Scripted(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(next(request));
    }
}
