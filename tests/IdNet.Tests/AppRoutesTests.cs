using IdNet.Client.App;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups step 4: the app routes the hosts read instead of the flat allowlist — built from the stored
/// app groups (<see cref="AppRoutes.From"/>) — and the connect note <see cref="ClientHost"/> logs from them (apps counted per
/// gateway, "this device" apart).</summary>
public sealed class AppRoutesTests
{
    [Fact]
    public void Groups_Split_Into_Tunnel_Apps_With_Their_Gateway_And_This_Device_Apps()
    {
        var routes = AppRoutes.From(
        [
            new AppGroup("Video", "gw-eu", ["org.example.video", "org.example.tv"]),
            new AppGroup("Direct", Gateway.Local, ["org.example.maps"]),
            new AppGroup("Apps", "", ["org.example.browser"]), // no node chosen: the Connection page target
        ]);

        Assert.Equal(["org.example.video", "org.example.tv", "org.example.browser"], routes.TunnelApps.Keys); // group order
        Assert.Equal(["gw-eu", "gw-eu", ""], routes.TunnelApps.Values);
        Assert.Equal(["org.example.maps"], routes.LocalApps.ToList());
        Assert.False(routes.IsEmpty);
    }

    [Fact]
    public void An_App_Listed_Twice_Keeps_Its_First_Group()
    {
        var routes = AppRoutes.From(
        [
            new AppGroup("Direct", Gateway.Local, ["org.example.maps"]),
            new AppGroup("Video", "gw-eu", ["org.example.video", "org.example.maps"]),
            new AppGroup("Other", "gw-us", ["org.example.video"]),
        ]);

        Assert.Equal(["org.example.video"], routes.TunnelApps.Keys);
        Assert.Equal("gw-eu", routes.TunnelApps["org.example.video"]);
        Assert.Equal(["org.example.maps"], routes.LocalApps.ToList());
    }

    [Fact]
    public void No_Apps_Means_Empty_Routes()
    {
        Assert.True(AppRoutes.Empty.IsEmpty);
        Assert.Empty(AppRoutes.Empty.TunnelApps);
        Assert.Empty(AppRoutes.Empty.LocalApps);
        Assert.True(AppRoutes.From([]).IsEmpty);
        Assert.True(AppRoutes.From([new AppGroup("Empty", "gw-eu", []), new AppGroup("Direct", Gateway.Local, [])]).IsEmpty);
        Assert.False(AppRoutes.From([new AppGroup("Direct", Gateway.Local, ["org.example.maps"])]).IsEmpty); // "this device" apps alone are routes too
    }

    [Fact]
    public void Connect_Note_Counts_The_Apps_Per_Gateway_And_This_Device_Apart()
    {
        var routes = AppRoutes.From(
        [
            new AppGroup("Apps", "", ["org.example.browser"]),
            new AppGroup("Video", "gw-eu", ["org.example.video", "org.example.tv"]),
            new AppGroup("Direct", Gateway.Local, ["org.example.maps", "org.example.bank"]),
            new AppGroup("More video", "gw-eu", ["org.example.stream"]),
            new AppGroup("Chat", "gw-us", ["org.example.chat"]),
        ]);

        Assert.Equal(
            "app groups: 1 app via the Connection page target (no node chosen), 3 apps via node gw-eu, 1 app via node gw-us · 2 apps on this device",
            ClientHost.AppGroupsConnectNote(routes));
        Assert.Equal("app groups: 1 app on this device", ClientHost.AppGroupsConnectNote(AppRoutes.From([new AppGroup("Direct", Gateway.Local, ["org.example.maps"])])));
        Assert.Equal("app groups: 2 apps via node gw-eu", ClientHost.AppGroupsConnectNote(AppRoutes.From([new AppGroup("Video", "gw-eu", ["a", "b"])])));
        Assert.Null(ClientHost.AppGroupsConnectNote(AppRoutes.Empty)); // mesh-only / exit-node sessions and no groups: nothing to say
    }
}
