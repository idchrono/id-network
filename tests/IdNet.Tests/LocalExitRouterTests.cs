using System.Net;
using IdNet.Client.Platform;
using IdNet.Client.Tunnel;
using IdNet.Core.Tun;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan local-exit-node: the per-destination route manager's decision logic — mode selection from the EFFECTIVE
/// default (runtime pick over persisted policy), first-rule-match carving in both modes, real-pick suppression with a live
/// mode switch back to full tunnel, delta application that retries failed adds on the next change, and the crash-recovery
/// state file. A recording platform stands in for the kernel — no route command ever runs.</summary>
public sealed class LocalExitRouterTests : IDisposable
{
    private static readonly IPAddress RuIp = IPAddress.Parse("198.51.100.7");   // example.ru → local rule
    private static readonly IPAddress MailIp = IPAddress.Parse("203.0.113.42");  // mail.example.com → real-node rule

    /// <summary>Records every kernel-touching call; can be told to fail adds for chosen IPs (once, or always).</summary>
    private sealed class FakePlatform : IClientPlatform
    {
        public readonly List<string> Calls = [];
        public HashSet<IPAddress>? FailAddsFor; // ips whose Add* throws while set — removed after one attempt (the retry path)

        private void Log(string what, IPAddress? ip = null) => Calls.Add(ip is null ? what : $"{what} {ip}");

        public string Name => "fake";
        public ITun CreateTun() => throw new NotSupportedException(); // this test never connects a tunnel — only the routing surface matters
        public void ConfigureInterface(string iface, IPAddress ip, string subnet) => Log("configure", ip);
        public void SetupFullTunnel(TunnelRouting r) => Log("setup-full-tunnel");
        public void TeardownFullTunnel(TunnelRouting r) { } // best-effort by contract — the router never calls it (the engine does)
        public string? ExitNodeUnsupported => "fake";
        public void SetupExitNodeNat() => throw new NotSupportedException();

        public void SetupDnsRedirect(int localPort, bool escapeNonLocal = false, IPAddress? serverAddress = null) => Log("dns-redirect"); // unused by the router — present for the interface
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

        public bool SubnetsRefused; // plan exit-node-lan-access: simulate a platform without CIDR rules (macOS/Windows v1) — Add* throws PlatformNotSupportedException while set

        private void ShouldFailSubnet(string cidr, string what)
        {
            if (!SubnetsRefused)
            {
                return;
            }

            Log($"{what}-FAILED", null);
            throw new PlatformNotSupportedException("simulated: no CIDR routing on this platform");
        }

        public void AddDirectRoute(IPAddress destination) { if (ShouldFail(destination, "add-direct")) { return; } Log("add-direct", destination); }
        public void AddTunnelRoute(IPAddress destination) { if (ShouldFail(destination, "add-tunnel")) { return; } Log("add-tunnel", destination); }
        public void AddTunnelSubnet(string cidr) { ShouldFailSubnet(cidr, "add-subnet"); Log($"add-subnet {cidr}"); } // plan exit-node-lan-access: recorded like the /32s so tests can assert on it
        public void RemoveDirectRoute(IPAddress destination) => Log("remove-direct", destination); // best effort by contract — never throws here either
        public void RemoveTunnelRoute(IPAddress destination) => Log("remove-tunnel", destination);
        public void RemoveTunnelSubnet(string cidr) => Log($"remove-subnet {cidr}");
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

    private static ExitRoutingPolicy Policy(string? def, params (string Pattern, string Gw)[] rules) =>
        new(def, rules.Select(r => new ExitNodeRule(Guid.NewGuid().ToString("N"), r.Pattern, r.Gw)));

    // ---- mode selection + per-destination carving ---------------------------------------------------------

    [Fact]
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

