using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan client-dns-modes: machine-wide DNS egress (direct-doh default, tunnel-doh, gateway — a routing setting,
/// not a profile field). Settings tolerance, the DohClient pinning seam (recursion guard), no-plaintext-fallback, the
/// provider-route owner, the local-exit exclusion, and the Engine's mode matrix end-to-end against a real
/// CoordinationServer behind a recording platform (no root needed). The store itself is covered by RoutingSettingsTests.</summary>
[Collection("engine-session")] // runs a real Engine that can log "exit-rules inert" to the process-wide AppLog — serialized with DnsCaptureIntegrationTests, which counts those lines (see its class comment)
public sealed class ClientDnsModesTests
{
    // ---- settings -------------------------------------------------------------------------------------------------------

    [Fact]
    public void Profiles_Carry_No_Dns_Fields_And_Legacy_Keys_Are_Dropped_On_Save()
    {
        var path = Path.Combine(Path.GetTempPath(), $"idnet-profiles-{Guid.NewGuid():N}.json");
        try
        {
            // A pre-server-controlled-dns file still carries the archived dns-over-https keys (doh.enabled/url/route); a
            // 24f9267-era one the brief per-profile DnsMode/DohProvider. Both are ignored on load and dropped on save —
            // the DNS egress choice lives in the machine-wide routing settings now (RoutingSettingsTests covers it).
            File.WriteAllText(path, """{"Profiles":[{"Id":"a","Name":"old","Host":"h","Doh":{"Enabled":false,"Url":"https://x/dns-query","Route":"tunnel"},"DohUrl":"https://y","DnsMode":"gateway","DohProvider":"google"}],"Active":"a"}""");
            var (list, _) = ProfileStore.Load(path);
            var p = Assert.Single(list);
            Assert.Equal("old", p.Name); // the legacy keys never surface on the record

            ProfileStore.Save([p], "a", path);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("\"Doh\"", raw);       // archived dns-over-https keys dropped on save
            Assert.DoesNotContain("\"DohUrl\"", raw);
            Assert.DoesNotContain("\"DnsMode\"", raw);   // …and so is the per-profile shape of this plan's first landing
            Assert.DoesNotContain("\"DohProvider\"", raw);
        }
        finally { try { File.Delete(path); } catch { /* best effort */ } }
    }

    [Theory]
    [InlineData("direct-doh", ClientDnsMode.DirectDoh)]
    [InlineData("TUNNEL-DOH", ClientDnsMode.TunnelDoh)]
    [InlineData(" gateway ", ClientDnsMode.Gateway)]
    [InlineData("system", ClientDnsMode.System)]
    public void Mode_Names_Round_Trip(string wire, ClientDnsMode mode)
    {
        Assert.Equal(mode, ClientDnsModes.TryParse(wire));
        Assert.Equal(wire.Trim().ToLowerInvariant(), mode.ToWire());
    }

    [Fact]
    public void Unknown_Mode_Is_Rejected_Strictly_But_Defaults_Tolerantly()
    {
        Assert.Null(ClientDnsModes.TryParse("split"));
        Assert.Equal(ClientDnsMode.DirectDoh, ClientDnsModes.ParseOrDefault("split"));
        Assert.Equal(ClientDnsMode.DirectDoh, ClientDnsModes.ParseOrDefault(null));
    }

    [Fact]
    public void Provider_Table_Is_Shared_With_The_Exit_Role()
    {
        foreach (var name in DohProviders.PresetNames)
        {
            Assert.Equal(DohProviders.Resolve(name), GatewayDnsSettings.Resolve(name));
        }

        Assert.Equal(DohProviders.DefaultUrl, GatewayDnsSettings.DefaultProvider);
        Assert.Null(DohProviders.Resolve("ftp://nope/"));
    }

    // ---- DnsServer: no plaintext fallback ---------------------------------------------------------------------------------

    [Fact]
    public async Task Doh_Failure_Without_Upstreams_Is_Servfail()
    {
        var handler = new Scripted(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var doh = new DohClient("https://doh.test/dns-query", TimeSpan.FromSeconds(1), retries: 0, useSocketMark: false, diag: null, handler);
        await using var dns = new DnsServer(new InMemoryNetworkRegistry(), port: 0, upstreams: [], forwardMode: DnsServer.ForwardMode.Doh, doh: doh, bind: IPAddress.Loopback);
        dns.Start();

        var (rcode, _) = await QueryAsync(dns.Port, "example.com");
        Assert.Equal(DnsWire.RcodeServFail, rcode);
        Assert.Equal(1, dns.Counters.Failed);
        Assert.Equal(1, doh.Stats.ErrorCount); // visible in the UI error stats
    }

    // ---- DohClient pinning (recursion guard) ------------------------------------------------------------------------------

    [Fact]
    public async Task Pinned_Client_Never_Resolves_The_Provider_Host()
    {
        // The host does not exist (.invalid is guaranteed unresolvable): a success proves the connection went to the pin.
        using var provider = new MiniHttpProvider(IPAddress.Parse("198.51.100.7"));
        using var doh = new DohClient($"http://doh.idnet-test.invalid:{provider.Port}/dns-query", TimeSpan.FromSeconds(3), retries: 0, useSocketMark: false,
            pinnedAddresses: [IPAddress.Loopback]);
        Assert.Equal([IPAddress.Loopback], doh.PinnedAddresses);

        var ips = await doh.ResolveAddressesAsync("anything.example", CancellationToken.None);
        Assert.Equal([IPAddress.Parse("198.51.100.7")], ips);
        Assert.Equal(1, provider.Requests);
    }

    [Fact]
    public async Task Unpinned_Client_Still_Self_Resolves()
    {
        using var doh = new DohClient("http://doh.idnet-test.invalid:1/dns-query", TimeSpan.FromSeconds(3), retries: 0, useSocketMark: false);
        Assert.Empty(doh.PinnedAddresses);
        Assert.Null(await doh.ResolveAddressesAsync("anything.example", CancellationToken.None)); // the system lookup of .invalid fails — the exit role's path, unchanged
        Assert.Equal(1, doh.Stats.ErrorCount);
    }

    [Fact]
    public void Repin_Ignores_Empty_And_A_Host_Change_Drops_The_Pin()
    {
        using var doh = new DohClient("https://a.example/dns-query", TimeSpan.FromSeconds(1), 0, false, pinnedAddresses: [IPAddress.Parse("192.0.2.1")]);
        doh.UpdatePinnedAddresses([]);
        Assert.Equal([IPAddress.Parse("192.0.2.1")], doh.PinnedAddresses);
        doh.UpdatePinnedAddresses([IPAddress.Parse("192.0.2.2")]);
        Assert.Equal([IPAddress.Parse("192.0.2.2")], doh.PinnedAddresses);
        doh.UpdateUrl("https://a.example/other"); // same host keeps the pin
        Assert.NotEmpty(doh.PinnedAddresses);
        doh.UpdateUrl("https://b.example/dns-query"); // a pin belongs to one host
        Assert.Empty(doh.PinnedAddresses);
    }

    // ---- provider routes + local-exit exclusion ---------------------------------------------------------------------------

    [Fact]
    public void Direct_Routes_Install_In_Either_Base_And_Follow_Repins()
    {
        var p = new RecordingPlatform();
        var state = TempFile();
        using (var r = new DohProviderRoutes(p, direct: true, localDefault: false, state, _ => { }))
        {
            r.SetPins([Ip("192.0.2.1"), Ip("192.0.2.2")]);
            Assert.Equal(0, p.Count("add-direct")); // SetPins never adds — LocalExitRouter must release first
            r.Apply();
            Assert.Equal(2, p.Count("add-direct"));
            Assert.True(File.Exists(state));
            Assert.True(r.Owns(Ip("192.0.2.1")));

            r.SetPins([Ip("192.0.2.2"), Ip("192.0.2.3")]);
            Assert.Equal(1, p.Count("remove-direct 192.0.2.1"));
            r.Apply();
            Assert.Equal(1, p.Count("add-direct 192.0.2.3"));
            r.SetLocalDefault(true); // direct routes are base-independent
            Assert.Equal(2, r.Applied.Count);
        }
        Assert.Equal(1, p.Count("remove-direct 192.0.2.2"));
        Assert.Equal(1, p.Count("remove-direct 192.0.2.3"));
        Assert.False(File.Exists(state));
    }

    [Fact]
    public void Tunnel_Routes_Exist_Only_In_Local_Default()
    {
        var p = new RecordingPlatform();
        using var r = new DohProviderRoutes(p, direct: false, localDefault: false, TempFile(), _ => { });
        r.SetPins([Ip("192.0.2.9")]);
        r.Apply();
        Assert.Equal(0, p.Count("add-tunnel"));   // TUN-default: the catch-all carries it
        Assert.True(r.Owns(Ip("192.0.2.9")));      // …but the IP stays excluded from the local-exit router all session
        r.SetLocalDefault(true);
        Assert.Equal(1, p.Count("add-tunnel 192.0.2.9"));
        r.SetLocalDefault(false);
        Assert.Equal(1, p.Count("remove-tunnel 192.0.2.9"));
    }

    [Fact]
    public void Failed_Adds_Are_Retried_And_Crash_Leftovers_Are_Cleaned()
    {
        var p = new RecordingPlatform { FailAdds = true };
        var state = TempFile();
        var r = new DohProviderRoutes(p, direct: true, localDefault: false, state, _ => { });
        r.SetPins([Ip("192.0.2.5")]);
        r.Apply();
        Assert.Empty(r.Applied);
        p.FailAdds = false;
        r.Apply();
        Assert.Single(r.Applied);

        // A killed run: no Dispose — cleanup-routing (another process) reads the state file.
        var fresh = new RecordingPlatform();
        DohProviderRoutes.CleanupLeftovers(fresh, state);
        Assert.Equal(1, fresh.Count("remove-direct 192.0.2.5"));
        Assert.False(File.Exists(state));
    }

    [Fact]
    public void Local_Exit_Router_Skips_Excluded_Ips_And_Reports_Mode_Switches()
    {
        var p = new RecordingPlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [Ip("192.0.2.1"), Ip("192.0.2.2")], 300);
        var policy = new ExitRoutingPolicy(Gateway.Local, [new ExitNodeRule("r1", "^mail\\.", "gw-mail")]);
        string? preferred = null;
        var switches = new List<bool>();
        using var r = new LocalExitRouter(p, () => policy, map, () => preferred, _ => { }, TempFile(), initialLocalMode: true, excluded: ip => ip.Equals(Ip("192.0.2.2")));
        r.ModeChanged += switches.Add;
        r.Apply();
        Assert.Equal(1, p.Count("add-tunnel 192.0.2.1"));
        Assert.Equal(0, p.Count("add-tunnel 192.0.2.2")); // the provider routes own it
        Assert.Empty(switches);

        preferred = "gw-real"; // a real pick forces the TUN-default base
        r.Apply();
        Assert.Equal([false], switches);
    }

    // ---- engine matrix ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Direct_Doh_Session_Redirects_System_Dns_To_A_Doh_Resolver_With_Provider_Routes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var routesState = TempFile();
        var engine = NewEngine(platform, routesState, out var handler);
        engine.SocketMarkEscapes = false; // the macOS/Windows shape: host routes instead of SO_MARK
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            var st = engine.DnsStatus!;
            Assert.Equal("direct-doh", st.DnsMode);
            Assert.Equal(DohProviders.CloudflareUrl, st.DohProvider);
            Assert.Equal(["203.0.113.53"], st.DohPinned);
            Assert.Equal(1, platform.Count("add-direct 203.0.113.53")); // the provider leaves outside the /1 split
            Assert.True(File.Exists(routesState));
            Assert.Equal(DohRoute.Direct, handler.Route);

            var (rcode, answers) = await QueryAsync(st.Port, "foreign.example");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(Ip("198.51.100.7"), Assert.Single(answers).A);
            Assert.Equal(1, handler.Requests);

            handler.Fail = true; // provider outage: SERVFAIL, no fallback, error stats visible
            var (failed, _) = await QueryAsync(st.Port, "down.example");
            Assert.Equal(DnsWire.RcodeServFail, failed);
            Assert.True(engine.DnsStatus!.DoH!.ErrorCount > 0);
            handler.Fail = false; // recovery is automatic
            Assert.Equal(DnsWire.RcodeNoError, (await QueryAsync(st.Port, "back.example")).Rcode);

            await engine.DisconnectAsync();
            await WaitUntilAsync(() => platform.Count("teardown-full-tunnel") >= 1, cts.Token); // the pump's own teardown may still be finishing when DisconnectAsync returns
            Assert.True(platform.Count("teardown-dns-redirect") >= 1);
            Assert.Equal(1, platform.Count("remove-direct 203.0.113.53"));
            Assert.False(File.Exists(routesState));
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Repin_Resolves_The_Provider_Over_Doh_And_Moves_The_Routes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var systemLookups = 0;
        var engine = NewEngine(platform, TempFile(), out var handler);
        engine.SocketMarkEscapes = false;
        engine.ProviderHostResolver = _ => { Interlocked.Increment(ref systemLookups); return [Ip("203.0.113.53")]; };
        engine.DohRepinInterval = TimeSpan.FromMilliseconds(200);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh));
            // The fake provider answers every A query — the provider's own host included — with 198.51.100.7: the re-pin moves there.
            await WaitUntilAsync(() => engine.DnsStatus is { DohPinned: ["198.51.100.7"] }, cts.Token, 15_000);
            await WaitUntilAsync(() => platform.Count("add-direct 198.51.100.7") == 1 && platform.Count("remove-direct 203.0.113.53") == 1, cts.Token);
            Assert.Equal(1, Volatile.Read(ref systemLookups)); // only the connect-time pre-resolution ever used system DNS
            Assert.True(handler.Requests >= 1);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Linux_Direct_Doh_Needs_No_Routes_And_Tunnel_Doh_Rides_The_Tunnel()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        foreach (var mode in new[] { ClientDnsMode.DirectDoh, ClientDnsMode.TunnelDoh })
        {
            var platform = new RecordingPlatform();
            var engine = NewEngine(platform, TempFile(), out var handler);
            engine.SocketMarkEscapes = true;
            try
            {
                Assert.Null(Connect(engine, fx, mode));
                await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);
                Assert.Equal(mode.ToWire(), engine.DnsStatus!.DnsMode);
                Assert.Equal(0, platform.Count("add-")); // SO_MARK (direct) / catch-all (tunnel, TUN-default): no per-IP routes
                Assert.Equal(mode == ClientDnsMode.TunnelDoh ? DohRoute.Tunnel : DohRoute.Direct, handler.Route);
                await engine.DisconnectAsync();
            }
            finally { engine.Shutdown(); }
        }
    }

    [Fact]
    public async Task Gateway_Mode_Keeps_The_Pre_Feature_Path()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var resolverCalls = 0;
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ProviderHostResolver = _ => { resolverCalls++; return [Ip("203.0.113.53")]; };
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.Gateway));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
            Assert.Equal("zone-only", engine.DnsStatus!.Mode);
            Assert.Equal("gateway", engine.DnsStatus.DnsMode);
            Assert.False(engine.DnsStatus.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Equal(0, resolverCalls); // nothing pinned, nothing resolved
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task System_Mode_Touches_No_Dns() // plan client-dns-system-mode: no pin, no provider routes, no redirect — zone-only on plain loopback
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var resolverCalls = 0;
        var engine = NewEngine(platform, TempFile(), out var handler);
        engine.SocketMarkEscapes = false; // the macOS/Windows shape: a doh mode WOULD add provider host routes here
        engine.ProviderHostResolver = _ => { Interlocked.Increment(ref resolverCalls); return [Ip("203.0.113.53")]; };
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.System));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
            await WaitUntilAsync(() => platform.Count("setup-full-tunnel") >= 1, cts.Token); // routing is up — provider routes would exist by now
            var st = engine.DnsStatus!;
            Assert.Equal("zone-only", st.Mode);
            Assert.Equal("system", st.DnsMode);
            Assert.Null(st.DohProvider);
            Assert.Empty(st.DohPinned!);
            Assert.False(st.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.Equal(0, platform.Count("add-tunnel"));
            Assert.Equal(0, Volatile.Read(ref resolverCalls)); // nothing pinned, nothing resolved
            Assert.Equal(0, handler.Requests);
            Assert.Contains("system DNS untouched (mode system)", AppLog.Snapshot());
            // MeshNode steering (SteerDns: false) has no engine-level seam: the recording TUN's far side is not exposed, so no
            // :53 packet can be injected here — MeshNode's own SteerDns test (GatewayDohDnsTests) covers the flag itself.
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task System_Mode_With_Rules_Reports_Inert()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ExitRouting = new ExitRoutingPolicy(null, [new ExitNodeRule("r1", "^mail\\.", "gw-mail")]); // ≥1 rule ⇒ observation wished
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.System));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { ObservationInertReason: not null }, cts.Token, 15_000);
            var st = engine.DnsStatus!;
            Assert.False(st.ObservationActive);
            Assert.Contains("system", st.ObservationInertReason);
            Assert.Equal("zone-only", st.Mode); // the wish never builds a forwarding resolver in system mode
            Assert.Equal("system", st.DnsMode);
            Assert.False(st.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Contains("exit-rules inert: DNS observation not running (DNS mode 'system'", AppLog.Snapshot());
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task System_Mode_Does_Not_Degrade()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { FailRedirect = true }; // any redirect attempt would throw — and a doh mode would degrade
        var engine = NewEngine(platform, TempFile(), out _);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.System));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
            await WaitUntilAsync(() => platform.Count("setup-full-tunnel") >= 1, cts.Token);
            Assert.Equal("system", engine.DnsStatus!.DnsMode); // never flipped to gateway
            Assert.Equal("zone-only", engine.DnsStatus.Mode);
            Assert.False(engine.DnsStatus.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect"));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Local_Zone_Answers_Own_Name_From_Live_Session_State() // plan resolver-self-name-nxdomain (AC1/AC3): <own>.<network>.idnet → own overlay IP, verified against the server authority; unknown names still NXDOMAIN
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        const string deviceName = "self-node"; // DNS-safe label: what we register under (RegisteredName) and query for
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.Gateway, deviceName)); // default Gateway mode → zone-only resolver on loopback at DnsBindPort
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);

            Assert.True(fx.Server.TryResolve(deviceName, out var ownIp), "the registered member must resolve on the server authority");
            Assert.NotNull(ownIp); // an overlay IP was assigned before Connected — nothing to lie about yet is not in play here

            var port = engine.DnsStatus!.Port;
            var (rcode, answers) = await QueryAsync(port, $"{deviceName}.{NetworkInfo.DefaultNetworkId}.idnet");
            Assert.Equal(DnsWire.RcodeNoError, rcode); // AC1: the local resolver answers its OWN name…
            Assert.Equal(Ip(ownIp!), Assert.Single(answers).A); // …with this node's current overlay IP (the server authority is the oracle)

            var (missRc, _) = await QueryAsync(port, $"no-such-device.{NetworkInfo.DefaultNetworkId}.idnet");
            Assert.Equal(DnsWire.RcodeNxDomain, missRc); // AC3: unknown device names still NXDOMAIN — self does not fabricate the rest of the zone

            var (foreignRc, _) = await QueryAsync(port, "www.example.com");
            Assert.Equal(DnsWire.RcodeRefused, foreignRc); // AC3: a zone-only resolver REFUSES non-idnet names, unchanged
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Pre_Resolution_Failure_Degrades_The_Session_To_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ProviderHostResolver = _ => throw new SocketException((int)SocketError.HostNotFound);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh)); // the connect itself never fails on DNS
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
            Assert.Equal("gateway", engine.DnsStatus!.DnsMode);
            Assert.Equal("zone-only", engine.DnsStatus.Mode);
            Assert.Equal(0, platform.Count("dns-redirect"));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Redirect_Failure_Degrades_And_Drops_Provider_Routes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { FailRedirect = true };
        var engine = NewEngine(platform, TempFile(), out _);
        engine.SocketMarkEscapes = false;
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "gateway" }, cts.Token, 15_000);
            Assert.Equal("zone-only", engine.DnsStatus!.Mode);
            Assert.False(engine.DnsStatus.RedirectInstalled);
            Assert.Equal(1, platform.Count("remove-direct 203.0.113.53")); // the provider IP is handed back
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Busy_Resolver_Port_Degrades_The_Session_To_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var busyPort = TakeFreeUdpPort();
        using var blocker = new UdpClient(new IPEndPoint(IPAddress.Loopback, busyPort)); // the Windows shape: a local DNS service squats the resolver's port (:53 there)
        var engine = NewEngine(platform, TempFile(), out _);
        engine.SocketMarkEscapes = false;
        engine.DnsBindPort = busyPort;
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh)); // the connect itself never fails on DNS
            // The degrade drops the provider routes — observable only AFTER the resolver bind failed (the bind runs first).
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.Count("remove-direct 203.0.113.53") == 1, cts.Token, 15_000);
            Assert.Null(engine.DnsStatus); // no resolver ever came up — the port stayed busy (the gateway-mode rebuild binds it too)
            Assert.Equal(0, platform.Count("dns-redirect")); // nothing was pointed at a dead resolver
            var log = AppLog.Snapshot(); // the criterion's "log line explaining why": unique on this test's port
            Assert.Contains($"could not bind 127.0.0.1:{busyPort}", log);
            Assert.Contains("falls back to gateway-served DNS", log);
            await engine.DisconnectAsync(); // the tunnel itself stayed up — DNS degraded, the session did not
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Doh_Answers_Feed_Observation_When_Capture_Is_Wished()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-dnsmodes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var settings = new RoutingSettings(Path.Combine(dir, "routing.json"));
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out var handler, Path.Combine(dir, "captured-domains.json"));
        try
        {
            engine.ExitRouting = settings.Policy; // flag off first: DoH resolves, nothing is captured
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);
            await QueryAsync(engine.DnsStatus!.Port, "unseen.example");
            Assert.Empty(engine.CapturedDomains);

            Assert.Null(settings.SetObserveDns(true)); // observe-only capture: the SAME resolver now feeds the map — no rebuild
            var port = engine.DnsStatus!.Port;
            await WaitUntilAsync(() => engine.ExitRouting is { WantsObservation: true }, cts.Token);
            await QueryAsync(port, "captured.example");
            await WaitUntilAsync(() => engine.CapturedDomains.Any(d => d.Domain == "captured.example"), cts.Token);
            Assert.Equal("doh", engine.DnsStatus!.Mode);
            Assert.Equal(1, platform.Count("dns-redirect")); // installed once — observation composes instead of duplicating
            await engine.DisconnectAsync();
        }
        finally
        {
            engine.Shutdown();
            settings.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task Resolver_Bind_Selection_Flows_To_SetupDnsRedirect_And_The_Resolver_Bind()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        // Force the bind-fallback chain via the test seam: the resolver must bind the chosen address and the override
        // must receive it. 127.0.0.2 (not a real 127.0.0.5x marker) because the resolver really binds it — every
        // supported OS routes all of 127/8 to loopback, so the test needs no alias and never touches :53 or netsh.
        var marker = Ip("127.0.0.2");
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(marker, IsMarkerAlias: true, ReuseAddress: false);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            // The chosen address flowed through to SetupDnsRedirect (the override points adapters at it)
            var addresses = platform.RedirectServerAddresses();
            Assert.Contains(addresses, a => marker.Equals(a));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact]
    public async Task Resolver_Bind_Selection_Failure_Degrades_Doh_To_Gateway()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        // Script the bind-fallback chain to throw — simulates :53 being completely unavailable (every candidate exhausted).
        // The doh-mode session must degrade to gateway, exactly like a busy DnsBindPort does today.
        engine.ResolverBindSelector = _ => throw new Exception("loopback port 53 is unavailable to the local resolver — tried: 127.0.0.1:53 plain bind (address in use); 127.0.0.1:53 SO_REUSEADDR (refused); 127.0.0.54:53 alias add failed (access denied)");
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DirectDoh));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "gateway" }, cts.Token, 15_000);
            Assert.Equal("zone-only", engine.DnsStatus!.Mode);
            Assert.False(engine.DnsStatus.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect")); // nothing was pointed at a dead resolver
            var log = AppLog.Snapshot();
            Assert.Contains("falls back to gateway-served DNS", log);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private static Engine NewEngine(RecordingPlatform platform, string routesState, out FakeProvider handler, string? capturePath = null)
    {
        var provider = new FakeProvider();
        handler = provider;
        return new Engine(platform)
        {
            CapturedDomainsPath = capturePath ?? TempFile(),
            DnsBindPort = TakeFreeUdpPort(),
            DohRoutesStatePath = routesState,
            LocalExitStatePath = TempFile(), // never the real client state dir
            ProviderHostResolver = _ => [Ip("203.0.113.53")],
            DohClientFactory = (url, route, pins, diag) => { provider.Route = route; return new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, provider, route: route, pinnedAddresses: pins); },
        };
    }

    private static string? Connect(Engine engine, MeshServerFixture fx, ClientDnsMode mode, string? deviceName = null) // plan resolver-self-name-nxdomain: an explicit DeviceName registers under it (RegisteredName), so the test can query its own name deterministically instead of the OS hostname
    {
        var (cfg, _) = fx.Mint(name: deviceName ?? $"dns-{mode}".ToLowerInvariant());
        return engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.PskHex), cfg.NodeKeyHex, cfg.Network, deviceName, false,
            DnsMode: mode, DohProvider: "cloudflare"));
    }

    private static IPAddress Ip(string s) => IPAddress.Parse(s);

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"idnet-dnsmodes-{Guid.NewGuid():N}.json");

    private static int TakeFreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!)!.Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("condition not met in time");
            }

            await Task.Delay(20, ct);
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

    /// <summary>Answers a DoH POST body with NOERROR/A 198.51.100.7 (or fails while <see cref="Fail"/>).</summary>
    private static byte[] Answer(byte[] query)
    {
        Assert.True(DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out var rd));
        return DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, Ip("198.51.100.7"));
    }

    private sealed class FakeProvider : HttpMessageHandler
    {
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public volatile bool Fail;
        public DohRoute Route;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            if (Fail)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Answer(body)) };
        }
    }

    private sealed class Scripted(Func<HttpRequestMessage, HttpResponseMessage> next) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(next(request));
    }

    /// <summary>A one-request-per-connection plain-HTTP DoH provider on loopback — real sockets, so DohClient's ConnectCallback runs.</summary>
    private sealed class MiniHttpProvider : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _requests;
        public int Port { get; }
        public int Requests => Volatile.Read(ref _requests);

        public MiniHttpProvider(IPAddress answer)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = await _listener.AcceptTcpClientAsync(); } catch { return; }
                    _ = Task.Run(() => ServeAsync(c, answer));
                }
            });
        }

        private async Task ServeAsync(TcpClient c, IPAddress answer)
        {
            using var _ = c;
            var stream = c.GetStream();
            var buf = new List<byte>();
            var tmp = new byte[4096];
            int headerEnd = -1, contentLength = 0;
            while (true)
            {
                var n = await stream.ReadAsync(tmp);
                if (n == 0)
                {
                    return;
                }

                buf.AddRange(tmp.AsSpan(0, n).ToArray());
                if (headerEnd < 0)
                {
                    var text = Encoding.ASCII.GetString([.. buf]);
                    var idx = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (idx < 0)
                    {
                        continue;
                    }

                    headerEnd = idx + 4;
                    foreach (var line in text[..idx].Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            contentLength = int.Parse(line[15..].Trim());
                        }
                    }
                }
                if (buf.Count >= headerEnd + contentLength)
                {
                    break;
                }
            }
            Interlocked.Increment(ref _requests);
            var query = buf.Skip(headerEnd).Take(contentLength).ToArray();
            Assert.True(DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out var rd));
            var body = DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, answer);
            var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/dns-message\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head);
            await stream.WriteAsync(body);
        }

        public void Dispose() { try { _listener.Stop(); } catch { /* already gone */ } }
    }

    /// <summary>Records every kernel-facing call; per-destination routing is supported so the provider-route paths run.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];
        public bool FailAdds;
        public bool FailRedirect;

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false, IPAddress? serverAddress = null) { if (FailRedirect) { throw new Exception("scripted redirect failure"); } Log($"dns-redirect :{localPort}{(serverAddress is null ? "" : $" @{serverAddress}")}"); }
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) => Log("setup-local-exit-base");
        public void InstallGlobalTunnelDefault() => Log("install-global");
        public void RemoveGlobalTunnelDefault() => Log("remove-global");
        public void AddDirectRoute(IPAddress d) { if (FailAdds) { throw new Exception("scripted"); } Log($"add-direct {d}"); }
        public void AddTunnelRoute(IPAddress d) { if (FailAdds) { throw new Exception("scripted"); } Log($"add-tunnel {d}"); }
        public void AddTunnelSubnet(string cidr) => Log($"add-subnet {cidr}"); // plan exit-node-lan-access: recorded like the /32s; no advertised routes in this fixture, so it stays quiet
        public void RemoveDirectRoute(IPAddress d) => Log($"remove-direct {d}");
        public void RemoveTunnelRoute(IPAddress d) => Log($"remove-tunnel {d}");
        public void RemoveTunnelSubnet(string cidr) => Log($"remove-subnet {cidr}");
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) { Log("install-self-update"); return Task.FromResult<string?>(null); } // plan client-auto-update: present for the interface — this test never installs anything

        private void Log(string what)
        {
            lock (_gate)
            {
                _calls.Add(what);
            }
        }
        public int Count(string prefix)
        {
            lock (_gate)
            {
                return _calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
            }
        }

        /// <summary>The serverAddress values passed to SetupDnsRedirect — the bind-fallback chain's pick
        /// (plan windows-exit-rules-dns-observation). Null entries mean the default (no marker).</summary>
        public IReadOnlyList<IPAddress?> RedirectServerAddresses()
        {
            lock (_gate)
            {
                return [.. _calls.Where(c => c.StartsWith("dns-redirect ", StringComparison.Ordinal)).Select(c =>
                {
                    var atIdx = c.IndexOf(" @", StringComparison.Ordinal);
                    return atIdx >= 0 ? IPAddress.Parse(c[(atIdx + 2)..]) : null;
                })];
            }
        }
    }
}
