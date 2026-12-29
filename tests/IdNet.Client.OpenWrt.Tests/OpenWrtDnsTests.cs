using IdNet.Client.OpenWrt;
using IdNet.Core.Net;
using Xunit;

namespace IdNet.Tests;

/// <summary>The OpenWrt dnsmasq upstream chain's command lists + snapshot parser (spec #380, Approach §3): pure data,
/// asserted NetConfig-style. dnsmasq holds :53 for the LAN, so the redirect points it at the session resolver's ACTUAL
/// loopback bind (the engine's bind-fallback pick) with noresolv=1 (never read resolv.conf back into itself); the
/// original upstreams are snapshotted and restored so the router is never left without DNS.</summary>
public class OpenWrtDnsTests
{
    private static string[] Render(IReadOnlyList<NetCommand> cmds) => [.. cmds.Select(c => c.ToString())];

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Points_Dnsmasq_At_The_Resolver_With_Noresolv_And_Restarts()
    {
        var cmds = OpenWrtDns.InstallCommands("127.0.0.2", 53);
        Assert.Equal(new[]
        {
            "uci set dhcp.@dnsmasq[0].noresolv=1",
            "uci delete dhcp.@dnsmasq[0].server",
            "uci add_list dhcp.@dnsmasq[0].server=127.0.0.2#53",
            "uci commit dhcp",
            "/etc/init.d/dnsmasq restart",
        }, Render(cmds));
        Assert.True(cmds[1].Quiet); // the server list may be absent on a clean host
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Install_Uses_The_Actual_Bind_Address_Not_Assumed_Loopback()
    {
        // The engine's bind-fallback ladder can pick 127.0.0.3 when dnsmasq squats 127.0.0.1:53 — the upstream must
        // name THAT address, or the chain loops back into dnsmasq.
        Assert.Contains("uci add_list dhcp.@dnsmasq[0].server=127.0.0.3#53", Render(OpenWrtDns.InstallCommands("127.0.0.3", 53)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restore_Puts_Back_The_Captured_Noresolv_And_Server_List()
    {
        var cmds = OpenWrtDns.RestoreCommands(new OpenWrtDns.DnsSnapshot("1", ["1.2.3.4", "5.6.7.8"]));
        Assert.Equal(new[]
        {
            "uci set dhcp.@dnsmasq[0].noresolv=1",
            "uci delete dhcp.@dnsmasq[0].server",
            "uci add_list dhcp.@dnsmasq[0].server=1.2.3.4",
            "uci add_list dhcp.@dnsmasq[0].server=5.6.7.8",
            "uci commit dhcp",
            "/etc/init.d/dnsmasq restart",
        }, Render(cmds));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restore_Deletes_An_Unset_Noresolv_And_An_Empty_Server_List()
    {
        var cmds = OpenWrtDns.RestoreCommands(new OpenWrtDns.DnsSnapshot(null, []));
        Assert.Equal(new[]
        {
            "uci delete dhcp.@dnsmasq[0].noresolv",
            "uci delete dhcp.@dnsmasq[0].server",
            "uci commit dhcp",
            "/etc/init.d/dnsmasq restart",
        }, Render(cmds));
        Assert.True(cmds[0].Quiet);
        Assert.True(cmds[1].Quiet);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseSnapshot_Reads_Noresolv_And_The_Server_List_Ignoring_Other_Options()
    {
        const string uciShow =
            "dhcp.@dnsmasq[0]=dnsmasq\n" +
            "dhcp.@dnsmasq[0].noresolv='1'\n" +
            "dhcp.@dnsmasq[0].server='1.2.3.4' '5.6.7.8'\n" +
            "dhcp.@dnsmasq[0].local='/idnet/'\n" +
            "dhcp.@dnsmasq[0].domain='lan'\n";

        var snapshot = OpenWrtDns.ParseSnapshot(uciShow);
        Assert.Equal("1", snapshot.NoResolv);
        Assert.Equal(["1.2.3.4", "5.6.7.8"], snapshot.Servers);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void ParseSnapshot_Of_A_Clean_Section_Is_Null_And_Empty()
    {
        var snapshot = OpenWrtDns.ParseSnapshot("dhcp.@dnsmasq[0]=dnsmasq\ndhcp.@dnsmasq[0].local='/idnet/'\n");
        Assert.Null(snapshot.NoResolv);
        Assert.Empty(snapshot.Servers);
    }

    // ---- #452: atomic snapshots and safe recovery of a broken one --------------------------------------------------

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Truncated_Dns_Snapshot_Parses_As_Missing()
    {
        // A partial write (ENOSPC mid-write, a power cut) must never read as a snapshot — it reads as missing,
        // and the recovery rules (RestorePlan / RecaptureSnapshot) decide instead.
        Assert.Null(OpenWrtDns.ParseSnapshotFile(""));
        Assert.Null(OpenWrtDns.ParseSnapshotFile("   "));
        Assert.Null(OpenWrtDns.ParseSnapshotFile("not json at all"));

        var complete = System.Text.Json.JsonSerializer.Serialize(new OpenWrtDns.DnsSnapshot("1", ["1.2.3.4"]));
        Assert.Null(OpenWrtDns.ParseSnapshotFile(complete[..(complete.Length - 4)])); // truncated mid-document

        var parsed = OpenWrtDns.ParseSnapshotFile(complete);
        Assert.Equal("1", parsed!.NoResolv);
        Assert.Equal(["1.2.3.4"], parsed.Servers);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Restore_Plan_For_A_Truncated_Snapshot_Resets_Only_An_Idnet_Redirect()
    {
        // The #452 regression pin: with an UNPARSABLE snapshot, only idnet's own redirect signature is reset —
        // on f4a65376 the stuck redirect was never restored (the file failed to parse and was kept forever).
        Assert.Null(OpenWrtDns.ParseSnapshotFile("{\"NoResolv\":\"1\",\"Ser")); // the truncated snapshot reads as missing

        var stuck = OpenWrtDns.ParseSnapshot("dhcp.@dnsmasq[0]=dnsmasq\n" +
                                            "dhcp.@dnsmasq[0].noresolv='1'\n" +
                                            "dhcp.@dnsmasq[0].server='127.0.0.2#5353'\n");
        Assert.Equal(new[]
        {
            "uci delete dhcp.@dnsmasq[0].noresolv",
            "uci delete dhcp.@dnsmasq[0].server",
            "uci commit dhcp",
            "/etc/init.d/dnsmasq restart",
        }, Render(OpenWrtDns.RestorePlan(null, stuck)));
        Assert.True(OpenWrtDns.RestorePlan(null, stuck)[0].Quiet);
        Assert.True(OpenWrtDns.RestorePlan(null, stuck)[1].Quiet);

        // The operator's own config is never touched: stock dnsmasq, or a foreign upstream, plans nothing.
        Assert.Empty(OpenWrtDns.RestorePlan(null, OpenWrtDns.ParseSnapshot("dhcp.@dnsmasq[0]=dnsmasq\n")));
        Assert.Empty(OpenWrtDns.RestorePlan(null, OpenWrtDns.ParseSnapshot("dhcp.@dnsmasq[0]=dnsmasq\n" +
                                                                           "dhcp.@dnsmasq[0].server='1.1.1.1'\n")));

        // A parsable snapshot still restores exactly what it captured.
        var saved = new OpenWrtDns.DnsSnapshot("1", ["1.2.3.4"]);
        Assert.Equal(Render(OpenWrtDns.RestoreCommands(saved)), Render(OpenWrtDns.RestorePlan(saved, stuck)));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Recapture_Over_A_Live_Redirect_Snapshots_Stock_Dnsmasq()
    {
        // A crashed run's stuck redirect recaptures as the OpenWrt default — the snapshot that restores it
        // re-applies stock, not the redirect itself; any other live section is snapshotted as-is.
        var redirected = OpenWrtDns.ParseSnapshot("dhcp.@dnsmasq[0]=dnsmasq\n" +
                                                  "dhcp.@dnsmasq[0].noresolv='1'\n" +
                                                  "dhcp.@dnsmasq[0].server='127.0.0.2#5353'\n");
        var recaptured = OpenWrtDns.RecaptureSnapshot(redirected);
        Assert.Null(recaptured.NoResolv);
        Assert.Empty(recaptured.Servers);
        Assert.Equal(OpenWrtDns.StockSnapshot, recaptured);

        var operators = OpenWrtDns.ParseSnapshot("dhcp.@dnsmasq[0]=dnsmasq\n" +
                                                 "dhcp.@dnsmasq[0].noresolv='0'\n" +
                                                 "dhcp.@dnsmasq[0].server='1.1.1.1' '9.9.9.9'\n");
        Assert.Equal(operators, OpenWrtDns.RecaptureSnapshot(operators));
    }
}
