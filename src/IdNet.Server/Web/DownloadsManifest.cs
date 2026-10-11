using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Server.Web;

/// <summary>One client artifact published for a release (plan client-auto-update): the platform key, the unversioned file name inside the version dir, and its integrity data. The sha256 is what clients verify downloads against — it also rides in the authenticated `registered.update` announcement.</summary>
public sealed record DownloadArtifact
{
    public required string Platform { get; init; }   // linux-x64 | linux-arm64 | osx-arm64 | win-x64 | android
    public required string File { get; init; }       // unversioned file name inside <dl-dir>/<version>/ (e.g. idnet-client-linux-x64)
    public required string Sha256 { get; init; }     // lowercase hex SHA-256 of the artifact bytes — verified by clients, never recomputed here
    public long Size { get; init; }                  // size in bytes on disk (display + sanity check only)
}

/// <summary>One published release in a root manifest: its version stamp plus that release's artifacts.</summary>
public sealed record DownloadVersionEntry
{
    public required string Version { get; init; }    // release stamp YYYY.MM.DD.HHMMSS — lexicographically sortable, so name order = chronological (plan client-auto-update)
    public List<DownloadArtifact> Artifacts { get; init; } = new();
}

/// <summary>The root `<dl-dir>/manifest.json` that deploy-server.sh writes: which releases are published and which one is latest. Wire shape is camelCase with nulls omitted (repo JSON convention, cf. ControlFraming.Json / NetworkStore). This type only declares intent — the catalog cross-checks it against disk.</summary>
public sealed record DownloadsManifest
{
    public string? Latest { get; init; }             // release to offer for updates; null = nothing marked (catalog falls back to newest stamp)
    public List<DownloadVersionEntry> Versions { get; init; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Parses a manifest document. Throws on malformed JSON or missing required fields — callers that must not throw (the catalog) catch and degrade to empty.</summary>
    public static DownloadsManifest Parse(string json) => JsonSerializer.Deserialize<DownloadsManifest>(json, Json) ?? new(); // bare "null" document = an empty manifest

    /// <summary>Serializes back into the wire shape (camelCase keys, nulls omitted).</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);
}
