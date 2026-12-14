namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral mesh peers area: the live peer list, moved verbatim out of <c>PeersEndpoints</c>' lambdas.
/// The per-peer access-rule routes left with the rules (#361 — every port to every peer is open; the file-backed
/// stores and the engine enforcement are gone).</summary>
internal static class PeersApi
{
    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // ---- mesh peers (plan mesh-inter-device-access's list half — the rule half retired with #361) -------
        new("GET", "/api/peers", (_, app) => Task.FromResult(ApiResponse.Ok(app.GetPeers()))),
    ];
}
