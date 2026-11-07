using System.Collections.Frozen;
using IdNet.Client.Tunnel;
using IdNet.Client.Web.Api;
using IdNet.Core.Mesh;

namespace IdNet.Client.App;

/// <summary>One launcher-visible app as <see cref="IAppInventory"/> reports it — a display label plus its package id.</summary>
public sealed record LaunchableApp(string Label, string Package);

/// <summary>How the app groups route the apps of a session (plan traffic-rules-app-groups) — what the hosts read instead of the old
/// flat allowlist (<see cref="DesktopApp.SessionAppRoutes()"/>). <see cref="TunnelApps"/>: the apps whose traffic uses the tunnel,
/// each mapped to its group's exit node id or <c>""</c> (no node chosen — the app follows the Connection page target), in group
/// order; <see cref="LocalApps"/>: the "this device" apps, which leave outside the tunnel. An app sits in at most one of the two.
/// Linux marks the tunnel apps' cgroup scopes (<see cref="IAppSplitTunnel.AppRoutesProvider"/>); Android turns both into its tunnel
/// membership (<see cref="AppVpnMembership"/>).</summary>
public sealed record AppRoutes(IReadOnlyDictionary<string, string> TunnelApps, IReadOnlySet<string> LocalApps)
{
    /// <summary>No app routed by a group: every app follows the session's base (the shape of a session without app groups).</summary>
    public static AppRoutes Empty { get; } = new(FrozenDictionary<string, string>.Empty, FrozenSet<string>.Empty);

    /// <summary>True when no app is routed by a group.</summary>
    public bool IsEmpty => TunnelApps.Count == 0 && LocalApps.Count == 0;

    /// <summary>The routes of <paramref name="groups"/> (the stored <c>RoutingSettings.AppGroups</c>): a group whose gateway is
    /// <c>local</c> puts its apps into <see cref="LocalApps"/>, every other group (a node id or <c>""</c>) into <see cref="TunnelApps"/>
    /// with that gateway — the same split as <c>RoutingSettings.TunnelApps</c> / <c>LocalApps</c>. An app listed twice keeps its
    /// first group, like the lenient load of a hand-edited file.</summary>
    public static AppRoutes From(IEnumerable<AppGroup> groups)
    {
        var tunnel = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        var local = new HashSet<string>(StringComparer.Ordinal);
        foreach (var group in groups)
        {
            foreach (var app in group.Apps)
            {
                if (tunnel.ContainsKey(app) || local.Contains(app))
                {
                    continue;
                }

                if (group.Gateway == Gateway.Local)
                {
                    local.Add(app);
                }
                else
                {
                    tunnel.Add(app, group.Gateway);
                }
            }
        }

        return tunnel.Count == 0 && local.Count == 0 ? Empty : new AppRoutes(tunnel, local);
    }
}

/// <summary>Host capability seam for the per-app tunnel allowlist UI (plan android-web-ui-parity task 09): Android answers it over
/// PackageManager's launchable activities; Linux answers it over <c>.desktop</c> files through <see cref="IAppSplitTunnel"/>; other
/// desktops register NOTHING, and without a provider <c>GET /api/apps</c> answers 404 and <c>/api/state.platform.apps</c> is false,
/// so the shared SPA never renders the card there either. Deliberately AspNetFree and
/// host-agnostic: the interface knows no Android type, only "what apps could a user pick".</summary>
public interface IAppInventory
{
    /// <summary>The installable-and-launchable apps in a STABLE order (the picker lists what this returns verbatim).</summary>
    IReadOnlyList<LaunchableApp> ListApps();
}

/// <summary>Optional desktop capability for the per-app tunnel allowlist (plan linux-per-app-split-tunnel): a platform layer that
/// can route only the selected apps' traffic through the tunnel implements this NEXT TO <see cref="Platform.IClientPlatform"/>,
/// which stays untouched. <see cref="ClientHost"/> wires it after the <see cref="DesktopApp"/> is built — only when
/// <see cref="AppSplitUnsupported"/> is null — by publishing <see cref="Inventory"/> as <see cref="DesktopApp.Apps"/> (so
/// <c>GET /api/apps</c> answers and <c>/api/state.platform.apps</c> turns true) and handing back a fresh reader of the app groups'
/// routes. Android keeps its own host wiring and does not implement this.</summary>
public interface IAppSplitTunnel
{
    /// <summary>Null when this host can split by app; otherwise why not (e.g. "needs the unified cgroup v2 hierarchy") — the
    /// host then registers no inventory, so the API answers 404 and the UI hides the card.</summary>
    string? AppSplitUnsupported { get; }

    /// <summary>What <c>GET /api/apps</c> lists on this host (the candidates the user can tick).</summary>
    IAppInventory Inventory { get; }

    /// <summary>Set once by the host: a FRESH read of the app groups' routes on every call (plan traffic-rules-app-groups — empty =
    /// no app routed by a group, every app follows the base), empty unless the live session runs full tunnel
    /// (<see cref="DesktopApp.SessionAppRoutes()"/>, plan route-mode-selector). Null until wired — the platform must treat that as
    /// <see cref="AppRoutes.Empty"/>.</summary>
    Func<AppRoutes>? AppRoutesProvider { set; }
}

