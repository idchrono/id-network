using System.Net;
using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups step 6.4 under plan one-routing-table #283: the per-flow APP identity, pure so it runs
/// off-device. A new flow's owner uid (<c>getConnectionOwnerUid</c>) → that uid's packages (<c>getPackagesForUid</c>) → the FIRST
/// of them an enabled app row names (gateway, local or block alike — the row says what it does; the resolver only says WHO);
/// every other outcome (an app no row names, an unknown owner, no packages, a failed lookup) is null — no opinion, the table never
/// sees an app for that flow. One lookup per flow (protocol + source port + destination + destination port), forgotten after 2 idle
/// minutes (UDP) / 30 (TCP), at most 8 192 flows; a table change reaches new flows only; a failing lookup warns at most once a
/// minute. Fake system lookups and a fake clock — no device. Plan macos-app-groups generalised the uid to an owner key (macOS: a
/// pid) with a constructor-set owner TTL; these Android-shaped tests run on the defaults.
public sealed class AppFlowGatewayResolverTests
{
    private const int VideoUid = 10_101;   // org.example.video — app row → gw-eu
    private const int MusicUid = 10_102;   // org.example.music — app row → gw-us
    private const int BrowserUid = 10_103; // org.example.browser — app row without a node (""): the identity still answers
    private const int MapsUid = 10_104;    // org.example.maps — app row local
    private const int OtherUid = 10_105;   // org.example.other — no row names it
    private const int EmptyUid = 10_106;   // a uid without packages
    private const int SharedUid = 10_107;  // several packages under one shared uid

    private static readonly uint Self = Ipv4Cidr.ToUInt32(IPAddress.Parse("100.64.0.7"));  // the session's tunnel address
    private static readonly uint Web = Ipv4Cidr.ToUInt32(IPAddress.Parse("203.0.113.10"));

    private readonly Dictionary<int, int> _owners = [];      // source port → the uid owning that socket (absent: unknown owner)
    private readonly Dictionary<int, string[]> _packages = new()
    {
        [VideoUid] = ["org.example.video"],
        [MusicUid] = ["org.example.music"],
        [BrowserUid] = ["org.example.browser"],
        [MapsUid] = ["org.example.maps"],
        [OtherUid] = ["org.example.other"],
        [EmptyUid] = [],
    };

    private readonly List<string> _warnings = [];
    private AppRoutes _routes = AppRoutes.FromRules(
    [
        new RoutingSettings.RuleRecord("r1", "app", "org.example.video", "gateway", "gw-eu"),
        new RoutingSettings.RuleRecord("r2", "app", "org.example.music", "gateway", "gw-us"),
        new RoutingSettings.RuleRecord("r3", "app", "org.example.browser", "gateway"),     // a row without a node still names the app
        new RoutingSettings.RuleRecord("r4", "app", "org.example.maps", "local"),          // the local row names its app too
    ]);

    private long _now = 1_000;
    private int _ownerLookups;
    private int _packageLookups;
    private int _routeReads;
    private Exception? _ownerFailure;
    private Exception? _packagesFailure;
    private Exception? _routesFailure;

    private AppFlowGatewayResolver NewResolver() => new(OwnerOf, PackagesOf, RoutesNow, () => _now, _warnings.Add);

    private int? OwnerOf(FlowKey flow)
    {
        _ownerLookups++;
        if (_ownerFailure is { } failure)
        {
            throw failure;
        }

        return _owners.TryGetValue(flow.SrcPort, out var uid) ? uid : null;
    }

    private IReadOnlyList<string> PackagesOf(int uid)
    {
        _packageLookups++;
        if (_packagesFailure is { } failure)
        {
            throw failure;
        }

        return _packages.TryGetValue(uid, out var packages) ? packages : [];
    }

    private AppRoutes RoutesNow()
    {
        _routeReads++;
        if (_routesFailure is { } failure)
        {
            throw failure;
        }

        return _routes;
    }

