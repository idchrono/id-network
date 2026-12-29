using System.Reflection;
using IdNet.Client;
using IdNet.Client.OpenWrt;
using IdNet.Client.Platform;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OpenWrt WAN-resolver detection parsers (spec #380, Approach §3): pure functions over captured
/// <c>/tmp/resolv.conf.auto</c> text and <c>ubus call network.interface.wan status</c> JSON. The contract is the
/// system-dns #167 one: every returned address is a storable plain forwarder entry (loopback/any/IPv6 out — never
/// dnsmasq's own stub, or the chain loops), deduped in order, and malformed input reads as the honest empty list.</summary>
public class OpenWrtSystemDnsTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResolvConfAuto_Reads_Nameservers_And_Filters_Loopback_Any_And_V6()
    {
        const string content =
            "# netifd WAN resolvers\n" +
            "nameserver 1.2.3.4\n" +
            "nameserver 5.6.7.8\n" +
            "nameserver 127.0.0.1\n" +   // dnsmasq's loopback stub — never report it (loop avoidance)
            "nameserver 0.0.0.0\n" +
            "nameserver ::1\n" +
            "nameserver 1.2.3.4\n";      // dedupe

        var servers = OpenWrtSystemDns.ParseResolvConfAuto(content);
        Assert.Equal(["1.2.3.4", "5.6.7.8"], servers.Select(s => s.Address));
        Assert.All(servers, s => Assert.Equal("resolv.conf.auto", s.Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResolvConfAuto_Strips_The_Zone_Suffix()
    {
        var servers = OpenWrtSystemDns.ParseResolvConfAuto("nameserver 1.2.3.4%eth0\n");
        Assert.Equal(["1.2.3.4"], servers.Select(s => s.Address));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ResolvConfAuto_All_Loopback_Is_Empty() =>
        Assert.Empty(OpenWrtSystemDns.ParseResolvConfAuto("nameserver 127.0.0.1\nnameserver 127.0.0.53\n"));

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ubus_Status_Reads_Dns_Server_Arrays_And_Filters_Loopback()
    {
        const string json =
            "{\"device\":\"eth0\",\"up\":true,\"dns-server\":[\"1.2.3.4\",\"127.0.0.1\",\"8.8.8.8\"]," +
            "\"inactive\":{\"dns-server\":[\"9.9.9.9\"]}}";

        var servers = OpenWrtSystemDns.ParseUbusDns(json);
        Assert.Equal(["1.2.3.4", "8.8.8.8", "9.9.9.9"], servers.Select(s => s.Address));
        Assert.All(servers, s => Assert.Equal("wan (ubus)", s.Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ubus_Status_Dedupes_Across_Arrays()
    {
        const string json = "{\"dns-server\":[\"1.2.3.4\"],\"inactive\":{\"dns-server\":[\"1.2.3.4\",\"5.6.7.8\"]}}";
        Assert.Equal(["1.2.3.4", "5.6.7.8"], OpenWrtSystemDns.ParseUbusDns(json).Select(s => s.Address));
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("{")]
    [InlineData("{\"dns-server\":\"1.2.3.4\"}")] // a string, not an array — nothing to read
    public void Ubus_Garbage_Is_Empty(string json) => Assert.Empty(OpenWrtSystemDns.ParseUbusDns(json));

    // ---- the operator's dnsmasq upstreams (spec #619 item 6) ------------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Dnsmasq_Upstreams_Keep_Https_Dns_Proxy_And_Drop_The_Stub_And_The_Resolvers_Bind()
    {
        // The operator's upstreams — https-dns-proxy's 127.0.0.1#5053/#5054 survive: a loopback entry with a
        // NON-default port is exactly what the WAN list (and the grammar) could never express. The dnsmasq stub and
        // the session resolver's own bind — both loopback :53 on this platform — are out; bare addresses keep
        // dnsmasq's :53 default; garbage, IPv6, 0.0.0.0, bad ports and duplicates are out.
        var servers = OpenWrtSystemDns.ParseDnsmasqServers(
            ["127.0.0.1#5053", "127.0.0.1#5054", "127.0.0.1#53", "127.0.0.2#53", "213.87.74.21", "127.0.0.1#5053", "0.0.0.0", "::1", "garbage", "1.2.3.4#99999", "1.2.3.4"],
            "dnsmasq (uci)");
        Assert.Equal(["127.0.0.1", "127.0.0.1", "213.87.74.21", "1.2.3.4"], servers.Select(s => s.Address));
        Assert.Equal([5053, 5054, 53, 53], servers.Select(s => s.Port));
        Assert.All(servers, s => Assert.Equal("dnsmasq (uci)", s.Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Live_Operator_Config_Is_Read_Directly_The_Redirect_Reads_The_Snapshot()
    {
        // The live section decides the source (spec #619 item 6): the operator's own config is read as-is; when the
        // live section carries the redirect signature AND a snapshot backs it, the PERSISTED snapshot carries the
        // operator's upstreams (the live list would point the chain back at the resolver).
        var live = new OpenWrtDns.DnsSnapshot(null, ["127.0.0.1#5053", "213.87.74.21"]);
        var redirected = new OpenWrtDns.DnsSnapshot("1", ["127.0.0.2#53"]);
        var saved = new OpenWrtDns.DnsSnapshot(null, ["127.0.0.1#5053", "127.0.0.1#5054"]);

        var own = OpenWrtSystemDns.SelectOperatorUpstreamSource(live, saved);
        Assert.Equal(["127.0.0.1#5053", "213.87.74.21"], own.Servers);
        Assert.Equal("dnsmasq (uci)", own.Source);

        var viaSnapshot = OpenWrtSystemDns.SelectOperatorUpstreamSource(redirected, saved);
        Assert.Equal(["127.0.0.1#5053", "127.0.0.1#5054"], viaSnapshot.Servers);
        Assert.Equal("dnsmasq (snapshot)", viaSnapshot.Source);

        // A redirect-shaped live section with NO snapshot behind it reads the LIVE list (F1): the operator's own
        // https-dns-proxy setup carries the same signature as idnet's redirect and must not be dropped. A genuine
        // idnet redirect's list is its own loopback :53 bind — ParseDnsmasqServers excludes it (the chain-loop
        // guard), so it reads as the honest empty list: the WAN fallback, never a loop.
        var noSnapshot = OpenWrtSystemDns.SelectOperatorUpstreamSource(redirected, null);
        Assert.Equal(["127.0.0.2#53"], noSnapshot.Servers);
        Assert.Equal("dnsmasq (uci)", noSnapshot.Source);
        Assert.Empty(OpenWrtSystemDns.ParseDnsmasqServers(noSnapshot.Servers, noSnapshot.Source));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Proxy_Operators_Own_Config_Is_Read_When_No_Snapshot_Backs_The_Signature()
    {
        // F1 (spec #619 item 6): a pure https-dns-proxy operator config — noresolv='1' + 127.0.0.1#5053/#5054, the
        // standard setup — carries the redirect signature yet is the operator's own config, and the signature cannot
        // tell it from idnet's own redirect. With no snapshot present (first connect, or after a clean uninstall) the
        // live list is parsed: the proxy upstreams are read WITH their ports, and the WAN fallback is never reached
        // for a router that has upstreams of its own.
        var proxy = new OpenWrtDns.DnsSnapshot("1", ["127.0.0.1#5053", "127.0.0.1#5054"]);
        Assert.True(OpenWrtDns.LooksRedirected(proxy)); // the signature reads it as a redirect…

        var picked = OpenWrtSystemDns.SelectOperatorUpstreamSource(proxy, null);
        Assert.Equal(["127.0.0.1#5053", "127.0.0.1#5054"], picked.Servers);
        Assert.Equal("dnsmasq (uci)", picked.Source);

        var servers = OpenWrtSystemDns.ParseDnsmasqServers(picked.Servers, picked.Source);
        Assert.Equal(["127.0.0.1", "127.0.0.1"], servers.Select(s => s.Address));
        Assert.Equal([5053, 5054], servers.Select(s => s.Port)); // …and the live list still yields the upstreams
        Assert.All(servers, s => Assert.Equal("dnsmasq (uci)", s.Source));
    }
}

/// <summary>The F4 pin (spec #619 item 6 / KB openwrt-client): a MISSING or CORRUPT snapshot behind a live
/// redirect-shaped section reads as the honest empty list with ONE debug line naming it (the WAN fallback stays).
/// It swaps the process-wide PATH (the fake `uci`) and <see cref="ConfigPaths.OverrideDirectory"/> (the snapshot
/// path), so it rides the engine-shared collection's serialization — the one OpenWrtPlatformTests and
/// OpenWrtGatewayTests carry for their OverrideDirectory swaps (issue #628: a "config-paths" collection with no
/// other members ran IN PARALLEL with those swappers — a concurrent swap of the process-wide override made this
/// test's SnapshotPath resolve inside another test's not-yet-created state dir, a DirectoryNotFoundException).</summary>
[Collection("engine-shared")]
public class OpenWrtSystemDnsSnapshotLogTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Missing_Or_Corrupt_Snapshot_Over_A_Live_Redirect_Logs_One_Debug_Line_And_Reads_The_Honest_Empty_List()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the fake `uci` below is a POSIX shell script — the suite's host is Linux (the CI .NET job is Linux-only)
        }

        // The live section comes from a fake `uci` on PATH carrying the redirect signature (noresolv='1' + a loopback
        // server#port — the shape a genuine idnet redirect leaves behind); the snapshot path resolves inside the
        // test's own state dir, never the real one. DetectOperatorUpstreams is the unit the finding names — it is
        // private and caches nothing itself (the 5 s Detect() cache would serve the second case a stale answer).
        var dir = TestTempDir.Create("openwrt-dns-snapshot");
        var bin = Path.Combine(dir, "bin");
        Directory.CreateDirectory(bin);
        var uci = Path.Combine(bin, "uci");
        File.WriteAllText(uci, "#!/bin/sh\necho \"dhcp.@dnsmasq[0].noresolv='1'\"\necho \"dhcp.@dnsmasq[0].server='127.0.0.2#53'\"\n");
        File.SetUnixFileMode(uci, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        var detect = typeof(OpenWrtSystemDns).GetMethod("DetectOperatorUpstreams", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        var previousDir = ConfigPaths.OverrideDirectory;
        var previousLevel = AppLog.MinimumLevel;
        try
        {
            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + previousPath);
            ConfigPaths.OverrideDirectory = dir;
            AppLog.MinimumLevel = AppLog.ClientDefaultLevel; // the ring keeps debug whatever an earlier test left the switch at

            // Case 1 — missing: the live section carries the redirect signature, no snapshot file stands. The honest
            // empty list (the live loopback :53 bind is excluded) WITH the one promised debug line.
            Assert.Empty((IReadOnlyList<SystemDnsServer>)detect.Invoke(null, null)!);
            Assert.Single(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Debug
                && e.Message.StartsWith("system-dns: the dnsmasq snapshot is missing", StringComparison.Ordinal));

            // Case 2 — corrupt: the snapshot file stands but does not parse (a partial write / a power cut) — the
            // same honest empty list, the same one-line promise, named for what it is.
            File.WriteAllText(OpenWrtDns.SnapshotPath, "not json");
            Assert.Empty((IReadOnlyList<SystemDnsServer>)detect.Invoke(null, null)!);
            Assert.Single(AppLog.Entries(), e => e.Level == IdNet.Core.Logging.LogLevel.Debug
                && e.Message.StartsWith("system-dns: the dnsmasq snapshot is corrupt", StringComparison.Ordinal));
        }
        finally
        {
            AppLog.MinimumLevel = previousLevel;
            ConfigPaths.OverrideDirectory = previousDir;
            Environment.SetEnvironmentVariable("PATH", previousPath); // null restores "unset", exactly as found
        }
    }
}
