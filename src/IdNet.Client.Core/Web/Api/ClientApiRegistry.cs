namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral client control-plane route table (plan android-web-ui-parity phase 0): the single source of truth both hosts
/// serve from — the desktop Kestrel adapter (<c>Web/AspNetApiAdapter.cs</c>) maps each area onto routes preserving today's token check
/// and wire bytes, and the future Android dispatcher resolves intercepted requests through <see cref="TryFind"/>. Task 02 moved the tunnel
/// trio; task 03 completed the table with every remaining REST area, so after this only SSE stays hand-mapped on both hosts (task 04 decides
/// the Android event transport). The golden contract tests (tests/IdNet.Tests/goldens) pin every entry's response shapes through the desktop
/// adapter so host drift fails loudly.</summary>
public static class ClientApiRegistry
{
    /// <summary>The tunnel lifecycle area (task 02 + the gateway pair from task 03).</summary>
    public static IReadOnlyList<ApiClientRoute> Tunnel { get; } = TunnelApi.Routes;

    /// <summary>Profiles list (#351: list-only — selection/rename/delete retired with the multi-profile surface).</summary>
    public static IReadOnlyList<ApiClientRoute> Profiles { get; } = ProfilesApi.Routes;

    /// <summary>Routing settings + dry-run check (task 03).</summary>
    public static IReadOnlyList<ApiClientRoute> Routing { get; } = RoutingApi.Routes;

    /// <summary>Captured domains read/clear (task 03).</summary>
    public static IReadOnlyList<ApiClientRoute> Domains { get; } = DomainsApi.Routes;

    /// <summary>One-time config import + join links (task 03).</summary>
    public static IReadOnlyList<ApiClientRoute> Import { get; } = ImportApi.Routes;

    /// <summary>Stats + log tail + log download (task 03).</summary>
    public static IReadOnlyList<ApiClientRoute> StatsLog { get; } = StatsLogApi.Routes;

    /// <summary>Mesh peers + per-peer access rules (task 03).</summary>
    public static IReadOnlyList<ApiClientRoute> Peers { get; } = PeersApi.Routes;

    /// <summary>Port-forward rules CRUD (task 03).</summary>
    public static IReadOnlyList<ApiClientRoute> PortForwards { get; } = PortForwardsApi.Routes;

    /// <summary>Self-update mirror + the two-step apply pipeline — /api/update/download fetches + verifies, /api/update/run installs the staged artifact (task 03, spec #237 S1).</summary>
    public static IReadOnlyList<ApiClientRoute> Updates { get; } = UpdatesApi.Routes;

    /// <summary>Per-app tunnel allowlist candidates — android-only capability, 404 wherever none is registered (task 09).</summary>
    public static IReadOnlyList<ApiClientRoute> Apps { get; } = AppsApi.Routes;

    /// <summary>Diagnostics ("doctor") run + last report (plan diagnostics-doctor-page task 06).</summary>
    public static IReadOnlyList<ApiClientRoute> Diagnostics { get; } = DiagApi.Routes;

    /// <summary>Temporary-files inventory + clean (spec #237 S3): GET /api/temp, POST /api/temp/clean.</summary>
    public static IReadOnlyList<ApiClientRoute> Temp { get; } = TempApi.Routes;

    /// <summary>Every registered route in registration order — the desktop adapter maps this list verbatim, keeping the historical
    /// route-table order intact (the one from the original hand-written MapApi calls). New areas APPEND at the end so every
    /// pre-existing route keeps its exact table position (apps first, then the diagnostics area, then the temp area).</summary>
    public static IReadOnlyList<ApiClientRoute> All { get; } = [.. Tunnel, .. Profiles, .. Routing, .. Domains, .. Import, .. StatsLog, .. Peers, .. PortForwards, .. Updates, .. Apps, .. Diagnostics, .. Temp];

    /// <summary>Resolves a request line to its route (case-insensitive method + literal path, with one optional <c>{id}</c> segment).
    /// Exact-literal matching is all the current table needs; SSE stays hand-mapped on both hosts for now.</summary>
    public static bool TryFind(string method, string path, out ApiClientRoute? route, out string? idPath)
    {
        foreach (var r in All)
        {
            if (!string.Equals(r.Method, method, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            idPath = MatchIdSegment(r.Path, path);
            if (idPath is not null || string.Equals(r.Path.TrimEnd('/'), path.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            {
                route = r;
                return true;
            }
        }

        route = null;
        idPath = null;
        return false;
    }

    /// <summary>Returns the captured value when <paramref name="pattern"/> carries an <c>{id}</c> segment and <paramref name="path"/> fits it, else null.</summary>
    private static string? MatchIdSegment(string pattern, string path)
    {
        var brace = pattern.IndexOf('{', StringComparison.Ordinal);
        if (brace < 0)
        {
            return null;
        }

        var prefix = pattern[..brace];
        var suffix = pattern[(pattern.IndexOf('}', brace) + 1)..];
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var id = path[prefix.Length..(path.Length - suffix.Length)];
        return id.Length > 0 && !id.Contains('/') ? Uri.UnescapeDataString(id) : null;
    }
}
