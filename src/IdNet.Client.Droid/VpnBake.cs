using System.Net;

namespace IdNet.Client.Droid;

/// <summary>Spec #639: the pure plan of the dual-stack entries <see cref="AndroidPlatform"/>'s <c>Establish()</c>
/// bakes into <c>VpnService.Builder</c> — the node's /128 address, the network's /48 route and (full tunnel) the
/// <c>::/0</c> catch-all — as data, so the phone-side bake is testable off-device: the Droid test project links this
/// file (the builder itself is net10.0-android and never referenced there). Android-free by construction — BCL types
/// only, the same discipline as the other linked pure files.</summary>
public static class VpnBake
{
    /// <summary>The v6 entries a dual-stack session bakes. The address and the /48 ride together (half a v6 bake —
    /// an address with no route, or a route with no address — is worse than none): when the server assigned no v6
    /// (an old server, a v4-only network) the plan is empty and the phone bakes exactly the v4 shape it bakes today.
    /// <paramref name="fullTunnel"/> adds the <c>::/0</c> catch-all beside the v4 <c>0.0.0.0/0</c>.</summary>
    public static VpnBakePlan OverlayV6Plan(IPAddress? overlayIpv6, string? subnetIpv6, bool fullTunnel)
    {
        var plan = new VpnBakePlan();
        if (overlayIpv6 is null || string.IsNullOrEmpty(subnetIpv6))
        {
            return plan; // no v6 assignment — the v4-only bake stands
        }

        plan.Addresses.Add((overlayIpv6.ToString(), 128)); // the node's own /128 — the spec's per-device shape
        var slash = subnetIpv6.IndexOf('/');
        var network = slash > 0 ? subnetIpv6[..slash] : subnetIpv6;
        var prefix = slash > 0 && int.TryParse(subnetIpv6[(slash + 1)..], out var p) && p is > 0 and <= 128 ? p : 48;
        plan.Routes.Add((network, prefix)); // the network's /48 — every member's v6 address, the mesh path
        if (fullTunnel)
        {
            plan.Routes.Add(("::", 0)); // capture everything else too — the v6 twin of the 0.0.0.0/0 bake
        }

        return plan;
    }
}

/// <summary>One <see cref="VpnBake.OverlayV6Plan"/>'s output: the <c>AddAddress</c> entries and the
/// <c>AddRoute</c> entries, in bake order — (address text, prefix length) pairs the builder takes verbatim.</summary>
public sealed record VpnBakePlan
{
    public System.Collections.Generic.List<(string Address, int PrefixLength)> Addresses { get; } = [];
    public System.Collections.Generic.List<(string Address, int PrefixLength)> Routes { get; } = [];
}
