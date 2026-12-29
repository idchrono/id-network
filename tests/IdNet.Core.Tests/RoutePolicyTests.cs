using System.Net;
using IdNet.Core.Mesh;
using Xunit;

namespace IdNet.Tests;

/// <summary>The one compiled routing policy (plan one-routing-table #283): the ordered-table law
/// (first match wins, file order is the policy), the matcher × action matrix compiled at the
/// constructor, <see cref="RoutePolicy.Effective"/>'s Default projection, the memoized
/// <see cref="RoutePolicy.Plan"/> (base mode, direct CIDRs on the LEADING local prefix only, the
/// derived observation wish, Android membership), and the fingerprint no-op that keeps hot reloads
/// quiet over unchanged content. The store's validation / seed / retired keys live in
/// <see cref="RoutingSettingsTests"/>; the mesh liveness walk in <c>ExitPickOrderTests</c>.</summary>
public class RoutePolicyTests
{
    private const string Firefox = "org.mozilla.firefox";
    private const string NodeX = "a1b2c3";

    private static IPAddress Ip(string s) => IPAddress.Parse(s);

    private static RouteRule App(string app, RouteActionKind action, string? node = null, bool enabled = true, string? id = null) =>
        new(id ?? "app-" + app, enabled, RouteMatchKind.App, app, action, node);

    private static RouteRule Domain(string pattern, RouteActionKind action, string? node = null, bool enabled = true, string? id = null) =>
        new(id ?? "dom-" + pattern, enabled, RouteMatchKind.Domain, pattern, action, node);

    private static RouteRule IpRow(string cidr, RouteActionKind action, bool enabled = true, string? id = null) =>
        new(id ?? "ip-" + cidr, enabled, RouteMatchKind.Ip, cidr, action);

