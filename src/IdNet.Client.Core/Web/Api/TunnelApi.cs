namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral tunnel lifecycle handlers (plan android-web-ui-parity task 02): /api/state, /api/connect and /api/disconnect
/// moved out of <c>TunnelEndpoints</c>' endpoint lambdas into plain functions over <see cref="App.DesktopApp"/>, registered through
/// <see cref="Routes"/> so both hosts serve identical bytes. The bodies were already transport-light — what moved here is only the parsing
/// that used to sit inline in the lambda (<see cref="ConnectBody"/> binding). Bearer auth stays host-side on purpose: desktop enforces it
/// in the adapter before the handler runs, Android trusts its in-process origin. Task 03 completes the area with the exit-node gateway
/// selection pair (/api/gateways, /api/gateway/select), hand-mapped in TunnelEndpoints until now.</summary>
internal static class TunnelApi
{
    private sealed record ConnectBody(string? ProfileId);

    private sealed record SelectGatewayBody(string? NodeIdHex);

    /// <summary>This area's routes in their original registration order (state first, then connect, disconnect, gateways, select).</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/state", (_, app) => Task.FromResult(ApiResponse.Ok(app.GetState()))),

        new("POST", "/api/connect", async (req, app) =>
        {
            var err = app.RequestConnect(req.Bind<ConnectBody>()?.ProfileId);
            if (err is null)
            {
                return ApiResponse.Ok(new { ok = true }, ApiStatus.Accepted);
            }

            // Nothing to connect with (no profile imported yet) is a bad request, not a conflict with the tunnel's state.
            return ApiResponse.Err(err, err == App.DesktopApp.NoProfileError ? ApiStatus.BadRequest : ApiStatus.Conflict);
        })
        { ConsumesJson = true },

        new("POST", "/api/disconnect", (request, app) =>
        {
            _ = Task.Run(() => app.RequestDisconnect()); // teardown is async (cancellation + dispose); the UI follows state via SSE
            return Task.FromResult(ApiResponse.Ok(new { ok = true }, ApiStatus.Accepted));
        }),

        // ---- exit-node gateway selection ---------------------------------------------------
        new("GET", "/api/gateways", (_, app) => Task.FromResult(ApiResponse.Ok(new
        {
            gateways = app.Engine.AvailableGateways.Select(g => new { g.NodeIdHex, g.Name, g.OverlayIp, g.Version }),
            activeGateway = app.Engine.ActiveGatewayNodeId,
        }))),

        new("POST", "/api/gateway/select", async (req, app) =>
        {
            var body = req.Bind<SelectGatewayBody>();
            var err = app.Engine.SelectGateway(body?.NodeIdHex);
            if (err == Tunnel.Engine.AppliesAtNextConnect)
            {
                // Plan full-tunnel-app-domain-rules: not a failure — the pick crosses a boundary baked at connect (Android's per-app tunnel)
                // and applies at the next connect; the SPA shows that instead of an error.
                return ApiResponse.Ok(new { ok = true, appliesAtNextConnect = true, message = err });
            }

            return err is null ? ApiResponse.Ok(new { ok = true }) : ApiResponse.Err(err, ApiStatus.BadRequest);
        })
        { ConsumesJson = true },
    ];
}
