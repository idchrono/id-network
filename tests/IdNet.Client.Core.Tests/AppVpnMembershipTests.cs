using IdNet.Client.App;
using IdNet.Client.Storage;
using IdNet.Client.Tunnel;
using Xunit;

namespace IdNet.Tests;

/// <summary>Plan traffic-rules-app-groups step 6.1: Android's tunnel membership is pure. An apps-only tunnel (target "this device") ALLOWS
/// exactly the tunnel apps; every other session DISALLOWS exactly the "this device" apps; nothing to list → no restriction — and
/// never both lists, because <c>VpnService.Builder</c> throws on a mix of <c>AddAllowedApplication</c> and
/// <c>AddDisallowedApplication</c>.</summary>
public sealed class AppVpnMembershipTests
{
    private static readonly AppRoutes Mixed = AppRoutes.FromRules(
    [
        new RoutingSettings.RuleRecord("r1", "app", "org.example.video", "gateway", "gw-eu"),
        new RoutingSettings.RuleRecord("r2", "app", "org.example.browser", "gateway", "gw-us"), // in the ONE table every gateway row names its node
        new RoutingSettings.RuleRecord("r3", "app", "org.example.maps", "local"),
        new RoutingSettings.RuleRecord("r4", "app", "org.example.bank", "local"),
    ]);

    private static readonly AppRoutes TunnelOnly = AppRoutes.FromRules([new RoutingSettings.RuleRecord("r1", "app", "org.example.video", "gateway", "gw-eu")]);
    private static readonly AppRoutes LocalOnly = AppRoutes.FromRules([new RoutingSettings.RuleRecord("r1", "app", "org.example.maps", "local")]);

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void An_Apps_Only_Vpn_Allows_Exactly_The_Tunnel_Apps()
    {
        var (allowed, disallowed) = AppVpnMembership.For(appsOnlyVpn: true, Mixed);

        Assert.Equal(["org.example.video", "org.example.browser"], allowed); // every gateway row names its node — both use the tunnel
        Assert.Null(disallowed); // the "this device" apps stay outside simply by not being allowed
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Any_Other_Session_Disallows_Exactly_The_This_Device_Apps()
    {
        var (allowed, disallowed) = AppVpnMembership.For(appsOnlyVpn: false, Mixed);

        Assert.Null(allowed); // every other app stays in the tunnel, the tunnel apps included
        Assert.NotNull(disallowed);
        Assert.Equal(["org.example.bank", "org.example.maps"], disallowed.Order(StringComparer.Ordinal));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Nothing_To_List_Restricts_Nothing() // meaningfulness: asserts via AssertUnrestricted (Allowed/Disallowed both null)
    {
        AssertUnrestricted(AppVpnMembership.For(true, AppRoutes.Empty));  // mesh-only and exit-node sessions get no routes
        AssertUnrestricted(AppVpnMembership.For(false, AppRoutes.Empty));
        AssertUnrestricted(AppVpnMembership.For(true, LocalOnly));        // apps-only without tunnel apps (the connect ran mesh only)
        AssertUnrestricted(AppVpnMembership.For(false, TunnelOnly));      // a node / auto target without "this device" apps: every app in the tunnel
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Never_Both_Lists()
    {
        foreach (var appsOnlyVpn in new[] { true, false })
        {
            foreach (var routes in new[] { AppRoutes.Empty, Mixed, TunnelOnly, LocalOnly })
            {
                var (allowed, disallowed) = AppVpnMembership.For(appsOnlyVpn, routes);
                Assert.False(allowed is not null && disallowed is not null, $"appsOnlyVpn={appsOnlyVpn}: both lists set");
                Assert.True(allowed is null || allowed.Count > 0);       // a list is never empty — null stands for "no restriction"
                Assert.True(disallowed is null || disallowed.Count > 0);
            }
        }
    }

    private static void AssertUnrestricted((IReadOnlyList<string>? Allowed, IReadOnlyList<string>? Disallowed) membership)
    {
        Assert.Null(membership.Allowed);
        Assert.Null(membership.Disallowed);
    }
}
