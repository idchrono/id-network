using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace IdNet.Client.Web;

/// <summary>The web layer's shared HTTP plumbing (the same pattern as the server admin UI): every endpoint's JSON
/// conventions + Bearer auth. The contract: null properties are omitted, errors ride { "error": message } with a
/// mapped status.</summary>
internal static class ApiResults
{
    /// <summary>The wire serializer now lives in the OS-neutral <see cref="Api.ApiJson"/> (plan android-web-ui-parity task 02) — one source
    /// of truth shared by both hosts; this alias keeps every existing desktop call site unchanged.</summary>
    public static JsonSerializerOptions Json => Api.ApiJson.Options;

    public static IResult Ok(HttpContext ctx, object payload, int status = StatusCodes.Status200OK)
    {
        if (status != StatusCodes.Status200OK)
        {
            ctx.Response.StatusCode = status;
        }

        return Results.Json(JsonSerializer.SerializeToElement(payload, Json));
    }

    public static IResult Err(HttpContext ctx, string message, int status) => Ok(ctx, new { error = message }, status);

    /// <summary>The canonical UTC ISO timestamp now lives in the OS-neutral <see cref="Api.Wire"/> (plan android-web-ui-parity task 03) —
    /// one source shared by both hosts' log wire shapes; this alias keeps the desktop call sites reading naturally.</summary>
    public static string IsoUtc(DateTime utc) => Api.Wire.IsoUtc(utc);

    /// <summary>Bearer-token check (constant-time). The query-string fallback exists because EventSource cannot set
    /// headers — the SSE stream authenticates with ?token=.</summary>
    public static bool Authorized(HttpContext ctx, string expected)
    {
        string? provided = null;
        if (System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(ctx.Request.Headers.Authorization, out var auth)
            && string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase))
        {
            provided = auth.Parameter;
        }

        if (string.IsNullOrEmpty(provided))
        {
            provided = ctx.Request.Query["token"]; // EventSource cannot set headers — the SSE stream falls back to ?token=
        }

        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(provided), System.Text.Encoding.UTF8.GetBytes(expected));
    }
}
