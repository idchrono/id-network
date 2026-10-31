namespace IdNet.Client.App;

/// <summary>Android's tunnel membership for a session (plan traffic-rules-app-groups step 6.1) — pure, so it is tested off-device.
/// <c>VpnService.Builder</c> takes EITHER an allow list (<c>AddAllowedApplication</c>: only those apps use the tunnel) OR a deny list
/// (<c>AddDisallowedApplication</c>: every app but those) and throws on a mix. An apps-only tunnel (<see cref="DesktopApp.AppsOnlyVpn"/>:
/// full tunnel whose unmatched-traffic target is this device) admits exactly the tunnel apps — everything else, the "this device"
/// apps included, keeps direct egress; any other session keeps every app in the tunnel except the "this device" apps. Null = no
/// restriction of that kind; never both non-null.</summary>
public static class AppVpnMembership
{
    /// <summary>The membership a tunnel established now bakes: <paramref name="appsOnlyVpn"/> → <c>Allowed</c> = the tunnel apps of
    /// <paramref name="routes"/> (null when there are none — a connect without tunnel apps already ran mesh only); otherwise
    /// <c>Disallowed</c> = its "this device" apps (null when there are none). Empty routes (mesh-only and exit-node sessions get
    /// <see cref="AppRoutes.Empty"/>) → both null: every app in the tunnel.</summary>
    public static (IReadOnlyList<string>? Allowed, IReadOnlyList<string>? Disallowed) For(bool appsOnlyVpn, AppRoutes routes)
    {
        if (appsOnlyVpn)
        {
            return (routes.TunnelApps.Count > 0 ? routes.TunnelApps.Keys.ToList() : null, null);
        }

        return (null, routes.LocalApps.Count > 0 ? routes.LocalApps.ToList() : null);
    }
}
