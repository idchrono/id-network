using IdNet.Client.Storage;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral port forwards area (plan port-forwarding, task 03): CRUD for the relay's listen→target rules, moved verbatim
/// out of <c>PortForwardsEndpoints</c>' lambdas. Mutations go through the shared store, whose Changed event re-applies edits to a running
/// session without reconnect.</summary>
internal static class PortForwardsApi
{
    // POST requires all three fields; PUT treats every absent field as keep — a PUT with nothing present is a 400
    // (mirroring the CLI update subcommand's "nothing to update").
    private sealed record PortForwardBody(int? ListenPort, string? TargetIp, int? TargetPort);

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/port-forwards", (_, app) => Task.FromResult(ApiResponse.Ok(new { forwards = app.GetPortForwards() }))),

        new("POST", "/api/port-forwards", (req, app) =>
        {
            var b = req.Bind<PortForwardBody>();
            if (b?.ListenPort is null)
            {
                return Task.FromResult(ApiResponse.Err("'listenPort' is required", ApiStatus.BadRequest));
            }

            if (string.IsNullOrWhiteSpace(b.TargetIp))
            {
                return Task.FromResult(ApiResponse.Err("'targetIp' is required", ApiStatus.BadRequest));
            }

            if (b.TargetPort is null)
            {
                return Task.FromResult(ApiResponse.Err("'targetPort' is required", ApiStatus.BadRequest));
            }

            try
            {
                return Task.FromResult(app.AddPortForward(b.ListenPort.Value, b.TargetIp, b.TargetPort.Value) is { } rule
                    ? ApiResponse.Ok(new { rule }, ApiStatus.Created)
                    : ApiResponse.Err($"a forward on listen port {b.ListenPort.Value} already exists", ApiStatus.Conflict));
            }
            catch (Exception e) { return Task.FromResult(ApiResponse.Err(e.Message, ApiStatus.BadRequest)); }
        })
        { ConsumesJson = true },

        new("PUT", "/api/port-forwards/{id}", (req, app) =>
        {
            var id = req.IdPath!;
            var b = req.Bind<PortForwardBody>();
            if (b is null || (b.ListenPort is null && b.TargetIp is null && b.TargetPort is null))
            {
                return Task.FromResult(ApiResponse.Err("give at least one of 'listenPort', 'targetIp' or 'targetPort'", ApiStatus.BadRequest));
            }

            try
            {
                var (rule, result) = app.UpdatePortForward(id, b.ListenPort, b.TargetIp, b.TargetPort);
                if (result == PortForwardUpdateResult.Updated)
                {
                    return Task.FromResult(ApiResponse.Ok(new { rule }));
                }

                return Task.FromResult(result == PortForwardUpdateResult.NotFound
                    ? ApiResponse.Err($"unknown rule '{id}'", ApiStatus.NotFound)
                    : ApiResponse.Err("another forward already listens on that port", ApiStatus.Conflict));
            }
            catch (Exception e) { return Task.FromResult(ApiResponse.Err(e.Message, ApiStatus.BadRequest)); }
        })
        { ConsumesJson = true },

        new("DELETE", "/api/port-forwards/{id}", (req, app) =>
            Task.FromResult(app.RemovePortForward(req.IdPath!) ? new ApiResponse(ApiStatus.NoContent, null) : ApiResponse.Err($"unknown rule '{req.IdPath!}'", ApiStatus.NotFound))),
    ];
}
