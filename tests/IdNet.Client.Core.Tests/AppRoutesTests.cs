using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan one-routing-table #283: the app routes the hosts read from the ONE table — built from its enabled app rows
/// (<see cref="AppRoutes.FromRules"/>) — and the connect note <see cref="ClientHost"/> logs from them (apps counted per
/// gateway row's node, "this device" apart).</summary>
public sealed class AppRoutesTests
{
    private static RoutingSettings.RuleRecord Row(string id, string app, string action, string? node = null, bool enabled = true) =>
        new(id, "app", app, action, node, enabled);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rows_Split_Into_Tunnel_Apps_With_Their_Node_And_This_Device_Apps()
    {
        var routes = AppRoutes.FromRules(
        [
            Row("r1", "org.example.video", "gateway", "gw-eu"),
            Row("r2", "org.example.tv", "gateway", "gw-eu"),
            Row("r3", "org.example.maps", "local"),
            Row("r4", "org.example.browser", "gateway", "gw-us"),
            Row("r5", "org.example.blocked", "block"), // named, but neither tunnel nor "this device"
            Row("r6", "org.example.off", "gateway", "gw-eu", enabled: false), // a switched-off row routes nothing
        ]);

        Assert.Equal(["org.example.video", "org.example.tv", "org.example.browser"], routes.TunnelApps.Keys); // row order
        Assert.Equal(["gw-eu", "gw-eu", "gw-us"], routes.TunnelApps.Values);
        Assert.Equal(["org.example.maps"], routes.LocalApps.ToList());
        Assert.Contains("org.example.blocked", routes.Named); // a refused app still has an identity — its row answers it
        Assert.DoesNotContain("org.example.off", routes.Named);
        Assert.False(routes.IsEmpty);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_App_Listed_Twice_Keeps_Its_First_Row()
    {
        var routes = AppRoutes.FromRules(
        [
            Row("r1", "org.example.maps", "local"),
            Row("r2", "org.example.video", "gateway", "gw-eu"),
            Row("r3", "org.example.maps", "gateway", "gw-us"), // second row for the same app: the store rejects the shape, the view keeps the first
            Row("r4", "org.example.video", "gateway", "gw-us"),
        ]);

        Assert.Equal(["org.example.video"], routes.TunnelApps.Keys);
        Assert.Equal("gw-eu", routes.TunnelApps["org.example.video"]);
        Assert.Equal(["org.example.maps"], routes.LocalApps.ToList());
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void No_Apps_Means_Empty_Routes()
    {
        Assert.True(AppRoutes.Empty.IsEmpty);
        Assert.Empty(AppRoutes.Empty.TunnelApps);
        Assert.Empty(AppRoutes.Empty.LocalApps);
        Assert.True(AppRoutes.FromRules([]).IsEmpty);
        Assert.True(AppRoutes.FromRules([Row("r1", "org.example.maps", "block")]).IsEmpty); // a lone block row names an app but routes nothing
        Assert.False(AppRoutes.FromRules([Row("r1", "org.example.maps", "local")]).IsEmpty); // "this device" apps alone are routes too
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Connect_Note_Counts_The_Apps_Per_Node_And_This_Device_Apart()
    {
        var routes = AppRoutes.FromRules(
        [
            Row("r1", "org.example.browser", "gateway", "gw-us"),
            Row("r2", "org.example.video", "gateway", "gw-eu"),
            Row("r3", "org.example.tv", "gateway", "gw-eu"),
            Row("r4", "org.example.maps", "local"),
            Row("r5", "org.example.bank", "local"),
            Row("r6", "org.example.stream", "gateway", "gw-eu"),
            Row("r7", "org.example.chat", "gateway", "gw-us"),
        ]);

        Assert.Equal(
            "app routes: 2 apps via node gw-us, 3 apps via node gw-eu · 2 apps on this device",
            ClientHost.AppGroupsConnectNote(routes));
        Assert.Equal("app routes: 1 app on this device", ClientHost.AppGroupsConnectNote(AppRoutes.FromRules([Row("r1", "org.example.maps", "local")])));
        Assert.Equal("app routes: 2 apps via node gw-eu", ClientHost.AppGroupsConnectNote(AppRoutes.FromRules([Row("r1", "a", "gateway", "gw-eu"), Row("r2", "b", "gateway", "gw-eu")])));
        Assert.Null(ClientHost.AppGroupsConnectNote(AppRoutes.Empty)); // mesh-only / exit-node sessions and no app rows: nothing to say
    }
}