    [Fact]
    public void LocalDefault_Mode_Carves_Real_Node_Rule_Ips_Into_The_Tunnel()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60); // rule says a real node → carve INTO the mesh...
        map.Record("other.net", [RuIp], 60);          // no matching rule → follows the local default: already direct, nothing to install

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true);
        r.Apply();

        Assert.Contains("add-tunnel 203.0.113.42", p.Calls); // mail.example.com's IP enters the tunnel via its rule
        Assert.DoesNotContain("add-direct", string.Join("\n", p.Calls));
        Assert.Equal(0, p.Count("remove-global-default"));   // no global default exists in local mode — nothing to remove twice
    }

    [Fact]
    public void First_Matching_Rule_Wins_Across_An_Ips_Several_Domains()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        // One shared/CDN address claimed by BOTH a local rule and a real-node rule — file order decides, like PickExitPeer.
        map.Record("example.ru", [RuIp], 60);
        map.Record("mail.example.com", [RuIp], 60);

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail"), ("example\\.ru$", Gateway.Local)), map, () => null, _ => { }, _statePath, initialLocalMode: true);
        // LOCAL-default mode with the mail rule FIRST in file order → the shared IP goes INTO the tunnel (the earlier real-node rule wins)

        r.Apply();

        Assert.Contains("add-tunnel 198.51.100.7", p.Calls);
        Assert.DoesNotContain("add-direct", string.Join("\n", p.Calls));
    }

    [Fact]
    public void A_Real_Pick_Restores_The_Global_Default_But_Keeps_Local_Rule_Bypass_Routes()
    {
        // Plan rules-override-gateway-pick: matched rules outrank the Connection-page selection — a real pick only replaces the default.
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);
        map.Record("example.ru", [RuIp], 60);

        string? preferred = null; // starts as auto-pick under a local default...
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail"), ("example\\.ru$", Gateway.Local)), map, () => preferred, _ => { }, _statePath, initialLocalMode: true);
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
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

    [Fact]
    public void Apply_Is_A_No_Op_When_Nothing_Changed()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true);
        r.Apply();
        Assert.Equal(1, p.Count("add-tunnel")); // the first pass installs it...

        var before = p.Calls.Count;
        r.Apply(); // ...the second finds kernel state == desired and touches nothing
        Assert.Equal(before, p.Calls.Count);
    }

    [Fact]
    public void A_Failed_Add_Stays_Out_Of_Applied_And_Retries_On_The_Next_Change()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);

        var diags = new List<string>();
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, m => diags.Add(m), _statePath, initialLocalMode: true);
        p.FailAddsFor = [MailIp]; // the kernel refuses this one address (e.g. a transient iproute2 failure)...

        r.Apply();
        Assert.DoesNotContain("add-tunnel 203.0.113.42", p.Calls); // ...so it is NOT counted as applied...
        Assert.Single(diags);                                      // ...and the refusal was diagnosed, not swallowed silently
        map.Record("mail.example.com", [MailIp], 60);              // the next observation change re-derives and retries

        Assert.Contains("add-tunnel 203.0.113.42", p.Calls);       // ...and this time it lands (the failure was one-shot)
    }

    [Fact]
    public void An_Expired_Mapping_Removes_Its_Route_Again()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap(minTtlSeconds: 1, maxTtlSeconds: 2); // a one-second floor so the test can age entries out fast

        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true);
        map.Record("mail.example.com", [MailIp], 1); // clamped to the one-second floor → carved into the tunnel...
        Assert.Contains("add-tunnel 203.0.113.42", p.Calls);

        Thread.Sleep(1_150); // ...until its only name expires — a dead mapping must not keep steering traffic
        r.Apply();           // re-derive: no live mapping → the route goes away again
        Assert.Contains("remove-tunnel 203.0.113.42", p.Calls);
    }

    [Fact]
    public void The_Changed_Event_Drives_Apply_Without_A_Call()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();

        // No explicit Apply at all: the router subscribes to the map in its constructor, so a resolver answer is enough.
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true);
        Assert.Empty(p.Calls); // nothing observed yet — the kernel must stay untouched

        map.Record("mail.example.com", [MailIp], 60); // fires Changed synchronously on this thread → Apply runs inline
        Assert.Contains("add-tunnel 203.0.113.42", p.Calls);
    }

    // ---- teardown + crash recovery -------------------------------------------------------------------------

    [Fact]
    public void Dispose_Removes_Everything_Clears_The_State_File_And_Stops_Listening()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);

        var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true);
        r.Apply();
        Assert.True(File.Exists(_statePath)); // the applied sets are mirrored to disk for crash recovery...

        r.Dispose();
        Assert.Contains("remove-tunnel 203.0.113.42", p.Calls);
        Assert.False(File.Exists(_statePath)); // ...and go away with a clean teardown

        map.Record("mail.example.com", [MailIp], 60); // the handler is unsubscribed — a late answer must not re-apply on a dead session
        Assert.Equal(1, p.Count("add-tunnel"));       // exactly one install ever: from the initial Apply only
    }

    [Fact]
    public void The_State_File_Mirrors_The_Applied_Sets()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60); // → tunnel set (local default mode)

        var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true);
        r.Apply();

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_statePath));
        var tunnelSet = doc.RootElement.GetProperty("Tunnel").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(new[] { "203.0.113.42" }, tunnelSet);
        Assert.Empty(doc.RootElement.GetProperty("Direct").EnumerateArray());

        r.Dispose();
    }

    [Fact]
    public void CleanupLeftovers_Removes_What_A_Killed_Run_Left_Behind_And_Clears_The_File()
    {
        var live = new FakePlatform();
        using (var map = new IpDomainMap())
        {
            map.Record("mail.example.com", [MailIp], 60);
            var r = new LocalExitRouter(live, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, _ => { }, _statePath, initialLocalMode: true);
            r.Apply(); // installs the route AND writes the state file — then this process "dies" without Dispose (no teardown)
        }

        var recovery = new FakePlatform(); // a separate `cleanup-routing` invocation with no live session at all
        LocalExitRouter.CleanupLeftovers(recovery, _statePath);

        Assert.Contains("remove-tunnel 203.0.113.42", recovery.Calls); // every recorded set is removed...
        Assert.False(File.Exists(_statePath));                        // ...and the mirror is cleared so a second run finds nothing
    }

    [Fact]
    public void CleanupLeftovers_Is_A_Quiet_No_Op_Without_A_State_File()
    {
        var p = new FakePlatform();
        LocalExitRouter.CleanupLeftovers(p, _statePath); // never connected here — no file, nothing to do, must not throw
        Assert.Empty(p.Calls);
    }

    [Fact]
    public void CleanupLeftovers_Survives_A_Corrupt_State_File()
    {
        File.WriteAllText(_statePath, "{ this is not json"); // a half-written file from a crash mid-rename (should be rare — the write is atomic)
        var p = new FakePlatform();

        LocalExitRouter.CleanupLeftovers(p, _statePath); // must neither throw nor loop...

        Assert.False(File.Exists(_statePath));           // ...and still clears the garbage so it cannot confuse a later run
    }

    // ---- advertised LAN subnets (plan exit-node-lan-access) ---------------------------------------------------

    [Fact]
    public void Advertised_Lan_Subnets_Enter_The_Tunnel_In_Local_Mode_And_Clear_On_A_Real_Pick()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap(); // no observation needed — subnets come from the directory, not DNS

        string? preferred = null;
        List<string> advertised = ["192.168.50.0/24", " 10.10.0.0/16 "]; // provider shape: raw values as read live (the router trims)
        using var r = new LocalExitRouter(p, () => Policy(Gateway.Local), map, () => preferred, _ => { }, _statePath, initialLocalMode: true, advertisedSubnetsProvider: () => advertised);

        r.Apply(); // LOCAL-default base — every advertised CIDR gets an into-tunnel rule of its own (no catch-all exists to cover them)
        Assert.Contains("add-subnet 192.168.50.0/24", p.Calls);
        Assert.Contains("add-subnet 10.10.0.0/16", p.Calls);

        preferred = "gw-real"; // a real pick restores the TUN base — the catch-all covers everything, so subnet rules go away
        r.Apply();
        Assert.Equal(1, p.Count("install-global-default"));
        Assert.Contains("remove-subnet 192.168.50.0/24", p.Calls);

        preferred = null; // back to local — they come right back (delete-then-add on the platform side makes this idempotent)
        r.Apply();
        Assert.Equal(2, p.Count("add-subnet 192.168.50.0/24"));
    }

    [Fact]
    public void The_Subnet_Set_Tracks_Provider_Changes_And_Dispose_Removes_Everything()
    {
        var p = new FakePlatform();
        using var map = new IpDomainMap();

        List<string> advertised = ["192.168.50.0/24"];
        using (var r = new LocalExitRouter(p, () => Policy(Gateway.Local), map, () => null, _ => { }, _statePath, initialLocalMode: true, advertisedSubnetsProvider: () => advertised))
        {
            r.Apply();
            Assert.Contains("add-subnet 192.168.50.0/24", p.Calls);

            advertised = ["10.10.0.0/16"]; // a gateway's list moved (or it left and another joined) — the engine re-applies from the node event
            r.Apply();
            Assert.Contains("remove-subnet 192.168.50.0/24", p.Calls);
            Assert.Contains("add-subnet 10.10.0.0/16", p.Calls);

            // The state file mirrors the CURRENT set — crash recovery removes exactly what is installed now...
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(_statePath));
            Assert.Equal(new[] { "10.10.0.0/16" }, doc.RootElement.GetProperty("Subnets").EnumerateArray().Select(e => e.GetString()!).ToList());

            r.Dispose(); // ...and a clean teardown removes it from the kernel too
        }
        Assert.Contains("remove-subnet 10.10.0.0/16", p.Calls);
    }

    [Fact]
    public void A_Platform_Without_Cidr_Routing_Refuses_Subnets_Once_And_Keeps_Working()
    {
        var p = new FakePlatform { SubnetsRefused = true }; // macOS/Windows v1: AddTunnelSubnet throws PlatformNotSupportedException by name
        using var map = new IpDomainMap();
        map.Record("mail.example.com", [MailIp], 60);

        List<string> advertised = ["192.168.50.0/24"];
        var diag = new List<string>();
        using (var r = new LocalExitRouter(p, () => Policy(Gateway.Local, ("^mail\\.", "gw-mail")), map, () => null, m => diag.Add(m), _statePath, initialLocalMode: true, advertisedSubnetsProvider: () => advertised))
        {
            r.Apply(); // the per-IP machinery keeps working...
            Assert.Contains("add-tunnel 203.0.113.42", p.Calls);
            Assert.DoesNotContain("add-subnet ", string.Join("\n", p.Calls)); // ...but nothing subnet-shaped was installed
            Assert.Equal(1, p.Count("add-subnet-FAILED"));                    // and the refusal is recorded exactly once for this pass

            map.Record("other.net", [RuIp], 60); // a later change re-applies — no second burst of refusals (the flag stops it)
        }
        Assert.Equal(1, p.Count("add-subnet-FAILED")); // still one: the platform-level refusal is remembered for the whole session
        Assert.Single(diag, m => m.Contains("not supported on this platform")); // ...and so is its log line — no flood on every map change (xUnit2031: predicate overload)
    }

    [Fact]
    public void CleanupLeftovers_Also_Removes_Advertised_Subs_From_The_State_File()
    {
        var live = new FakePlatform();
        List<string> advertised = ["192.168.50.0/24"];
        using (var map = new IpDomainMap())
        {
            var r = new LocalExitRouter(live, () => Policy(Gateway.Local), map, () => null, _ => { }, _statePath, initialLocalMode: true, advertisedSubnetsProvider: () => advertised);
            r.Apply(); // installs + mirrors — then this process "dies" without Dispose (no teardown)
        }

        var recovery = new FakePlatform(); // a separate `cleanup-routing` invocation with no live session at all
        LocalExitRouter.CleanupLeftovers(recovery, _statePath);
        Assert.Contains("remove-subnet 192.168.50.0/24", recovery.Calls); // the advertised-LAN rules a killed run left behind go too...
        Assert.False(File.Exists(_statePath));                            // ...and the mirror is cleared so a second run finds nothing

        // A PRE-FEATURE state file (no Subnets key) still cleans up fine — old shape parses, nothing extra to remove.
        File.WriteAllText(_statePath, """{"Direct":[],"Tunnel":["203.0.113.42"]}""");
        var recovery2 = new FakePlatform();
        LocalExitRouter.CleanupLeftovers(recovery2, _statePath);
        Assert.Contains("remove-tunnel 203.0.113.42", recovery2.Calls);
        Assert.DoesNotContain("remove-subnet", string.Join("\n", recovery2.Calls));
    }
}
