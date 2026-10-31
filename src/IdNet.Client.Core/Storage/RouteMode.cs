namespace IdNet.Client.Storage;

/// <summary>How THIS machine routes its traffic while connected (plan route-mode-selector): ONE explicit choice stored in
/// routing.json's <c>RouteMode</c> key. Applied at CONNECT time only. The app list and the domain rules apply inside
/// <see cref="Full"/>.</summary>
public enum RouteMode
{
    /// <summary>Route internet traffic through the mesh (written as NO key): the selected apps (<see cref="RoutingSettings.TunnelApps"/>)
    /// enter the tunnel first, then a matching per-domain exit rule decides (node → through it, <c>local</c> → direct), and
    /// everything unmatched goes to <see cref="RoutingSettings.DefaultExitNodeId"/> (missing = auto, <c>local</c> = this device).</summary>
    Full,

    /// <summary>Join the mesh and reach peers by overlay IP only — the host's own routing and DNS stay untouched (plan mesh-only-mode).</summary>
    Mesh,
}

/// <summary>The wire/storage names of <see cref="RouteMode"/> (<c>full</c> | <c>mesh</c>) — what routing.json, <c>/api/routing</c>
/// and the CLI use. Same shape as <see cref="RoutingSettings.ParseTransport"/> / <see cref="RoutingSettings.TransportName"/>:
/// trimmed, case-insensitive parse; anything else is rejected.</summary>
public static class RouteModes
{
    public const string Full = "full";
    public const string Mesh = "mesh";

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

    private static string Normalize(string? raw) => (raw ?? "").Trim().ToLowerInvariant();
}
