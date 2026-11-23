using System.Text.Json;

namespace IdNet.Client.Web.Api;

/// <summary>The status + object pair every neutral handler returns (plan android-web-ui-parity task 02): the host serializes
/// <see cref="Body"/> with <see cref="ApiJson.Options"/> (null properties omitted), so an <see cref="Err"/> is always the wire's
/// canonical { "error": message } shape. A null body writes status-only (the DELETE areas answer 204 this way). Task 03 adds the
/// streaming shape (<see cref="Stream"/>): routes like GET /api/logs/download carry no JSON body at all but a provider that
/// renders bytes into any sink — the Kestrel adapter pipes it straight onto the response, the future Android interceptor will
/// wrap the very same provider around its WebResourceResponse InputStream.</summary>
public sealed record ApiResponse(int Status, object? Body)
{
    public static ApiResponse Ok(object payload, int status = ApiStatus.Ok) => new(status, payload);

    public static ApiResponse Err(string message, int status) => new(status, new { error = message });

    /// <summary>A streamed response: the host sets <paramref name="contentType"/> (and optional content-disposition) then awaits
    /// <paramref name="writeBody"/> against its own output stream; cancellation surfaces through the caller-provided token.</summary>
    public static ApiResponse Stream(Func<Stream, CancellationToken, Task> writeBody, string contentType, int status = ApiStatus.Ok, string? contentDisposition = null)
        => new(status, null) { StreamBody = writeBody, ContentType = contentType, ContentDisposition = contentDisposition };

    /// <summary>A whole in-memory text document as a downloadable attachment (<c>Content-Disposition: attachment; filename="…"</c>),
    /// UTF-8 encoded — the route-trace report (spec #300) and any other rendered-once download.</summary>
    public static ApiResponse Attachment(string fileName, string contentType, string body)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        return Stream((stream, ct) => stream.WriteAsync(bytes, ct).AsTask(), contentType, ApiStatus.Ok, $"attachment; filename=\"{fileName}\"");
    }

    /// <summary>Set by <see cref="Stream"/> only: renders the response body; null for every JSON/status-only result.</summary>
    public Func<Stream, CancellationToken, Task>? StreamBody { get; init; }

    /// <summary>The Content-Type header a streamed response carries (JSON results keep the host's application/json default).</summary>
    public string? ContentType { get; init; }

    /// <summary>The optional Content-Disposition header of an attachment-style streamed response.</summary>
    public string? ContentDisposition { get; init; }
}

/// <summary>The status codes the neutral contract speaks — mirrors <c>Microsoft.AspNetCore.Http.StatusCodes</c> so handlers stay AspNetFree.</summary>
public static class ApiStatus
{
    public const int Ok = 200;
    public const int Created = 201;
    public const int Accepted = 202;
    public const int NoContent = 204;
    public const int BadRequest = 400;
    public const int Unauthorized = 401;
    public const int NotFound = 404;
    public const int Conflict = 409;
    public const int InternalServerError = 500;
    public const int BadGateway = 502;
}

/// <summary>Wire-format helpers shared by the neutral handlers and both hosts' transports. Lives here because task 03 moved the
/// log/stats handlers into the registry: the canonical UTC ISO timestamp on every log wire shape must be produced identically no
/// matter which host answers, and <c>ApiResults.IsoUtc</c> is desktop-only code.</summary>
public static class Wire
{
    /// <summary>The canonical UTC ISO timestamp on the log wire shapes (`2026-10-19T12:33:05.123Z`) — byte-for-byte
    /// the timestamp form of a rendered file line, so an incident's ts copies between SSE, /api/logs and day files.</summary>
    public static string IsoUtc(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}
