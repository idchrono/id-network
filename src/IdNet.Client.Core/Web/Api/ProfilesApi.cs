using System.Text.Json;
using IdNet.Client.Storage;

namespace IdNet.Client.Web.Api;

/// <summary>The OS-neutral profiles area (plan android-web-ui-parity task 03): list, rename, delete + the UI's selection (which
/// profile to connect with next) — validation wording, statuses and wire shapes are the contract. Profiles are import-only (plan #20):
/// there is no create route (<c>POST /api/profiles</c> gets the host's unknown-route answer), and <c>PUT /api/profiles/{id}</c> changes
/// the display name only — the server address, ports, server key and identity come from an imported config. Neither route hands
/// the stored node key back: profiles go out as <see cref="ProfileView"/> (plan per-client-keys).</summary>
internal static class ProfilesApi
{
    private sealed record SelectionBody(string? ProfileId);

    private const string OnlyNameError = "only 'name' can be changed — import a new config to change the server";
    private const string NameRequiredError = "'name' is required";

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

        // Rename — the only hand edit (plan #20): the body must be a JSON object whose sole key is `name` (matched
        // case-insensitively, like the binder). The body is validated BEFORE the id is resolved, so a malformed request is a
        // 400 whatever the target; only a valid rename of an unknown id is a 404.
        new("PUT", "/api/profiles/{id}", (req, app) =>
        {
            var id = req.IdPath!;
            var error = ReadName(req.Body, out var name);
            if (error is not null)
            {
                return Task.FromResult(ApiResponse.Err(error, ApiStatus.BadRequest));
            }

            return Task.FromResult(app.RenameProfile(id, name!) is { } renamed ? ApiResponse.Ok(new { profile = ProfileView.From(renamed) }) : ApiResponse.Err($"unknown profile '{id}'", ApiStatus.NotFound));
        })
        { ConsumesJson = true },

        new("DELETE", "/api/profiles/{id}", (req, app) =>
            Task.FromResult(app.DeleteProfile(req.IdPath!) ? new ApiResponse(ApiStatus.NoContent, null) : ApiResponse.Err($"unknown profile '{req.IdPath!}'", ApiStatus.NotFound))),
    ];

    /// <summary>Validates a rename body: a JSON object (else "a JSON object body is required"), no key but <c>name</c> (else
    /// <see cref="OnlyNameError"/>), and <c>name</c> a non-blank string (else <see cref="NameRequiredError"/>). Returns the error
    /// text, or null with <paramref name="name"/> set.</summary>
    private static string? ReadName(string? body, out string? name)
    {
        name = null;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(body ?? ""); }
        catch (JsonException) { return "a JSON object body is required"; }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return "a JSON object body is required";
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(prop.Name, "name", StringComparison.OrdinalIgnoreCase))
                {
                    return OnlyNameError;
                }

                name = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
            }
        }

        return string.IsNullOrWhiteSpace(name) ? NameRequiredError : null;
    }
}
