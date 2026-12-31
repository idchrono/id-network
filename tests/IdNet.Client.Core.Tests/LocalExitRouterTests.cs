using System.Net;
using IdNet.Client.Platform;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan local-exit-node: the per-destination route manager's decision logic — mode selection from the EFFECTIVE
/// default (the runtime pick over the FROZEN connect target, #347: a policy hot-reload moves the rows, never the default
/// slot), first-rule-match carving in both modes, real-pick suppression with a live mode switch back to full tunnel, delta
/// application that retries failed adds on the next change, and the crash-recovery state file. A recording platform stands
/// in for the kernel — no route command ever runs.</summary>
public sealed class LocalExitRouterTests : IDisposable
{
    private static readonly IPAddress RuIp = IPAddress.Parse("198.51.100.7");   // example.ru → local rule
    private static readonly IPAddress MailIp = IPAddress.Parse("203.0.113.42");  // mail.example.com → real-node rule

    /// <summary>Records every kernel-touching call; can be told to fail adds for chosen IPs (once, or always).
    /// #645: the router's installs run on its DEDICATED route-install thread — the call list is locked so the test
    /// thread can poll it while a pass runs, and the add paths count the installs that ran on a pool thread (the
    /// starvation flood test's pin: zero — every install rides the dedicated thread).</summary>
    private sealed class FakePlatform : IClientPlatform
    {
        private readonly object _callsGate = new();
        private readonly List<string> _calls = [];
        private int _poolThreadInstalls;
        public HashSet<IPAddress>? FailAddsFor; // ips whose Add* throws while set — removed after one attempt (the retry path)

        /// <summary>#645 starvation test: every add attempt waits on this gate first (held) — the in-flight window
        /// the test posts its pool probe into, then releases. Null = installs run straight through.</summary>
        public ManualResetEventSlim? InstallGate;

        /// <summary>Add attempts started (Interlocked — parked ones included): "an install is genuinely in flight".</summary>
        public int InstallAttempts;

        /// <summary>Every recorded call, in order — a fresh snapshot per read, safe to enumerate off the install thread.</summary>
        public List<string> Calls { get { lock (_callsGate) { return [.. _calls]; } } }

        /// <summary>How many install attempts ran on a THREAD-POOL thread — #645's pin: zero.</summary>
        public int PoolThreadInstalls => Volatile.Read(ref _poolThreadInstalls);

        private void Log(string what, IPAddress? ip = null)
        {
            var entry = ip is null ? what : $"{what} {ip}";
            lock (_callsGate) { _calls.Add(entry); }
        }

        /// <summary>Every add path rides through here: counts the attempt, pins the thread it ran on (#645), and
        /// parks on the test's gate while the starvation test holds the install in flight.</summary>
        private void NoteInstall()
        {
            Interlocked.Increment(ref InstallAttempts);
            if (Thread.CurrentThread.IsThreadPoolThread) { Interlocked.Increment(ref _poolThreadInstalls); }
            InstallGate?.Wait();
        }

        public string Name => "fake";
        public ITun CreateTun() => throw new NotSupportedException(); // this test never connects a tunnel — only the routing surface matters
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => Log("configure", ip);
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) { } // best-effort by contract — the router never calls it (the engine does)
        public string? ExitNodeUnsupported => "fake";
        public void SetupExitNodeNat() => throw new NotSupportedException();

        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log("dns-redirect"); // unused by the router — present for the interface
        public void TeardownDnsRedirect() { }

        public string? LocalExitUnsupported => null; // the whole point: this fake CAN do per-destination routing
        public void SetupLocalExitBase(TunnelRouting r) => Log("setup-local-exit-base");
        public void InstallGlobalTunnelDefault() => Log("install-global-default");
        public void RemoveGlobalTunnelDefault() => Log("remove-global-default");

        private bool ShouldFail(IPAddress ip, string what)
        {
            if (FailAddsFor is null || !FailAddsFor.Contains(ip))
            {
                return false;
            }

            FailAddsFor.Remove(ip); // one failed attempt per IP — the next change retries clean
            Log($"{what}-FAILED", ip);
            throw new Exception($"simulated kernel failure for {ip}");
        }

