using System.Collections.Frozen;
using IdNet.Client.Tunnel;
using IdNet.Client.Web.Api;
using IdNet.Core.Mesh;

namespace IdNet.Client.App;

/// <summary>One launcher-visible app as <see cref="IAppInventory"/> reports it — a display label plus its package id.</summary>
public sealed record LaunchableApp(string Label, string Package);

/// <summary>How the ONE table routes the apps of a session (plan one-routing-table #283) — what the hosts read instead of the old
/// flat allowlist (<see cref="DesktopApp.SessionAppRoutes()"/>). Derived from the <c>app</c> rows in table order:
/// <see cref="TunnelApps"/>: the apps whose traffic uses the tunnel, each mapped to its gateway row's node id (the table
/// cannot produce a no-node value); <see cref="LocalApps"/>: the "this device" apps of the <c>local</c> rows, which leave
/// outside the tunnel. An app sits in at most one of the two. Linux marks the tunnel apps' cgroup scopes
/// (<see cref="IAppSplitTunnel.AppRoutesProvider"/>); Android turns both into its tunnel
/// membership (<see cref="AppVpnMembership"/>).</summary>
public sealed record AppRoutes(IReadOnlyDictionary<string, string> TunnelApps, IReadOnlySet<string> LocalApps, IReadOnlySet<string>? NamedApps = null)
{
    /// <summary>No app row routes an app: every app follows the session's base (the shape of a table without app rows).</summary>
    public static AppRoutes Empty { get; } = new(FrozenDictionary<string, string>.Empty, FrozenSet<string>.Empty, FrozenSet<string>.Empty);

    /// <summary>True when no app row carries an app into the tunnel or out this device (a block row alone is no membership).</summary>
    public bool IsEmpty => TunnelApps.Count == 0 && LocalApps.Count == 0;

    /// <summary>Identity view (plan one-routing-table #283): EVERY app an enabled app row names — gateway, local and
    /// <b>block</b> alike: a refused app is still identified so its own block row can answer it. Hosts naming a flow's app
    /// (<see cref="IAppFlowIdentities.AppFor"/>) gate on this; kernel membership (<see cref="TunnelApps"/> /
    /// <see cref="LocalApps"/>) stays the routed-vs-bypass split.</summary>
    public IReadOnlySet<string> Named => NamedApps ?? TunnelApps.Keys.Concat(LocalApps).ToHashSet(StringComparer.Ordinal);

    /// <summary>The routes of the ONE table (plan one-routing-table #283): an ENABLED <c>app</c> row with action
    /// <c>local</c> puts its app into <see cref="LocalApps"/>, one with action <c>gateway</c> into
    /// <see cref="TunnelApps"/> mapped to its node id. A <c>block</c> row is not a membership — the app follows the
    /// session's base and its packets meet the refusal. First row per app id wins (the store guarantees one anyway),
    /// file order preserved.</summary>
    public static AppRoutes FromRules(IEnumerable<IdNet.Client.Storage.RoutingSettings.RuleRecord> rules)
    {
        var tunnel = new OrderedDictionary<string, string>(StringComparer.Ordinal);
        var local = new HashSet<string>(StringComparer.Ordinal);
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (!rule.IsEnabled || rule.Kind != "app")
            {
                continue;
            }

            var app = rule.Match;
            named.Add(app); // even a block row's app keeps an identity — its row answers the refusal
            if (tunnel.ContainsKey(app) || local.Contains(app))
            {
                continue;
            }

            if (rule.Action == "local")
            {
                local.Add(app);
            }
            else if (rule.Action == "gateway" && rule.NodeId is { Length: > 0 } node)
            {
                tunnel.Add(app, node);
            }
        }

        return named.Count == 0 ? Empty : new AppRoutes(tunnel, local, named);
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

/// <summary>Optional host capability for kernel-decided per-app routing (plan linux-per-app-split-tunnel, re-cast by plan
/// one-routing-table #283): Linux marks each app's cgroup from the ONE table's gateway rows and SNATs its tunnelled flows into
/// that node's port slot, so by pick time the flow's DESTINATION needs no re-derivation — the node comes back from the source
/// port. <see cref="Tunnel.Engine"/> hands <see cref="GatewayFor"/> to the session's MeshNode
/// (<c>MeshNode.Options.KernelRouteFor</c>) for rule-applying sessions only; it leads the walk as the already-made decision.</summary>
public interface IAppFlowGateways
{
    /// <summary>The node id the KERNEL already routed this flow to (Linux: read back from the app session's SNAT port slot —
    /// plan one-routing-table #283: the kernel applied the one table upstream, this is the echo), or null for no opinion. A
    /// consulted flow skips the table walk: its decision was made where the app's cgroup was marked. Only hosts whose per-app
    /// routing lives in the kernel implement this; hosts with a per-flow owner lookup answer <see cref="IAppFlowIdentities.AppFor"/>
    /// instead and let the table decide. Runs on the packet path — it must be cheap and must not throw.</summary>
    string? GatewayFor(FlowKey flow);
}

/// <summary>Optional host capability for per-flow app identity (plan one-routing-table #283): a platform that can name the APP a
/// tunnelled flow belongs to implements this NEXT TO <see cref="Platform.IClientPlatform"/> — Android 10+ asks
/// <c>ConnectivityManager.getConnectionOwnerUid</c>, macOS the kernel's PCB list. <see cref="Tunnel.Engine"/> hands
/// <see cref="AppFor"/> to the session's MeshNode (<c>MeshNode.Options.PacketAppFor</c>) for rule-applying sessions only; the
/// ONE ordered table's app rows then decide what that app's traffic does (whose node, out this device, refused) — the platform
/// has no opinion on the answer.</summary>
public interface IAppFlowIdentities
{
    /// <summary>The app id the flow's owner runs (a package / bundle id / normalized path), or null for no opinion (not a TCP/UDP
    /// flow, an owner the system cannot name, an app no table row names). Runs on the packet path — it must be cheap and must not
    /// throw; null simply means the packet takes the destination-only walk.</summary>
    string? AppFor(FlowKey flow);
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
