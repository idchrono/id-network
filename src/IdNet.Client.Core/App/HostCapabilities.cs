using IdNet.Client.Web.Api;

namespace IdNet.Client.App;

/// <summary>One launcher-visible app as <see cref="IAppInventory"/> reports it — a display label plus its package id.</summary>
public sealed record LaunchableApp(string Label, string Package);

/// <summary>Host capability seam for the per-app VPN allowlist UI (plan android-web-ui-parity task 09): Android answers it over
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
/// <c>GET /api/apps</c> answers and <c>/api/state.platform.apps</c> turns true) and handing back a fresh reader of the persisted
/// allowlist. Android keeps its own host wiring and does not implement this.</summary>
public interface IAppSplitTunnel
{
    /// <summary>Null when this host can split by app; otherwise why not (e.g. "needs the unified cgroup v2 hierarchy") — the
    /// host then registers no inventory, so the API answers 404 and the UI hides the card.</summary>
    string? AppSplitUnsupported { get; }

    /// <summary>What <c>GET /api/apps</c> lists on this host (the candidates the user can tick).</summary>
    IAppInventory Inventory { get; }

    /// <summary>Set once by the host: a FRESH read of <c>RoutingSettings.AllowedApps</c> on every call (empty = every app routed,
    /// today's behaviour), empty unless the live session runs App split (<see cref="DesktopApp.SessionAllowedApps()"/>, plan
    /// route-mode-selector). Null until wired — the platform must treat that as an empty allowlist.</summary>
    Func<IReadOnlyList<string>>? AllowedAppsProvider { set; }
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
