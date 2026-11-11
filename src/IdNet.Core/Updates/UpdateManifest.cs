using System.Text.Json;
using System.Text.Json.Serialization;
using IdNet.Core.Protocol;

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

    /// <summary>Picks THIS client's offer out of a parsed manifest (plan #132: per-platform selection). The release to offer is the <b>newest version entry carrying a usable artifact for <paramref name="platformKey"/></b> — a release that skipped this platform no longer hides the older retained artifact of the same platform behind it (server-side retention keeps one latest copy per platform, plan #132). The <see cref="DownloadsManifest.Latest"/> marker takes no part here (it stays the catalog's/announcement's notion of the freshly published release). Then STRICTLY newer than <paramref name="currentVersion"/> via <see cref="AppVersion.Compare"/>. Anything else is silently up-to-date (null, no error state) — same contract as ApkUpdate.SelectOffer: equal/older stamps never reinstall or downgrade, nothing is offered when no release carries this platform's artifact.</summary>
    public static UpdateOffer? SelectOffer(DownloadsManifest? manifest, string? downloadsUrl, string platformKey, string currentVersion)
    {
        var versions = manifest?.Versions;
        if (versions is not { Count: > 0 } || string.IsNullOrWhiteSpace(downloadsUrl))
        {
            return null; // nothing published / nowhere to download from
        }

        var (release, artifact) = ResolvePlatformRelease(versions!, platformKey);
        if (release is null || artifact is null || AppVersion.Compare(release.Version, currentVersion) <= 0)
        {
            return null; // no release carries this platform's artifact, or equal/older stamp: never offer a downgrade or a reinstall of the same build
        }

        var url = $"{downloadsUrl!.TrimEnd('/')}/{release.Version}/{artifact.File.TrimStart('/')}"; // trailing-slash normalization on both sides of the join — no doubled separator whatever the config looks like
        return new UpdateOffer(release.Version, artifact.Sha256.Trim(), url);
    }

    /// <summary>The announcement hash cross-check (plan client-update-sources #38): returns the hash the connected server's
    /// authenticated announcement carries for <paramref name="platformKey"/> when it CONTRADICTS <paramref name="offer"/>, else null.
    /// The check applies only when all of these hold — otherwise there is nothing to compare and the answer is null:
    /// the announcement's <see cref="UpdateAnnouncement.BaseUrl"/> IS <paramref name="sourceUrl"/> (the root the offer was read from),
    /// its version equals the offer's and it carries a hash for this platform. The source is matched by URL rather than by the
    /// server key of its list entry: the BaseUrl travels inside the same authenticated message as the hashes, so the announcement
    /// itself vouches for exactly that root — whichever way the entry got into the list (auto-added server entry or a manual entry
    /// naming the same root) and without any keying the caller would have to thread through. URLs compare after canonicalization
    /// (scheme/host case, default port, trailing slash); paths stay case-sensitive. http and https alike.</summary>
    public static string? AnnouncedHashConflict(UpdateAnnouncement? announcement, string? sourceUrl, string platformKey, UpdateOffer offer)
    {
        if (announcement?.Artifacts is null || offer is null || announcement.Version != offer.Version)
        {
            return null; // no announcement, or it speaks about another release — nothing to compare
        }

        var announcedRoot = CanonicalRoot(announcement.BaseUrl);
        if (announcedRoot is null || announcedRoot != CanonicalRoot(sourceUrl))
        {
            return null; // the selected source is not the root the connected server announced (another server's, or a foreign manual one)
        }

        if (!announcement.Artifacts.TryGetValue(platformKey, out var announced) || string.IsNullOrWhiteSpace(announced))
        {
            return null; // the announcement carries no hash for this platform
        }

        return string.Equals(announced.Trim(), offer.Sha256.Trim(), StringComparison.OrdinalIgnoreCase) ? null : announced.Trim();
    }

    /// <summary>Comparable form of a downloads root: absolute http(s) only, scheme/host lower-cased and default port dropped by
    /// <see cref="Uri"/>, query/fragment cut, exactly one trailing slash. Null when it is not such a URL.</summary>
    private static string? CanonicalRoot(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/";
    }

    /// <summary>The release to offer this client (plan #132): the newest version entry (ordinal stamp order — stamps are chronologically sortable) carrying a usable artifact for the platform; an artifact counts only with a matching Platform and non-blank File and Sha256. Null pair when no release carries this platform. Null list elements are skipped because a hostile document can smuggle them past deserialization.</summary>
    private static (DownloadVersionEntry? Entry, DownloadArtifact? Artifact) ResolvePlatformRelease(List<DownloadVersionEntry> versions, string platformKey)
    {
        foreach (var entry in versions.Where(v => v is not null).OrderByDescending(v => v.Version, StringComparer.Ordinal))
        {
            foreach (var a in entry.Artifacts ?? [])
            {
                if (a is not null && a.Platform == platformKey && !string.IsNullOrWhiteSpace(a.Sha256) && !string.IsNullOrWhiteSpace(a.File))
                {
                    return (entry, a);
                }
            }
        }

        return (null, null);
    }
}
