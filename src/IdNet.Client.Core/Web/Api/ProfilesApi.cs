using IdNet.Client.Storage;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral profiles area (plan android-web-ui-parity task 03): CRUD + the UI's selection (which profile to connect
/// with next), moved verbatim out of <c>ProfilesEndpoints</c>' lambdas — validation wording, statuses and wire shapes are the contract.
/// Wire shapes mirror the server admin API.</summary>
internal static class ProfilesApi
{
    // Old UIs may still send a "mode" field ("split"/"full"/"extended") — it no longer exists, so it is ignored.
    private sealed record SelectionBody(string? ProfileId);

    // dnsMode/dohProvider of a pre-move UI stay ignored too: the DNS egress choice (plan client-dns-modes) moved out of
    // the per-profile shape into GET/PUT /api/routing — machine-local state that applies to every profile, like the LAN
    // bypass. The legacy dns/doh* fields of pre-server-controlled-dns UIs stay ignored. No fullTunnel either — the mode
    // is a connection-time selection (POST /api/selection), not a profile field. A "stealth" field of an old UI is
    // accepted-and-ignored as well: sealing became unconditional (plan control-channel-stealth-always-on), so it is no
    // longer part of the profile shape and cannot be toggled here.
    private sealed record ProfileBody(string? Name, string? Host, int? TcpPort, int? UdpPort, string? PskHex);

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/profiles", (_, app) => Task.FromResult(ApiResponse.Ok(app.GetProfiles()))),

        // The UI's selection: which profile to connect with next. Persisted so a reopened window restores it. An
        // unknown target is a 400.
        new("POST", "/api/selection", (req, app) =>
        {
            var body = req.Bind<SelectionBody>();
            var err = app.SetSelection(body?.ProfileId);
            return Task.FromResult(err is null ? ApiResponse.Ok(new { ok = true }) : ApiResponse.Err(err, ApiStatus.BadRequest));
        })
        { ConsumesJson = true },

        new("POST", "/api/profiles", (req, app) =>
        {
            var b = req.Bind<ProfileBody>();
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
            {
                return Task.FromResult(ApiResponse.Err("'name' and 'host' are required", ApiStatus.BadRequest));
            }

            try { return Task.FromResult(ApiResponse.Ok(new { profile = app.UpsertProfile(FromBody(null, b!)) }, ApiStatus.Created)); }
            catch (Exception e) { return Task.FromResult(ApiResponse.Err(e.Message, ApiStatus.BadRequest)); }
        })
        { ConsumesJson = true },

        new("PUT", "/api/profiles/{id}", (req, app) =>
        {
            var id = req.IdPath!;
            var b = req.Bind<ProfileBody>();
            if (b is null || string.IsNullOrWhiteSpace(b.Name) || string.IsNullOrWhiteSpace(b.Host))
            {
                return Task.FromResult(ApiResponse.Err("'name' and 'host' are required", ApiStatus.BadRequest));
            }

            try
            {
                // Identity fields (node key / client id / network / device name) are import-only — a hand edit
                // must not change WHO the device is.
                return Task.FromResult(app.UpsertProfile(FromBody(id, b)) is { } up ? ApiResponse.Ok(new { profile = up }) : ApiResponse.Err($"unknown profile '{id}'", ApiStatus.NotFound));
            }
            catch (Exception e) { return Task.FromResult(ApiResponse.Err(e.Message, ApiStatus.BadRequest)); }
        })
        { ConsumesJson = true },

        new("DELETE", "/api/profiles/{id}", (req, app) =>
            Task.FromResult(app.DeleteProfile(req.IdPath!) ? new ApiResponse(ApiStatus.NoContent, null) : ApiResponse.Err($"unknown profile '{req.IdPath!}'", ApiStatus.NotFound))),
    ];

    static Profile FromBody(string? id, ProfileBody b) => new()
    {
        Id = id ?? Guid.NewGuid().ToString("N"),
        Name = b.Name!.Trim(),
        Host = b.Host!.Trim(),
        TcpPort = b.TcpPort is > 0 and < 65536 ? b.TcpPort.Value : 7443,
        UdpPort = b.UdpPort is > 0 and < 65536 ? b.UdpPort.Value : 7443,
        PskHex = (b.PskHex ?? "").Trim(),
    };
}
