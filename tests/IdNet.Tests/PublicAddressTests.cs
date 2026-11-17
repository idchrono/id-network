using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using System.Text;
using IdNet.Server.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server's WAN-address detector (plan auto-server-address): pin > http > observed, public-IPv4-only
/// filtering (incl. CGNAT and IPv4-mapped sources), URL-chain fallback, no event storms, and a stale value
/// surviving a dead egress. HTTP runs against a fake HttpMessageHandler — no real network is touched. The last test
/// pins the <c>endpointObserved</c> hook on CoordinationServer that feeds <c>Observe</c> from the UDP rx loop —
/// behind the session + anti-spoof gate (#212), so only authenticated sources can pin the address.</summary>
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

    // ---- the RUNTIME pin (spec #236 task 02: PUT /api/settings/public-ip) ------------------------------

    [Fact]
    public async Task SetPin_Wins_Live_Replaces_An_Env_Pin_And_Clearing_Resumes_Auto_Detect() // xUnit1031: awaited probe
    {
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.9"))));
        int changes = 0;
        pa.Changed += () => changes++;

        pa.SetPin(null);                                              // clearing a never-set pin is a silent no-op
        Assert.Equal(0, changes);
        Assert.Throws<ArgumentException>(() => pa.SetPin("not-an-ip")); // same validation as the boot pin, nothing changed
        Assert.Throws<ArgumentException>(() => pa.SetPin("::1"));
        Assert.Equal("none", pa.Source);

        pa.SetPin("203.0.113.5");                                     // the runtime equivalent of IDNET_PUBLIC_IP…
        Assert.Equal("203.0.113.5", pa.Current);
        Assert.Equal("pin", pa.Source);                               // join links + configs read it immediately
        pa.Observe(new IPEndPoint(IPAddress.Parse("203.0.113.7"), 999));
        await pa.RefreshFromHttpAsync();                              // …and auto-detection defers to it, as at boot
        Assert.Equal("203.0.113.5", pa.Current);
        pa.SetPin("203.0.113.5");                                     // re-asserting the same pin stays silent
        Assert.Equal(1, changes);
        pa.SetPin("198.51.100.42");                                   // replacing it fires exactly once
        Assert.Equal(2, changes);

        // The task-02 rule: a runtime pin replaces even a BOOT (env) pin — the env only re-seeds at the next boot.
        var bootPinned = PublicAddress.Create("203.0.113.1", new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.9"))));
        bootPinned.SetPin("198.51.100.42");
        Assert.Equal("198.51.100.42", bootPinned.Current);
        Assert.Equal("pin", bootPinned.Source);

        pa.SetPin(null);                                              // unpinned: auto-detection owns the value again…
        Assert.Equal("none", pa.Source);
        await WaitUntilAsync(() => pa.Current == "198.51.100.9");     // …and the clear kicked an immediate http probe
        Assert.Equal("http", pa.Source);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !condition())
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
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
    public async Task UdpLoop_Observes_Only_Authenticated_Sources() // xUnit1031: awaited teardown, no blocking task ops
    {
        // #212: the observer hook feeding PublicAddress fires only AFTER FindUdpSession + the srcId anti-spoof gate.
        // Spraying garbage UDP at the coordination port never pins the WAN address (the hook stays silent and a
        // wired PublicAddress keeps Source == "none"), while a real member's WhoAmI still reports its source —
        // that source is exactly the endpoint clients dial.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("laptop", serverHost: "vps");
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex));
        var seen = new List<IPEndPoint>();
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => throw new HttpRequestException("no egress")))); // nothing better can arrive — observed is the only candidate
        var server = new CoordinationServer(new NetworkStore(null).Snapshot(), serverKey, tcpPort: 0, udpPort: 0,
            clients.FindByNodeId,
            endpointObserved: ep => { lock (seen) { seen.Add(ep); } });
        try
        {
            server.Start();

            using (var spam = new UdpClient()) // garbage the server cannot open: no session seals it — must never reach the hook
            {
                for (var i = 0; i < 5; i++)
                {
                    spam.Send([1, 2, 3, 4, 5, 6, 7], 7, new IPEndPoint(IPAddress.Loopback, server.UdpPort));
                }
            }

            await Task.Delay(300, cts.Token);
            lock (seen)
            {
                Assert.Empty(seen);
            }

            Assert.Equal("none", pa.Source); // garbage could not pin it

            var (conn, reg, _) = await ControlClient.RawRegisterAsync(server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "laptop", cts.Token);
            Assert.NotNull(reg); // live session — its sealed frames authenticate
            using (conn)
            {
                using var member = new UdpClient(AddressFamily.InterNetwork);
                var spoofed = conn.SealDatagram(UdpType.WhoAmI, new byte[16], [], []); // sealed under the session but speaking for ANOTHER node id
                await member.SendAsync(spoofed, new IPEndPoint(IPAddress.Loopback, server.UdpPort), cts.Token); // anti-spoof drops it before the hook

                await Task.Delay(300, cts.Token);
                lock (seen)
                {
                    Assert.Empty(seen);
                }

                var frame = conn.SealDatagram(UdpType.WhoAmI, kp.Id, [], []); // its own id: opens, observed, answered
                await member.SendAsync(frame, new IPEndPoint(IPAddress.Loopback, server.UdpPort), cts.Token);
                var got = await member.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token); // the WhoAmIResp proves the frame authenticated end to end
                Assert.True(conn.TryOpenDatagram(got.Buffer, out var env)); // sealed under the session's s2c key
                Assert.Equal(UdpType.WhoAmIResp, env.Type);

                lock (seen)
                {
                    Assert.Single(seen); // exactly the honest source — the spam and the spoofed frame never got there
                    Assert.Equal(((IPEndPoint)member.Client.LocalEndPoint!).Port, seen[0].Port);
                }
            }
        }
        finally { await server.DisposeAsync(); }
    }
}