    /// <summary>The spec's AC1 table: [ip 192.168.1.0/24 → local, app firefox → X, domain ^ads\. → block] with Default auto.</summary>
    private static RoutePolicy SpecTable(RouteActionKind? appAction = null) => new(
        [
            IpRow("192.168.1.0/24", RouteActionKind.Local),
            App(Firefox, appAction ?? RouteActionKind.Gateway, NodeX),
            Domain("^ads\\.", RouteActionKind.Block),
        ],
        null);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Effective_Answers_Local_Gateway_Block_From_One_Table()
    {
        var p = SpecTable();
        // a firefox packet to a LAN address: the ip row precedes the app row → Local
        Assert.Equal(RouteActionKind.Local, p.Effective(RouteQuery.ForPacket(Ip("192.168.1.10"), Firefox, [])).Kind);
        // a firefox packet to the internet: the app row wins → Gateway(X)
        var gw = p.Effective(RouteQuery.ForPacket(Ip("93.184.216.34"), Firefox, null));
        Assert.Equal(RouteActionKind.Gateway, gw.Kind);
        Assert.Equal(NodeX, gw.NodeId);
        Assert.Equal(1, gw.RowIndex);
        // a NON-firefox packet to an observed ads.example.com: the domain row answers → Block
        var b = p.Effective(RouteQuery.ForPacket(Ip("93.184.216.34"), "org.other.app", ["ads.example.com"]));
        Assert.Equal(RouteActionKind.Block, b.Kind);
        Assert.Equal(2, b.RowIndex);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Effective_Falls_To_Default_No_Row_Index()
    {
        Assert.Equal(RouteActionKind.Auto, new RoutePolicy([], null).Effective(RouteQuery.ForStateRead()).Kind);
        Assert.Equal(RouteActionKind.Local, new RoutePolicy([], "local").Effective(RouteQuery.ForStateRead()).Kind);
        Assert.Equal(RouteActionKind.Block, new RoutePolicy([], "block").Effective(RouteQuery.ForStateRead()).Kind);
        var d = new RoutePolicy([], NodeX).Effective(RouteQuery.ForStateRead());
        Assert.Equal(RouteActionKind.Gateway, d.Kind);
        Assert.Equal(NodeX, d.NodeId);
        Assert.Null(d.RowIndex); // the default is not a row
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void File_Order_Is_The_Policy_Both_Ways()
    {
        var blockFirst = new RoutePolicy(
        [
            Domain("^ads\\.", RouteActionKind.Block, id: "d1"),
            App(Firefox, RouteActionKind.Gateway, NodeX, id: "a1"),
        ], null);
        // domain → block ABOVE app → X: firefox to an ads host is refused (the deliberate semantic change)
        Assert.Equal(RouteActionKind.Block, blockFirst.Effective(RouteQuery.ForPacket(Ip("1.2.3.4"), Firefox, ["ads.example.com"])).Kind);

        var appFirst = new RoutePolicy(
        [
            App(Firefox, RouteActionKind.Gateway, NodeX, id: "a1"),
            Domain("^ads\\.", RouteActionKind.Block, id: "d1"),
        ], null);
        // the SAME table with only the order changed: the app row wins again
        Assert.Equal(RouteActionKind.Gateway, appFirst.Effective(RouteQuery.ForPacket(Ip("1.2.3.4"), Firefox, ["ads.example.com"])).Kind);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Matches_Returns_Every_Hit_In_File_Order_Without_Default()
    {
        var p = SpecTable();
        var hits = p.Matches(RouteQuery.ForPacket(Ip("192.168.1.10"), Firefox, ["ads.example.com"]));
        Assert.Equal([RouteActionKind.Local, RouteActionKind.Gateway, RouteActionKind.Block], hits.Select(h => h.Kind));
        Assert.Equal([0, 1, 2], hits.Select(h => h.RowIndex!.Value));
        Assert.Empty(p.Matches(RouteQuery.ForStateRead())); // a state read matches no row — the default is never appended
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Disabled_Rows_Match_Nothing_and_Never_Plan()
    {
        var p = new RoutePolicy([App(Firefox, RouteActionKind.Gateway, NodeX, enabled: false)], null);
        Assert.Empty(p.Matches(RouteQuery.ForPacket(Ip("1.2.3.4"), Firefox, null)));
        Assert.Equal(RouteActionKind.Auto, p.Effective(RouteQuery.ForPacket(Ip("1.2.3.4"), Firefox, null)).Kind);
        Assert.False(p.Plan().HasAppRows);
        Assert.Empty(p.Plan().TunnelApps);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ip_Rows_Judge_By_Destination_Even_Without_Domains()
    {
        var p = new RoutePolicy([IpRow("10.0.0.0/8", RouteActionKind.Block)], null);
        Assert.Equal(RouteActionKind.Block, p.Effective(RouteQuery.ForKernel(Ip("10.9.9.9"), null)).Kind);
        Assert.Equal(RouteActionKind.Auto, p.Effective(RouteQuery.ForKernel(Ip("11.0.0.1"), null)).Kind);
        Assert.Equal(RouteActionKind.Auto, p.Effective(RouteQuery.ForKernel(IPAddress.IPv6Loopback, null)).Kind); // v6 matches no v4 CIDR
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ip_Cidr_Is_Canonicalized_At_Compile()
    {
        var p = new RoutePolicy([IpRow("203.0.113.7/24", RouteActionKind.Local)], null);
        Assert.Equal(["203.0.113.0/24"], p.Plan().DirectCidrs); // host bits masked
        Assert.Equal(RouteActionKind.Local, p.Effective(RouteQuery.ForKernel(Ip("203.0.113.99"), null)).Kind);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Ip_Row_Gateway_Compiles_And_Matches_By_Destination()
    {
        // issue #622: an ip row may name a node — the CIDR's traffic rides it, matched by destination like every gateway row
        var p = new RoutePolicy([new RouteRule("i-gw", true, RouteMatchKind.Ip, "203.0.113.7/24", RouteActionKind.Gateway, NodeX)], null);
        var d = p.Effective(RouteQuery.ForKernel(Ip("203.0.113.99"), null));
        Assert.Equal(RouteActionKind.Gateway, d.Kind);
        Assert.Equal(NodeX, d.NodeId);
        Assert.Equal(0, d.RowIndex);
        Assert.Equal(RouteActionKind.Auto, p.Effective(RouteQuery.ForKernel(Ip("203.0.114.1"), null)).Kind); // outside the CIDR — no row answers
        // the matrix law that stays: a gateway row (ip included) must name a node id
        Assert.Throws<ArgumentException>(() => new RoutePolicy([new RouteRule("i0", true, RouteMatchKind.Ip, "10.0.0.0/8", RouteActionKind.Gateway)], null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Action_Matcher_Matrix_Throws_At_Compile()
    {
        // gateway without a node, local/block carrying one
        Assert.Throws<ArgumentException>(() => new RoutePolicy([App(Firefox, RouteActionKind.Gateway, null)], null));
        Assert.Throws<ArgumentException>(() => new RoutePolicy([App(Firefox, RouteActionKind.Local, NodeX)], null));
        Assert.Throws<ArgumentException>(() => new RoutePolicy([Domain("^a", RouteActionKind.Block, NodeX)], null));
        // auto is the unset default, not a row action
        Assert.Throws<ArgumentException>(() => new RoutePolicy([App(Firefox, RouteActionKind.Auto)], null));
        // empty match, bad regex, bad CIDR, duplicate app, duplicate id
        Assert.Throws<ArgumentException>(() => new RoutePolicy([Domain("", RouteActionKind.Block)], null));
        Assert.Throws<ArgumentException>(() => new RoutePolicy([Domain("^(unclosed", RouteActionKind.Block)], null));
        Assert.Throws<ArgumentException>(() => new RoutePolicy([IpRow("not-a-cidr", RouteActionKind.Local)], null));
        Assert.Throws<ArgumentException>(() => new RoutePolicy([App(Firefox, RouteActionKind.Local, id: "r1"), App(Firefox, RouteActionKind.Gateway, NodeX, id: "r2")], null));
        Assert.Throws<ArgumentException>(() => new RoutePolicy([App("a", RouteActionKind.Local, id: "same"), App("b", RouteActionKind.Local, id: "same")], null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Domain_Pattern_Length_Cap()
    {
        var ok = new string('a', RoutePolicy.MaxPatternLength);
        var p = new RoutePolicy([Domain(ok, RouteActionKind.Block)], null);
        Assert.True(p.Plan().HasDomainRows);
        Assert.Throws<ArgumentException>(() => new RoutePolicy([Domain(ok + "a", RouteActionKind.Block)], null));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Plan_Base_Mode_Comes_From_Default()
    {
        Assert.Equal(RouteBase.Local, new RoutePolicy([], "local").Plan().BaseMode);
        Assert.Equal(RouteBase.Tun, new RoutePolicy([], "block").Plan().BaseMode);
        Assert.Equal(RouteBase.Tun, new RoutePolicy([], null).Plan().BaseMode);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Plan_DirectCidrs_Honour_Only_The_Leading_Local_Prefix()
    {
        // A hand-edited file that misorders a local row after a flow row: the kernel base is decided
        // BEFORE any of this runs, so only the leading run of local rows lands in the plan.
        var p = new RoutePolicy(
        [
            IpRow("192.168.1.0/24", RouteActionKind.Local),
            App(Firefox, RouteActionKind.Gateway, NodeX),
            IpRow("10.0.0.0/8", RouteActionKind.Local), // too late — never a kernel bypass
        ], null);
        Assert.Equal(["192.168.1.0/24"], p.Plan().DirectCidrs);
        // Matches still answers every row as stored — the disagreement is the lenient-load warn's business.
        Assert.Equal(RouteActionKind.Local, p.Effective(RouteQuery.ForKernel(Ip("10.1.1.1"), null)).Kind);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Plan_Observation_Is_Derived_And_Explicit_Flag_Still_Stands()
    {
        var noRows = new RoutePolicy([], null);
        Assert.False(noRows.Plan().ObservesDns);
        Assert.True(new RoutePolicy([], null, observeDns: true).Plan().ObservesDns); // capture with zero rules
        Assert.True(new RoutePolicy([Domain("^ads\\.", RouteActionKind.Block)], null).Plan().ObservesDns);
        Assert.True(new RoutePolicy([Domain("^ads\\.", RouteActionKind.Block)], null).ObservesDns);
        Assert.False(new RoutePolicy([Domain("^ads\\.", RouteActionKind.Block, enabled: false)], null).Plan().ObservesDns);
        Assert.False(new RoutePolicy([App(Firefox, RouteActionKind.Local)], null).Plan().ObservesDns); // app-only table keeps the resolver down
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Plan_Android_Membership_From_App_Rows()
    {
        var p = new RoutePolicy(
        [
            App(Firefox, RouteActionKind.Gateway, NodeX),
            App("org.local.app", RouteActionKind.Local),
        ], "local");
        Assert.Contains(Firefox, p.Plan().TunnelApps);
        Assert.DoesNotContain("org.local.app", p.Plan().TunnelApps);
        Assert.Contains("org.local.app", p.Plan().DirectApps);
        Assert.True(p.Plan().HasAppRows);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Set_Swaps_Hot_And_Fires_Only_On_Real_Change()
    {
        var p = new RoutePolicy([IpRow("192.168.1.0/24", RouteActionKind.Local)], null);
        var fired = 0;
        p.Changed += () => fired++;

        p.Set([IpRow("192.168.1.0/24", RouteActionKind.Local)], null); // content-identical: silent
        Assert.Equal(0, fired);

        p.Set([IpRow("192.168.1.0/24", RouteActionKind.Local), Domain("^ads\\.", RouteActionKind.Block)], null);
        Assert.Equal(1, fired);
        Assert.True(p.Plan().ObservesDns); // hot: the observation wish moved with the swap — no reconnect

        p.Set([IpRow("192.168.1.0/24", RouteActionKind.Local)], null);
        Assert.Equal(2, fired);
        Assert.False(p.Plan().ObservesDns);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Default_Auto_Spelling_Normalizes()
    {
        Assert.Null(new RoutePolicy([], "auto").Default);
        Assert.Null(new RoutePolicy([], "").Default);
        Assert.Equal(NodeX, new RoutePolicy([], NodeX).Default);
    }
}
