using IdNet.Client.App;

namespace IdNet.Client.Web.Api;

/// <summary>One entry of the OS-neutral client route table (plan android-web-ui-parity task 02): method + path pattern dispatching to a
/// plain async handler over the shared <see cref="DesktopApp"/>. The path may carry one <c>{id}</c> segment (e.g.
/// <c>/api/profiles/{id}</c>) whose captured value arrives in <see cref="ApiRequest.IdPath"/> — no migrated route uses it yet, but the
/// CRUD areas that follow do, and both hosts resolve it identically via <see cref="ClientApiRegistry.TryFind"/>. Handlers must stay
/// AspNetFree (this whole folder compiles under net10.0-android); auth is deliberately NOT part of the contract — the desktop adapter
/// enforces today's Bearer check around every call, while the Android dispatcher trusts its in-process WebView origin.</summary>
public sealed record ApiClientRoute(string Method, string Path, Func<ApiRequest, DesktopApp, Task<ApiResponse>> Handler)
{
    /// <summary>True when the handler binds a JSON body: the host then requires an application/json Content-Type (415 otherwise, like
    /// ReadFromJsonAsync did pre-migration) and reads the request stream into <see cref="ApiRequest.Body"/> before calling.</summary>
    public bool ConsumesJson { get; init; }

    /// <summary>True when the handler consumes the raw request text WITHOUT any content-type guard (POST /api/import takes the one-time
    /// config verbatim, exactly as the old lambda's bare StreamReader over the body did). The host reads the stream into
    /// <see cref="ApiRequest.Body"/> either way; only the 415 check differs between the two flags.</summary>
    public bool ReadsRawBody { get; init; }
}
