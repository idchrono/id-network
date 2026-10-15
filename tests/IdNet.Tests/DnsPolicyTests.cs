using System.Net;
using System.Net.Sockets;
using IdNet.Core.Coordination;
using IdNet.Core.Crypto;
using IdNet.Core.Protocol;
using IdNet.Core.Tun;
using System.Text;
using System.Text.Json;
using Xunit;

namespace IdNet.Tests;

/// <summary>Server-controlled DNS protocol (plan server-controlled-dns): <see cref="DnsPolicy"/> framing and
/// mixed-version tolerance, <c>Registered.Dns</c> delivery through the endpoint function, the policy pushes on
/// gateway join / leave / rebind, and the MeshNode-side application (registration seed + runtime update +
/// <c>DnsPolicyChanged</c> only on actual change).</summary>
public class DnsPolicyTests
{
    private static readonly DnsEndpoint Ep = new("100.64.0.9", 5300);
    private static readonly DnsEndpoint Ep2 = new("100.64.0.9", 5301);

    // ---- framing / mixed versions ----------------------------------------------------------

    private static async Task<ControlMessage?> RoundTripAsync(ControlMessage msg)
    {
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, msg, CancellationToken.None);
        ms.Position = 0;
        return await ControlFraming.ReadAsync(ms, CancellationToken.None);
    }

    [Fact]
    public async Task DnsPolicy_Framing_RoundTrips_With_And_Without_Endpoint()
    {
        Assert.Equal(new DnsPolicy { Dns = Ep }, await RoundTripAsync(new DnsPolicy { Dns = Ep }));

        // A null endpoint is omitted from the wire (WhenWritingNull) — the same convention as Subnet / LatestUpdate,
        // so an old client's JSON reader never even sees the property.
        using var ms = new MemoryStream();
        await ControlFraming.WriteAsync(ms, new DnsPolicy(), CancellationToken.None);
        var json = Encoding.UTF8.GetString(ms.ToArray()[4..]);
        Assert.Contains("\"t\":\"dns-policy\"", json);
        Assert.DoesNotContain("\"dns\"", json);
        var back = Assert.IsType<DnsPolicy>(await RoundTripAsync(new DnsPolicy()));
        Assert.Null(back.Dns);
    }

    [Fact]
    public async Task Unknown_Control_Type_Becomes_ControlUnknown_Instead_Of_Killing_The_Link()
    {
        // The "old server" side of a mixed mesh: a discriminator this build predates is skipped, never fatal.
        var json = Encoding.UTF8.GetBytes("""{"t":"some-future-message","x":1}""");
        var frame = new byte[4 + json.Length];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame, json.Length);
        json.CopyTo(frame.AsSpan(4));
        using var ms = new MemoryStream(frame);
        Assert.Equal("some-future-message", Assert.IsType<ControlUnknown>(await ControlFraming.ReadAsync(ms, CancellationToken.None)).Type);
    }

    [Fact]
    public void Registered_From_An_Old_Server_Omits_Dns_And_Parses_As_Null()
    {
        // New client + old server: no "dns" property on the wire -> Registered.Dns is null -> the client simply
        // has no mesh DNS (a server upgrade is required) — no error, no default.
        var json = JsonSerializer.SerializeToElement(
            new Registered { AssignedIp = "100.64.0.2", Peers = [], ServerVersion = "old" }, ControlFraming.Json).GetRawText();
        Assert.DoesNotContain("\"dns\"", json);
        Assert.Null(JsonSerializer.Deserialize<Registered>(json, ControlFraming.Json)!.Dns);
    }

    // ---- Registered.Dns delivery ---------------------------------------------------------------

    [Fact]
    public async Task Registered_Carries_The_Served_Endpoint()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(dnsEndpoint: () => Ep);

        var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, "default-pc", cts.Token);
        using (connA)
        {
            Assert.Null(rejA);
            Assert.Equal(Ep, regA!.Dns);
        }
    }

    [Fact]
    public async Task Server_Without_Dns_Serves_Null_Endpoint()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(); // no dnsEndpoint wired (a DNS-off deployment)
        var (conn, reg, rej, _) = await ControlClient.RegisterAsync(fx, "pc", cts.Token);
        using (conn)
        {
            Assert.Null(rej);
            Assert.Null(reg!.Dns);
        }
    }

    // ---- runtime policy pushes ------------------------------------------------------------------

    /// <summary>Reads frames until a <see cref="DnsPolicy"/> arrives (directory chatter like PeerJoined may precede it).</summary>
    private static async Task<DnsPolicy> ReadDnsPolicyAsync(Stream stream, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        while (true)
        {
            var msg = await ControlFraming.ReadAsync(stream, linked.Token);
            if (msg is null)
            {
                throw new InvalidOperationException("control stream closed before a DnsPolicy arrived");
            }

            if (msg is DnsPolicy dp)
            {
                return dp;
            }
        }
    }

    [Fact]
    public async Task DnsPolicy_Pushed_To_Members_On_Gateway_Join_Leave_And_Rebind()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        // The same resolution the production DnsController uses: an endpoint exists only while a gateway is
        // registered in the network (its overlay IP is what gets served). The holder breaks the declaration cycle
        // (the endpoint function is only ever invoked during a registration, after the server is live).
        var holder = new ServerHolder();
        await using var fx = MeshServerFixture.Create(
            dnsEndpoint: () => holder.Server is { } s
                && s.GetDevices().Any(d => d.Gateway && d.Online) ? Ep : null);
        holder.Server = fx.Server;
        var server = fx.Server;

        // The production wiring (Program.cs): on every gateway presence change, push the current policy.
        // The core server only RAISES the event — the endpoint resolution lives in the server binary.
        server.GatewayPresenceChanged += () =>
        {
            var ep = server.GetDevices().Any(d => d.Gateway && d.Online) ? Ep : null;
            server.SendToAll(new DnsPolicy { Dns = ep });
        };

        // The observer registers FIRST — before any gateway exists, so its registration carries no endpoint.
        var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, "observer", cts.Token);
        using (connA)
        {
            Assert.Null(rejA);
            Assert.Null(regA!.Dns);
            var streamA = connA.GetStream();

            // The gateway registers (minted like the exit node's own record): members get the endpoint pushed, and
            // the gateway's OWN registration already carries it — it is live by the time its reply is built.
            var (gwCfg, gwKp) = fx.Mint();
            var (connG, regG, rejG) = await ControlClient.RawRegisterAsync(
                server, Identity.Display(gwKp.Id), gwKp.Public.ToHex(), ControlClient.PskDefault, gwCfg.Network, "exit-node", cts.Token, gateway: true);
            Assert.Null(rejG);
            Assert.Equal(Ep, regG!.Dns);
            Assert.Equal(Ep, (await ReadDnsPolicyAsync(streamA, cts.Token)).Dns);

            // The gateway leaves: the endpoint is gone, so a null policy goes out (members drop their redirection).
            connG.Dispose();
            Assert.Null((await ReadDnsPolicyAsync(streamA, cts.Token)).Dns);

            // The same gateway identity re-registers (reconnect after a crash): the endpoint is pushed again.
            var (connG2, regG2, rejG2) = await ControlClient.RawRegisterAsync(
                server, Identity.Display(gwKp.Id), gwKp.Public.ToHex(), ControlClient.PskDefault, gwCfg.Network, "exit-node", cts.Token, gateway: true);
            using (connG2)
            {
                Assert.Null(rejG2);
                Assert.Equal(Ep, regG2!.Dns);
                Assert.Equal(Ep, (await ReadDnsPolicyAsync(streamA, cts.Token)).Dns);
            }
        }
    }

    private sealed class ServerHolder { public CoordinationServer? Server; }

    [Fact]
    public async Task Network_Wide_Resolver_Through_GatewayEndpointFor_Stamps_And_Pushes()
    {
        // Program.cs wiring shape (plan server-embedded-exit-node step 2.3): the network-wide resolver derives the
        // served endpoint from the ONE GatewayEndpointFor(nodeId) derivation keyed on the embedded exit node's identity,
        // and every gateway presence change pushes the resolved policy network-wide. The holder breaks the declaration
        // cycle exactly like production — the resolver is only complete once the exit node's bootstrap has published
        // its node id (here: a gateway minted like the runner's record, mid-test).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Func<DnsEndpoint?>? resolver = null; // Program.cs's holder: assigned before Start, complete after the launch
        await using var fx = MeshServerFixture.Create(dnsEndpoint: () => resolver?.Invoke());
        var server = fx.Server;

        // The production wiring verbatim: on every gateway presence change, push the currently resolved endpoint.
        server.GatewayPresenceChanged += () => server.SendDnsPolicy(resolver?.Invoke());

        // The observer registers FIRST — before any gateway exists, so its registration carries no endpoint.
        var (connA, regA, rejA, _) = await ControlClient.RegisterAsync(fx, "observer", cts.Token);
        using (connA)
        {
            Assert.Null(rejA);
            Assert.Null(regA!.Dns);
            var streamA = connA.GetStream();

            // The gateway (the embedded exit stand-in) registers with the DNS capability: its OWN registration is
            // stamped from the resolver (the GatewayEndpointFor derivation of its overlay IP:53)…
            var (gwCfg, gwKp) = fx.Mint(name: "exit-node");
            resolver = () => server.GatewayEndpointFor(Identity.Display(gwKp.Id));
            var (connG, regG, rejG) = await ControlClient.RawRegisterAsync(
                server, Identity.Display(gwKp.Id), gwKp.Public.ToHex(), ControlClient.PskDefault, gwCfg.Network, "exit-node", cts.Token, gateway: true, dns: true);
            Assert.Null(rejG);
            Assert.Equal(new DnsEndpoint(regG!.AssignedIp, 53), regG.Dns);
            // …and the join pushes the same endpoint to the members already on the mesh.
            Assert.Equal(new DnsEndpoint(regG.AssignedIp, 53), (await ReadDnsPolicyAsync(streamA, cts.Token)).Dns);

            // The gateway leaves: the member is gone, the resolver resolves to null, a null policy goes out
            // (consumers drop the mesh redirection).
            connG.Dispose();
            Assert.Null((await ReadDnsPolicyAsync(streamA, cts.Token)).Dns);

            // The same identity re-registers (reconnect/rebind): the endpoint is stamped and pushed again.
            var (connG2, regG2, rejG2) = await ControlClient.RawRegisterAsync(
                server, Identity.Display(gwKp.Id), gwKp.Public.ToHex(), ControlClient.PskDefault, gwCfg.Network, "exit-node", cts.Token, gateway: true, dns: true);
            Assert.Null(rejG2);
            Assert.Equal(new DnsEndpoint(regG2!.AssignedIp, 53), regG2.Dns);
            Assert.Equal(new DnsEndpoint(regG2.AssignedIp, 53), (await ReadDnsPolicyAsync(streamA, cts.Token)).Dns);

            // The capability withdrawn while the session stays live (the DNS bind-failure degrade: SetServeDns(false) +
            // a re-register with Dns=false): the derivation yields NO endpoint, so nothing dangles at an overlayIp:53
            // that stopped answering — and the same-id re-register's push carries the null (no leave involved).
            var (connG3, regG3, rejG3) = await ControlClient.RawRegisterAsync(
                server, Identity.Display(gwKp.Id), gwKp.Public.ToHex(), ControlClient.PskDefault, gwCfg.Network, "exit-node", cts.Token, gateway: true);
            using (connG3)
            {
                Assert.Null(rejG3);
                Assert.Null(regG3!.Dns);
                Assert.Null((await ReadDnsPolicyAsync(streamA, cts.Token)).Dns);
            }

            connG2.Dispose();
        }
    }

    [Fact]
    public async Task SendToAll_Delivers_To_Every_Member()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var fx = MeshServerFixture.Create(dnsEndpoint: () => Ep);
        var server = fx.Server;

        var (connA, _, _, _) = await ControlClient.RegisterAsync(fx, "alice", cts.Token);
        var (connB, _, _, _) = await ControlClient.RegisterAsync(fx, "bob", cts.Token);
        using (connA) using (connB)
        {
            server.SendToAll(new DnsPolicy { Dns = Ep2 }); // web-UI save shape: push to the one served network
            Assert.Equal(Ep2, (await ReadDnsPolicyAsync(connA.GetStream(), cts.Token)).Dns);
            Assert.Equal(Ep2, (await ReadDnsPolicyAsync(connB.GetStream(), cts.Token)).Dns);
        }
    }

    // ---- MeshNode side ---------------------------------------------------------------------------

    [Fact]
    public async Task MeshNode_Sees_The_Endpoint_From_Registration_And_Hot_Pushes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var fx = MeshServerFixture.Create(dnsEndpoint: () => Ep);
        var server = fx.Server;

        var (tun, _) = LoopbackTun.CreatePair();
        await using var node = fx.Node(tun);
        var seen = new List<DnsEndpoint?>();
        node.DnsPolicyChanged += ep => { lock (seen) { seen.Add(ep); } };
        await node.StartAsync(cts.Token);

        // The registration seeds the policy (null -> endpoint IS a change, so the event fires once).
        await ControlClient.WaitUntilAsync(() => node.Dns == Ep, cts.Token);
        Assert.Equal(Ep, node.Dns);
        lock (seen)
        {
            Assert.Equal([Ep], seen);
        }

        // A runtime push moves the policy; repeating the same value is not a change (no extra event).
        server.SendToAll(new DnsPolicy { Dns = Ep2 });
        await ControlClient.WaitUntilAsync(() => node.Dns == Ep2, cts.Token);
        server.SendToAll(new DnsPolicy { Dns = Ep2 });
        await Task.Delay(200, cts.Token);

        // And null drops it (DNS switched off / gateway gone).
        server.SendToAll(new DnsPolicy());
        await ControlClient.WaitUntilAsync(() => node.Dns is null, cts.Token);

        lock (seen)
        {
            Assert.Equal([Ep, Ep2, null], seen);
        }
    }
}
