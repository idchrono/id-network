using IdNet.Client.Storage;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral profiles area (plan android-web-ui-parity task 03): LIST only. #351: one profile per
/// device — the selection route (<c>POST /api/selection</c>), the rename (<c>PUT /api/profiles/{id}</c>) and the
/// delete (<c>DELETE /api/profiles/{id}</c>) are gone; those paths get the host's unknown-route answer — desktop
/// 405 with an empty body, Android 404 <c>no route &lt;method&gt; &lt;path&gt;</c> — the same answer
/// <c>POST /api/profiles</c> gets for a known path under an unregistered method. Profiles are import-only
/// (plan #20): there is no create route either, and the stored node key never goes out — profiles are served as
/// <see cref="ProfileView"/> (plan per-client-keys).</summary>
internal static class ProfilesApi
{
    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        new("GET", "/api/profiles", (_, app) => Task.FromResult(ApiResponse.Ok(app.GetProfiles()))),
    ];
}
