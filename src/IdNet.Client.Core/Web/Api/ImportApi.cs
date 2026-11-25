using IdNet.Client.Storage;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral one-time import area (plan android-web-ui-parity task 03): the web UI's "Add device" JSON (the credential)
/// and the one-time join links (plan join-links — the link is the credential, burned by the server on this fetch), moved verbatim out
/// of <c>ImportEndpoints</c>' lambdas. Both routes answer 201 <c>{ profile }</c> as <see cref="ProfileView"/> (#321 item 11): the imported
/// config carries the device's private node key, and the API never hands a stored secret back — same rule as GET /api/profiles.</summary>
internal static class ImportApi
{
    private sealed record ImportLinkBody(string? Url);

    /// <summary>This area's routes in their original registration order.</summary>
    public static IReadOnlyList<ApiClientRoute> Routes { get; } =
    [
        // ---- one-time config import (the web UI's "Add device" JSON is the credential) ----
        // The body arrives as raw text with NO content-type guard (ReadsRawBody) — exactly what the old lambda's bare
        // StreamReader over the request body accepted; parse failures ride the catch into the established 400 shape.
        new("POST", "/api/import", (req, app) =>
        {
            try
            {
                var profile = ProfileView.From(app.ImportConfig(req.Body ?? ""));
                return Task.FromResult(ApiResponse.Ok(new { profile }, ApiStatus.Created));
            }
            catch (Exception e) { return Task.FromResult(ApiResponse.Err(e.Message, ApiStatus.BadRequest)); }
        })
        { ReadsRawBody = true },

        // ---- one-time join link import (plan join-links): the link is the credential — the server burns it
        // on this fetch, so a failed import (bad/expired link) has already cost the admin a re-add ----
        new("POST", "/api/import-link", async (req, app) =>
        {
            var body = req.Bind<ImportLinkBody>();
            if (string.IsNullOrWhiteSpace(body?.Url))
            {
                return ApiResponse.Err("'url' (the one-time join link) is required", ApiStatus.BadRequest);
            }

            try
            {
                var profile = ProfileView.From(await app.ImportFromUrlAsync(body!.Url!));
                return ApiResponse.Ok(new { profile }, ApiStatus.Created);
            }
            catch (Exception e) { return ApiResponse.Err(e.Message, ApiStatus.BadRequest); }
        })
        { ConsumesJson = true },
    ];
}
