using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using System.Text;
using IdNet.Server.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server's WAN-address detector (plan auto-server-address): pin > http > observed, public-IPv4-only
/// filtering (incl. CGNAT and IPv4-mapped sources), URL-chain fallback, no event storms, and a stale value
/// surviving a dead egress. HTTP runs against a fake HttpMessageHandler — no real network is touched. The last test
/// pins the <c>endpointObserved</c> hook on CoordinationServer that feeds <c>Observe</c> from the UDP rx loop.</summary>
public class PublicAddressTests
{
    private sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond) { _respond = respond; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(_respond(request));
    }

    private static HttpResponseMessage Text(HttpStatusCode code, string body)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    [Fact]
    public async Task Pin_Wins_Over_Observe_And_Http() // xUnit1031: async — the refresh is awaited, never blocked on
    {
        var pa = PublicAddress.Create("203.0.113.9", new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.1"))));
        Assert.Equal("203.0.113.9", pa.Current);
        Assert.Equal("pin", pa.Source);
        pa.Observe(new IPEndPoint(IPAddress.Parse("203.0.113.7"), 1234));
        await pa.RefreshFromHttpAsync();
        Assert.Equal("203.0.113.9", pa.Current);
        Assert.Equal("pin", pa.Source);
    }

    [Fact]
    public void Pin_Validation_Rejects_Non_Ipv4_And_Allows_A_Cgnat_Address()
    {
        Assert.Throws<ArgumentException>(() => PublicAddress.Create("not-an-ip"));
        Assert.Throws<ArgumentException>(() => PublicAddress.Create("::1"));
        // the point of the pin: behind CGNAT the dial-able address IS a 100.64.x one, which auto-detection filters
        var cgNat = PublicAddress.Create("100.64.0.7");
        Assert.Equal("100.64.0.7", cgNat.Current);
        Assert.Equal("pin", cgNat.Source);
    }

    [Fact]
    public async Task Observed_Accepts_Only_Public_Ipv4_And_Http_Beats_Observed() // xUnit1031: awaited, not blocked on
    {
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.1"))));
        foreach (var bad in new[] { "10.1.2.3", "172.16.5.5", "192.168.1.1", "127.0.0.1", "169.254.1.1", "100.64.0.9" })
        {
            pa.Observe(new IPEndPoint(IPAddress.Parse(bad), 999));
            Assert.Null(pa.Current); // Docker bridge / LAN / loopback / link-local / CGNAT are all filtered
        }
        int changes = 0;
        pa.Changed += () => changes++;
        pa.Observe(new IPEndPoint(IPAddress.Parse("203.0.113.7"), 999));
        pa.Observe(new IPEndPoint(IPAddress.Parse("203.0.113.7"), 998)); // the same source again — no event storm
        Assert.Equal("203.0.113.7", pa.Current);
        Assert.Equal("observed", pa.Source);
        Assert.Equal(1, changes);
        await pa.RefreshFromHttpAsync();
        Assert.Equal("198.51.100.1", pa.Current); // the http result re-asserts over the observed one
        Assert.Equal("http", pa.Source);
    }

    [Fact]
    public void Observed_Handles_Ipv4_Mapped_Sources()
    {
        var pa = PublicAddress.Create(null);
        pa.Observe(new IPEndPoint(IPAddress.Parse("::ffff:203.0.113.8"), 1234));
        Assert.Equal("203.0.113.8", pa.Current);
        Assert.Equal("observed", pa.Source);
    }

    [Fact]
    public async Task Http_Url_Chain_Falls_Back_To_The_Next_On_Error()
    {
        var fake = new FakeHttp(req => req.RequestUri!.Host == "ifconfig.me"
            ? Text(HttpStatusCode.InternalServerError, "boom")
            : Text(HttpStatusCode.OK, "198.51.100.2"));
        var pa = PublicAddress.Create(null, new HttpClient(fake));
        await pa.RefreshFromHttpAsync();
        Assert.Equal("198.51.100.2", pa.Current);
        Assert.Equal("http", pa.Source);
    }

    [Fact]
    public async Task Http_Non_Ipv4_Response_Is_Ignored_And_The_Chain_Continues()
    {
        var fake = new FakeHttp(req => req.RequestUri!.Host == "ifconfig.me"
            ? Text(HttpStatusCode.OK, "2606:4700:4700::1111\n") // an IPv6 egress — not dial-able by the IPv4-only mesh
            : Text(HttpStatusCode.OK, "198.51.100.3"));
        var pa = PublicAddress.Create(null, new HttpClient(fake));
        await pa.RefreshFromHttpAsync();
        Assert.Equal("198.51.100.3", pa.Current);
    }

    [Fact]
    public async Task Stale_Value_Survives_A_Failed_Refresh()
    {
        var fail = false;
        var fake = new FakeHttp(_ =>
        {
            if (fail)
            {
                throw new HttpRequestException("egress dead");
            }

            return Text(HttpStatusCode.OK, "198.51.100.4");
        });
        var pa = PublicAddress.Create(null, new HttpClient(fake) { Timeout = TimeSpan.FromSeconds(2) });
        await pa.RefreshFromHttpAsync();
        Assert.Equal("198.51.100.4", pa.Current);
        fail = true;
        int changes = 0;
        pa.Changed += () => changes++;
        await pa.RefreshFromHttpAsync(); // every URL fails — the stale value stays, no event
        Assert.Equal("198.51.100.4", pa.Current);
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task Refresh_With_The_Same_Value_Fires_No_Changed()
    {
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.5"))));
        await pa.RefreshFromHttpAsync();
        int changes = 0;
        pa.Changed += () => changes++;
        await pa.RefreshFromHttpAsync();
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task UdpLoop_Reports_Every_Received_Endpoint_To_The_Hook() // xUnit1031: awaited teardown, no blocking task ops
    {
        // The Core side of the feature: every datagram on the server's UDP port reveals a client's public source —
        // even one that is not idnet traffic (the callback fires before parsing, dedupe lives in the detector).
        var networks = new NetworkStore(null);
        var seen = new List<IPEndPoint>();
        var first = new SemaphoreSlim(0);
        var server = new CoordinationServer(networks.Snapshot(), IdNet.Core.Crypto.KeyPair.Generate(), tcpPort: 0, udpPort: 0,

            clientLookup: _ => null,
            endpointObserved: ep => { lock (seen) { seen.Add(ep); } first.Release(); });
        try
        {
            server.Start();
            using var udp = new UdpClient();
            udp.Send([1, 2, 3, 4, 5], 5, new IPEndPoint(IPAddress.Loopback, server.UdpPort));
            Assert.True(first.Wait(TimeSpan.FromSeconds(5)), "the observed-endpoint hook never fired");
            lock (seen)
            {
                Assert.Single(seen);
            }

            lock (seen)
            {
                Assert.Equal(IPAddress.Loopback, seen[0].Address);
            }
        }
        finally { await server.DisposeAsync(); }
    }
}