        public void AddDirectRoute(IPAddress destination) { NoteInstall(); if (ShouldFail(destination, "add-direct")) { return; } Log("add-direct", destination); }
        public void AddTunnelRoute(IPAddress destination) { NoteInstall(); if (ShouldFail(destination, "add-tunnel")) { return; } Log("add-tunnel", destination); }
        public void RemoveDirectRoute(IPAddress destination) => Log("remove-direct", destination); // best effort by contract — never throws here either
        public void RemoveTunnelRoute(IPAddress destination) => Log("remove-tunnel", destination);
        public void AddTunnelPrefixRoute(string cidr) { NoteInstall(); lock (_callsGate) { _calls.Add($"add-tunnel-prefix {cidr}"); } }   // issue #622: the ip-row prefix rule — recorded like the /32 sets
        public void RemoveTunnelPrefixRoute(string cidr) { lock (_callsGate) { _calls.Add($"remove-tunnel-prefix {cidr}"); } }
        public void AddCarveAllow(IPAddress destination) { NoteInstall(); Log("add-carve", destination); }   // spec #373: the guard allow rides with the direct route — recorded to pin the pairing
        public void RemoveCarveAllow(IPAddress destination) => Log("remove-carve", destination);
        public void CleanupRouting() { }
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) { Log("install-self-update"); return Task.FromResult<string?>(null); } // plan client-auto-update: present for the interface — this test never installs anything

        public int Count(string prefix) => Calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal));
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"idnet-local-exit-{Guid.NewGuid():N}");
    private readonly string _statePath;

    public LocalExitRouterTests() { Directory.CreateDirectory(_dir); _statePath = Path.Combine(_dir, "local-exit-routes.json"); }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static RoutePolicy Policy(string? def, params (string Pattern, string Gw)[] rules) =>
        new(rules.Select(r => new RouteRule(Guid.NewGuid().ToString("N"), true, RouteMatchKind.Domain, r.Pattern,
            r.Gw == Gateway.Local ? RouteActionKind.Local : RouteActionKind.Gateway, r.Gw == Gateway.Local ? null : r.Gw)).ToList(), def);

    // ---- mode selection + per-destination carving ---------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void TunDefault_Mode_Carves_Only_Local_Rule_Ips_Out_Of_The_Tunnel()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60);      // rule says local → carve out...
        map.Record("other.net", [MailIp], 60);     // no matching rule → stays in the tunnel: nothing to install

        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false);
        // ^ default is a REAL node (TUN-default mode) — the local rule still carves its IPs out of the tunnel

        r.Apply();

        Assert.Contains("add-direct 198.51.100.7", p.Calls);   // example.ru's IP leaves via this machine
        Assert.DoesNotContain("add-tunnel", string.Join("\n", p.Calls));
        Assert.Equal(0, p.Count("install-global-default"));    // the base was already full tunnel — no mode switch
        Assert.False(r.IsLocalDefault);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void LocalDefault_Mode_Carves_Real_Node_Rule_Ips_Into_The_Tunnel()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60); // rule says a real node → carve INTO the mesh...
        map.Record("other.net", [RuIp], 60);          // no matching rule → follows the local default: already direct, nothing to install

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();

        Assert.Contains("add-tunnel 203.0.113.42", p.Calls); // mail.example.com's IP enters the tunnel via its rule
        Assert.DoesNotContain("add-direct", string.Join("\n", p.Calls));
        Assert.Equal(0, p.Count("remove-global-default"));   // no global default exists in local mode — nothing to remove twice
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Hand_Edited_Local_Default_In_Any_Case_Switches_To_Local_Default_Mode()
    {
        // #317: the router compares the default against "local" ordinally — the store must hand it the canonical word,
        // or a hand-typed "Local" would leave the session in full-tunnel mode while the UI reads "this device".
        // #347: the word reaches the router as the FROZEN connect target (the engine compiles the store's policy at
        // connect) — the hand-edited file still lands canonical, and the frozen slot still switches the base.
        var routingPath = Path.Combine(_dir, "routing.json");
        File.WriteAllText(routingPath, """{"Rules":[],"Default":"Local"}""");
        using var settings = new RoutingSettings(routingPath);
        var p = new FakePlatform();
        Assert.Equal(Gateway.Local, settings.Policy?.Default); // the store normalized the hand-typed word

        using var r = new LocalExitRouter(p, () => settings.Policy, null, () => null, _ => { }, _statePath, initialLocalMode: false, connectDefault: settings.Policy?.Default);
        r.Apply();

        Assert.True(r.IsLocalDefault);
        Assert.Equal(1, p.Count("remove-global-default")); // TUN → LOCAL: the catch-all came down
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void First_Matching_Rule_Wins_Across_An_Ips_Several_Domains()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        // One shared/CDN address claimed by BOTH a local rule and a real-node rule — file order decides, like PickExitPeer.
        map.Record("example.ru", [RuIp], 60);
        map.Record("mail.example.com", [RuIp], 60);

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail"), ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        // LOCAL-default mode with the mail rule FIRST in file order → the shared IP goes INTO the tunnel (the earlier real-node rule wins)

        r.Apply();

        Assert.Contains("add-tunnel 198.51.100.7", p.Calls);
        Assert.DoesNotContain("add-direct", string.Join("\n", p.Calls));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Real_Pick_Restores_The_Global_Default_But_Keeps_Local_Rule_Bypass_Routes()
    {
        // Plan rules-override-gateway-pick: matched rules outrank the Connection-page selection — a real pick only replaces the default.
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);
        map.Record("example.ru", [RuIp], 60);

        string? preferred = null; // starts as auto-pick under a local default...
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail"), ("example\\.ru$", Gateway.Local)), map, () => preferred, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();
        Assert.Contains("add-tunnel 203.0.113.42", p.Calls); // ...so the mail rule's IP is carved into the tunnel; .ru is already direct

        preferred = "gw-real"; // user picks a real node — the TUN base comes back, but the local rule still carves .ru out of it
        r.Apply();

        Assert.Equal(1, p.Count("install-global-default"));
        Assert.Contains("remove-tunnel 203.0.113.42", p.Calls); // redundant under the TUN base (the mesh routes it per rule)
        Assert.Contains("add-direct 198.51.100.7", p.Calls);    // the local rule wins over the selection
        Assert.False(r.IsLocalDefault);

        preferred = null; // back to auto-pick → local base again: the bypass route is dropped (direct is the base now), the carve-in returns
        r.Apply();

        Assert.Equal(1, p.Count("remove-global-default"));
        Assert.Contains("remove-direct 198.51.100.7", p.Calls);
        Assert.Equal(2, p.Count("add-tunnel 203.0.113.42"));
        Assert.True(r.IsLocalDefault);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Switching_A_Real_Pick_On_And_Off_Under_A_Real_Default_Keeps_Bypass_Routes_Untouched()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60);

        string? preferred = null;
        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => preferred, _ => { }, _statePath, initialLocalMode: false);
        r.Apply();
        preferred = "gw-real"; r.Apply(); // auto → N
        preferred = null; r.Apply(); // N → auto

        Assert.Equal(1, p.Count("add-direct 198.51.100.7")); // installed once and never torn down across both switches
        Assert.Equal(0, p.Count("remove-direct 198.51.100.7"));
        Assert.Equal(0, p.Count("install-global-default") + p.Count("remove-global-default")); // TUN base throughout
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Picking_Local_Live_Switches_A_Full_Tunnel_Session_To_The_Local_Base()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60);

        string? preferred = null; // session started full-tunnel: the persisted default is a real node...
        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => preferred, _ => { }, _statePath, initialLocalMode: false);

        r.Apply(); // TUN-default mode — the local rule already carves its IP out of the tunnel
        Assert.Contains("add-direct 198.51.100.7", p.Calls);
        Assert.Equal(0, p.Count("remove-global-default"));

        preferred = Gateway.Local; // ...then "local" is picked live → drop the catch-all (the per-IP sets are unchanged)
        r.Apply();

        Assert.Equal(1, p.Count("remove-global-default"));
        Assert.True(r.IsLocalDefault);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Rules_And_No_Local_Default_Installs_Nothing_At_All()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60); // observed, but no rule names it and the default is a real node

        using var r = new LocalExitRouter(p, () => Policy("gw-1"), map, () => null, _ => { }, _statePath, initialLocalMode: false);
        r.Apply();

        Assert.DoesNotContain("add-direct", string.Join("\n", p.Calls)); // plain full tunnel — observation alone must not touch the kernel
        Assert.DoesNotContain("add-tunnel", string.Join("\n", p.Calls));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Runtime_Local_Pick_Flips_The_Base_Even_With_No_Policy_At_All()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60);

        // No policy object (feature never configured): the effective default is just the runtime pick — "local" alone flips the base...
        string? preferred = Gateway.Local;
        using var r = new LocalExitRouter(p, () => null, map, () => preferred, _ => { }, _statePath, initialLocalMode: false);
        r.Apply();

        Assert.Equal(1, p.Count("remove-global-default")); // ...the catch-all goes...
        Assert.DoesNotContain("add-tunnel", string.Join("\n", p.Calls)); // ...but with no rules nothing is carved in — everything stays direct
    }

    // ---- delta application + retry -------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Apply_Is_A_No_Op_When_Nothing_Changed()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();
        Assert.Equal(1, p.Count("add-tunnel")); // the first pass installs it...

        var before = p.Calls.Count;
        r.Apply(); // ...the second finds kernel state == desired and touches nothing
        Assert.Equal(before, p.Calls.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Failed_Add_Stays_Out_Of_Applied_And_Retries_On_The_Next_Change()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);

        var diags = new List<string>();
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, m => diags.Add(m), _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        p.FailAddsFor = [MailIp]; // the kernel refuses this one address (e.g. a transient iproute2 failure)...

        r.Apply();
        Assert.DoesNotContain("add-tunnel 203.0.113.42", p.Calls); // ...so it is NOT counted as applied...
        Assert.Single(diags);                                      // ...and the refusal was diagnosed, not swallowed silently
        map.Record("mail.example.com", [MailIp], 60);              // the next observation change re-derives and retries — via the dedicated thread's coalesced pass (#645)

        await Wait.UntilAsync(() => p.Calls.Contains("add-tunnel 203.0.113.42"), TimingBudget.Beat(500)); // ...and this time it lands (the failure was one-shot)
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Expired_Mapping_Removes_Its_Route_Again()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2); // a one-second floor so the test can age entries out fast

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local, graceSeconds: 0);
        // ^ grace 0: this test pins the no-grace behavior — spec #373's grace window has its own tests below
        map.Record("mail.example.com", [MailIp], 1); // clamped to the one-second floor → carved into the tunnel (via the Changed signal → the dedicated thread's coalesced pass, #645)…
        await Wait.UntilAsync(() => p.Calls.Contains("add-tunnel 203.0.113.42"), TimingBudget.Beat(500));

        Thread.Sleep(1_150); // ...until its only name expires — a dead mapping must not keep steering traffic
        r.Apply();           // re-derive: no live mapping → the route goes away again
        Assert.Contains("remove-tunnel 203.0.113.42", p.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task The_Changed_Event_Drives_Apply_Without_A_Call()
    {
        // No explicit Apply at all: the router subscribes to the map in its constructor, so a resolver answer is enough.
        var p = new FakePlatform();
        using var map = new IpDomainMap();

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        Assert.Empty(p.Calls); // nothing observed yet — the kernel must stay untouched

        map.Record("mail.example.com", [MailIp], 60); // fires Changed → the router SIGNALS its dedicated install thread (#645) — the pass runs THERE, coalesced within the window; never inline on the answer's thread
        await Wait.UntilAsync(() => p.Calls.Contains("add-tunnel 203.0.113.42"), TimingBudget.Beat(500)); // the coalesced pass landed the route
    }

    // ---- spec #373: the carve-out allow + the grace window --------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Direct_Carve_Out_Rides_With_Its_Guard_Allow()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60); // local rule → direct carve-out...

        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false);
        r.Apply();

        Assert.Contains("add-carve 198.51.100.7", p.Calls);   // ...and the leak-guard allow for the very same IP
        Assert.Contains("add-direct 198.51.100.7", p.Calls);
        Assert.True(p.Calls.IndexOf("add-carve 198.51.100.7") < p.Calls.IndexOf("add-direct 198.51.100.7"),
            "the allow goes first — a failed route add leaves a harmless allow behind, retried on the next change");
        Assert.True(r.HasDirectRoute(RuIp));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task AppliedDirect_Exposes_The_Live_Direct_Set_Including_Grace_Retained_Departures()
    {
        // Spec #373: the leak guard's arm/refresh re-syncs the platform's carve-out surface from the router's applied
        // DIRECT set — so that set must be readable, must include grace-retained departures (they are kernel state
        // until removed), and must hand out a SNAPSHOT so the re-sync can never mutate the router's live state.
        var p = new FakePlatform();
        using var map = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2);

        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false, graceSeconds: 60);
        Assert.Empty(r.AppliedDirect); // nothing applied yet

        map.Record("example.ru", [RuIp], 1); // → direct carve-out with its allow (Changed fires → the router signals; the dedicated thread's coalesced pass installs it, #645)…
        await Wait.UntilAsync(() => r.AppliedDirect.Contains(RuIp), TimingBudget.Beat(500));
        Assert.Equal([RuIp], r.AppliedDirect); // …and the applied set carries exactly that destination

        Thread.Sleep(1_150); // the mapping expires (one-second floor)…
        r.Apply();           // …and the router re-derives WITHIN the grace window…
        Assert.Equal([RuIp], r.AppliedDirect); // …so the grace-retained departure is STILL in the applied set (kernel state until removed)

        // The accessor hands out a fresh SNAPSHOT each read — the leak guard's re-sync iterates it without holding the
        // router's lock, and a caller mutating the copy can never corrupt the live set.
        var snapshot = r.AppliedDirect;
        Assert.NotSame(r.AppliedDirect, snapshot); // a new copy each call, never the live collection itself
        Assert.Equal([RuIp], snapshot);
        Assert.Equal([RuIp], r.AppliedDirect);     // the live set is untouched by the copy the caller holds
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task An_Expired_Carve_Out_Outlives_Its_Mapping_For_The_Grace_Window()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2);

        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false, graceSeconds: 60);
        map.Record("example.ru", [RuIp], 1); // → direct carve-out with its allow (Changed fires → the router signals; the dedicated thread's coalesced pass installs it, #645)…
        await Wait.UntilAsync(() => p.Calls.Contains("add-direct 198.51.100.7"), TimingBudget.Beat(500));
        Assert.Contains("add-carve 198.51.100.7", p.Calls); // the allow rides FIRST — by the time the route landed it is in the list too

        Thread.Sleep(1_150); // the mapping expires (one-second floor)...
        r.Apply();           // ...and the router re-derives WITHIN the grace window...

        Assert.DoesNotContain("remove-direct 198.51.100.7", string.Join("\n", p.Calls)); // ...so the route outlives it...
        Assert.DoesNotContain("remove-carve 198.51.100.7", string.Join("\n", p.Calls));   // ...and so does its guard allow
        Assert.True(r.HasDirectRoute(RuIp)); // still applied — and mirrored to the state file (kernel state)

        map.Record("example.ru", [RuIp], 1); // re-observed → the deadline refreshes: a stale one must not fire after a later departure
        Thread.Sleep(1_150);
        r.Apply();
        Assert.DoesNotContain("remove-direct 198.51.100.7", string.Join("\n", p.Calls)); // still under the refreshed window
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Carve_Out_The_New_Mode_Wants_In_The_Other_Set_Goes_Immediately()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60);

        RoutePolicy? policy = Policy("gw-1", ("example\\.ru$", Gateway.Local));
        string? preferred = null;
        using var r = new LocalExitRouter(p, () => policy, map, () => preferred, _ => { }, _statePath, initialLocalMode: false, graceSeconds: 60);
        r.Apply(); // TUN-default: the local rule carves the IP out — route + allow installed
        Assert.Contains("add-direct 198.51.100.7", p.Calls);
        Assert.Contains("add-carve 198.51.100.7", p.Calls);

        policy = Policy("gw-1", ("example\\.ru$", "gw-2")); // the rule now names a real node…
        preferred = Gateway.Local;                          // …and the base flips to local-default in the same change
        r.Apply();

        // LOCAL-default: the real-node rule carves the IP INTO the tunnel — the contradicting want (spec #373: "now wanted in the other set")…
        Assert.Contains("remove-direct 198.51.100.7", p.Calls); // …takes the direct route down IMMEDIATELY — grace never holds an opposed move
        Assert.Contains("remove-carve 198.51.100.7", p.Calls);  // …and its allow with it
        Assert.Contains("add-tunnel 198.51.100.7", p.Calls);    // the into-tunnel route takes over on the same pass
        Assert.False(r.HasDirectRoute(RuIp));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Mode_Switch_Reconverges_On_Its_Pass_No_Grace_Holds_Routes()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60);

        string? preferred = null;
        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => preferred, _ => { }, _statePath, initialLocalMode: false, graceSeconds: 60);
        r.Apply(); // TUN-default: carved direct with its allow
        Assert.Contains("add-direct 198.51.100.7", p.Calls);

        preferred = Gateway.Local; // base flips to local-default — the bypass route is redundant now (direct IS the base)…
        r.Apply();

        Assert.Contains("remove-direct 198.51.100.7", p.Calls); // …and comes down on the switched pass itself (spec #373: a mode switch re-converges, grace state cleared)
        Assert.Contains("remove-carve 198.51.100.7", p.Calls);
        Assert.True(r.IsLocalDefault);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Grace_Expiry_Fires_On_Its_Own_Timer_Without_A_New_Map_Event()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2);

        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false, graceSeconds: 2);
        map.Record("example.ru", [RuIp], 1); // installed via the Changed signal → the dedicated thread's coalesced pass (#645)…
        await Wait.UntilAsync(() => p.Calls.Contains("add-direct 198.51.100.7"), TimingBudget.Beat(500));
        Thread.Sleep(1_150); // …the mapping's TTL runs out…
        r.Apply();           // …and the sweep's Changed (here: this explicit apply) registers the departure — route stays, deadline = now + 2s
        Assert.DoesNotContain("remove-direct", string.Join("\n", p.Calls));

        await Wait.UntilAsync(() => p.Calls.Contains("remove-direct 198.51.100.7"), TimingBudget.Beat(130)); // NO further map event — wait for the router's own timer to SIGNAL the install thread, which fires the removal at the deadline (#645; the old 2.6 s sleep)
        Assert.Contains("remove-direct 198.51.100.7", p.Calls);
        Assert.Contains("remove-carve 198.51.100.7", p.Calls);
        Assert.False(r.HasDirectRoute(RuIp));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task With_No_Grace_An_Expired_Carve_Out_Goes_In_The_Same_Pass()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2);

        using var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false, graceSeconds: 0);
        map.Record("example.ru", [RuIp], 1); // installed via the Changed signal → the dedicated thread's coalesced pass (#645)…
        await Wait.UntilAsync(() => p.Calls.Contains("add-direct 198.51.100.7"), TimingBudget.Beat(500));
        Assert.Contains("add-carve 198.51.100.7", p.Calls); // the allow rides first — it is in the list by now

        Thread.Sleep(1_150); // the mapping died...
        r.Apply();           // ...with grace 0 the route AND its allow come down in this same pass — no window at all

        Assert.Contains("remove-direct 198.51.100.7", p.Calls);
        Assert.Contains("remove-carve 198.51.100.7", p.Calls);
        Assert.False(r.HasDirectRoute(RuIp));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Teardown_And_Cleanup_Remove_Carve_Allows_With_The_Routes()
    {
        // session end: the allow is session-scoped — it goes with its route...
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 60);
        var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false);
        r.Apply();
        r.Dispose();
        Assert.Contains("remove-direct 198.51.100.7", p.Calls);
        Assert.Contains("remove-carve 198.51.100.7", p.Calls);

        // ...a grace-retained carve-out is kernel state too — teardown still takes it down, allow included
        var g = new FakePlatform();
        using var map2 = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2);
        var r2 = new LocalExitRouter(g, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map2, () => null, _ => { }, _statePath, initialLocalMode: false, graceSeconds: 60);
        map2.Record("example.ru", [RuIp], 1); // installed via the Changed signal → the dedicated thread's coalesced pass (#645)…
        await Wait.UntilAsync(() => g.Calls.Contains("add-direct 198.51.100.7"), TimingBudget.Beat(500));
        Thread.Sleep(1_150);                  // ...the mapping died…
        r2.Apply();                           // ...the route is retained under grace…
        Assert.Contains("add-direct 198.51.100.7", g.Calls);
        Assert.DoesNotContain("remove-direct 198.51.100.7", string.Join("\n", g.Calls));
        r2.Dispose();
        Assert.Contains("remove-direct 198.51.100.7", g.Calls);
        Assert.Contains("remove-carve 198.51.100.7", g.Calls);

        // a killed run: the state file's Direct list carries the carve-outs — recovery removes their allows too
        var live = new FakePlatform();
        using (var map3 = new IpDomainMap())
        {
            var r3 = new LocalExitRouter(live, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map3, () => null, _ => { }, _statePath, initialLocalMode: false);
            map3.Record("example.ru", [RuIp], 60); // installs the route + allow via the Changed signal → the dedicated thread's coalesced pass (#645) AND writes the state file — then this process "dies" (no Dispose)
            await Wait.UntilAsync(() => live.Calls.Contains("add-direct 198.51.100.7") && File.Exists(_statePath), TimingBudget.Beat(500)); // the pass mirrors the state file AFTER the adds — both must be there before the "death"
        }

        var recovery = new FakePlatform(); // a separate `cleanup-routing` invocation with no live session at all
        LocalExitRouter.CleanupLeftovers(recovery, _statePath);
        Assert.Contains("remove-direct 198.51.100.7", recovery.Calls);
        Assert.Contains("remove-carve 198.51.100.7", recovery.Calls);
        Assert.False(File.Exists(_statePath));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Post_Dispose_Apply_Readds_Nothing_And_Recreates_No_State_File()
    {
        // Spec #373: a grace-timer callback that fires just before Dispose waits on the gate — by the time it gets it,
        // teardown has removed everything. The router must not recompute from the still-live map (the engine disposes
        // the router BEFORE the map) and the still-answering policy: the long TTL keeps the want set non-empty after
        // dispose, so without the disposed flag this Apply would re-add the carve-out AND recreate the state file.
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("example.ru", [RuIp], 300); // long TTL — the mapping outlives the router, its want set stays non-empty

        var r = new LocalExitRouter(p, () => Policy("gw-1", ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: false);
        r.Apply();
        Assert.Contains("add-carve 198.51.100.7", p.Calls);
        Assert.True(File.Exists(_statePath));

        r.Dispose();
        var callsAtTeardown = p.Calls.Count;
        Assert.False(File.Exists(_statePath)); // teardown took the route + allow down and cleared the mirror

        r.Apply(); // a post-dispose Apply — the install thread is stopped, the item is dropped: a no-op (#645 keeps the post-dispose contract)
        Assert.Equal(callsAtTeardown, p.Calls.Count); // nothing re-added — and no remove-noise either
        Assert.False(File.Exists(_statePath));        // the state file stays gone
        Assert.False(r.HasDirectRoute(RuIp));
    }

    // ---- issue #622: the ip rows' prefix rules (LOCAL base) ----------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Local_Default_Installs_The_Prefix_Rule_For_An_Ip_Gateway_Row()
    {
        // LOCAL base + the row: the CIDR rides the tunnel as a PREFIX rule — no /32 needed (the prefix carries the whole CIDR)
        var p = new FakePlatform();
        var policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();

        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p.Calls);
        Assert.DoesNotContain(p.Calls, c => c.StartsWith("add-tunnel ", StringComparison.Ordinal)); // no /32 — the prefix rule is the whole story
        Assert.True(r.IsLocalDefault);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Tun_Default_Installs_No_Prefix_Rule_The_Catch_All_Supersedes_It()
    {
        var p = new FakePlatform();
        var policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], "gw-1");
        using var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: false);
        r.Apply();

        Assert.DoesNotContain("add-tunnel-prefix", string.Join("\n", p.Calls)); // TUN base: everything already enters the tunnel
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Hot_Adding_An_Ip_Gateway_Row_Installs_Its_Prefix_Rule_Without_Reconnect()
    {
        // the row saved mid-session: the policy hot-reload's re-apply installs the prefix rule on the next pass
        var p = new FakePlatform();
        RoutePolicy? policy = new RoutePolicy([], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();
        Assert.DoesNotContain("add-tunnel-prefix", string.Join("\n", p.Calls));

        policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);
        r.Apply(); // the same re-apply the engine's policy Changed handler drives — no reconnect
        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Removing_The_Row_Removes_The_Prefix_Rule_On_The_Same_Pass()
    {
        // table-derived: no grace window — a deleted (or disabled) row's rule goes immediately
        var p = new FakePlatform();
        RoutePolicy? policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();
        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p.Calls);

        policy = new RoutePolicy([new RouteRule("i1", false, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);
        r.Apply(); // disabled — the kernel cannot see it
        Assert.Contains("remove-tunnel-prefix 203.0.113.0/24", p.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Mode_Switch_Installs_And_Removes_The_Prefix_Rule_With_The_Base()
    {
        var p = new FakePlatform();
        var policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], null);
        string? preferred = null;
        using var r = new LocalExitRouter(p, () => policy, null, () => preferred, _ => { }, _statePath, initialLocalMode: false);
        r.Apply(); // TUN base: nothing installed
        Assert.DoesNotContain("add-tunnel-prefix", string.Join("\n", p.Calls));

        preferred = Gateway.Local; // live "this device" pick → LOCAL base
        r.Apply();
        Assert.Contains("remove-global-default", string.Join("\n", p.Calls));            // the catch-all came down…
        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p.Calls);                    // …and the prefix rule came in with it

        preferred = null; // back to auto → TUN base again
        r.Apply();
        Assert.Contains("remove-tunnel-prefix 203.0.113.0/24", p.Calls); // the prefix rule goes with the base
        Assert.Equal(1, p.Count("add-tunnel-prefix 203.0.113.0/24"));    // exactly one install ever
        Assert.Equal(1, p.Count("remove-tunnel-prefix 203.0.113.0/24")); // and exactly one removal
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Observed_Ip_Under_A_Leading_Local_Row_Over_A_Prefix_Cidr_Get_A_32_Direct_Override()
    {
        // the shadow edge: a domain→local row ABOVE the ip→gateway CIDR — the observed IP's first match is local,
        // so a /32 DIRECT route (PrioDirect 98) overrides the prefix rule (100): the kernel and the walk stay consistent, no blackhole
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("local.example", [IPAddress.Parse("203.0.113.5")], 60);
        var policy = new RoutePolicy(
        [
            new RouteRule("d1", true, RouteMatchKind.Domain, "^local\\.", RouteActionKind.Local),
            new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1"),
        ], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();

        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p.Calls); // the CIDR's prefix rule stands…
        Assert.Contains("add-direct 203.0.113.5", p.Calls);           // …but the observed IP leaves via this device
        Assert.Contains("add-carve 203.0.113.5", p.Calls);            // the carve-out rides with its guard allow
        Assert.DoesNotContain("add-tunnel 203.0.113.5", p.Calls);     // never into the tunnel — no blackhole
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Ip_Gateway_Cidr_Contained_In_A_Leading_Ip_Local_Row_Get_No_Prefix_Rule()
    {
        // the table says local over that space — under LOCAL base it is direct anyway, so no rule
        var p = new FakePlatform();
        var policy = new RoutePolicy(
        [
            new RouteRule("i0", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Local),
            new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/25", RouteActionKind.Gateway, "gw-1"), // contained in i0
        ], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();
        Assert.DoesNotContain("add-tunnel-prefix", string.Join("\n", p.Calls));

        // a local row that does NOT contain the CIDR leaves the prefix rule standing
        var p2 = new FakePlatform();
        var policy2 = new RoutePolicy(
        [
            new RouteRule("i0", true, RouteMatchKind.Ip, "192.168.0.0/16", RouteActionKind.Local),
            new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1"),
        ], Gateway.Local);
        using var r2 = new LocalExitRouter(p2, () => policy2, null, () => null, _ => { }, _statePath + "-b", initialLocalMode: true, connectDefault: Gateway.Local);
        r2.Apply();
        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p2.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Observed_Ip_Inside_A_Prefix_Cidr_Skips_The_Redundant_32_Tunnel_Route()
    {
        // the /32 set stays walk-consistent: a real-node rule's IP inside a prefix CIDR is already carried — no /32
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [IPAddress.Parse("203.0.113.42")], 60);
        var policy = new RoutePolicy(
        [
            new RouteRule("d1", true, RouteMatchKind.Domain, "^mail\\.", RouteActionKind.Gateway, "gw-mail"),
            new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1"),
        ], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();

        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p.Calls);
        Assert.DoesNotContain("add-tunnel 203.0.113.42", p.Calls); // the prefix rule already carries the whole CIDR
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void HasTunnelPrefixRoute_Asked_About_An_Ip_The_Applied_Prefix_Rule_Carries()
    {
        // Issue #622 Q1 + the route trace's kernel-local reason (spec #300): the prefix set is the third applied set —
        // the read-only query Engine.KernelLocalReason consults for a destination the /32 sets do not carry, so a
        // prefix-carved address is not answered "the local default — no route carves it".
        var p = new FakePlatform();
        var policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();

        Assert.True(r.HasTunnelPrefixRoute(IPAddress.Parse("203.0.113.42")));  // inside the applied CIDR — the kernel hands it to the tunnel
        Assert.True(r.HasTunnelPrefixRoute(IPAddress.Parse("203.0.113.0")));   // the CIDR's own network address rides it too
        Assert.False(r.HasTunnelPrefixRoute(IPAddress.Parse("203.0.114.5")));  // the next /24 over — outside every applied CIDR
        Assert.False(r.HasTunnelPrefixRoute(IPAddress.Parse("198.51.100.7")));
        Assert.False(r.HasTunnelPrefixRoute(IPAddress.Parse("2001:db8::1")));  // IPv6 — the defensive guard: the data plane is IPv4, so the query answers false for it

        // TUN base: the prefix set is LOCAL-only (the catch-all supersedes every prefix rule) — the query stays false
        var p2 = new FakePlatform();
        using var r2 = new LocalExitRouter(p2, () => policy, null, () => null, _ => { }, _statePath + "-tun", initialLocalMode: false);
        r2.Apply();
        Assert.DoesNotContain("add-tunnel-prefix", string.Join("\n", p2.Calls));
        Assert.False(r2.HasTunnelPrefixRoute(IPAddress.Parse("203.0.113.42")));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Prefix_Rules_Are_Tunnel_Bound_And_Need_No_Carve_Allow()
    {
        // parity with the /32 tunnel set: a prefix rule sends INTO the tunnel — nothing to allow out past the guard
        var p = new FakePlatform();
        var policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);
        using var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();

        Assert.Contains("add-tunnel-prefix 203.0.113.0/24", p.Calls);
        Assert.DoesNotContain("add-carve", string.Join("\n", p.Calls));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Teardown_And_Cleanup_Remove_The_Prefix_Rules()
    {
        var policy = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);

        // session end: the prefix rule goes with the /32 sets, and the state file goes with them
        var p = new FakePlatform();
        var r = new LocalExitRouter(p, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();
        r.Dispose();
        Assert.Contains("remove-tunnel-prefix 203.0.113.0/24", p.Calls);
        Assert.False(File.Exists(_statePath));

        // a killed run: the state file carries the prefix entries — recovery removes them
        var live = new FakePlatform();
        var r2 = new LocalExitRouter(live, () => policy, null, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r2.Apply(); // installs AND writes the state file — then this process "dies" (no Dispose)
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_statePath)))
        {
            Assert.Equal(["203.0.113.0/24"], doc.RootElement.GetProperty("TunnelPrefixes").EnumerateArray().Select(e => e.GetString()).ToList());
        }

        var recovery = new FakePlatform(); // a separate `cleanup-routing` invocation with no live session at all
        LocalExitRouter.CleanupLeftovers(recovery, _statePath);
        Assert.Contains("remove-tunnel-prefix 203.0.113.0/24", recovery.Calls);
        Assert.False(File.Exists(_statePath));
    }

    // ---- teardown + crash recovery -------------------------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dispose_Removes_Everything_Clears_The_State_File_And_Stops_Listening()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);

        var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();
        Assert.True(File.Exists(_statePath)); // the applied sets are mirrored to disk for crash recovery...

        r.Dispose();
        Assert.Contains("remove-tunnel 203.0.113.42", p.Calls);
        Assert.False(File.Exists(_statePath)); // ...and go away with a clean teardown

        map.Record("mail.example.com", [MailIp], 60); // the handler is unsubscribed — a late answer must not re-apply on a dead session
        Assert.Equal(1, p.Count("add-tunnel"));       // exactly one install ever: from the initial Apply only
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_State_File_Mirrors_The_Applied_Sets()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60); // → tunnel set (local default mode)

        var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        r.Apply();

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_statePath));
        var tunnelSet = doc.RootElement.GetProperty("Tunnel").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(new[] { "203.0.113.42" }, tunnelSet);
        Assert.Empty(doc.RootElement.GetProperty("Direct").EnumerateArray());

        r.Dispose();
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CleanupLeftovers_Removes_What_A_Killed_Run_Left_Behind_And_Clears_The_File()
    {
        var live = new FakePlatform();
        using (var map = new IpDomainMap())
        {
            map.Record("mail.example.com", [MailIp], 60);
            var r = new LocalExitRouter(live, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
            r.Apply(); // installs the route AND writes the state file — then this process "dies" without Dispose (no teardown)
        }

        var recovery = new FakePlatform(); // a separate `cleanup-routing` invocation with no live session at all
        LocalExitRouter.CleanupLeftovers(recovery, _statePath);

        Assert.Contains("remove-tunnel 203.0.113.42", recovery.Calls); // every recorded set is removed...
        Assert.False(File.Exists(_statePath));                        // ...and the mirror is cleared so a second run finds nothing
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CleanupLeftovers_Is_A_Quiet_No_Op_Without_A_State_File()
    {
        var p = new FakePlatform();
        LocalExitRouter.CleanupLeftovers(p, _statePath); // never connected here — no file, nothing to do, must not throw
        Assert.Empty(p.Calls);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void CleanupLeftovers_Survives_A_Corrupt_State_File()
    {
        File.WriteAllText(_statePath, "{ this is not json"); // a half-written file from a crash mid-rename (should be rare — the write is atomic)
        var p = new FakePlatform();

        LocalExitRouter.CleanupLeftovers(p, _statePath); // must neither throw nor loop...

        Assert.False(File.Exists(_statePath));           // ...and still clears the garbage so it cannot confuse a later run
    }

    // ---- #645: the dedicated route-install thread + coalescing (thread-pool starvation) ------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task Pool_Starvation_With_An_Observed_Dns_Flood_Keeps_The_Pool_Answering_And_Installs_Off_It()
    {
        // #645 AC1: under simulated thread-pool starvation (#619's drain-test seam — wall-to-wall blocked work)
        // combined with a flood of observed DNS answers, the pool stays responsive and NO route-install work runs
        // on a pool thread. The pre-#645 shape ran Apply inline on the answer's thread: under churn that piled
        // blocking `ip rule` installs (the field's 10-20 s drain hangs) onto pool threads until the pool starved
        // and the process froze. Here every answer only SIGNALS the router's dedicated install thread — the
        // installs run there, and the pool answers a latency probe while they are in flight.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90)); // headroom for full-suite starvation; every wait below is condition-bounded
        var p = new FakePlatform { InstallGate = new ManualResetEventSlim(false) }; // every add parks until the test releases it — the in-flight window
        using var map = new IpDomainMap();
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^flood", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);

        // Load the pool wall-to-wall (#619's drain test): a core-scaled backlog of blocked tasks — every worker
        // gets one and the backlog keeps the pool mustering all of them.
        using var poolGate = new ManualResetEventSlim(false);
        var blockers = Enumerable.Range(0, Environment.ProcessorCount * 4).Select(_ => Task.Run(() => poolGate.Wait())).ToArray();
        await Task.Delay(500, cts.Token); // let the pool muster its workers onto the blockers

        // The flood: the answer-handler shape — Record on pool threads (queued behind the blockers, exactly like
        // #619's burst whose handlers wait for workers), each firing Changed.
        const int burst = 100;
        var flood = Enumerable.Range(0, burst)
            .Select(i => Task.Run(() => map.Record($"flood{i}.example", [IPAddress.Parse($"203.0.113.{i + 1}")], 60), cts.Token))
            .ToArray();

        // Release the blockers: the flood tasks run. Each Record only signals now — no install work on any of them.
        poolGate.Set();
        await Task.WhenAll(flood).WaitAsync(TimeSpan.FromSeconds(30), cts.Token);

        // The coalescing window opens on the first signal; the dedicated thread picks the burst up and its first
        // install parks on the held gate — wait until an install is genuinely in flight.
        await Wait.UntilAsync(() => Volatile.Read(ref p.InstallAttempts) > 0, TimingBudget.Beat(500), cts.Token);

        // The pool answers a latency probe WHILE the installs are in flight on the dedicated thread: a starved
        // pool (the pre-#645 shape's installs piled onto workers) does not.
        var probe = Task.Run(() => 42, cts.Token);
        Assert.Equal(42, await probe.WaitAsync(TimeSpan.FromSeconds(5), cts.Token));

        // Let the in-flight installs finish and the burst converge.
        p.InstallGate.Set();
        await Wait.UntilAsync(() => p.Count("add-tunnel") == burst, TimingBudget.Beat(500), cts.Token);

        // (a) No install ever ran on a pool thread — every add rode the router's dedicated thread.
        Assert.Equal(0, p.PoolThreadInstalls);
        // (b) The flood coalesced: a bounded number of install passes, not one per answer.
        Assert.True(r.ApplyPassCount <= 3, $"the {burst}-answer flood ran {r.ApplyPassCount} install passes — coalescing must bound them");
        // (c) The diff converged exactly: every observed IP installed once (AC3 — idempotent over the coalesced fires).
        for (var i = 1; i <= burst; i++)
        {
            Assert.Equal(1, p.Calls.Count(c => c == $"add-tunnel 203.0.113.{i}"));
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task ABurst_Of_Map_Changes_Coalesces_Into_Bounded_Install_Passes()
    {
        // #645 AC2: a burst of rapid IpDomainMap.Changed fires (DNS churn) results in bounded route-install work —
        // coalesced, not one blocking install pass per answer. The pass is a diff over the live set, so the
        // coalesced pass loses nothing: every observed IP still converges — exactly once each (AC3).
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^churn", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);

        const int burst = 50;
        for (var i = 0; i < burst; i++)
        {
            map.Record($"churn{i}.example", [IPAddress.Parse($"203.0.113.{i + 1}")], 60); // each fires Changed → Signal
        }

        await Wait.UntilAsync(() => p.Count("add-tunnel") == burst, TimingBudget.Beat(500), cts.Token);
        Assert.True(r.ApplyPassCount <= 2, $"the {burst}-answer burst ran {r.ApplyPassCount} install passes — coalescing must bound them to about one per window");
        for (var i = 1; i <= burst; i++)
        {
            Assert.Equal(1, p.Calls.Count(c => c == $"add-tunnel 203.0.113.{i}")); // exactly once each — nothing duplicated, nothing lost
        }
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Thread_Ends_With_Dispose_And_Never_Before_It()
    {
        // #645: the dedicated route-install thread ends when the router is disposed — and only then. A session
        // per connect means a thread that outlived Dispose would leak one per reconnect (the #619 F2 failure
        // shape for the DNS-gate thread); Stop drains the queue and joins, so the thread is gone by the time
        // Dispose returns. Mirrors #619's Dns_Gate_Thread_Ends_With_Shutdown for the new dispatcher.
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);
        var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true, connectDefault: Gateway.Local);
        try
        {
            r.Apply(); // the first item starts the thread; it runs the pass, then waits for the next — alive
            Assert.True(InstallThread(r)?.IsAlive == true, "the route-install thread should be alive after an Apply");
            r.Dispose(); // Stop drains + joins — the thread ends before Dispose returns
            Assert.True(InstallThread(r)?.IsAlive == false, "the route-install thread should have ended with Dispose");
        }
        finally
        {
            r.Dispose(); // idempotent — a safety net if an assertion above threw before the explicit Dispose
        }
    }

    /// <summary>The router's dedicated route-install thread (#645), reached by reflection — the same observability
    /// #619's DnsGateThreadStarted uses for the DNS-gate thread. Null before the first item starts it; the ended
    /// Thread object stays reachable so IsAlive reads false after Dispose.</summary>
    private static Thread? InstallThread(LocalExitRouter r) =>
        (Thread?)typeof(RouteInstallDispatcher)
            .GetField("_thread", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(typeof(LocalExitRouter)
                .GetField("_installs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(r));

}

/// <summary>Issue #622 Q1 (the route trace's kernel-local reason): under the LOCAL base an ip→gateway row's CIDR rides
/// the tunnel as a PREFIX rule — a destination inside it has no /32 of its own, yet the kernel hands it to the tunnel,
/// so <see cref="Engine.KernelLocalReason"/> must answer null for it (not "the local default — no route carves it") and
/// the tracer's kernel-local layer stays off (no false <c>LocalCarveMissing</c>). A real Engine connected to a real
/// fixture server behind a recording platform (the FullTunnelEngineTests discipline) — the prefix set is table-derived,
/// so no DNS observation is needed.</summary>
[Collection("engine-shared")] // shares process-wide client statics (AppLog surface / ConfigPaths override / Console capture / ClientHost hook-store / ACL seams) — serialized with the other shared-statics classes (spec #617 split; xUnit allows one collection per class and these states are transitively connected)
public sealed class LocalExitRouterTestsKernelLocal
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public async Task A_Prefix_Carved_Destination_Is_Not_Answered_The_Local_Default()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60)); // headroom for full-suite starvation; every wait below is condition-bounded
        await using var fx = MeshServerFixture.Create();
        var platform = new RecordingPlatform();
        var engine = TestClientApp.CreateEngine(platform);
        var dir = TestTempDir.Create("kernel-local");
        engine.LocalExitStatePath = Path.Combine(dir, "local-exit-routes.json");      // never the real client state dir
        engine.DirectRoutesStatePath = Path.Combine(dir, "mesh-direct-routes.json");  // …nor the LAN-direct mirror's
        engine.ExitRouting = new RoutePolicy([new RouteRule("i1", true, RouteMatchKind.Ip, "203.0.113.0/24", RouteActionKind.Gateway, "gw-1")], Gateway.Local);
        try
        {
            var (cfg, _) = fx.Mint();
            Assert.Null(engine.Connect(new ConnectParams("test", "127.0.0.1", fx.Server.TcpPort, fx.Server.UdpPort,
                Convert.FromHexString(cfg.ServerPubHex), cfg.NodeKeyHex, cfg.Network, null, DnsMode: ClientDnsMode.System)));
            await Wait.UntilAsync(() => engine.State == TunnelState.Connected, TimingBudget.Beat(750), cts.Token); // 15 s as a ratio of the 20 ms sampling beat — the FullTunnelEngineTests wait

            // The LOCAL base came up and the ip row's CIDR rides it as a prefix rule — no /32 (the prefix carries the whole CIDR)…
            Assert.Equal(Gateway.Local, engine.ConnectTarget);
            Assert.Equal(1, platform.Count("setup-local-exit-base"));
            Assert.Contains("add-tunnel-prefix 203.0.113.0/24", platform.Calls);
            Assert.DoesNotContain("add-tunnel 203.0.113.42", platform.Calls);

            // …so the kernel-local reason for a destination INSIDE the CIDR is null — the kernel hands it to the
            // tunnel (the prefix rule carves it in), not "the local default — no route carves it" (issue #622 Q1).
            Assert.Null(engine.KernelLocalReason(IPAddress.Parse("203.0.113.42")));

            // …while a destination OUTSIDE every CIDR still names the local default — the fix did not widen the null.
            Assert.Equal("the local default — no route carves it into the tunnel", engine.KernelLocalReason(IPAddress.Parse("198.51.100.7")));

            await engine.DisconnectAsync();
        }
        finally { engine.Shutdown(); }
    }

    /// <summary>Records every kernel-facing call and hands out a loopback TUN — the kernel surface the engine's
    /// connect drives; per-destination routing is supported, so the LOCAL base comes up as usual.</summary>
    private sealed class RecordingPlatform : IClientPlatform
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];

        public string Name => "recording";
        public ITun CreateTun() { Log("create-tun"); return LoopbackTun.CreatePair().A; }
        public void ConfigureInterface(string iface, IPAddress ip, string subnet, IPAddress? ipv6 = null, string? subnetIpv6 = null) => Log($"configure-interface {ip}");
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) => Log("teardown-full-tunnel");
        public string? ExitNodeUnsupported => "not needed in this test";
        public void SetupExitNodeNat() => throw new NotSupportedException();
        public void SetupDnsRedirect(int localPort, IPAddress? serverAddress = null) => Log($"dns-redirect :{localPort}");
        public void TeardownDnsRedirect() => Log("teardown-dns-redirect");
        public string? LocalExitUnsupported => null; // per-destination routing: the LOCAL base comes up
        public void SetupLocalExitBase(TunnelRouting r) => Log("setup-local-exit-base");
        public void InstallGlobalTunnelDefault() => Log("install-global");
        public void RemoveGlobalTunnelDefault() => Log("remove-global");
        public void AddDirectRoute(IPAddress d) => Log($"add-direct {d}");
        public void AddTunnelRoute(IPAddress d) => Log($"add-tunnel {d}");
        public void RemoveDirectRoute(IPAddress d) => Log($"remove-direct {d}");
        public void RemoveTunnelRoute(IPAddress d) => Log($"remove-tunnel {d}");
        public void AddTunnelPrefixRoute(string cidr) => Log($"add-tunnel-prefix {cidr}");   // issue #622: the ip-row prefix rule
        public void RemoveTunnelPrefixRoute(string cidr) => Log($"remove-tunnel-prefix {cidr}");
        public void CleanupRouting() => Log("cleanup-routing");
        public Task<string?> InstallSelfUpdateAsync(string stagedFile, CancellationToken ct) => Task.FromResult<string?>(null);

        private void Log(string what) { lock (_gate) { _calls.Add(what); } }
        public IReadOnlyList<string> Calls { get { lock (_gate) { return [.. _calls]; } } }
        public int Count(string prefix) { lock (_gate) { return _calls.Count(c => c.StartsWith(prefix, StringComparison.Ordinal)); } }
    }
}
