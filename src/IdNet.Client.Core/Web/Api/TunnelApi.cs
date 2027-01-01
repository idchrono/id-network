using System.Text.Json;
using IdNet.Client.App;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral tunnel lifecycle handlers (plan android-web-ui-parity task 02): /api/state, /api/connect and /api/disconnect
/// moved out of <c>TunnelEndpoints</c>' endpoint lambdas into plain functions over <see cref="App.DesktopApp"/>, registered through
/// <see cref="Routes"/> so both hosts serve identical bytes. The bodies were already transport-light — what moved here is only the parsing
/// that used to sit inline in the lambda (<see cref="ConnectBody"/> binding). Bearer auth stays host-side on purpose: desktop enforces it
/// in the adapter before the handler runs, Android trusts its in-process origin. Task 03 completes the area with the gateway listing
/// (/api/gateways), hand-mapped in TunnelEndpoints until now. #347 removed the live /api/gateway/select pair with the client's
/// live-switch path — the exit target now saves and applies at the next connect.</summary>
internal static class TunnelApi
{
    private sealed record ConnectBody(string? ProfileId);

    private sealed record DisconnectBody(bool? KeepLeakGuard);

    /// <summary>The optional disconnect payload (the reconnect banner's drop half): <c>{"keepLeakGuard":true}</c> tears the
    /// session down WITHOUT restoring plain internet — the OS block stands until the follow-up Connect press re-arms it
    /// (plan leak-guard-desktop invariant "only user intent lifts it": the banner's Disconnect was never that intent).
    /// Absent, empty or malformed reads as false — a plain Disconnect, today's behavior; never throw on the fail-safe path.
    /// The Android twin parses the same shape at its /api/disconnect intercept.</summary>
    internal static bool KeepLeakGuardRequested(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        try { return JsonSerializer.Deserialize<DisconnectBody>(body, ApiJson.Options)?.KeepLeakGuard ?? false; }
        catch (JsonException) { return false; }
    }

    /// <summary>This area's routes in their original registration order (state first, then connect, disconnect, gateways).</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/state", (_, app) => Task.FromResult(ApiResponse.Ok(app.GetState()))),

        new("POST", "/api/connect", async (req, app) =>
        {
            // #351: the body's profileId is a compatibility seam — any/missing/stale id resolves to the ONE profile,
            // so the only 400 left here is the empty store's NoProfileError; validation refusals stay 409.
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
            var keep = KeepLeakGuardRequested(request.Body);
            _ = Task.Run(() => app.RequestDisconnect(keep)); // teardown is async (cancellation + dispose); the UI follows state via SSE
            return Task.FromResult(ApiResponse.Ok(new { ok = true }, ApiStatus.Accepted));
        }) { ReadsRawBody = true }, // the body is OPTIONAL (plain Disconnect = no body, today's bytes); read raw, never 415 old callers

        // ---- exit-node gateway selection ---------------------------------------------------
        new("GET", "/api/gateways", (_, app) => Task.FromResult(ApiResponse.Ok(new
        {
            gateways = app.Engine.AvailableGateways.Select(DesktopApp.GatewayView), // spec #660: the row projection is DesktopApp.GatewayView (internal for tests, pinned without a live session) — the gateway's /128 overlay IPv6 rides the list (null omitted on a v4-only member)
            activeGateway = app.Engine.ActiveGatewayNodeId,
        }))),
        // #347: no /api/gateway/select — the exit target saves through /api/routing and applies at the next connect.
    ];
}
