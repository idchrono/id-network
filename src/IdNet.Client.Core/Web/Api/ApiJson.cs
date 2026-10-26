using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Client.Web.Api;

/// <summary>The wire contract's single serializer (plan android-web-ui-parity task 02): moved here from the desktop-only
/// <c>ApiResults</c> so every host — the Kestrel adapter and the future Android dispatcher — serializes handler bodies with
/// byte-identical options. The contract: null properties are omitted, errors ride { "error": message } with a mapped status.</summary>
public static class ApiJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, // contract: null properties are omitted
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }, // enums as "allow"/"block", "include"/"exclude" (lowercase, like every other string in this API — the UI compares them verbatim), not 0/1
    };
}
