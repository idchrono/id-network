namespace IdNet.Client.Storage;

/// <summary>How THIS machine routes its traffic while connected (plan route-mode-selector): ONE explicit choice stored in
/// routing.json's <c>RouteMode</c> key, replacing the implicit switches it grew out of (the full-tunnel checkbox, a non-empty app
/// allowlist, a LOCAL default, the exit-rules master switch). Applied at CONNECT time only. Plan full-tunnel-app-domain-rules
/// collapsed the former four modes into two: App split and Domain routing are gone — their app list and domain rules now apply
/// inside <see cref="Full"/>.</summary>
public enum RouteMode
{
    /// <summary>Route internet traffic through the mesh (written as NO key): the selected apps (<see cref="RoutingSettings.AllowedApps"/>)
    /// enter the tunnel first, then a matching per-domain exit rule decides (node → through it, <c>local</c> → direct), and
    /// everything unmatched goes to <see cref="RoutingSettings.DefaultExitNodeId"/> (missing = auto, <c>local</c> = this device).</summary>
    Full,

    /// <summary>Join the mesh and reach peers by overlay IP only — the host's own routing and DNS stay untouched (plan mesh-only-mode).</summary>
    Mesh,
}

/// <summary>The wire/storage names of <see cref="RouteMode"/> (<c>full</c> | <c>mesh</c>) — what routing.json, <c>/api/routing</c>
/// and the CLI use. Same shape as <see cref="RoutingSettings.ParseTransport"/> / <see cref="RoutingSettings.TransportName"/>:
/// trimmed, case-insensitive parse; anything else is rejected. The removed names (<c>apps</c>, <c>domains</c> — plan
/// full-tunnel-app-domain-rules) are known only to <see cref="IsRemoved"/>, so the CLI/API can say "was removed" instead of
/// "unknown".</summary>
public static class RouteModes
{
    public const string Full = "full";
    public const string Mesh = "mesh";

    // Plan full-tunnel-app-domain-rules: the former App split / Domain routing names — never parsed, only recognized for the error text.
    private const string RemovedApps = "apps";
    private const string RemovedDomains = "domains";

    /// <summary>The accepted names, for error messages.</summary>
    public const string Names = "full or mesh";

    public static string ToWire(this RouteMode mode) => mode == RouteMode.Mesh ? Mesh : Full;

    /// <summary>Parses a route-mode name (trimmed, case-insensitive); null when it is not one of the two names.</summary>
    public static RouteMode? Parse(string? raw) => Normalize(raw) switch
    {
        Full => RouteMode.Full,
        Mesh => RouteMode.Mesh,
        _ => null,
    };

    /// <summary>The bool-returning shape of <see cref="Parse"/>: false (and <see cref="RouteMode.Full"/>) for an unknown name.</summary>
    public static bool TryParse(string? raw, out RouteMode mode)
    {
        var parsed = Parse(raw);
        mode = parsed ?? RouteMode.Full;
        return parsed is not null;
    }

    /// <summary>Whether <paramref name="raw"/> (trimmed, case-insensitive) names a removed mode — <c>apps</c> or <c>domains</c>
    /// (plan full-tunnel-app-domain-rules): the CLI and the API reject it with a "was removed" message rather than "unknown".</summary>
    public static bool IsRemoved(string? raw) => Normalize(raw) is RemovedApps or RemovedDomains;

    private static string Normalize(string? raw) => (raw ?? "").Trim().ToLowerInvariant();
}
