using System.Net;
using IdNet.Client.App;
using IdNet.Client.Tunnel;
using IdNet.Core.Mesh;
using IdNet.Core.Protocol;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups step 6.4: Android 10+'s per-flow app gateway, pure so it runs off-device. A new flow's owner uid
/// (<c>getConnectionOwnerUid</c>) → that uid's packages (<c>getPackagesForUid</c>) → the FIRST of them that is a tunnel app → its group's
/// node; every other outcome (no node chosen, a "this device" app, an app in no group, an unknown owner, no packages, a failed lookup) is
/// null — no opinion, the usual exit pick decides. One lookup per flow (protocol + source port + destination + destination port),
/// forgotten after 2 idle minutes (UDP) / 30 (TCP), at most 8 192 flows; a routes change reaches new flows only; a failing lookup warns
/// at most once a minute. Fake system lookups and a fake clock — no device. Plan macos-app-groups generalised the uid to an owner key
/// (macOS: a pid) with a constructor-set owner TTL; these Android-shaped tests run on the defaults.
public sealed class AppFlowGatewayResolverTests
{
    private const int VideoUid = 10_101;   // org.example.video — group "Video" → gw-eu
    private const int MusicUid = 10_102;   // org.example.music — group "Music" → gw-us
    private const int BrowserUid = 10_103; // org.example.browser — group "Apps", no node chosen
    private const int MapsUid = 10_104;    // org.example.maps — group "Direct", this device
    private const int OtherUid = 10_105;   // org.example.other — in no group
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
    private AppRoutes _routes = AppRoutes.From(
    [
        new AppGroup("Video", "gw-eu", ["org.example.video"]),
        new AppGroup("Music", "gw-us", ["org.example.music"]),
        new AppGroup("Apps", "", ["org.example.browser"]),           // no node chosen: the Connection page target decides
        new AppGroup("Direct", Gateway.Local, ["org.example.maps"]), // this device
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

    [Fact]
    public void A_Tunnel_App_Whose_Group_Names_A_Node_Answers_That_Node()
    {
        var resolver = NewResolver();

        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_001)));
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_002, AppFlowGatewayResolver.IpProtoUdp))); // UDP alike
        Assert.Equal("gw-us", resolver.GatewayFor(Flow(MusicUid, 40_003)));
        Assert.Empty(_warnings);
    }

    [Theory]
    [InlineData(BrowserUid)] // its group names no node ("") — the Connection page target decides
    [InlineData(MapsUid)]    // a "this device" app: outside the tunnel — should one reach the TUN anyway, no opinion
    [InlineData(OtherUid)]   // an app in no group
    [InlineData(EmptyUid)]   // a uid without packages
    [InlineData(null)]       // the system knows no owner (Process.INVALID_UID)
    public void Anything_But_A_Tunnel_App_With_A_Node_Has_No_Opinion_And_Is_Cached_As_None(int? uid)
    {
        var resolver = NewResolver();
        var flow = Flow(uid, 40_001);

        Assert.Null(resolver.GatewayFor(flow));
        Assert.Null(resolver.GatewayFor(flow)); // its next packet: the cached "none", nothing asked again
        Assert.Equal(1, _ownerLookups);
        Assert.Equal(1, resolver.FlowCount);
        Assert.Empty(_warnings);
    }

    [Fact]
    public void A_Shared_Uid_Follows_Its_First_Package_That_Is_A_Tunnel_App()
    {
        var resolver = NewResolver();
        _packages[SharedUid] = ["org.example.other", "org.example.maps", "org.example.music", "org.example.video"];

        // org.example.other is in no group and org.example.maps is a "this device" app: the first TUNNEL app (music) decides,
        // the later one (video) does not.
        Assert.Equal("gw-us", resolver.GatewayFor(Flow(SharedUid, 40_001)));

        _packages[SharedUid + 1] = ["org.example.browser", "org.example.video"];
        Assert.Null(resolver.GatewayFor(Flow(SharedUid + 1, 40_002))); // the first tunnel app decides even when its group names no node
    }

    [Fact]
    public void A_Cache_Hit_Asks_Nothing_And_Every_Field_Of_The_Key_Names_Another_Flow()
    {
        var resolver = NewResolver();
        var flow = Flow(VideoUid, 40_001);

        Assert.Equal("gw-eu", resolver.GatewayFor(flow));
        Assert.Equal("gw-eu", resolver.GatewayFor(flow));
        Assert.Equal((1, 1, 1), (_ownerLookups, _packageLookups, _routeReads)); // the hit asked nothing, not even the routes

        Assert.Equal("gw-eu", resolver.GatewayFor(flow with { Protocol = AppFlowGatewayResolver.IpProtoUdp }));
        Assert.Equal("gw-eu", resolver.GatewayFor(flow with { DstIp = Web + 1 }));
        Assert.Equal("gw-eu", resolver.GatewayFor(flow with { DstPort = 8443 }));
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_002)));
        Assert.Equal(5, _ownerLookups);   // four more flows, one owner lookup each…
        Assert.Equal(1, _packageLookups); // …the uid's packages were cached
        Assert.Equal(5, resolver.FlowCount);
    }

    [Fact]
    public void Udp_Flows_Are_Forgotten_After_Two_Idle_Minutes_And_Tcp_Flows_After_Thirty()
    {
        var resolver = NewResolver();
        var udp = Flow(VideoUid, 40_001, AppFlowGatewayResolver.IpProtoUdp);
        var tcp = Flow(VideoUid, 40_002);
        resolver.GatewayFor(udp);
        resolver.GatewayFor(tcp);
        Assert.Equal(2, _ownerLookups);

        _now += AppFlowGatewayResolver.UdpIdleMs - 1;
        Assert.Equal("gw-eu", resolver.GatewayFor(udp)); // a packet just inside the idle limit keeps the flow (and restarts its idle time)
        Assert.Equal(2, _ownerLookups);

        _now += AppFlowGatewayResolver.UdpIdleMs;        // 2 idle minutes since that packet
        Assert.Equal("gw-eu", resolver.GatewayFor(udp));
        Assert.Equal(3, _ownerLookups);                  // forgotten: asked anew
        Assert.Equal("gw-eu", resolver.GatewayFor(tcp)); // TCP idle for ≈ 4 min: still known
        Assert.Equal(3, _ownerLookups);

        _now += AppFlowGatewayResolver.TcpIdleMs - 1;
        Assert.Equal("gw-eu", resolver.GatewayFor(tcp)); // just inside 30 idle minutes
        Assert.Equal(3, _ownerLookups);

        _now += AppFlowGatewayResolver.TcpIdleMs;        // 30 idle minutes since that packet
        Assert.Equal("gw-eu", resolver.GatewayFor(tcp));
        Assert.Equal(4, _ownerLookups);
    }

    [Fact]
    public void The_Cache_Never_Holds_More_Than_8192_Flows_The_Least_Recently_Seen_Goes_First()
    {
        var resolver = NewResolver();
        var first = Flow(VideoUid, 40_001);
        FlowKey Nth(int n) => first with { DstIp = first.DstIp + (uint)n };

        for (var n = 0; n < AppFlowGatewayResolver.MaxFlows; n++)
        {
            resolver.GatewayFor(Nth(n));
            _now++;
        }

        Assert.Equal(8192, resolver.FlowCount);

        resolver.GatewayFor(Nth(0)); // the oldest flow sends again: Nth(1) is the least recently seen now
        _now++;
        resolver.GatewayFor(Nth(AppFlowGatewayResolver.MaxFlows)); // full of live flows: one goes
        Assert.Equal(AppFlowGatewayResolver.MaxFlows, resolver.FlowCount);

        var lookups = _ownerLookups;
        resolver.GatewayFor(Nth(0));
        Assert.Equal(lookups, _ownerLookups);     // kept
        resolver.GatewayFor(Nth(1));
        Assert.Equal(lookups + 1, _ownerLookups); // evicted: asked anew on its next packet…
        Assert.Equal(AppFlowGatewayResolver.MaxFlows, resolver.FlowCount); // …and still never more than the cap
    }

    [Fact]
    public void A_Full_Cache_Drops_Its_Expired_Flows_On_The_Next_Insert()
    {
        var resolver = NewResolver();
        var first = Flow(VideoUid, 40_001, AppFlowGatewayResolver.IpProtoUdp);
        for (var n = 0; n < AppFlowGatewayResolver.MaxFlows; n++)
        {
            resolver.GatewayFor(first with { DstPort = 1 + n });
        }

        _now += AppFlowGatewayResolver.UdpIdleMs; // every UDP flow idle for 2 minutes
        Assert.Equal(AppFlowGatewayResolver.MaxFlows, resolver.FlowCount); // nothing is swept before the cache must grow…

        resolver.GatewayFor(Flow(VideoUid, 40_002));
        Assert.Equal(1, resolver.FlowCount); // …then every expired flow goes at once
    }

    [Theory]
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

        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_001)));
        _now += 30_000;
        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_002)));
        _now += AppFlowGatewayResolver.WarnIntervalMs - 30_000 - 1; // 59.999 s after the first warning
        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_003)));
        var warning = Assert.Single(_warnings);
        Assert.Contains("InvalidOperationException: binder died", warning);

        _now += 1; // a minute after the first warning
        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_004)));
        Assert.Equal(2, _warnings.Count);
        Assert.Contains("(+2 suppressed)", _warnings[1]);

        var asked = (_ownerLookups, _packageLookups, _routeReads);
        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_001))); // a failed flow is cached like any answer: its next packet asks nothing
        Assert.Equal(asked, (_ownerLookups, _packageLookups, _routeReads));

        (_ownerFailure, _packagesFailure, _routesFailure) = (null, null, null);
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_005))); // the lookups work again: new flows resolve
        Assert.Equal(2, _warnings.Count);
    }

    [Fact]
    public void A_Routes_Change_Reaches_New_Flows_Only()
    {
        var resolver = NewResolver();
        var open = Flow(VideoUid, 40_001);
        Assert.Equal("gw-eu", resolver.GatewayFor(open));

        _routes = AppRoutes.From([new AppGroup("Video", "gw-us", ["org.example.video"])]); // the group switched node
        Assert.Equal("gw-eu", resolver.GatewayFor(open));                  // the open connection keeps its node
        Assert.Equal("gw-us", resolver.GatewayFor(Flow(VideoUid, 40_002))); // a new one takes the new node

        _routes = AppRoutes.Empty; // the app left its group
        Assert.Equal("gw-eu", resolver.GatewayFor(open));
        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_003)));
    }

    [Fact]
    public void Without_A_Node_In_Any_Group_The_System_Is_Not_Asked()
    {
        var resolver = NewResolver();
        _routes = AppRoutes.From(
        [
            new AppGroup("Apps", "", ["org.example.video"]),
            new AppGroup("Direct", Gateway.Local, ["org.example.maps"]),
        ]);

        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_001)));
        _routes = AppRoutes.Empty;
        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_002)));

        Assert.Equal((0, 0), (_ownerLookups, _packageLookups)); // the answer is null whoever owns the flow: no binder call
        Assert.Equal(2, resolver.FlowCount);                    // still cached — the routes are not re-read per packet
    }

    [Fact]
    public void Only_Tcp_And_Udp_Flows_Are_Looked_Up()
    {
        var resolver = NewResolver();

        Assert.Null(resolver.GatewayFor(new FlowKey(1, Self, 0, Web, 0))); // ICMP: the owner lookup takes TCP / UDP only

        Assert.Equal((0, 0, 0), (_ownerLookups, _packageLookups, _routeReads));
        Assert.Equal(0, resolver.FlowCount);
    }

    [Fact]
    public void Never_Answers_Local()
    {
        var resolver = NewResolver();
        _routes = new AppRoutes( // hand-built: AppRoutes.From never maps a tunnel app to "local"
            new Dictionary<string, string> { ["org.example.video"] = Gateway.Local, ["org.example.music"] = " gw-us " },
            new HashSet<string>());

        Assert.Null(resolver.GatewayFor(Flow(VideoUid, 40_001)));
        Assert.Equal("gw-us", resolver.GatewayFor(Flow(MusicUid, 40_002))); // a node id is trimmed
    }

    [Fact]
    public void A_Uids_Packages_Are_Trusted_For_Ten_Minutes_Uids_Are_Reused_After_An_Uninstall()
    {
        var resolver = NewResolver();
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_001)));

        _packages[VideoUid] = ["org.example.music"]; // the video app was uninstalled, the music app got its uid
        _now += AppFlowGatewayResolver.DefaultOwnerTtlMs - 1;
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_002))); // the cached package list still answers
        Assert.Equal(1, _packageLookups);

        _now += 1;
        Assert.Equal("gw-us", resolver.GatewayFor(Flow(VideoUid, 40_003))); // ten minutes on: read again
        Assert.Equal(2, _packageLookups);
    }

    [Fact]
    public void The_Default_Owner_Ttl_Is_Androids_Ten_Minutes()
    {
        Assert.Equal(10 * 60_000, AppFlowGatewayResolver.DefaultOwnerTtlMs); // plan macos-app-groups: Android's behaviour is unchanged
    }

    [Fact]
    public void A_Shorter_Owner_Ttl_Rereads_The_Owners_Apps_Sooner_Macos_Pids_Are_Reused()
    {
        // Plan macos-app-groups: the owner key is a pid on macOS, reused far sooner than an Android uid — the host passes a 30 s TTL.
        const long ttl = 30_000;
        var resolver = new AppFlowGatewayResolver(OwnerOf, PackagesOf, RoutesNow, () => _now, _warnings.Add, ownerTtlMs: ttl);
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_001)));

        _packages[VideoUid] = ["org.example.music"]; // the pid exited and was reused by the music app
        _now += ttl - 1;
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_002))); // within the TTL: the cached app ids still answer
        Assert.Equal(1, _packageLookups);

        _now += 1;
        Assert.Equal("gw-us", resolver.GatewayFor(Flow(VideoUid, 40_003))); // the TTL is over: the owner's apps are read again
        Assert.Equal(2, _packageLookups);
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_001))); // an open flow keeps its node — only new flows re-resolve
        Assert.Empty(_warnings);
    }

    // ---- plan macos-app-groups: ReportLocal (macOS app mode, where "this device" apps enter the TUN) -------------------------------

    [Fact]
    public void Report_Local_Is_Off_By_Default_A_This_Device_App_Has_No_Opinion()
    {
        var resolver = NewResolver();

        Assert.False(resolver.ReportLocal);
        Assert.Null(resolver.GatewayFor(Flow(MapsUid, 40_001))); // Android / Linux: unchanged
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_002)));
    }

    [Fact]
    public void With_Report_Local_A_This_Device_App_Answers_Local_And_Node_Apps_Keep_Their_Node()
    {
        var resolver = new AppFlowGatewayResolver(OwnerOf, PackagesOf, RoutesNow, () => _now, _warnings.Add, reportLocal: true);

        Assert.True(resolver.ReportLocal);
        Assert.Equal(Gateway.Local, resolver.GatewayFor(Flow(MapsUid, 40_001)));
        Assert.Equal("gw-eu", resolver.GatewayFor(Flow(VideoUid, 40_002)));
        Assert.Null(resolver.GatewayFor(Flow(BrowserUid, 40_003))); // "" = follow the target: still no opinion
        Assert.Null(resolver.GatewayFor(Flow(OtherUid, 40_004)));   // in no group
        Assert.Empty(_warnings);
    }

    [Fact]
    public void With_Report_Local_Only_This_Device_Groups_Are_Enough_To_Ask_The_System()
    {
        _routes = AppRoutes.From([new AppGroup("Direct", Gateway.Local, ["org.example.maps"])]); // no group names a node
        var off = NewResolver();
        Assert.Null(off.GatewayFor(Flow(MapsUid, 40_001)));
        Assert.Equal(0, _ownerLookups); // off: nothing to answer — the system is not even asked

        var on = new AppFlowGatewayResolver(OwnerOf, PackagesOf, RoutesNow, () => _now, _warnings.Add, reportLocal: true);
        Assert.Equal(Gateway.Local, on.GatewayFor(Flow(MapsUid, 40_002)));
        Assert.Equal(1, _ownerLookups);
    }

    [Fact]
    public void Flipping_Report_Local_Forgets_The_Cached_Flows_Setting_The_Same_Value_Does_Not()
    {
        var resolver = NewResolver();
        var maps = Flow(MapsUid, 40_001);
        Assert.Null(resolver.GatewayFor(maps));
        Assert.Equal(1, resolver.FlowCount);

        resolver.ReportLocal = false; // unchanged: the cache stays
        Assert.Equal(1, resolver.FlowCount);

        resolver.ReportLocal = true; // an app-mode session starts: answers given without it must not outlive the flip
        Assert.Equal(0, resolver.FlowCount);
        Assert.Equal(Gateway.Local, resolver.GatewayFor(maps));

        resolver.ReportLocal = false; // the session ends: "local" is never answered again
        Assert.Equal(0, resolver.FlowCount);
        Assert.Null(resolver.GatewayFor(maps));
        Assert.Equal(3, _ownerLookups);
    }
}