    /// <summary>A flow from source port <paramref name="port"/>, whose socket <paramref name="uid"/> owns (null: the system knows no owner).</summary>
    private FlowKey Flow(int? uid, int port, byte protocol = AppFlowGatewayResolver.IpProtoTcp)
    {
        if (uid is { } owner)
        {
            _owners[port] = owner;
        }

        return new FlowKey(protocol, Self, port, Web, 443);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Row_Named_App_Answers_Its_Id_Every_Protocol()
    {
        var resolver = NewResolver();

        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_001)));
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_002, AppFlowGatewayResolver.IpProtoUdp))); // UDP alike
        Assert.Equal("org.example.music", resolver.AppFor(Flow(MusicUid, 40_003)));
        Assert.Empty(_warnings);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Apps_Without_A_Node_And_Local_Row_Apps_Are_Named_Too_The_Table_Decides_What_They_Do()
    {
        var resolver = NewResolver();

        Assert.Equal("org.example.browser", resolver.AppFor(Flow(BrowserUid, 40_001))); // its row names no node — the id still rides the query
        Assert.Equal("org.example.maps", resolver.AppFor(Flow(MapsUid, 40_002)));       // a local row's app is an app too
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData(OtherUid)] // no row names it
    [InlineData(EmptyUid)] // a uid without packages
    [InlineData(null)]     // the system knows no owner (Process.INVALID_UID)
    public void Anything_A_Row_Never_Names_Has_No_Opinion_And_Is_Cached_As_None(int? uid)
    {
        var resolver = NewResolver();
        var flow = Flow(uid, 40_001);

        Assert.Null(resolver.AppFor(flow));
        Assert.Null(resolver.AppFor(flow)); // its next packet: the cached "none", nothing asked again
        Assert.Equal(1, _ownerLookups);
        Assert.Equal(1, resolver.FlowCount);
        Assert.Empty(_warnings);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Shared_Uid_Follows_Its_First_Package_That_A_Row_Names()
    {
        var resolver = NewResolver();
        _packages[SharedUid] = ["org.example.other", "org.example.maps", "org.example.music", "org.example.video"];

        // org.example.other is named by no row; the first named package (maps, its row says local) decides — the later
        // ones (music, video) do not: the identity seam stays a single deterministic answer per flow.
        Assert.Equal("org.example.maps", resolver.AppFor(Flow(SharedUid, 40_001)));

        _packages[SharedUid + 1] = ["org.example.browser", "org.example.video"];
        Assert.Equal("org.example.browser", resolver.AppFor(Flow(SharedUid + 1, 40_002))); // a row without a node names its app all the same
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Cache_Hit_Asks_Nothing_And_Every_Field_Of_The_Key_Names_Another_Flow()
    {
        var resolver = NewResolver();
        var flow = Flow(VideoUid, 40_001);

        Assert.Equal("org.example.video", resolver.AppFor(flow));
        Assert.Equal("org.example.video", resolver.AppFor(flow));
        Assert.Equal((1, 1, 1), (_ownerLookups, _packageLookups, _routeReads)); // the hit asked nothing, not even the routes

        Assert.Equal("org.example.video", resolver.AppFor(flow with { Protocol = AppFlowGatewayResolver.IpProtoUdp }));
        Assert.Equal("org.example.video", resolver.AppFor(flow with { DstIp = Web + 1 }));
        Assert.Equal("org.example.video", resolver.AppFor(flow with { DstPort = 8443 }));
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_002)));
        Assert.Equal(5, _ownerLookups);   // four more flows, one owner lookup each…
        Assert.Equal(1, _packageLookups); // …the uid's packages were cached
        Assert.Equal(5, resolver.FlowCount);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Udp_Flows_Are_Forgotten_After_Two_Idle_Minutes_And_Tcp_Flows_After_Thirty()
    {
        var resolver = NewResolver();
        var udp = Flow(VideoUid, 40_001, AppFlowGatewayResolver.IpProtoUdp);
        var tcp = Flow(VideoUid, 40_002);
        resolver.AppFor(udp);
        resolver.AppFor(tcp);
        Assert.Equal(2, _ownerLookups);

        _now += AppFlowGatewayResolver.UdpIdleMs - 1;
        Assert.Equal("org.example.video", resolver.AppFor(udp)); // a packet just inside the idle limit keeps the flow (and restarts its idle time)
        Assert.Equal(2, _ownerLookups);

        _now += AppFlowGatewayResolver.UdpIdleMs;        // 2 idle minutes since that packet
        Assert.Equal("org.example.video", resolver.AppFor(udp));
        Assert.Equal(3, _ownerLookups);                  // forgotten: asked anew
        Assert.Equal("org.example.video", resolver.AppFor(tcp)); // TCP idle for ≈ 4 min: still known
        Assert.Equal(3, _ownerLookups);

        _now += AppFlowGatewayResolver.TcpIdleMs - 1;
        Assert.Equal("org.example.video", resolver.AppFor(tcp)); // just inside 30 idle minutes
        Assert.Equal(3, _ownerLookups);

        _now += AppFlowGatewayResolver.TcpIdleMs;        // 30 idle minutes since that packet
        Assert.Equal("org.example.video", resolver.AppFor(tcp));
        Assert.Equal(4, _ownerLookups);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Cache_Never_Holds_More_Than_8192_Flows_The_Least_Recently_Seen_Goes_First()
    {
        var resolver = NewResolver();
        var first = Flow(VideoUid, 40_001);
        FlowKey Nth(int n) => first with { DstIp = first.DstIp + (uint)n };

        for (var n = 0; n < AppFlowGatewayResolver.MaxFlows; n++)
        {
            resolver.AppFor(Nth(n));
            _now++;
        }

        Assert.Equal(8192, resolver.FlowCount);

        resolver.AppFor(Nth(0)); // the oldest flow sends again: Nth(1) is the least recently seen now
        _now++;
        resolver.AppFor(Nth(AppFlowGatewayResolver.MaxFlows)); // full of live flows: one goes
        Assert.Equal(AppFlowGatewayResolver.MaxFlows, resolver.FlowCount);

        var lookups = _ownerLookups;
        resolver.AppFor(Nth(0));
        Assert.Equal(lookups, _ownerLookups);     // kept
        resolver.AppFor(Nth(1));
        Assert.Equal(lookups + 1, _ownerLookups); // evicted: asked anew on its next packet…
        Assert.Equal(AppFlowGatewayResolver.MaxFlows, resolver.FlowCount); // …and still never more than the cap
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Full_Cache_Drops_Its_Expired_Flows_On_The_Next_Insert()
    {
        var resolver = NewResolver();
        var first = Flow(VideoUid, 40_001, AppFlowGatewayResolver.IpProtoUdp);
        for (var n = 0; n < AppFlowGatewayResolver.MaxFlows; n++)
        {
            resolver.AppFor(first with { DstPort = 1 + n });
        }

        _now += AppFlowGatewayResolver.UdpIdleMs; // every UDP flow idle for 2 minutes
        Assert.Equal(AppFlowGatewayResolver.MaxFlows, resolver.FlowCount); // nothing is swept before the cache must grow…

        resolver.AppFor(Flow(VideoUid, 40_002));
        Assert.Equal(1, resolver.FlowCount); // …then every expired flow goes at once
    }

    [Theory(Timeout = TestTimeouts.DefaultMs)]
    [InlineData("owner")]
    [InlineData("packages")]
    [InlineData("routes")]
    public void A_Failing_Lookup_Answers_Null_And_Warns_At_Most_Once_A_Minute(string failing)
    {
        var failure = new InvalidOperationException("binder died");
        switch (failing)
        {
            case "owner":
                _ownerFailure = failure;
                break;
            case "packages":
                _packagesFailure = failure;
                break;
            default:
                _routesFailure = failure;
                break;
        }

        var resolver = NewResolver();

        Assert.Null(resolver.AppFor(Flow(VideoUid, 40_001)));
        _now += 30_000;
        Assert.Null(resolver.AppFor(Flow(VideoUid, 40_002)));
        _now += AppFlowGatewayResolver.WarnIntervalMs - 30_000 - 1; // 59.999 s after the first warning
        Assert.Null(resolver.AppFor(Flow(VideoUid, 40_003)));
        var warning = Assert.Single(_warnings);
        Assert.Contains("InvalidOperationException: binder died", warning);

        _now += 1; // a minute after the first warning
        Assert.Null(resolver.AppFor(Flow(VideoUid, 40_004)));
        Assert.Equal(2, _warnings.Count);
        Assert.Contains("(+2 suppressed)", _warnings[1]);

        var asked = (_ownerLookups, _packageLookups, _routeReads);
        Assert.Null(resolver.AppFor(Flow(VideoUid, 40_001))); // a failed flow is cached like any answer: its next packet asks nothing
        Assert.Equal(asked, (_ownerLookups, _packageLookups, _routeReads));

        (_ownerFailure, _packagesFailure, _routesFailure) = (null, null, null);
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_005))); // the lookups work again: new flows resolve
        Assert.Equal(2, _warnings.Count);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Rows_Change_Reaches_New_Flows_Only()
    {
        var resolver = NewResolver();
        var open = Flow(VideoUid, 40_001);
        Assert.Equal("org.example.video", resolver.AppFor(open));

        _routes = AppRoutes.FromRules([new RoutingSettings.RuleRecord("r1", "app", "org.example.video", "gateway", "gw-us")]); // the row switched node — the identity is unchanged, the TABLE reads the node per packet
        Assert.Equal("org.example.video", resolver.AppFor(open));
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_002)));

        _routes = AppRoutes.Empty; // the row is gone
        Assert.Equal("org.example.video", resolver.AppFor(open));                  // an open flow keeps the identity it was given
        Assert.Null(resolver.AppFor(Flow(VideoUid, 40_003)));                       // a new one: no row, no question asked
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void While_No_Row_Names_An_App_The_System_Is_Not_Asked()
    {
        var resolver = NewResolver();
        _routes = AppRoutes.Empty; // the identity seam sleeps until the table names at least one app

        Assert.Null(resolver.AppFor(Flow(VideoUid, 40_002)));

        Assert.Equal((0, 0), (_ownerLookups, _packageLookups)); // the answer is null whoever owns the flow: no binder call
        Assert.Equal(1, resolver.FlowCount);                    // still cached — the routes are not re-read per packet
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Local_Row_Names_Its_App_And_A_Blocked_One_Keeps_Its_Identity()
    {
        // Built straight from table rows (plan one-routing-table #283): membership stays gateway/local, identity also covers block.
        var resolver = NewResolver();
        _routes = AppRoutes.FromRules(
        [
            new IdNet.Client.Storage.RoutingSettings.RuleRecord("r1", "app", "org.example.maps", "local", null, true),
            new IdNet.Client.Storage.RoutingSettings.RuleRecord("r2", "app", "org.example.video", "block", null, true),
        ]);

        Assert.Equal("org.example.maps", resolver.AppFor(Flow(MapsUid, 40_001)));
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_002))); // a block row's app is named — its own row refuses

        Assert.Equal((2, 2), (_ownerLookups, _packageLookups));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Only_Tcp_And_Udp_Flows_Are_Looked_Up()
    {
        var resolver = NewResolver();

        Assert.Null(resolver.AppFor(new FlowKey(1, Self, 0, Web, 0))); // ICMP: the owner lookup takes TCP / UDP only

        Assert.Equal((0, 0, 0), (_ownerLookups, _packageLookups, _routeReads));
        Assert.Equal(0, resolver.FlowCount);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Uids_Packages_Are_Trusted_For_Ten_Minutes_Uids_Are_Reused_After_An_Uninstall()
    {
        var resolver = NewResolver();
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_001)));

        _packages[VideoUid] = ["org.example.music"]; // the video app was uninstalled, the music app got its uid
        _now += AppFlowGatewayResolver.DefaultOwnerTtlMs - 1;
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_002))); // the cached package list still answers
        Assert.Equal(1, _packageLookups);

        _now += 1;
        Assert.Equal("org.example.music", resolver.AppFor(Flow(VideoUid, 40_003))); // ten minutes on: read again
        Assert.Equal(2, _packageLookups);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_Default_Owner_Ttl_Is_Androids_Ten_Minutes()
    {
        Assert.Equal(10 * 60_000, AppFlowGatewayResolver.DefaultOwnerTtlMs); // plan macos-app-groups: Android's behaviour is unchanged
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void The_First_Named_App_Is_Cached_Across_Protocols_Of_One_Family()
    {
        // The per-flow answer is the IDENTITY; two ports of one app resolve independently and agree.
        var resolver = NewResolver();
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_001)));
        Assert.Equal("org.example.video", resolver.AppFor(Flow(VideoUid, 40_002)));
        Assert.Equal(2, _ownerLookups); // a flow is a flow — the owner seam runs per flow key
        Assert.Equal(1, _packageLookups); // one packages listing served both
    }
}
