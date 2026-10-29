using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;

namespace IdNet.Server.Web;

/// <summary>The web layer's shared HTTP plumbing (plan T3): the JSON conventions of every endpoint + Bearer auth.
/// The contract: null properties are omitted, errors ride { "error": message } with a mapped status.</summary>
internal static class ApiResults
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // contract: null properties are omitted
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

    /// <summary><see cref="HttpContext.Items"/> key the central session gate (plan server-web-2fa-totp task 03) sets once a
    /// request carries a live TOTP session. <see cref="Authorized"/> honors it so every existing per-endpoint call site keeps
    /// working unchanged when 2FA is on; with 2FA off the key never appears and behavior is byte-identical to before.</summary>
    internal static readonly object SessionAuthorizedKey = new();

    /// <summary>Bearer-token check (constant-time). The query-string fallback exists because EventSource cannot set
    /// headers — the SSE stream authenticates with ?token=. A request already authorized by the central session gate passes
    /// without re-checking: under enabled 2FA its credential is a session token, not the admin token.</summary>
    public static bool Authorized(HttpContext ctx, string expected)
    {
        if (ctx.Items.ContainsKey(SessionAuthorizedKey))
        {
            return true; // validated by the gate middleware (session path) — endpoints need no knowledge of 2FA
        }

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
