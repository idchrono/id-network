using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace IdNet.Client.Web;

/// <summary>The web layer's shared HTTP plumbing (the same pattern as the server admin UI): every endpoint's JSON
/// conventions + Bearer auth. The contract: null properties are omitted, errors ride { "error": message } with a
/// mapped status.</summary>
internal static class ApiResults
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // contract: null properties are omitted
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) }, // enums as "allow"/"block", "include"/"exclude" (lowercase, like every other string in this API — the UI compares them verbatim), not 0/1
    };

    public static IResult Ok(HttpContext ctx, object payload, int status = StatusCodes.Status200OK)
    {
        if (status != StatusCodes.Status200OK)
        {
            ctx.Response.StatusCode = status;
        }

        return Results.Json(JsonSerializer.SerializeToElement(payload, Json));
    }

    public static IResult Err(HttpContext ctx, string message, int status) => Ok(ctx, new { error = message }, status);

    /// <summary>The canonical UTC ISO timestamp on the log wire shapes (`2026-10-19T12:33:05.123Z`) — byte-for-byte
    /// the timestamp form of a rendered file line, so an incident's ts copies between SSE, /api/logs and day files.</summary>
    public static string IsoUtc(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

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
