using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdNet.Core.Updates;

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

/// <summary>The root `<dl-dir>/manifest.json` that deploy-server.sh writes: which releases are published and which one is latest. Wire shape is camelCase with nulls omitted (repo JSON convention, cf. ControlFraming.Json / NetworkStore). This type only declares intent — the catalog cross-checks it against disk. Shared wire shape for server and clients (plan #28 off-mesh updates, task 01): the server publishes it, clients run <see cref="UpdateOffers"/> over the fetched document without ever joining the mesh.</summary>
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

/// <summary>An update offer selected from a downloads manifest for one client (plan #28 off-mesh updates, task 01): the release stamp to move to, the lowercase hex SHA-256 the downloaded bytes must match, and where to fetch it (<c>{downloadsUrl}/{version}/{file}</c>). Mirrors ApkUpdate.Offer — same triple desktop sees over the announcement path.</summary>
public sealed record UpdateOffer(string Version, string Sha256, string Url);

/// <summary>Pure client-side offer selection over a parsed <see cref="DownloadsManifest"/> (plan #28 off-mesh updates, task 01) — the manifest half of an off-mesh update check: no ASP.NET, no disk, no mesh session, so tests drive it with strings. The download itself stays unauthenticated; the sha256 is what makes swapped bytes detectable.</summary>
public static class UpdateOffers
{
    /// <summary>Selects this client's offer straight from fetched manifest.json text: missing/empty/malformed document → null (silent UpToDate), never throws across this surface — the degradation a client wants when whatever answers at the downloads URL may not be a manifest at all (proxy error page, truncated body).</summary>
    public static UpdateOffer? SelectOffer(string? manifestJson, string? downloadsUrl, string platformKey, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(manifestJson))
        {
            return null; // nothing to select from
        }

        DownloadsManifest manifest;
        try
        {
            manifest = DownloadsManifest.Parse(manifestJson!); // required-field violations land in the same catch — corrupt document, same degradation as bad JSON
        }
        catch (JsonException)
        {
            return null;
        }

        return SelectOffer(manifest, downloadsUrl, platformKey, currentVersion);
    }

    /// <summary>Picks THIS client's offer out of a parsed manifest. First resolve the release to offer — <see cref="DownloadsManifest.Latest"/> wins when it names an existing version entry, else fall back to the newest stamp (same rule as <c>DownloadsCatalog</c>, minus its disk cross-check). Then require STRICTLY newer than <paramref name="currentVersion"/> via <see cref="AppVersion.Compare"/> and an artifact whose Platform matches <paramref name="platformKey"/>. Anything else is silently up-to-date (null, no error state) — same contract as ApkUpdate.SelectOffer: equal/older stamps never reinstall or downgrade, a release without this platform's artifact offers nothing even when other releases have one.</summary>
    public static UpdateOffer? SelectOffer(DownloadsManifest? manifest, string? downloadsUrl, string platformKey, string currentVersion)
    {
        var versions = manifest?.Versions;
        if (versions is not { Count: > 0 } || string.IsNullOrWhiteSpace(downloadsUrl))
        {
            return null; // nothing published / nowhere to download from
        }

        var release = ResolveRelease(versions!, manifest!.Latest);
        if (release is null || AppVersion.Compare(release.Version, currentVersion) <= 0)
        {
            return null; // equal or older stamp: never offer a downgrade or a reinstall of the same build
        }

        foreach (var a in release.Artifacts ?? [])
        {
            if (a is null || a.Platform != platformKey || string.IsNullOrWhiteSpace(a.Sha256) || string.IsNullOrWhiteSpace(a.File))
            {
                continue; // another platform's entry, or one with nothing verifiable/fetchable in it
            }

            var url = $"{downloadsUrl!.TrimEnd('/')}/{release.Version}/{a.File.TrimStart('/')}"; // trailing-slash normalization on both sides of the join — no doubled separator whatever the config looks like
            return new UpdateOffer(release.Version, a.Sha256.Trim(), url);
        }

        return null; // newer release exists but publishes nothing for this platform → silently up-to-date
    }

    /// <summary>The release to offer: the Latest marker wins when it names an existing version entry, else the newest stamp. Stamps are lexicographically sortable, so ordinal order IS chronological (cf. DownloadsCatalog's resolution rule).</summary>
    private static DownloadVersionEntry? ResolveRelease(List<DownloadVersionEntry> versions, string? latestMarker)
    {
        if (!string.IsNullOrEmpty(latestMarker))
        {
            foreach (var v in versions)
            {
                if (v?.Version == latestMarker)
                {
                    return v;
                }
            }
        }

        return versions.Where(v => v is not null).MaxBy(v => v.Version, StringComparer.Ordinal); // explicit null-skips because a hostile document can smuggle null list elements past deserialization
    }
}
