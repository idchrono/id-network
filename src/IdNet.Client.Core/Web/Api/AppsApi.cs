using IdNet.Client.App;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral per-app tunnel allowlist area (plan android-web-ui-parity task 09): <c>GET /api/apps</c> lists the apps the
/// user could route through (or around) the tunnel — answered ONLY while the host registered an <see cref="IAppInventory"/> on the
/// DesktopApp. Android does (PackageManager launchable activities); desktop registers none and the route answers a plain 404, which
/// is also what keeps every desktop golden byte untouched: no desktop scenario ever had a reason to call this path. The SELECTION
/// itself persists as <c>app</c> rows of the ONE routing table (<c>RoutingSettings.Rules</c>, exposed via GET/PUT /api/routing
/// as <c>rules</c> — plan one-routing-table #283), not here —
/// this endpoint only enumerates candidates.</summary>
internal static class AppsApi
{
    /// <summary>This area's routes in registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/apps", (_, app) => Task.FromResult(app.Apps is { } inventory
            ? ApiResponse.Ok(new { apps = inventory.ListApps().Select(a => new { label = a.Label, package = a.Package }) })
            : ApiResponse.Err("this platform has no app inventory", ApiStatus.NotFound))),
    ];
}
