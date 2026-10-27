namespace IdNet.Client.Storage;

/// <summary>How THIS machine routes its traffic while connected (plan route-mode-selector): ONE explicit, mutually exclusive
/// choice stored in routing.json's <c>RouteMode</c> key, replacing the implicit switches it grew out of (the full-tunnel
/// checkbox, a non-empty app allowlist, a LOCAL default, the exit-rules master switch). Applied at CONNECT time only.</summary>
public enum RouteMode
{
    /// <summary>Everything through the selected mesh exit node — the pre-feature default (written as NO key).</summary>
    Full,

    /// <summary>Only the apps in <see cref="RoutingSettings.AllowedApps"/> enter the tunnel; the rest goes direct.</summary>
    Apps,

    /// <summary>Only destinations matched by the per-domain exit rules leave through their gateways; unmatched traffic goes to
    /// <see cref="RoutingSettings.DefaultExitNodeId"/> (missing = this device, direct).</summary>
    Domains,

    /// <summary>Join the mesh and reach peers by overlay IP only — the host's own routing and DNS stay untouched (plan mesh-only-mode).</summary>
    Mesh,
}

/// <summary>The wire/storage names of <see cref="RouteMode"/> (<c>full</c> | <c>apps</c> | <c>domains</c> | <c>mesh</c>) — what
/// routing.json, <c>/api/routing</c> and the CLI use. Same shape as <see cref="RoutingSettings.ParseTransport"/> /
/// <see cref="RoutingSettings.TransportName"/>: trimmed, case-insensitive parse; anything else is rejected.</summary>
public static class RouteModes
{
    public const string Full = "full";
    public const string Apps = "apps";
    public const string Domains = "domains";
    public const string Mesh = "mesh";

    /// <summary>The accepted names, for error messages.</summary>
    public const string Names = "full, apps, domains or mesh";

    public static string ToWire(this RouteMode mode) => mode switch
    {
        RouteMode.Apps => Apps,
        RouteMode.Domains => Domains,
        RouteMode.Mesh => Mesh,
        _ => Full,
    };

    /// <summary>Parses a route-mode name (trimmed, case-insensitive); null when it is not one of the four names.</summary>
    public static RouteMode? Parse(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        Full => RouteMode.Full,
        Apps => RouteMode.Apps,
        Domains => RouteMode.Domains,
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
}
