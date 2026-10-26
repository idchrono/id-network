using System.Text;
using System.Text.Json;

namespace IdNet.Client.Web.Api;

/// <summary>The transport-neutral request an <see cref="ApiClientRoute"/> handler receives (plan android-web-ui-parity task 02):
/// the host adapter has already extracted method/path/query and read the raw body text before the handler runs, so handlers never
/// see ASP.NET types. <see cref="Body"/> is the unparsed JSON exactly as it arrived; <see cref="Bind{T}"/> reproduces what the
/// pre-migration lambdas' <c>ReadFromJsonAsync&lt;T&gt;(ApiResults.Json)</c> did — camelCase-insensitive binding through
/// <see cref="ApiJson.Options"/>, with malformed or empty input throwing <see cref="JsonException"/> (the desktop host lets that
/// bubble to a 500 exactly like the old inline call did). A wrong Content-Type fails earlier: the route's <c>ConsumesJson</c> flag
/// makes the desktop adapter answer 415 before the handler sees anything, mirroring ReadFromJsonAsync's own guard.</summary>
public sealed record ApiRequest(string Method, string Path, IReadOnlyDictionary<string, string> Query, string? Body, string? IdPath = null)
{
    /// <summary>Binds the JSON body to <typeparamref name="T"/> (null only for a literal <c>null</c> payload). Throws
    /// <see cref="JsonException"/> on missing/empty/malformed JSON — same failure surface as the endpoint lambdas this replaced.</summary>
    public T? Bind<T>() => JsonSerializer.Deserialize<T>(Body ?? "", ApiJson.Options);

    /// <summary>The streaming twin of <see cref="Bind{T}"/> for handlers that CATCH parse failures and turn them into their own 400
    /// text (PUT /api/routing et al.): deserializing over a stream is what <c>ReadFromJsonAsync</c> did, and the serializer's empty-input
    /// message differs between its sync and streaming paths ("…when isFinalBlock is true…"), so byte-identical error bodies require the
    /// streaming call. The future Android dispatcher reads intercepted request bodies off a stream too, keeping both hosts' texts equal.</summary>
    public async Task<T?> BindAsync<T>()
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(Body ?? ""));
        return await JsonSerializer.DeserializeAsync<T>(ms, ApiJson.Options);
    }

    /// <summary>A query parameter value or null when absent/empty — the exact predicate every pre-migration handler used
    /// (<c>StringValues.IsNullOrEmpty</c>): <c>?from=</c> reads the same as no <c>from</c> at all.</summary>
    public string? QueryValue(string key) => Query.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
}