/// <summary>Optional host capability for per-app exit nodes (plan traffic-rules-app-groups): a platform that can tell which app a
/// tunnelled flow belongs to implements this NEXT TO <see cref="Platform.IClientPlatform"/> — Linux reads the app group's gateway
/// slot back from the SNAT source-port range, Android 10+ asks <c>ConnectivityManager.getConnectionOwnerUid</c> once per new flow.
/// <see cref="Tunnel.Engine"/> hands <see cref="GatewayFor"/> to the session's MeshNode (<c>MeshNode.Options.FlowGatewayFor</c>) for
/// rule-applying sessions only; the node asks it first in its exit pick, for non-DNS IPv4 TCP/UDP packets. macOS (plan macos-app-groups)
/// asks its socket-owner lookup the same way and, in app mode, may answer "this device" too (see <see cref="GatewayFor"/>).</summary>
public interface IAppFlowGateways
{
    /// <summary>The node id the flow's app is pinned to, or null for no opinion (not an app flow, an app group that follows the
    /// Connection page target, an unknown owner). May answer <see cref="Tunnel.Gateway.Local"/> (<c>"local"</c>, plan macos-app-groups):
    /// a "this device" app whose flows DO enter the TUN (macOS app mode) — the node reflects such a flow only when the session wires
    /// <c>MeshNode.Options.LocalEgress</c>; otherwise <c>local</c> falls through like an offline node. Linux and Android never answer it
    /// (their "this device" apps never enter the TUN). Runs on the packet path — it must be cheap and must not throw; an offline or
    /// unknown id simply falls through to the rules and the selection.</summary>
    string? GatewayFor(FlowKey flow);
}

/// <summary>Optional host capability for the macOS app mode (plan macos-app-groups, termination re-design of issue #19): a platform
/// whose "this device" apps' flows DO enter the TUN (no cgroups, no per-app tunnel) implements this NEXT TO <see cref="Platform.IClientPlatform"/> to
/// terminate a direct verdict in the daemon (macOS: <c>MacLocalRelay</c> — TCP flows end in a userspace <c>LocalTcpFlow</c> with two
/// sequence spaces, UDP and ICMP echo are carried per packet, and all three leave through one raw-BPF tap on the WAN that the app-mode
/// <c>/1</c> split cannot trap; replies are injected back with dst = the overlay address, and no pf rule is involved).
/// <see cref="Tunnel.Engine"/> runs a session in app mode only when it is a rule-applying one, the platform
/// implements this, <see cref="Platform.IClientPlatform.AppLocalUnsupported"/> is null and the app groups route at least one app at
/// connect (<see cref="Tunnel.ConnectParams.AppMode"/>): the TUN base always, no per-destination carve-out routes, and
/// <see cref="Reflect"/> wired as the session MeshNode's <c>LocalEgress</c> once <see cref="InstallAppDirect"/> succeeded.</summary>
public interface IAppLocalEgress
{
    /// <summary>Installs the relay plumbing for this session (macOS: starts the <c>MacLocalRelay</c> on the physical interface with its
    /// raw-BPF egress — no pf block, no listener port) and switches the platform's flow resolver into
    /// local-reporting mode (its "this device" apps answer <c>local</c>). Called after the TUN base is up, and again when the overlay IP
    /// is reassigned (must be idempotent — the running relay is kept). Throws on failure — the engine then logs an error and runs the
    /// session without "this device" for app groups.</summary>
    void InstallAppDirect(Platform.TunnelRouting routing);

    /// <summary>Removes what <see cref="InstallAppDirect"/> installed and switches the flow resolver back (no <c>local</c> answers).
    /// Best effort: never throws — called on every app-mode teardown, also after a failed install.</summary>
    void RemoveAppDirect();

    /// <summary>Hands one outbound packet (a raw IPv4 datagram with a direct verdict) to the relay (macOS: the termination relay consumes
    /// it — TCP into its flow table, UDP / ICMP echo onto the raw egress — and writes only its own replies, dst = the overlay address,
    /// back into the session's TUN; anything unrelayable is dropped). Runs on the packet path with a span of the TUN pump's pooled buffer: it must consume the span synchronously,
    /// be cheap, and never throw (a failure drops the packet).</summary>
    void Reflect(ReadOnlySpan<byte> packet);
}

/// <summary>Host capability seam replacing the desktop self-update pipeline behind the standard updates contract (plan
/// android-web-ui-parity task 09). Desktop registers nothing → <c>UpdatesApi</c> runs today's download + self-replace flow
/// byte-for-byte unchanged. Android registers an APK-backed implementation over its existing UpdateFlow/ApkInstaller stack:
/// the SAME routes (<c>GET /api/update</c>, <c>POST /api/update/run</c>) answer with the SAME wire shapes, but "apply" ends in
/// the system package-installer prompt instead of replacing a running executable — there is none to replace on Android.</summary>
public interface IClientUpdateHost
{
    /// <summary>The GET /api/update body for this host — identical field names/semantics to <c>UpdatesApi.Snapshot</c> so the
    /// shared UpdatesCard renders it untouched (nulls omitted by the wire contract as usual).</summary>
    object GetSnapshot(DesktopApp app);

    /// <summary>The POST /api/update/run semantics for this host. Returns the response the route answers with verbatim; the
    /// shared one-at-a-time run gate around it stays the caller's job exactly like on desktop.</summary>
    Task<ApiResponse> RunAsync(DesktopApp app);

    /// <summary>Optional SSE trigger source: called once per live event stream with a listener that must fire whenever the
    /// snapshot changed (the desktop path uses <c>UpdateService.StateChanged</c> directly). Default = never fires.</summary>
    IDisposable SubscribeChanged(Action onChanged) => new NoopSubscription();

    private sealed class NoopSubscription : IDisposable
    {
        public void Dispose() { }
    }
}
