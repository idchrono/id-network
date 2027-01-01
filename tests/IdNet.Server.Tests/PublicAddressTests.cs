using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using System.Text;
using IdNet.Server.Net;
using IdNet.Server.Web;
using Xunit;

namespace IdNet.Tests;

/// <summary>The server's WAN-address detector (plan auto-server-address): pin > http > none, public-IPv4-only
/// filtering of the echo answer, URL-chain fallback, no event storms, a stale value surviving a dead egress, and
/// (#315) no address ever taken from client traffic plus the one-shot startup Warn. HTTP runs against a fake
/// HttpMessageHandler — no real network is touched. The UDP test pins Core's <c>endpointObserved</c> hook on
/// CoordinationServer behind the session + anti-spoof gate (#212); the server no longer wires it.</summary>
public class PublicAddressTests
{
    private sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        private readonly Task? _gate; // #663: when set, every answer waits on it first — holds a kicked probe's outcome back until the test releases the gate

        public FakeHttp(Func<HttpRequestMessage, HttpResponseMessage> respond, Task? gate = null) { _respond = respond; _gate = gate; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (_gate is not null)
            {
                await _gate.ConfigureAwait(false);
            }

            return _respond(request);
        }
    }

    private static HttpResponseMessage Text(HttpStatusCode code, string body)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Pin_Wins_Over_Http() // xUnit1031: async — the refresh is awaited, never blocked on
    {
        var pa = PublicAddress.Create("203.0.113.9", new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.1"))));
        Assert.Equal("203.0.113.9", pa.Current);
        Assert.Equal("pin", pa.Source);
        await pa.RefreshFromHttpAsync();
        Assert.Equal("203.0.113.9", pa.Current);
        Assert.Equal("pin", pa.Source);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task SetPin_Wins_Live_Replaces_An_Env_Pin_And_Clearing_Resumes_Auto_Detect() // xUnit1031: awaited probe
    {
        // #663: the final clear kicks an immediate probe whose answer the gated handler holds back, so the
        // synchronous "none" read below cannot catch the probe's post-outcome value mid-flight; the gate is
        // released after that read and the outcome is observed as before.
        var probeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.9"), probeRelease.Task)));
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
        Assert.Equal("none", pa.Source);                              // #663: deterministic — the kicked probe is parked on the gate, not past it
        probeRelease.SetResult();                                     // release the gate: the clear's immediate probe may answer now…
        await WaitUntilAsync(() => pa.Current == "198.51.100.9");     // …and the clear kicked an immediate http probe
        Assert.Equal("http", pa.Source);
    }

    /// <summary>Spec #617: rides the shared <see cref="Wait"/> helper — the old 5 s deadline becomes a
    /// <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat; a miss throws rather than reaching the
    /// old trailing assert (the test fails either way).</summary>
    private static Task WaitUntilAsync(Func<bool> condition)
        => Wait.UntilAsync(condition, TimingBudget.Beat(250));

    // ---- #315: no address from client traffic, one startup Warn ------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task No_Egress_Leaves_The_Address_Unknown_And_The_Type_Has_No_Observe_Member()
    {
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => throw new HttpRequestException("no egress"))));
        await pa.RefreshFromHttpAsync();
        Assert.Null(pa.Current);
        Assert.Equal("none", pa.Source);

        // A client datagram's source is the client's address, never the server's: no member may take one in.
        Assert.Empty(typeof(PublicAddress).GetMember("Observe", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static));
        Assert.DoesNotContain(typeof(PublicAddress).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance),
            m => m.GetParameters().Any(p => p.ParameterType == typeof(IPEndPoint) || p.ParameterType == typeof(IPAddress)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Program_Wiring_Answers_None_After_An_Authenticated_WhoAmI() // xUnit1031: awaited teardown
    {
        // The Program.cs shape after #315: CoordinationServer built WITHOUT endpointObserved, PublicAddress with no egress.
        // An authenticated client WhoAmI (203.0.113.7 in production; loopback here — no member of PublicAddress can take a
        // client source any more, see the reflection test above) leaves /api/server/address at {"source":"none"}.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("laptop", serverHost: "vps");
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex));
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => throw new HttpRequestException("no egress"))));
        await pa.RefreshFromHttpAsync();
        var server = new CoordinationServer(new NetworkStore(null).Snapshot(), serverKey, tcpPort: 0, udpPort: 0, clients.FindByNodeId);
        var web = new WebServer(new WebOptions(0, AdminToken, new InMemoryNetworkRegistry(), clients, new JoinLinkStore(), null, pa));
        try
        {
            server.Start();
            web.Start();
            var (conn, reg, _) = await ControlClient.RawRegisterAsync(server, kp, Convert.FromHexString(cfg.ServerPubHex), cfg.Network, "laptop", cts.Token);
            Assert.NotNull(reg);
            using (conn)
            {
                using var member = new UdpClient(AddressFamily.InterNetwork);
                var frame = conn.SealDatagram(UdpType.WhoAmI, kp.Id, [], []);
                await member.SendAsync(frame, new IPEndPoint(IPAddress.Loopback, server.UdpPort), cts.Token);
                var got = await member.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5), cts.Token);
                Assert.True(conn.TryOpenDatagram(got.Buffer, out var env)); // the WhoAmI authenticated end to end
                Assert.Equal(UdpType.WhoAmIResp, env.Type);
            }

            using var http = new HttpClient { BaseAddress = new Uri(web.BaseUrl), Timeout = TimeSpan.FromSeconds(5) };
            var req = new HttpRequestMessage(HttpMethod.Get, "/api/server/address")
            {
                Headers = { Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", AdminToken) },
            };
            using var res = await http.SendAsync(req, cts.Token);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            Assert.False(doc.RootElement.TryGetProperty("host", out _));
            Assert.Equal("none", doc.RootElement.GetProperty("source").GetString());
        }
        finally
        {
            await web.DisposeAsync();
            await server.DisposeAsync();
        }
    }

    private const string AdminToken = "test-admin-token";

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task First_Refresh_Pass_Without_An_Address_Warns_Exactly_Once()
    {
        var probes = 0;
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ =>
        {
            Interlocked.Increment(ref probes);
            throw new HttpRequestException("no egress");
        })), refreshEvery: TimeSpan.FromMilliseconds(20));
        var warns = new List<string>();
        using var cts = new CancellationTokenSource();
        pa.StartRefreshLoop(cts.Token, warn: m => { lock (warns) { warns.Add(m); } });
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 8); // two URLs per pass — at least four passes ran
        await cts.CancelAsync();
        lock (warns)
        {
            Assert.Equal(["public address: unknown — set the public IP on the Server access card (or IDNET_PUBLIC_IP); new join links fall back to the address you browse from"], warns);
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task First_Refresh_Pass_With_An_Address_Never_Warns()
    {
        var probes = 0;
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ =>
        {
            Interlocked.Increment(ref probes);
            return Text(HttpStatusCode.OK, "198.51.100.6");
        })), refreshEvery: TimeSpan.FromMilliseconds(20));
        var pinned = PublicAddress.Create("203.0.113.9", refreshEvery: TimeSpan.FromMilliseconds(20));
        var warns = 0;
        using var cts = new CancellationTokenSource();
        pa.StartRefreshLoop(cts.Token, warn: _ => Interlocked.Increment(ref warns));
        pinned.StartRefreshLoop(cts.Token, warn: _ => Interlocked.Increment(ref warns));
        await WaitUntilAsync(() => Volatile.Read(ref probes) >= 3); // three passes of the http-backed loop ran
        await Task.Delay(100);
        await cts.CancelAsync();
        Assert.Equal(0, Volatile.Read(ref warns));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Http_Non_Ipv4_Response_Is_Ignored_And_The_Chain_Continues()
    {
        var fake = new FakeHttp(req => req.RequestUri!.Host == "ifconfig.me"
            ? Text(HttpStatusCode.OK, "2606:4700:4700::1111\n") // an IPv6 egress — not dial-able by the IPv4-only mesh
            : Text(HttpStatusCode.OK, "198.51.100.3"));
        var pa = PublicAddress.Create(null, new HttpClient(fake));
        await pa.RefreshFromHttpAsync();
        Assert.Equal("198.51.100.3", pa.Current);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Refresh_With_The_Same_Value_Fires_No_Changed()
    {
        var pa = PublicAddress.Create(null, new HttpClient(new FakeHttp(_ => Text(HttpStatusCode.OK, "198.51.100.5"))));
        await pa.RefreshFromHttpAsync();
        int changes = 0;
        pa.Changed += () => changes++;
        await pa.RefreshFromHttpAsync();
        Assert.Equal(0, changes);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task UdpLoop_Observes_Only_Authenticated_Sources() // xUnit1031: awaited teardown, no blocking task ops
    {
        // #212: Core's observer hook fires only AFTER FindUdpSession + the srcId anti-spoof gate. Spraying garbage UDP
        // at the coordination port never reaches it, while a real member's WhoAmI still reports its source. (#315: the
        // server no longer wires this hook to its WAN address — the seam stays for Core's own tests.)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var serverKey = KeyPair.Generate();
        var clients = new ClientStore(null, serverKey.Public);
        var cfg = clients.CreateClient("laptop", serverHost: "vps");
        var kp = KeyPair.FromPrivate(Convert.FromHexString(cfg.NodeKeyHex));
        var seen = new List<IPEndPoint>();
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
