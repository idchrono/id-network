using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using IdNet.Client;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Coordination;
using IdNet.Core.Dns;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan dns-two-mode-unification: machine-wide DNS egress (dns-forwarding | system, default system — a routing
/// setting, not a profile field). Settings tolerance, the DohClient pinning seam (recursion guard), no-plaintext-fallback, the
/// provider-route owner, the local-exit exclusion, and the Engine's two-mode matrix end-to-end against a real
/// CoordinationServer behind a recording platform (no root needed). The store itself is covered by RoutingSettingsTests.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class ClientDnsModesTests
{
    private const string DohUrl = "https://doh.test/dns-query";

    /// <summary>One-provider forwarder around a pre-built client (plan dns-doh-failover-cache): the factory hands
    /// out the scripted client; the forwarder (and through it the DnsServer) owns and disposes it.</summary>
    private static DnsForwarder Single(string url, DohClient client) =>
        new([new DnsForwarder.Provider(url)], null, (p, d) => client);

    // ---- settings -------------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Profiles_Carry_No_Dns_Fields_And_Old_Keys_Are_Dropped_On_Save()
    {
        var path = Path.Combine(TestTempDir.Create("profiles"), "profiles.json");
        try
        {
            // A pre-server-controlled-dns file still carries the archived dns-over-https keys (doh.enabled/url/route); a
            // 24f9267-era one the brief per-profile DnsMode/DohProvider. Both are ignored on load and dropped on save —
            // the DNS egress choice lives in the machine-wide routing settings now (RoutingSettingsTests covers it).
            File.WriteAllText(path, """{"Profiles":[{"Id":"a","Name":"old","Host":"h","Doh":{"Enabled":false,"Url":"https://x/dns-query","Route":"tunnel"},"DohUrl":"https://y","DnsMode":"gateway","DohProvider":"google"}],"Active":"a"}""");
            var (list, _) = ProfileStore.Load(path);
            var p = Assert.Single(list);
            Assert.Equal("old", p.Name); // the old keys never surface on the record

            ProfileStore.Save([p], "a", path);
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("\"Doh\"", raw);       // archived dns-over-https keys dropped on save
            Assert.DoesNotContain("\"DohUrl\"", raw);
            Assert.DoesNotContain("\"DnsMode\"", raw);   // …and so is the per-profile shape of this plan's first landing
            Assert.DoesNotContain("\"DohProvider\"", raw);
        }
        finally { try { File.Delete(path); } catch { /* best effort */ } }
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("dns-forwarding", ClientDnsMode.DnsForwarding)]
    [InlineData("system", ClientDnsMode.System)]
    public void Mode_Names_Round_Trip(string wire, ClientDnsMode mode)
    {
        Assert.Equal(mode, ClientDnsModes.TryParse(wire));
        Assert.Equal(wire.Trim().ToLowerInvariant(), mode.ToWire());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Removed_Mode_Names_Are_Rejected_Strictly_But_Default_Tolerantly()
    {
        Assert.Null(ClientDnsModes.TryParse("tunnel-doh"));
        Assert.Null(ClientDnsModes.TryParse("gateway"));
        Assert.Null(ClientDnsModes.TryParse("split"));
        Assert.Null(ClientDnsModes.TryParse("direct-doh")); // the retired name (plan dns-forwarding #135) is unknown to the strict parse…
        Assert.Equal(ClientDnsMode.DnsForwarding, ClientDnsModes.ParseOrDefault("tunnel-doh")); // #352: old stored values read as the FIXED default — every session forwards through this device's resolver
        Assert.Equal(ClientDnsMode.DnsForwarding, ClientDnsModes.ParseOrDefault("gateway"));
        Assert.Equal(ClientDnsMode.DnsForwarding, ClientDnsModes.ParseOrDefault("split"));
        Assert.Equal(ClientDnsMode.DnsForwarding, ClientDnsModes.ParseOrDefault("direct-doh")); // …and reads as forwarding tolerantly — like any removed name, nothing resolves it (#134, now #352)
        Assert.Equal(ClientDnsMode.DnsForwarding, ClientDnsModes.ParseOrDefault(null));
        Assert.Equal(ClientDnsMode.DnsForwarding, ClientDnsModes.Default); // #352: the fixed mode — the choice is retired, the constant only feeds the tolerant parses
    }

    // ---- DnsServer: no plaintext fallback ---------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Failure_Is_Servfail()
    {
        var handler = new Scripted(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var doh = new DohClient("https://doh.test/dns-query", TimeSpan.FromSeconds(1), retries: 0, useSocketMark: false, diag: null, handler);
        await using var dns = new DnsServer(new InMemoryNetworkRegistry(), port: 0, forwardMode: DnsServer.ForwardMode.Doh, forwarder: Single(DohUrl, doh), bind: IPAddress.Loopback);
        dns.Start();

        var (rcode, _) = await QueryAsync(dns.Port, "example.com");
        Assert.Equal(DnsWire.RcodeServFail, rcode);
        Assert.Equal(1, dns.Counters.Failed);
        Assert.Equal(1, doh.Stats.ErrorCount); // visible in the UI error stats
    }

    // ---- DohClient pinning (recursion guard) ------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Unpinned_Client_Still_Self_Resolves()
    {
        using var doh = new DohClient("http://doh.idnet-test.invalid:1/dns-query", TimeSpan.FromSeconds(3), retries: 0, useSocketMark: false);
        Assert.Empty(doh.PinnedAddresses);
        Assert.Null(await doh.ResolveAddressesAsync("anything.example", CancellationToken.None)); // the system lookup of .invalid fails — the exit role's path, unchanged
        Assert.Equal(1, doh.Stats.ErrorCount);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Direct_Routes_Install_And_Follow_Repins()
    {
        var p = new RecordingPlatform();
        var state = TempFile();
        using (var r = new DohProviderRoutes(p, state, _ => { }))
        {
            r.SetPins([("https://a.test/dns-query", new[] { Ip("192.0.2.1"), Ip("192.0.2.2") })]);
            Assert.Equal(0, p.Count("add-direct")); // SetPins never adds — LocalExitRouter must release first
            r.Apply();
            Assert.Equal(2, p.Count("add-direct"));
            Assert.True(File.Exists(state));
            Assert.True(r.Owns(Ip("192.0.2.1")));

            r.SetPins([("https://a.test/dns-query", new[] { Ip("192.0.2.2"), Ip("192.0.2.3") })]);
            Assert.Equal(1, p.Count("remove-direct 192.0.2.1"));
            r.Apply();
            Assert.Equal(1, p.Count("add-direct 192.0.2.3"));
            Assert.Equal(2, r.Applied.Count);
        }
        Assert.Equal(1, p.Count("remove-direct 192.0.2.2"));
        Assert.Equal(1, p.Count("remove-direct 192.0.2.3"));
        Assert.False(File.Exists(state));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Failed_Adds_Are_Retried_And_Crash_Leftovers_Are_Cleaned()
    {
        var p = new RecordingPlatform { FailAdds = true };
        var state = TempFile();
        var r = new DohProviderRoutes(p, state, _ => { });
        r.SetPins([("https://a.test/dns-query", new[] { Ip("192.0.2.5") })]);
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Local_Exit_Router_Skips_Excluded_Ips_And_Reports_Mode_Switches()
    {
        var p = new RecordingPlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [Ip("192.0.2.1"), Ip("192.0.2.2")], 300);
        var policy = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], Gateway.Local);
        string? preferred = null;
        var switches = new List<bool>();
        using var r = new LocalExitRouter(p, () => policy, map, () => preferred, _ => { }, TempFile(), initialLocalMode: true, excluded: ip => ip.Equals(Ip("192.0.2.2")), connectDefault: Gateway.Local); // #347: the frozen default slot
        r.ModeChanged += switches.Add;
        r.Apply();
        Assert.Equal(1, p.Count("add-tunnel 192.0.2.1"));
        Assert.Equal(0, p.Count("add-tunnel 192.0.2.2")); // the provider routes own it
        Assert.Empty(switches);

        preferred = "gw-real"; // a real pick forces the TUN-default base
        r.Apply();
        Assert.Equal([false], switches);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void State_File_Is_Per_Provider_And_Cleans_Old_And_Corrupt_Shapes()
    {
        var p = new RecordingPlatform();
        var state = TempFile();
        using (var r = new DohProviderRoutes(p, state, _ => { }))
        {
            r.SetPins([("https://a.test/dns-query", new[] { Ip("192.0.2.1") }), ("https://b.test/dns-query", new[] { Ip("192.0.2.8"), Ip("192.0.2.9") })]);
            r.Apply();
            var shape = JsonDocument.Parse(File.ReadAllText(state));
            var providers = shape.RootElement.GetProperty("Providers");
            Assert.Equal(2, providers.GetArrayLength()); // one entry per provider, in order, with its own Direct list
            Assert.Equal("https://a.test/dns-query", providers[0].GetProperty("Url").GetString());
            Assert.Equal(2, providers[1].GetProperty("Direct").GetArrayLength());
        }

        // The pre-#131 flat shape is not migrated — but its routes are still removed, and the file goes away (#5).
        File.WriteAllText(state, """{"Direct":["192.0.2.7"]}""");
        var fresh = new RecordingPlatform();
        DohProviderRoutes.CleanupLeftovers(fresh, state);
        Assert.Equal(1, fresh.Count("remove-direct 192.0.2.7"));
        Assert.False(File.Exists(state));

        File.WriteAllText(state, "not json {{{");
        DohProviderRoutes.CleanupLeftovers(fresh, state); // never throws
        Assert.False(File.Exists(state));
    }

    // ---- engine matrix ----------------------------------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dns_Forwarding_Session_Redirects_System_Dns_To_A_Doh_Resolver_With_Provider_Routes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var routesState = TempFile();
        var engine = NewEngine(platform, routesState, out var handler);
        engine.SocketMarkEscapes = false; // the macOS/Windows shape: host routes instead of SO_MARK
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            var st = engine.DnsStatus!;
            Assert.Equal("dns-forwarding", st.DnsMode);
            Assert.Equal([DohProviders.CloudflareUrl], st.DnsProviders);
            Assert.Equal([["203.0.113.53"]], st.DnsPinned);
            Assert.Equal(0L, st.ReceiveErrors); // plan #171: the resilience tally rides the same 1 Hz frame
            Assert.Equal(1, platform.Count("add-direct 203.0.113.53")); // the provider leaves outside the /1 split
            Assert.True(File.Exists(routesState));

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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dns_Forwarding_Mixed_List_Plain_Entry_Resolves_Nothing_And_Is_Never_Re_Pinned() // plan dns-forwarding #135 (spec AC 7)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var lookups = new List<string>();
        var engine = TestClientApp.CreateEngine(platform);
        engine.DohProviderRoutesStatePath = TempFile();
        engine.LocalExitStatePath = TempFile();
        engine.ProviderHostResolver = host => { lock (lookups) { lookups.Add(host); } return host == "cloudflare-dns.com" ? [Ip("203.0.113.53")] : throw new Exception($"unexpected host lookup: {host}"); };
        engine.DohClientFactory = (url, pins, diag) => new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, new FakeProvider(), pinnedAddresses: pins);
        engine.SocketMarkEscapes = false; // the macOS/Windows shape: host routes — a plain entry gets one for its own address
        engine.DohRepinInterval = TimeSpan.FromMilliseconds(200);
        try
        {
            var (cfg, _) = fx.Mint(name: "dns-mixed");
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, "dns-mixed",
                DnsMode: ClientDnsMode.DnsForwarding, DohProviders: ["192.0.2.1", "cloudflare"]))); // the spec's AC 7 list

            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh" }, cts.Token, 15_000);

            var st = engine.DnsStatus!;
            Assert.Equal(["192.0.2.1", DohProviders.CloudflareUrl], st.DnsProviders); // the frame lists the configured order — the plain entry as configured
            Assert.Equal([["192.0.2.1"], ["203.0.113.53"]], st.DnsPinned);            // its pins are its own address; the DoH slot resolved normally
            Assert.Equal(1, platform.Count("add-direct 192.0.2.1"));                  // route platforms host-route the plain entry too
            lock (lookups) { Assert.Equal(["cloudflare-dns.com"], lookups); }         // the plain entry never consumed a hostname resolution

            // The re-pin loop moves the DoH provider's pin (the fake answers every A query — its own host included —
            // with 198.51.100.7) while the plain entry sits untouched: never re-dialed, never re-resolved, route kept.
            await WaitUntilAsync(() => engine.DnsStatus is { } st2 && st2.DnsPinned is [["192.0.2.1"], ["198.51.100.7"]], cts.Token, 15_000);
            // The status shows the new pin the moment ApplyDohPins records it, a step before it swaps the routes (DnsStatus
            // reads the pins without the DNS lock) — a loaded CI runner once caught that gap (add-direct counted 0). Wait for
            // the swap, as Repin_Resolves_The_Provider_Over_Doh_And_Moves_The_Routes does, then pin its exact shape.
            await WaitUntilAsync(() => platform.Count("add-direct 198.51.100.7") >= 1 && platform.Count("remove-direct 203.0.113.53") >= 1, cts.Token);
            Assert.Equal(1, platform.Count("add-direct 198.51.100.7"));
            Assert.Equal(1, platform.Count("remove-direct 203.0.113.53"));
            Assert.Equal(0, platform.Count("remove-direct 192.0.2.1"));
            lock (lookups) { Assert.Equal(["cloudflare-dns.com"], lookups); } // …and system DNS never saw another lookup either
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            // The fake provider answers every A query — the provider's own host included — with 198.51.100.7: the re-pin moves there.
            await WaitUntilAsync(() => engine.DnsStatus is { DnsPinned: [["198.51.100.7"]] }, cts.Token, 15_000);
            await WaitUntilAsync(() => platform.Count("add-direct 198.51.100.7") == 1 && platform.Count("remove-direct 203.0.113.53") == 1, cts.Token);
            Assert.Equal(1, Volatile.Read(ref systemLookups)); // only the connect-time pre-resolution ever used system DNS
            Assert.True(handler.Requests >= 1);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Linux_Dns_Forwarding_Needs_No_Routes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out var handler);
        engine.SocketMarkEscapes = true;
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);
            Assert.Equal("dns-forwarding", engine.DnsStatus!.DnsMode);
            Assert.Equal(0, platform.Count("add-")); // SO_MARK: no per-IP routes
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
            Assert.Null(st.DnsProviders);
            Assert.Empty(st.DnsPinned!);
            Assert.False(st.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect"));
            Assert.Equal(0, platform.Count("add-direct"));
            Assert.Equal(0, platform.Count("add-tunnel"));
            Assert.Equal(0, Volatile.Read(ref resolverCalls)); // nothing pinned, nothing resolved
            Assert.Equal(0, handler.Requests);
            Assert.Contains("system DNS untouched (mode system)", AppLog.Snapshot());
            // The recording TUN's far side is not exposed, so no :53 packet can be injected here.
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Mode_With_Rules_Reports_Inert()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null); // ≥1 domain row ⇒ observation wished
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
            Assert.Contains("routing rules inert: DNS observation not running (DNS mode 'system'", AppLog.Snapshot());
            Assert.Contains(AppLog.Entries(), e => e.Message.StartsWith("routing rules inert: DNS observation not running (DNS mode 'system'", StringComparison.Ordinal) && e.Level == IdNet.Core.Logging.LogLevel.Warn);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Local_Zone_Answers_Own_Name_From_Live_Session_State() // plan resolver-self-name-nxdomain (AC1/AC3): <own>.<network>.idnet → own overlay IP, verified against the server authority; unknown names still NXDOMAIN
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        const string deviceName = "self-node"; // DNS-safe label: what we register under (RegisteredName) and query for
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.System, deviceName)); // system mode → zone-only resolver on loopback at the requested resolver port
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Pre_Resolution_Failure_Degrades_The_Session_To_System()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ProviderHostResolver = _ => throw new SocketException((int)SocketError.HostNotFound);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding)); // the connect itself never fails on DNS
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is not null, cts.Token, 15_000);
            Assert.Equal("system", engine.DnsStatus!.DnsMode);
            Assert.Equal("zone-only", engine.DnsStatus.Mode);
            Assert.Equal(0, platform.Count("dns-redirect"));
            var log = AppLog.Snapshot();
            Assert.Contains("falls back to system DNS", log);
            Assert.Contains("reconnect to retry dns-forwarding", log);
            Assert.Contains(AppLog.Entries(), e => e.Message.Contains("falls back to system DNS") && e.Level == IdNet.Core.Logging.LogLevel.Warn); // a DNS fallback is a degradation, the tunnel continues
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Redirect_Failure_Degrades_And_Drops_Provider_Routes()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { FailRedirect = true };
        var engine = NewEngine(platform, TempFile(), out _);
        engine.SocketMarkEscapes = false;
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "system" }, cts.Token, 15_000);
            Assert.Equal("zone-only", engine.DnsStatus!.Mode);
            Assert.False(engine.DnsStatus.RedirectInstalled);
            Assert.Equal(1, platform.Count("remove-direct 203.0.113.53")); // the provider IP is handed back
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Inert_Loopback_Redirect_Degrades_And_Names_The_Layer() // spec #312 AC1: a rule the kernel stored but never translates is not observation
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null); // ≥1 domain row ⇒ observation wished, so the inert reason is reported
        engine.LoopbackProbeSender = (_, _, _) => Task.CompletedTask; // the OS stub path swallows the query — the resolver never counts it
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "system", ObservationInertReason: { } why }
                && why.Contains("loopback redirect inert", StringComparison.Ordinal), cts.Token, 90_000);

            var st = engine.DnsStatus!;
            Assert.False(st.ObservationActive);                                       // no ObservationActive claim on the stats frame
            Assert.Contains("loopback redirect inert (self-test not seen)", st.ObservationInertReason); // the failing layer, verbatim
            Assert.False(st.RedirectInstalled);                                       // the unproven redirect was taken back out
            Assert.Contains("system DNS could not be redirected", AppLog.Snapshot());
            Assert.Equal(1, AppLog.Entries().Count(e => e.Level == IdNet.Core.Logging.LogLevel.Warn
                && e.Message.StartsWith("routing rules inert", StringComparison.Ordinal)
                && e.Message.Contains("loopback redirect inert", StringComparison.Ordinal))); // one line per apply, not per attempt
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Proven_Loopback_Redirect_Keeps_Observation_Active() // spec #312 AC2: a probe the resolver sees IS the proof
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        // The self-test's sender delivers the query to the session resolver the engine bound — exactly what pf's rdr rule is
        // supposed to do with a query that arrives at the OS stub. The engine's own counter check is the proof.
        engine.LoopbackProbeSender = async (_, name, ct) =>
        {
            using var udp = new UdpClient();
            await udp.SendAsync(DnsWire.BuildQuery((ushort)Random.Shared.Next(1, ushort.MaxValue), name, DnsWire.TypeA),
                new IPEndPoint(IPAddress.Loopback, LiveDnsPort(engine)), ct);
        };
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { ObservationActive: true }, cts.Token, 15_000);

            var st = engine.DnsStatus!;
            Assert.True(st.RedirectInstalled);
            Assert.Null(st.ObservationInertReason);   // observation live ⇒ no fault to report
            Assert.Equal("doh", st.Mode);
            Assert.Equal(1, platform.Count("dns-redirect")); // the first proof passed — no retry
            Assert.Contains("system DNS redirected through the local DoH resolver", AppLog.Snapshot());
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Pf_Layer_Failure_Degrades_With_That_Layer_Wording() // spec #312 AC1: task 01's layer word reaches the frame, not a bare "system"
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        const string layer = "main ruleset has no com.apple anchor point — `pfctl -s rules` does not attach rdr-anchor \"com.apple/*\" and anchor \"com.apple/*\"; com.apple/000.idnet-dns is inert";
        var platform = new RecordingPlatform { FailRedirect = true, RedirectFailure = layer };
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        engine.LoopbackProbeSender = (_, _, _) => Task.CompletedTask; // never reached — the install throws before the self-test
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.DnsStatus is { DnsMode: "system", ObservationInertReason: { } why }
                && why.Contains("com.apple anchor point", StringComparison.Ordinal), cts.Token, 15_000);

            var st = engine.DnsStatus!;
            Assert.False(st.ObservationActive);
            Assert.Contains(layer, st.ObservationInertReason);  // the layer the proof failed at, quoted in full
            Assert.Contains("main ruleset has no com.apple anchor point", AppLog.Snapshot()); // …and in the retry/degrade lines
            Assert.Equal(1, AppLog.Entries().Count(e => e.Level == IdNet.Core.Logging.LogLevel.Warn
                && e.Message.StartsWith("routing rules inert", StringComparison.Ordinal)
                && e.Message.Contains("com.apple anchor point", StringComparison.Ordinal))); // one "routing rules inert" line
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- macOS system-resolver override (spec #322): loopback :53 + the system DNS pointing at it -------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mac_Override_Binds_The_Chosen_Loopback_And_Is_Proven_Through_The_System_Resolver()
    {
        // Spec #322 AC1: an observation-wanted dns-forwarding session on a system-override platform binds the bind
        // ladder's pick and hands the SAME address to the platform; a fresh probe resolved through the system resolver
        // (here: a scripted sender aimed at that resolver) raises the counter → proven → observation live.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        var chosen = Ip("127.0.0.2"); // every OS routes 127/8 to loopback: the resolver really binds it, no :53, no alias
        var selectedPorts = new List<int>();
        engine.ResolverBindSelector = port => { lock (selectedPorts) { selectedPorts.Add(port); } return new Core.Net.WinResolverBind.Selection(chosen, IsMarkerAlias: false, ReuseAddress: false); };
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null); // ≥1 domain row ⇒ observation wished
        var names = new List<string>();
        engine.SystemDnsProbeSender = (name, ct) =>
        {
            lock (names) { names.Add(name); }
            return SendProbeAsync(chosen, LiveDnsPort(engine), name, ct);
        };
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { ObservationActive: true }, cts.Token, 15_000);

            var st = engine.DnsStatus!;
            Assert.Equal("doh", st.Mode);
            Assert.Equal(chosen.ToString(), st.BindAddress);                          // the resolver bound the ladder's pick…
            Assert.Contains(platform.RedirectServerAddresses(), a => chosen.Equals(a)); // …and the system DNS points at exactly it
            Assert.Equal(0, Assert.Single(selectedPorts));                            // the ladder ran at the requested port (0 = OS-assigned)
            var actualPort = LiveDnsPort(engine);
            Assert.NotEqual(0, actualPort);
            Assert.Equal(st.Port, actualPort);                                         // the actual resolver port is the same on every surface
            Assert.Equal(actualPort, Assert.Single(platform.RedirectPorts()));        // …including the platform's recorded redirect port
            Assert.Equal(1, platform.Count("dns-redirect"));                          // proven on the first try — no retry
            Assert.Equal(0, platform.Count("teardown-dns-redirect"));
            Assert.Contains("system DNS redirected through the local DoH resolver", AppLog.Snapshot());
            List<string> seen;
            lock (names) { seen = [.. names]; }
            Assert.NotEmpty(seen);                                                    // spec #495: the probe name is inside the resolver's own zone
            Assert.All(seen, probe => Assert.Matches(@"^idnet-probe-[0-9a-f]{16}\.idnet$", probe));
            Assert.All(seen, probe => Assert.DoesNotContain(".invalid", probe));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Resolver_Probe_Retries_Fresh_Idnet_Names_Within_The_Budget() // spec #495 AC2
    {
        // Spec #495: a probe dropped during a transient startup window (e.g. dnsmasq restarting) must not fail the
        // proof — fresh names are re-issued within the 2 s budget and a later one that reaches the resolver proves it.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        var chosen = Ip("127.0.0.2");
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(chosen, IsMarkerAlias: false, ReuseAddress: false);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        var names = new List<string>();
        engine.SystemDnsProbeSender = (name, ct) =>
        {
            bool first;
            lock (names) { names.Add(name); first = names.Count == 1; }
            return first ? Task.CompletedTask : SendProbeAsync(chosen, LiveDnsPort(engine), name, ct); // drop the first query
        };
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { ObservationActive: true }, cts.Token, 15_000);

            var st = engine.DnsStatus!;
            Assert.Equal("doh", st.Mode);
            Assert.True(st.ObservationActive);
            Assert.Null(st.ObservationInertReason);
            Assert.Equal(1, platform.Count("dns-redirect"));
            Assert.Equal(0, platform.Count("teardown-dns-redirect"));
            Assert.Contains("system DNS redirected through the local DoH resolver", AppLog.Snapshot());
            List<string> seen;
            lock (names) { seen = [.. names]; }
            Assert.True(seen.Count >= 2);
            Assert.All(seen, n => Assert.Matches(@"^idnet-probe-[0-9a-f]{16}\.idnet$", n));
            Assert.Equal(seen.Count, seen.Distinct(StringComparer.Ordinal).Count());
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Resolver_Probe_Abandons_A_Hung_Lookup_With_Cancellation_Before_Disposal()
    {
        // A lookup that outlives its attempt window must be signalled through the per-attempt token, not left running
        // when the timer is merely disposed: the abandoned probe observes cancellation and the next fresh name proves it.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        var chosen = Ip("127.0.0.2");
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(chosen, IsMarkerAlias: false, ReuseAddress: false);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = true;
        engine.SystemDnsProbeAttemptTimer = static (_, _) => { }; // suppress the CancelAfter timer so only the explicit Cancel() can signal the hung lookup
        engine.SystemDnsProbeSender = (name, ct) =>
        {
            if (first)
            {
                first = false;
                ct.Register(() => hung.TrySetCanceled(ct));
                return hung.Task;
            }

            return SendProbeAsync(chosen, LiveDnsPort(engine), name, ct);
        };
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { ObservationActive: true }, cts.Token, 15_000);

            Assert.True(hung.Task.IsCanceled); // only the explicit Cancel() could signal it: the attempt timer was suppressed
            Assert.Equal(1, platform.Count("dns-redirect"));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mac_System_Resolver_Probe_Miss_Restores_The_Previous_Servers_And_Degrades() // spec #322 AC2
    {
        // The override is installed and the OS resolver's answer never reaches us, while the resolver's OWN bind
        // does answer the direct signature probe (#619 item 3: dnsmasq/the OS path is what is not forwarding):
        // past the miss threshold the previous servers go back (the install's own reverse) and the session degrades
        // with the layer word. The retries re-prove without reinstalling — the install count stays one.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(Ip("127.0.0.2"), IsMarkerAlias: false, ReuseAddress: false);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        var names = new List<string>();
        engine.SystemDnsProbeSender = (name, _) =>
        {
            lock (names) { names.Add(name); }
            return Task.CompletedTask; // the system resolver answered somewhere else — the name never reached us
        };
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.DnsStatus is { DnsMode: "system", ObservationInertReason: { } why }
                && why.Contains("system DNS does not reach the session resolver", StringComparison.Ordinal), cts.Token, 30_000);

            var st = engine.DnsStatus!;
            Assert.False(st.ObservationActive);
            Assert.False(st.RedirectInstalled);                                          // the unproven override was taken back out
            Assert.Contains("system DNS does not reach the session resolver", st.ObservationInertReason); // the failing layer, verbatim
            Assert.Equal(1, platform.Count("dns-redirect"));                              // installed once — the hysteresis retries re-proved, never reinstalled
            Assert.Equal(1, platform.Count("teardown-dns-redirect"));                     // the previous servers were restored
            Assert.Contains("falls back to system DNS", AppLog.Snapshot());
            List<string> seen;                                                           // spec #495: fresh .idnet probes were re-issued across the budgets
            lock (names) { seen = [.. names]; }
            Assert.True(seen.Count > 1);
            Assert.All(seen, n => Assert.Matches(@"^idnet-probe-[0-9a-f]{16}\.idnet$", n));
            Assert.Equal(seen.Count, seen.Distinct(StringComparer.Ordinal).Count());
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- #619 item 3: system-path proof hysteresis — a miss is not a verdict -------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Resolver_Proof_Miss_While_The_Resolvers_Own_Bind_Is_Silent_Keeps_The_Redirection()
    {
        // Spec #619 item 3: the proof query never reaches the resolver AND the direct-to-resolver signature probe
        // is silent too — the resolver ITSELF is stalled (the pool-starvation case this spec hardens against).
        // Tearing the redirection down in that state would buy 1–3 s of dead LAN DNS (the dnsmasq restart) plus an
        // amplifying re-install/re-prove loop, so the session keeps doh mode, the redirection stays installed, and
        // the proof retries non-destructively on the next apply. The hang watchdog owns the stalled-resolver case.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(Ip("127.0.0.2"), IsMarkerAlias: false, ReuseAddress: false);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        engine.SystemDnsProbeSender = (_, _) => Task.CompletedTask;  // the OS path never reaches us…
        engine.DirectProbeSender = (_, _, _) => Task.CompletedTask;   // …nor does the resolver's own bind — stalled
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 30_000); // the proof burns its three budgets + delays first
            await Task.Delay(500, cts.Token); // give any spurious teardown time to land

            var st = engine.DnsStatus!;
            Assert.Equal("doh", st.Mode);
            Assert.Equal("dns-forwarding", st.DnsMode);              // no degrade — the session keeps its mode
            Assert.True(st.RedirectInstalled);                       // the redirection stays up — LAN DNS keeps flowing through it
            Assert.False(st.ObservationActive);                      // unproven — observation is not claimed
            Assert.Equal(1, platform.Count("dns-redirect"));         // installed once — the retries re-proved, never reinstalled
            Assert.Equal(0, platform.Count("teardown-dns-redirect")); // nothing torn down — and the mode above proves no degrade
            Assert.Contains("keeping the redirection installed", AppLog.Snapshot()); // the non-destructive verdict, in words (this line is #619's own)
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Resolver_Proof_Miss_Then_Hit_Proves_On_Retry_Without_Teardown()
    {
        // Spec #619 item 3's non-destructive retry, end to end: the first attempt's budget passes with nothing
        // counted; the second attempt's fresh name reaches the resolver — the redirection is proven on the retry:
        // no reinstall, no teardown, no degrade.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        var chosen = Ip("127.0.0.2");
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(chosen, IsMarkerAlias: false, ReuseAddress: false);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        var started = DateTime.UtcNow;
        engine.SystemDnsProbeSender = (name, ct) =>
            DateTime.UtcNow - started < TimeSpan.FromSeconds(3)
                ? Task.CompletedTask // the whole first attempt (2 s budget) is dropped
                : SendProbeAsync(chosen, LiveDnsPort(engine), name, ct);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { ObservationActive: true }, cts.Token, 30_000);

            var st = engine.DnsStatus!;
            Assert.Equal("doh", st.Mode);
            Assert.True(st.RedirectInstalled);
            Assert.True(st.ObservationActive);                       // proven on the retry
            Assert.Equal(1, platform.Count("dns-redirect"));         // installed once — the retry re-proved, never reinstalled
            Assert.Equal(0, platform.Count("teardown-dns-redirect"));
            Assert.Contains("system DNS redirected through the local DoH resolver", AppLog.Snapshot());
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Confirmed_Broken_Redirect_Comes_Down_After_The_Miss_Threshold()
    {
        // Spec #619 item 3's destructive half, scripted: the OS-path proof misses every attempt AND the
        // direct-to-resolver signature probe counts (the resolver is alive; dnsmasq is what is not forwarding):
        // past the threshold the redirection comes down and the session degrades with the layer word — exactly
        // the verdict the pre-#619 build reached on the FIRST miss, now earned by the hysteresis.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(Ip("127.0.0.2"), IsMarkerAlias: false, ReuseAddress: false);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        engine.SystemDnsProbeSender = (_, _) => Task.CompletedTask; // the OS path never reaches us…
        engine.DirectProbeSender = (ep, name, ct) => SendProbeAsync(ep.Address, LiveDnsPort(engine), name, ct); // …but the resolver's own bind counts it
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.DnsStatus is { DnsMode: "system", ObservationInertReason: { } why }
                && why.Contains("system DNS does not reach the session resolver", StringComparison.Ordinal), cts.Token, 30_000);

            var st = engine.DnsStatus!;
            Assert.False(st.RedirectInstalled);
            Assert.Equal(1, platform.Count("dns-redirect"));
            Assert.Equal(1, platform.Count("teardown-dns-redirect"));
            Assert.Contains("falls back to system DNS", AppLog.Snapshot());
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Failing_Proof_Leaves_The_Pool_Responsive() // spec #619 item 2
    {
        // The install/proof/teardown sequence runs on the engine's dedicated DNS-gate thread: while a failing
        // proof burns its budgets, thread-pool work still runs — the pre-#619 shape ran the whole sequence on
        // pool threads (Thread.Sleep polls, Wait/GetResult delays), and a starved pool froze the resolver's own
        // plumbing with it. Here the proof misses every attempt and the signature reads "stalled" (no teardown —
        // the keep path runs its full course) while pool work lands immediately.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(Ip("127.0.0.2"), IsMarkerAlias: false, ReuseAddress: false);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        engine.SystemDnsProbeSender = (_, _) => Task.CompletedTask;  // every proof misses — the sequence runs its full course
        engine.DirectProbeSender = (_, _, _) => Task.CompletedTask;  // the signature reads "stalled" — the keep path
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            // Wait for the redirection to install — the proof sequence (three 2 s budgets + 2 s delays) is now
            // burning its course on the gate thread: pool work must land RIGHT NOW.
            await WaitUntilAsync(() => engine.DnsStatus is { RedirectInstalled: true }, cts.Token, 15_000);
            var poolProbe = Task.Run(() => 42);
            Assert.Equal(42, await poolProbe.WaitAsync(TimeSpan.FromSeconds(2), cts.Token));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected, cts.Token, 30_000);
            Assert.True(engine.DnsStatus!.RedirectInstalled); // and the redirection survived the whole failing-proof course
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dns_Gate_Thread_Ends_With_Shutdown_And_Never_Before_It() // #619 F2
    {
        // The DNS-gate thread had no termination path — while(true) + Monitor.Wait with nothing signalling it, so
        // every engine that ever ran a gate item leaked a thread blocked forever. Shutdown() now pulses the queue
        // gate: the thread ends on the first drained-queue pass afterwards — never while the engine is live — and an
        // item that lands after the signal (the exit teardown's own DNS steps race it) restarts the thread, runs it,
        // and ends the same way. Here: a live doh session (the gate thread ran the install), then a bare Shutdown —
        // the teardown's removal still runs on the gate thread, and the thread ends with the engine.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.SocketMarkEscapes = false;
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { RedirectInstalled: true }, cts.Token, 15_000);
            Assert.Equal(1, DnsGateThreadStarted(engine)); // the gate thread is live while the engine is…

            engine.Shutdown(); // …no disconnect first: the exit teardown races the stop signal itself

            await WaitUntilAsync(() => platform.Count("teardown-dns-redirect") >= 1, cts.Token, 15_000); // the post-signal removal ran on the gate thread — restarted it if it had already ended
            await WaitUntilAsync(() => DnsGateThreadStarted(engine) == 0, cts.Token, 15_000); // …and the thread ended once the queue drained
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Entry_Expansion_Carries_The_Detected_Port() // spec #619 item 6
    {
        // The OpenWrt `system` expansion reads the operator's dnsmasq upstreams — https-dns-proxy's 127.0.0.1#5053
        // arrives WITH its port and expands to that endpoint (a hand-written entry would have been refused by the
        // grammar's loopback rule; the alias path builds the endpoint directly). A default-port entry keeps its
        // bare-address form, and the dnsmasq stub (:53 loopback) never arrives at all.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform
        {
            SystemDns = [new SystemDnsServer("127.0.0.1", "dnsmasq (uci)", 5053), new SystemDnsServer("213.87.74.21", "dnsmasq (uci)")],
        };
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler> { ["https://one.test/dns-query"] = new ScriptedProvider(_ => Ip("198.51.100.1")) };
        var engine = NewMultiEngine(platform, providers, _ => [Ip("203.0.113.53")]);
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["system"]));
            await WaitUntilAsync(() => engine.DnsStatus is { DnsProviders: ["127.0.0.1:5053", "213.87.74.21"] }, cts.Token, 15_000);
            Assert.DoesNotContain("127.0.0.1:53", engine.DnsStatus!.DnsProviders!); // the stub is never dialed
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mac_Override_Expands_The_System_Entry_From_The_Real_Servers_Never_Its_Own()
    {
        // Spec #322 AC3: the chain's `system` entry holds what the machine really resolves with — expanded from the
        // pre-override detection — and can never contain the loopback address the override points the system at.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform
        {
            SystemResolverOverride = true,
            SystemDns = [new SystemDnsServer("1.1.1.1", "Wi-Fi"), new SystemDnsServer("8.8.8.8", "Wi-Fi")],
        };
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler> { ["https://one.test/dns-query"] = new ScriptedProvider(_ => Ip("198.51.100.1")) };
        var engine = NewMultiEngine(platform, providers, _ => [Ip("203.0.113.53")]);
        var chosen = Ip("127.0.0.2"); // the loopback alias this host really binds (MacResolverBindTests' own surface is the ladder)
        engine.ResolverBindSelector = _ => new Core.Net.WinResolverBind.Selection(chosen, IsMarkerAlias: false, ReuseAddress: false);
        engine.SystemDnsProbeSender = (name, ct) => SendProbeAsync(chosen, LiveDnsPort(engine), name, ct);
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["https://one.test/dns-query", "system"]));
            await WaitUntilAsync(() => engine.DnsStatus is { ObservationActive: true, DnsProviders: ["https://one.test/dns-query", "1.1.1.1", "8.8.8.8"] }, cts.Token, 15_000);

            Assert.Equal(1, platform.SystemDnsCalls); // one snapshot per connect — the expansion never re-reads the live (overridden) answer
            Assert.DoesNotContain(chosen.ToString(), engine.DnsStatus!.DnsProviders!); // the chain never dials the resolver it expands into
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mac_Ladder_With_Loopback_Held_Moves_The_Resolver_And_The_System_Dns_To_The_Next_Alias()
    {
        // Spec #322 AC6 (first half): with 127.0.0.1:<port> held, the real MacResolverBind ladder takes 127.0.0.2 — the
        // resolver binds there and the platform's override points the system at it. A test port keeps the suite off :53.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var blocker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // a local DNS service squatting plain loopback
        var port = ((IPEndPoint)blocker.Client.LocalEndPoint!).Port;
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _, resolverBindPort: port);
        engine.ExitRouting = new RoutePolicy([new RouteRule("r1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail")], null);
        var moved = Ip("127.0.0.2");
        engine.SystemDnsProbeSender = (name, ct) => SendProbeAsync(moved, port, name, ct);
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.DnsStatus is { Mode: "doh", ObservationActive: true }, cts.Token, 15_000);

            Assert.Equal(moved.ToString(), engine.DnsStatus!.BindAddress);                // the ladder skipped the held address
            Assert.Contains(platform.RedirectServerAddresses(), a => moved.Equals(a));     // and the system DNS points at the alias
            Assert.DoesNotContain(platform.RedirectServerAddresses(), a => IPAddress.Loopback.Equals(a));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Mac_Ladder_With_Every_Alias_Held_Changes_No_Dns_And_Degrades_With_The_Named_Reason()
    {
        // Spec #322 AC6 (second half): the ladder reports every candidate taken, so there is no loopback address left to
        // point the system at. The session must NOT install an override it cannot prove — no DNS is changed — and the
        // degrade quotes the ladder's own word. (The ladder's nine-attempt throw itself is MacResolverBindTests'; this pins
        // the ENGINE's contract on it, with the selector seam, so no test here depends on this host's loopback aliases.)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        using var blocker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // the held port the ladder reports as taken on every alias
        var port = ((IPEndPoint)blocker.Client.LocalEndPoint!).Port;
        var platform = new RecordingPlatform { SystemResolverOverride = true };
        var engine = NewEngine(platform, TempFile(), out _, resolverBindPort: port);
        engine.ResolverBindSelector = _ => throw new Exception($"loopback :{port} is taken on every alias — tried: 127.0.0.1:{port} (in use); 127.0.0.2:{port} (in use)");
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => AppLog.Snapshot().Contains($"loopback :{port} is taken on every alias", StringComparison.Ordinal), cts.Token, 20_000);

            Assert.Equal(0, platform.Count("dns-redirect")); // nothing was pointed at a resolver that cannot exist
            var log = AppLog.Snapshot();
            Assert.Contains("taken on every alias", log);   // the named reason
            Assert.Contains("falls back to system DNS", log);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Busy_Resolver_Port_Degrades_The_Session_To_System()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        using var blocker = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); // the Windows shape: a local DNS service squats the resolver's port (:53 there)
        var busyPort = ((IPEndPoint)blocker.Client.LocalEndPoint!).Port;
        var engine = NewEngine(platform, TempFile(), out _, resolverBindPort: busyPort);
        engine.SocketMarkEscapes = false;
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding)); // the connect itself never fails on DNS
            // The degrade drops the provider routes — observable only AFTER the resolver bind failed (the bind runs first).
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && platform.Count("remove-direct 203.0.113.53") == 1, cts.Token, 15_000);
            Assert.Null(engine.DnsStatus); // no resolver ever came up — the port stayed busy (the system-mode rebuild binds it too)
            Assert.Equal(0, platform.Count("dns-redirect")); // nothing was pointed at a dead resolver
            var log = AppLog.Snapshot(); // the criterion's "log line explaining why": unique on this test's port
            Assert.Contains($"could not bind 127.0.0.1:{busyPort}", log);
            Assert.Contains("falls back to system DNS", log);
            await engine.DisconnectAsync(); // the tunnel itself stayed up — DNS degraded, the session did not
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Doh_Answers_Feed_Observation_When_A_Domain_Row_Is_Stored()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var dir = Path.Combine(Path.GetTempPath(), $"idnet-dnsmodes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var settings = new RoutingSettings(Path.Combine(dir, "routing.json"));
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        try
        {
            // #353: an enabled domain row IS the observation wish — no flag to flip; the DoH resolver records from
            // the first answer and the count rides the status (the list surface is retired).
            Assert.Null(settings.MergeRules([new RoutingSettings.RuleRecord("d1", "domain", "^captured[.]", "block", Enabled: true)], false, null));
            engine.ExitRouting = settings.Policy;
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);
            Assert.True(engine.DnsStatus!.ObservationActive); // the stored row arms the session

            var port = engine.DnsStatus!.Port;
            await QueryAsync(port, "captured.example");
            await WaitUntilAsync(() => engine.DnsStatus!.CapturedDomainCount >= 1, cts.Token);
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

    [Fact(Timeout = TestTimeouts.DefaultMs)]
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
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh", RedirectInstalled: true }, cts.Token, 15_000);

            // The chosen address flowed through to SetupDnsRedirect (the override points adapters at it)
            var addresses = platform.RedirectServerAddresses();
            Assert.Contains(addresses, a => marker.Equals(a));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Resolver_Bind_Selection_Failure_Degrades_Doh_To_System()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        // Script the bind-fallback chain to throw — simulates :53 being completely unavailable (every candidate exhausted).
        // The doh-mode session must degrade to system, exactly like a busy resolver bind port does.
        engine.ResolverBindSelector = _ => throw new Exception("loopback port 53 is unavailable to the local resolver — tried: 127.0.0.1:53 plain bind (address in use); 127.0.0.1:53 SO_REUSEADDR (refused); 127.0.0.54:53 alias add failed (access denied)");
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "system" }, cts.Token, 15_000);
            Assert.Equal("zone-only", engine.DnsStatus!.Mode);
            Assert.False(engine.DnsStatus.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect")); // nothing was pointed at a dead resolver
            var log = AppLog.Snapshot();
            Assert.Contains("falls back to system DNS", log);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- multi-provider (plan dns-doh-failover-cache) ------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Dead_Provider_Host_At_Connect_Is_Dropped_The_Session_Lives_On_The_Survivors()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var one = new ScriptedProvider(_ => Ip("198.51.100.1"));
        var two = new ScriptedProvider(_ => Ip("198.51.100.2"));
        var three = new ScriptedProvider(_ => Ip("198.51.100.3"));
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler>
        {
            ["https://one.test/dns-query"] = one,
            ["https://two.test/dns-query"] = two,
            ["https://three.test/dns-query"] = three,
        };
        var engine = NewMultiEngine(platform, providers,
            host => host == "one.test" ? throw new SocketException((int)SocketError.HostNotFound) : [Ip("203.0.113.53")]);
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["https://one.test/dns-query", "https://two.test/dns-query", "https://three.test/dns-query"]));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh" }, cts.Token, 15_000);
            var st = engine.DnsStatus!;
            // The dead host dropped from the live list — the session connected on the survivors, in order.
            Assert.Equal(["https://two.test/dns-query", "https://three.test/dns-query"], st.DnsProviders);
            Assert.Equal(2, st.DnsPinned!.Count);
            Assert.Contains("could not pre-resolve the DoH provider one.test", AppLog.Snapshot());
            Assert.Equal(0, one.Requests); // dropped before a client for it was ever built
            // A foreign query rides the first SURVIVING provider — 1 is absent from the list entirely.
            var (rcode, answers) = await QueryAsync(st.Port, "foreign.example");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(Ip("198.51.100.2"), Assert.Single(answers).A);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Provider_Routes_Cover_Every_Provider_And_Follow_Only_Their_Owner()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var one = new ScriptedProvider(name => name == "one.test" ? Ip("192.0.2.1") : Ip("198.51.100.1")); // its re-pin returns the SAME ip — nothing moves
        var two = new ScriptedProvider(name => name == "two.test" ? Ip("198.51.100.9") : Ip("198.51.100.2"));
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler>
        {
            ["https://one.test/dns-query"] = one,
            ["https://two.test/dns-query"] = two,
        };
        var engine = NewMultiEngine(platform, providers,
            host => host == "one.test" ? [Ip("192.0.2.1")] : [Ip("192.0.2.2")], repin: TimeSpan.FromMilliseconds(200));
        engine.SocketMarkEscapes = false; // the macOS/Windows shape: a direct route per provider IP
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["https://one.test/dns-query", "https://two.test/dns-query"]));
            await WaitUntilAsync(() => platform.Count("add-direct 192.0.2.1") == 1 && platform.Count("add-direct 192.0.2.2") == 1, cts.Token, 15_000);
            Assert.Equal(2, engine.DohProviderAddresses.Count); // the guard union covers EVERY provider's pins

            // Provider 2 re-pins over its own working dial; provider 1's route stays untouched.
            await WaitUntilAsync(() => platform.Count("add-direct 198.51.100.9") == 1 && platform.Count("remove-direct 192.0.2.2") == 1, cts.Token, 15_000);
            Assert.Equal(0, platform.Count("remove-direct 192.0.2.1"));
            Assert.Contains("192.0.2.1", engine.DohProviderAddresses); // string-typed like the guard feeds it
            Assert.Contains("198.51.100.9", engine.DohProviderAddresses);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task All_Provider_Hosts_Dead_At_Connect_Degrades_To_System()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var one = new ScriptedProvider(_ => Ip("198.51.100.1"));
        var two = new ScriptedProvider(_ => Ip("198.51.100.2"));
        var three = new ScriptedProvider(_ => Ip("198.51.100.3"));
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler>
        {
            ["https://one.test/dns-query"] = one,
            ["https://two.test/dns-query"] = two,
            ["https://three.test/dns-query"] = three,
        };
        var engine = NewMultiEngine(platform, providers, _ => throw new SocketException((int)SocketError.HostNotFound));
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["https://one.test/dns-query", "https://two.test/dns-query", "https://three.test/dns-query"]));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "system" }, cts.Token, 15_000);
            var st = engine.DnsStatus!;
            Assert.Equal("zone-only", st.Mode);
            Assert.Null(st.DnsProviders);
            Assert.False(st.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect")); // nothing pointed at a resolver that cannot forward
            var log = AppLog.Snapshot();
            Assert.Contains("dropped from this session's provider list", log); // one line per dead host
            Assert.Contains("no DoH provider survived pre-resolution — this session falls back to system DNS", log);
            Assert.Equal(0, one.Requests + two.Requests + three.Requests);
            var (rcode, _) = await QueryAsync(st.Port, "foreign.example");
            Assert.Equal(DnsWire.RcodeRefused, rcode); // a zone-only resolver refuses — never a plaintext forward
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- one-shot platform (plan degrade-system-dns-at-establish #137) -----------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Degraded_Dns_Mode_Reaches_The_One_Shot_Establish()
    {
        // AC1 (#137): the engine degrades BEFORE announcing, so the fake one-shot platform's Establish bakes the
        // system shape — a real Android Establish could not build a carrier or a responder from what it is given.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform();
        var engine = NewEngine(platform, TempFile(), out _);
        engine.ProviderHostResolver = _ => throw new SocketException((int)SocketError.HostNotFound); // every provider host is dead
        try
        {
            Assert.Null(Connect(engine, fx, ClientDnsMode.DnsForwarding));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            var established = platform.Established!;
            Assert.Equal(ClientDnsMode.System, established.Mode); // the degrade is visible where the kernel bakes
            Assert.Empty(established.Providers);                  // nothing left to point a responder at
            Assert.Equal(0, platform.Redirects);                  // and the redirection never ran either
            Assert.Contains(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Warn
                && e.Message.Contains("no DoH provider survived pre-resolution — this session falls back to system DNS"));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task One_Shot_Establish_Bakes_The_Engine_Survivors()
    {
        // One source of survivors/pins (#137): the announced payload IS the engine's survivor list with its
        // connect-time pins — the one-shot platform bakes exactly that, in order; the dead host is absent, not
        // parked with an empty pin set (the divergent policy this issue removed).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform();
        var one = new ScriptedProvider(_ => Ip("198.51.100.1"));
        var two = new ScriptedProvider(_ => Ip("198.51.100.2"));
        var three = new ScriptedProvider(_ => Ip("198.51.100.3"));
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler>
        {
            ["https://one.test/dns-query"] = one,
            ["https://two.test/dns-query"] = two,
            ["https://three.test/dns-query"] = three,
        };
        var engine = NewMultiEngine(platform, providers,
            host => host == "one.test" ? throw new SocketException((int)SocketError.HostNotFound) : [Ip("203.0.113.53")]);
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["https://one.test/dns-query", "https://two.test/dns-query", "https://three.test/dns-query"]));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            var established = platform.Established!;
            Assert.Equal(ClientDnsMode.DnsForwarding, established.Mode); // survivors exist — the session stays forwarding
            Assert.Equal(["https://two.test/dns-query", "https://three.test/dns-query"], established.Providers.Select(p => p.Entry));
            Assert.All(established.Providers, p =>
            {
                Assert.NotNull(p.Pins);
                Assert.Equal([Ip("203.0.113.53")], p.Pins!); // the engine's connect-time pins rode along — no second resolution
            });

            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "dns-forwarding" }, cts.Token, 15_000); // no degrade — the session lives on the survivors
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- the `system` alias (plan system-dns #167) --------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Alias_Expands_In_Place_To_Detected_Plain_Servers()
    {
        // The alias rides the ordinary plain path — dialed by number, order-preserving: the survivors the session
        // settles on and the one-shot platform bakes are the detected servers in place of the alias, then the rest of the chain.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform { SystemDns = [new SystemDnsServer("192.168.1.1", "Wi-Fi"), new SystemDnsServer("8.8.8.8", "Wi-Fi")] };
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(),
            _ => throw new InvalidOperationException("plain entries are dialed by number — no hostname resolution anywhere"));
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["system", "1.1.1.1"]));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            var established = platform.Established!;
            Assert.Equal(ClientDnsMode.DnsForwarding, established.Mode); // survivors exist — no degrade
            Assert.Equal(["192.168.1.1", "8.8.8.8", "1.1.1.1"], established.Providers.Select(p => p.Entry)); // expansion in place, chain order kept
            Assert.All(established.Providers, p => Assert.NotNull(p.Endpoint)); // every one rides the dial-by-number path
            Assert.Equal(Ip("192.168.1.1"), established.Providers[0].Endpoint!.Address); // :53 implied — the text names the endpoint
            Assert.Equal(53, established.Providers[0].Endpoint!.Port);
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsProviders: ["192.168.1.1", "8.8.8.8", "1.1.1.1"] }, cts.Token, 15_000);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Alias_Dedupes_Against_Hand_Written_Plain_Servers()
    {
        // One address, one dial: the expansion collapses against the chain exactly like hand-written entries —
        // duplicate to the FIRST occurrence, and the trailing hand-written `1.1.1.1` gives its turn away to the alias's.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform { SystemDns = [new SystemDnsServer("1.1.1.1", "Ethernet"), new SystemDnsServer("9.9.9.9", "Ethernet")] };
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(), _ => throw new InvalidOperationException());
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["8.8.8.8", "system", "1.1.1.1"]));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            Assert.Equal(["8.8.8.8", "1.1.1.1", "9.9.9.9"], platform.Established!.Providers.Select(p => p.Entry));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Alias_Without_Detection_Drops_Beside_A_Live_Entry()
    {
        // Undetectable system DNS (the seam's honest empty list): the alias alone drops, the chain lives on its
        // hand-written server — one dead entry must not sink the session, the rule every entry already obeys.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform(); // SystemDns default: detects nothing
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(), _ => throw new InvalidOperationException());
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["system", "1.1.1.1"]));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            Assert.Equal(ClientDnsMode.DnsForwarding, platform.Established!.Mode);
            Assert.Equal(["1.1.1.1"], platform.Established.Providers.Select(p => p.Entry));
            Assert.Contains(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Warn && e.Message.Contains("system DNS could not be detected"));
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sole_Undetectable_System_Alias_Degrades_The_Session()
    {
        // A chain of nothing else leaves zero survivors — the existing degrade path, unchanged: the session connects
        // on system DNS (the irony is exactly the point: the machine's own servers, just not one we can name).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform();
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(), _ => throw new InvalidOperationException());
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["system"]));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            Assert.Equal(ClientDnsMode.System, platform.Established!.Mode);
            Assert.Empty(platform.Established.Providers);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Sole_System_Alias_With_Detection_Forwards_Through_The_Detected_Servers() // #352
    {
        // The FIXED egress (#352): every non-exit session connects with the system-only chain — the session's
        // forwarders ARE this machine's detected servers, in place, dialed by number. This is the exact shape
        // DesktopApp passes for every profile now; the mechanism itself is #167's alias expansion.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform { SystemDns = [new SystemDnsServer("192.168.1.1", "Wi-Fi"), new SystemDnsServer("8.8.8.8", "Wi-Fi")] };
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(),
            _ => throw new InvalidOperationException("plain entries are dialed by number — no hostname resolution anywhere"));
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["system"])); // the fixed chain — nothing else
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            var established = platform.Established!;
            Assert.Equal(ClientDnsMode.DnsForwarding, established.Mode); // survivors exist — no degrade
            Assert.Equal(["192.168.1.1", "8.8.8.8"], established.Providers.Select(p => p.Entry)); // the detected servers, in place
            Assert.All(established.Providers, p => Assert.NotNull(p.Endpoint)); // every one rides the dial-by-number path
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsProviders: ["192.168.1.1", "8.8.8.8"] }, cts.Token, 15_000);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task System_Detection_Runs_Once_Per_Connect()
    {
        // One snapshot per connect: a second alias in the chain re-expands the SAME list and dedupe leaves no second dial.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform { SystemDns = [new SystemDnsServer("1.1.1.1", "Wi-Fi")] };
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(), _ => throw new InvalidOperationException());
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["system", "system"]));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            Assert.Equal(["1.1.1.1"], platform.Established!.Providers.Select(p => p.Entry));
            Assert.Equal(1, platform.SystemDnsCalls); // asked once, not once per alias
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Chain_Without_The_Alias_Never_Ask_The_Platform()
    {
        // Detection is lazy: no `system` in the chain — the platform seam stays untouched.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new OneShotPlatform { SystemDns = [new SystemDnsServer("1.1.1.1", "Wi-Fi")] };
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(), _ => [Ip("203.0.113.53")]);
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["1.1.1.1", "google"]));
            await WaitUntilAsync(() => platform.Established is not null, cts.Token, 15_000);
            Assert.Equal(0, platform.SystemDnsCalls);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Empty_Provider_Chain_At_Connect_Degrades_To_System()
    {
        // #138: an explicitly saved empty chain is a configured choice — zero providers, no silent cloudflare.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = NewMultiEngine(platform, new Dictionary<string, System.Net.Http.HttpMessageHandler>(),
            _ => throw new InvalidOperationException("an empty chain pre-resolves nothing"));
        try
        {
            Assert.Null(ConnectMulti(engine, fx, []));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { DnsMode: "system" }, cts.Token, 15_000);
            var st = engine.DnsStatus!;
            Assert.Equal("zone-only", st.Mode); // the session ended in system mode exactly like the all-dead case
            Assert.Null(st.DnsProviders);
            Assert.False(st.RedirectInstalled);
            Assert.Equal(0, platform.Count("dns-redirect")); // nothing pointed at a resolver that cannot forward
            Assert.Empty(engine.DohProviderAddresses); // no DoH pinning happened — no provider host was ever resolved
            Assert.Contains("no DoH provider survived pre-resolution — this session falls back to system DNS", AppLog.Snapshot());
            var (rcode, _) = await QueryAsync(st.Port, "foreign.example");
            Assert.Equal(DnsWire.RcodeRefused, rcode); // a zone-only resolver refuses — never a plaintext forward
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Null_Provider_Chain_At_Connect_Pins_The_Default_Chain()
    {
        // #138: a never-configured (null) list reads DohProviders.DefaultProviders — the cloudflare, google, adguard chain.
        // (#352: this is the engine's defensive default now — RoutingSettings.DnsProviders answers the fixed ["system"]
        // projection and never the unset shape, so only a directly-built ConnectParams reaches this path.)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var one = new ScriptedProvider(_ => Ip("198.51.100.1"));
        var two = new ScriptedProvider(_ => Ip("198.51.100.2"));
        var three = new ScriptedProvider(_ => Ip("198.51.100.3"));
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler>
        {
            [DohProviders.CloudflareUrl] = one,
            [DohProviders.GoogleUrl] = two,
            [DohProviders.AdGuardUnfilteredUrl] = three,
        };
        var engine = NewMultiEngine(platform, providers, _ => [Ip("203.0.113.53")]);
        try
        {
            Assert.Null(ConnectMulti(engine, fx, null));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh" }, cts.Token, 15_000);
            var st = engine.DnsStatus!;
            Assert.Equal([DohProviders.CloudflareUrl, DohProviders.GoogleUrl, DohProviders.AdGuardUnfilteredUrl], st.DnsProviders);
            Assert.Equal(3, st.DnsPinned!.Count);
            // A foreign query rides the FIRST chain entry — cloudflare answered, the rest stay untouched.
            var (rcode, answers) = await QueryAsync(st.Port, "foreign.example");
            Assert.Equal(DnsWire.RcodeNoError, rcode);
            Assert.Equal(Ip("198.51.100.1"), Assert.Single(answers).A);
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Repin_Moves_The_Healthy_Provider_And_Keeps_The_Dead_Ones_Last_Good_Pin()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var one = new ScriptedProvider(_ => null); // dead dial: NOERROR/NODATA for everything it is asked
        var two = new ScriptedProvider(name => name == "two.test" ? Ip("198.51.100.9") : name == "one.test" ? null : Ip("198.51.100.77"));
        var providers = new Dictionary<string, System.Net.Http.HttpMessageHandler>
        {
            ["https://one.test/dns-query"] = one,
            ["https://two.test/dns-query"] = two,
        };
        var engine = NewMultiEngine(platform, providers, _ => [Ip("203.0.113.53")], repin: TimeSpan.FromMilliseconds(200));
        try
        {
            Assert.Null(ConnectMulti(engine, fx, ["https://one.test/dns-query", "https://two.test/dns-query"]));
            await WaitUntilAsync(() => engine.State == TunnelState.Connected && engine.DnsStatus is { Mode: "doh" }, cts.Token, 15_000);
            // Provider 2's host re-pins to the answer its own dial returns; provider 1 stays on its connect-time pin
            // (NODATA through itself AND through provider 2's working DoH).
            await WaitUntilAsync(() => engine.DnsStatus is { DnsPinned: [["203.0.113.53"], ["198.51.100.9"]] }, cts.Token, 15_000);
            Assert.Contains("one.test", two.QueriedNames); // the dead host was retried through the working provider
            Assert.Contains("re-pin got no answer for one.test — keeping 203.0.113.53", AppLog.Snapshot());
            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private static Engine NewEngine(IClientPlatform platform, string routesState, out FakeProvider handler, int resolverBindPort = 0)
    {
        var provider = new FakeProvider();
        handler = provider;
        var engine = TestClientApp.CreateEngine(platform, resolverBindPort);
        engine.DohProviderRoutesStatePath = routesState;
        engine.LocalExitStatePath = TempFile(); // never the real client state dir
        engine.ProviderHostResolver = _ => [Ip("203.0.113.53")];
        engine.DohClientFactory = (url, pins, diag) => new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, provider, pinnedAddresses: pins);
        return engine;
    }

    private static Engine NewMultiEngine(IClientPlatform platform, IReadOnlyDictionary<string, System.Net.Http.HttpMessageHandler> providers,
        Func<string, IReadOnlyList<IPAddress>> resolver, TimeSpan? repin = null)
    {
        // plan dns-doh-failover-cache: the multi-provider shape of NewEngine — one scripted endpoint per provider URL.
        var engine = TestClientApp.CreateEngine(platform);
        engine.DohProviderRoutesStatePath = TempFile();
        engine.LocalExitStatePath = TempFile();
        engine.ProviderHostResolver = resolver;
        engine.DohClientFactory = (url, pins, diag) => new DohClient(url, TimeSpan.FromSeconds(2), 0, false, diag, providers[url], pinnedAddresses: pins);
        engine.DohRepinInterval = repin ?? TimeSpan.FromHours(1);
        return engine;
    }

    private static string? ConnectMulti(Engine engine, MeshServerFixture fx, IReadOnlyList<string>? providers) // null = never-configured chain (#138)
    {
        var (cfg, _) = fx.Mint(name: "dns-multi");
        return engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, "dns-multi",
            DnsMode: ClientDnsMode.DnsForwarding, DohProviders: providers));
    }

    /// <summary>Scripted DoH endpoint (plan dns-doh-failover-cache): every A query is answered with the rule's IP —
    /// null means NOERROR/NODATA. Records every name it was asked about.</summary>
    private sealed class ScriptedProvider(Func<string, IPAddress?> answer) : System.Net.Http.HttpMessageHandler
    {
        private readonly List<string> _names = [];
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public IReadOnlyList<string> QueriedNames { get { lock (_names) { return [.. _names]; } } }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            var query = await request.Content!.ReadAsByteArrayAsync(ct); // the handler seam carries the raw DNS message as the body
            if (!DnsWire.TryParseQuery(query, out var id, out var name, out var qtype, out var rd))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }

            lock (_names)
            {
                _names.Add(name);
            }

            var ip = answer(name);
            var body = ip is null
                ? DnsWire.BuildAnswerResponse(query, DnsWire.RcodeNoError, [])
                : DnsWire.BuildResponse(id, name, qtype, DnsWire.RcodeNoError, rd, 60, ip);
            var msg = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
            msg.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message");
            return msg;
        }
    }

    private static string? Connect(Engine engine, MeshServerFixture fx, ClientDnsMode mode, string? deviceName = null) // plan resolver-self-name-nxdomain: an explicit DeviceName registers under it (RegisteredName), so the test can query its own name deterministically instead of the OS hostname
    {
        var (cfg, _) = fx.Mint(name: deviceName ?? $"dns-{mode}".ToLowerInvariant());
        return engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort, Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, deviceName,
            DnsMode: mode, DohProviders: ["cloudflare"])); // plan full-tunnel-app-domain-rules: rules/observation apply in every full-tunnel session
    }

    private static IPAddress Ip(string s) => IPAddress.Parse(s);

    /// <summary>The live resolver's actual bound port (the engine requests 0 = OS-assigned by default).</summary>
    private static int LiveDnsPort(Engine engine) =>
        engine.LocalResolverPort ?? throw new InvalidOperationException("the resolver is not live");

    /// <summary>The engine's private DNS-gate thread state (#619 F2): 1 from the first DNS-gate item until the
    /// thread ends on a requested shutdown — the observable shape of "the gate thread is live / has ended".</summary>
    private static int DnsGateThreadStarted(Engine engine) =>
        (int)typeof(Engine).GetField("_dnsGateThreadStarted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(engine)!;

    private static string TempFile() => Path.Combine(TestTempDir.Create("dnsmodes"), "dnsmodes.json");

    /// <summary>Spec #617: the old hand-rolled sampling loop now rides the shared <see cref="Wait"/> helper —
    /// the magic-ms deadline becomes a <see cref="TimingBudget.Beat"/> ratio of the 20 ms sampling beat.
    /// Cancellation still surfaces as <see cref="OperationCanceledException"/>, the deadline as <see cref="TimeoutException"/>.</summary>
    private static Task WaitUntilAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 5_000)
        => Wait.UntilAsync(condition, TimingBudget.Beat((timeoutMs + Wait.PollMs - 1) / Wait.PollMs), ct);

    /// <summary>The macOS system-path proof's scripted sender (spec #322): the OS resolver would put the name on the wire —
    /// here the query goes straight to the resolver the engine bound, so the engine's own counter check is the proof.</summary>
    private static async Task SendProbeAsync(IPAddress bind, int port, string name, CancellationToken ct)
    {
        using var udp = new UdpClient();
        await udp.SendAsync(DnsWire.BuildQuery((ushort)Random.Shared.Next(1, ushort.MaxValue), name, DnsWire.TypeA), new IPEndPoint(bind, port), ct);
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
        /// <summary>The message <see cref="SetupDnsRedirect"/> throws while <see cref="FailRedirect"/> is set — tests script
        /// task 01's layer wording here (spec #312).</summary>
        public string RedirectFailure = "scripted redirect failure";

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log($"configure-interface {ip}");

        /// <summary>Spec #322: the platform's redirect is a SYSTEM-resolver override (macOS), so the engine must bind at the
        /// ladder's pick and prove the install through the system resolver. Off by default — every other test keeps the
        /// install-as-proof / #312 behaviour.</summary>
        public bool SystemResolverOverride;

        public bool DnsRedirectUsesSystemResolver => SystemResolverOverride;

        /// <summary>The machine's DNS as this fake reports it (the `system` alias expansion, spec #322 AC3).</summary>
        public IReadOnlyList<SystemDnsServer> SystemDns { get; set; } = [];
        public int SystemDnsCalls;

        public IReadOnlyList<SystemDnsServer> DetectSystemDns()
        {
            Interlocked.Increment(ref SystemDnsCalls);
            return SystemDns;
        }
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        private readonly List<int> _redirectPorts = [];
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null)
        {
            if (FailRedirect)
            {
                throw new Exception(RedirectFailure);
            }

            lock (_gate)
            {
                _calls.Add($"dns-redirect :{localPort}{(serverAddress is null ? "" : $" @{serverAddress}")}");
                _redirectPorts.Add(localPort);
            }
        }
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) => Log("setup-local-exit-base");
        public void InstallGlobalTunnelDefault() => Log("install-global");
        public void RemoveGlobalTunnelDefault() => Log("remove-global");
        public void AddDirectRoute(IPAddress d) { if (FailAdds) { throw new Exception("scripted"); } Log($"add-direct {d}"); }
        public void AddTunnelRoute(IPAddress d) { if (FailAdds) { throw new Exception("scripted"); } Log($"add-tunnel {d}"); }
        public void RemoveDirectRoute(IPAddress d) => Log($"remove-direct {d}");
        public void RemoveTunnelRoute(IPAddress d) => Log($"remove-tunnel {d}");
        public void AddTunnelPrefixRoute(string cidr) { } // issue #622 seam stub — the DoH-provider route tests never reach it
        public void RemoveTunnelPrefixRoute(string cidr) { }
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

        /// <summary>The localPort values passed to SetupDnsRedirect — the actual resolver port the platform was pointed at.</summary>
        public IReadOnlyList<int> RedirectPorts()
        {
            lock (_gate)
            {
                return [.. _redirectPorts];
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

    /// <summary>An Android-shaped one-shot fake (plan degrade-system-dns-at-establish #137): the announce is the ONLY
    /// source of the session shape and "Establish" (ConfigureInterface) bakes exactly what the announce carried —
    /// mirrors <c>AndroidPlatform._announced</c> + <c>Establish</c>, so a test asserts what the kernel step sees.</summary>
    private sealed class OneShotPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private ConnectParams? _announced;
        private IReadOnlyList<DnsForwarder.Provider>? _announcedProviders;

        public sealed record EstablishedShape(ClientDnsMode Mode, IReadOnlyList<DnsForwarder.Provider> Providers);

        /// <summary>What the last Establish baked — null until the engine reaches ConfigureInterface.</summary>
        public EstablishedShape? Established { get; private set; }

        public int Redirects;

        /// <summary>Plan system-dns #167: what the `system` alias expands to on this fake, and how often the engine asked.</summary>
        public IReadOnlyList<SystemDnsServer> SystemDns { get; set; } = [];
        public int SystemDnsCalls;

        public string Name => "one-shot";

        public IReadOnlyList<SystemDnsServer> DetectSystemDns()
        {
            Interlocked.Increment(ref SystemDnsCalls);
            return SystemDns;
        }

        public void AnnounceConnect(ConnectParams p, IReadOnlyList<DnsForwarder.Provider>? dohProviders = null,
            Action<string, IReadOnlyList<IPAddress>, int>? onObservedAnswer = null)
        {
            lock (_gate)
            {
                _announced = p;
                _announcedProviders = dohProviders;
            }
        }

        public ITun CreateTun() => LoopbackTun.CreatePair().A;

        public void ConfigureInterface(string iface, IPAddress ip, string subnet)
        {
            lock (_gate)
            {
                Established = new EstablishedShape(_announced!.DnsMode, _announcedProviders ?? []); // Establish refuses without an announce — same as the real platform
            }
        }

        public void SetupFullTunnel(TunnelRouting r) { }
        public void TeardownFullTunnel(TunnelRouting r) { }
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Interlocked.Increment(ref Redirects);
        public void TeardownDnsRedirect() { }
        public string? LocalExitUnsupported => null;
        public void SetupLocalExitBase(TunnelRouting r) { }
        public void InstallGlobalTunnelDefault() { }
        public void RemoveGlobalTunnelDefault() { }
        public void AddDirectRoute(IPAddress d) { }
        public void AddTunnelRoute(IPAddress d) { }
        public void RemoveDirectRoute(IPAddress d) { }
        public void RemoveTunnelRoute(IPAddress d) { }
        public void AddTunnelPrefixRoute(string cidr) { } // issue #622 seam stub — never reached
        public void RemoveTunnelPrefixRoute(string cidr) { }
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);
    }
}
