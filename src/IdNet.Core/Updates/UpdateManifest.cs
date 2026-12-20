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
    public string? Url { get; init; }                // ABSOLUTE artifact URL the release publishes (spec #378: GitHub serves releases/download/<tag>/<file>, not a joinable tree) — null/blank → clients join {root}/{version}/{file} as before; additive both ways (null → canonical payload bytes unchanged)
}

/// <summary>One published release in a root manifest: its version stamp plus that release's artifacts.</summary>
public sealed record DownloadVersionEntry
{
    public required string Version { get; init; }    // release stamp YYYY.MM.DD.HHMMSS — lexicographically sortable, so name order = chronological (plan client-auto-update)
    public List<DownloadArtifact> Artifacts { get; init; } = new();
}

/// <summary>The root `<dl-dir>/manifest.json` that the publisher writes: which releases are published and which one is latest. Wire shape is camelCase with nulls omitted (repo JSON convention, cf. ControlFraming.Json / NetworkStore). This type only declares intent — the catalog cross-checks it against disk. Shared wire shape for server and clients (plan #28 off-mesh updates, task 01): the server publishes it, clients run <see cref="UpdateOffers"/> over the fetched document without ever joining the mesh.</summary>
public sealed record DownloadsManifest
{
    public string? Latest { get; init; }             // release to offer for updates; null = nothing marked (catalog falls back to newest stamp)
    public List<DownloadVersionEntry> Versions { get; init; } = new();
    public string? Signature { get; init; }          // Ed25519 signature (lowercase hex) over the CANONICAL PAYLOAD — this document serialized with signature omitted (UpdateSigning.CanonicalPayload). Spec #210: the vouch the offer/hash needed since the manifest's own sha256 could only vouch for itself. Additive both ways: a signature-less document parses (null, old publisher / old client shape), an old client ignores the field it does not know.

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

/// <summary>An update offer selected from a downloads manifest for one client (plan #28 off-mesh updates, task 01): the release stamp to move to, the lowercase hex SHA-256 the downloaded bytes must match, where to fetch it — the artifact's own absolute <see cref="DownloadArtifact.Url"/> when it carries one (spec #378, the official GitHub-release feed), else the join <c>{downloadsUrl}/{version}/{file}</c> — and — since spec #278 — the artifact's declared size in bytes from the manifest (0 = unknown, so no size cap applies to the download). Mirrors ApkUpdate.Offer — same shape desktop sees over the announcement path.</summary>
public sealed record UpdateOffer(string Version, string Sha256, string Url, long Size = 0);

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

        var url = ArtifactUrl(release, artifact, downloadsUrl!);
        return new UpdateOffer(release.Version, artifact.Sha256.Trim(), url, artifact.Size); // Size rides along for the spec #278 download cap — 0 when the manifest predates the field
    }

    /// <summary>The newest artifact this platform is offered IGNORING the version gate (spec #301): the release
    /// <see cref="SelectOffer"/> would pick from if any stamp were acceptable — it exists so a check that selects no
    /// offer can tell "the source publishes nothing for this RID" (null here) from "what it publishes is equal/older"
    /// (a version here, whose <see cref="UpdateOffer.Version"/> the check names as the newest applicable one). Same
    /// per-platform resolution, URL join and size carry-over as <see cref="SelectOffer"/>; only the strictly-newer
    /// comparison is dropped — this is a diagnostic, never a download source of its own.</summary>
    public static UpdateOffer? NewestForPlatform(DownloadsManifest? manifest, string? downloadsUrl, string platformKey)
    {
        var versions = manifest?.Versions;
        if (versions is not { Count: > 0 } || string.IsNullOrWhiteSpace(downloadsUrl))
        {
            return null; // nothing published / nowhere to download from
        }

        var (release, artifact) = ResolvePlatformRelease(versions!, platformKey);
        if (release is null || artifact is null)
        {
            return null; // no release carries this platform's artifact
        }

        var url = ArtifactUrl(release, artifact, downloadsUrl!);
        return new UpdateOffer(release.Version, artifact.Sha256.Trim(), url, artifact.Size);
    }

    /// <summary>Where the artifact of a release is fetched from (spec #378): the manifest's own absolute
    /// <see cref="DownloadArtifact.Url"/> when it carries one (the official GitHub-release feed — GitHub serves
    /// <c>releases/download/&lt;tag&gt;/&lt;file&gt;</c>, not a joinable tree), else the canonical join
    /// <c>{root}/{version}/{file}</c> as before — trailing-slash normalization on both sides of the join, no doubled
    /// separator whatever the config looks like. ONE rule shared by <see cref="SelectOffer"/> and
    /// <see cref="NewestForPlatform"/>, so the diagnostic pick can never name a different URL than the offer.</summary>
    private static string ArtifactUrl(DownloadVersionEntry release, DownloadArtifact artifact, string downloadsUrl) =>
        string.IsNullOrWhiteSpace(artifact.Url)
            ? $"{downloadsUrl.TrimEnd('/')}/{release.Version}/{artifact.File.TrimStart('/')}"
            : artifact.Url.Trim();

    /// <summary>The announcement cross-check (plan client-update-sources #38, STRICT since spec #210): returns a non-null
    /// conflict marker when the connected server's authenticated announcement vouches for <paramref name="sourceUrl"/>
    /// (its <see cref="UpdateAnnouncement.BaseUrl"/> canonicalizes to the same root — the announcement vouches for exactly its
    /// own root) AND the offer contradicts it — version differs, the announcement carries no hash for this platform, or the
    /// hash differs (the announced hash itself is the returned value, the legacy shape). A matching version + hash returns null.
    /// A root the announcement does NOT vouch for is null here — not "safe", merely "not this announcement's word": the caller's
    /// signature layer (<see cref="VerifyOffer"/>) decides. URLs compare after canonicalization (scheme/host case, default port,
    /// trailing slash); paths stay case-sensitive. http and https alike.</summary>
    public static string? AnnouncedHashConflict(UpdateAnnouncement? announcement, string? sourceUrl, string platformKey, UpdateOffer offer)
    {
        var (vouches, reason, announcedHash) = BindToAnnouncement(announcement, sourceUrl, platformKey, offer);
        return vouches ? reason ?? announcedHash : null;
    }

    /// <summary>The spec #210 verification gate both platforms run between fetching a manifest and landing its offer — the single
    /// decision point replacing #38's same-version-only cross-check. Layer 1: when the connected server's announcement vouches for
    /// the fetched root, binding is STRICT — version mismatch, no artifact for this platform, or hash mismatch reject (a stale or
    /// contradicting announcement is never "silence"). Layer 2: no announcement vouches for this root → the manifest document itself
    /// must carry a <c>signature</c> verifying against the client's pinned update key (learned from the server at join/registration
    /// — never from this download); unsigned, foreign-key or corrupt signatures reject naming the failure. Layer 3: neither
    /// announcement nor pinned key → fail closed: updates are only verifiable after the client has connected to its server once.
    /// Returns null when the offer may land, the human-readable rejection reason otherwise (call it over the existing reject path —
    /// no offer, nothing downloaded).</summary>
    public static string? VerifyOffer(DownloadsManifest manifest, UpdateOffer offer, string sourceUrl, string platformKey, UpdateAnnouncement? announcement, string? pinnedSignPublicKeyHex)
    {
        var (vouches, reason, announcedHash) = BindToAnnouncement(announcement, sourceUrl, platformKey, offer);
        if (vouches)
        {
            if (announcedHash is not null)
            {
                return $"update v{offer.Version} rejected: sha256 mismatch between the manifest at {sourceUrl}/manifest.json ({offer.Sha256}) and the connected server's announcement ({announcedHash}) for {platformKey} — the source may have been tampered with; nothing was downloaded";
            }

            return reason is null ? null : $"update v{offer.Version} rejected: {reason} — the source may have been tampered with; nothing was downloaded";
        }

        // No announcement vouches for this root: the signed manifest is the only remaining vouch (spec #210).
        if (!string.IsNullOrWhiteSpace(pinnedSignPublicKeyHex))
        {
            if (string.IsNullOrWhiteSpace(manifest.Signature))
            {
                return $"update v{offer.Version} rejected: the manifest at {sourceUrl}/manifest.json carries no update signature — with no announcement vouching for this source the signature is the only vouch left, and this client verifies it; nothing was downloaded";
            }

            return UpdateSigning.TryVerify(manifest, pinnedSignPublicKeyHex)
                ? null
                : $"update v{offer.Version} rejected: the update signature on the manifest at {sourceUrl}/manifest.json does not verify against this client's pinned update key — the source may have been tampered with; nothing was downloaded";
        }

        return $"update v{offer.Version} rejected: no connected server announces updates for {sourceUrl} and this client has no update key pinned — connect to your server once to learn it before accepting updates from this source; nothing was downloaded";
    }

    /// <summary>The strict announcement binding behind <see cref="AnnouncedHashConflict"/> and <see cref="VerifyOffer"/>:
    /// <c>Vouches</c> = the announcement is for this very root (so it binds, for good or ill); <c>Reason</c> = why the offer
    /// contradicts it (version/platform arms); <c>AnnouncedHash</c> = the announced hash where it is the hash that differs (legacy
    /// return shape of the cross-check).</summary>
    private static (bool Vouches, string? Reason, string? AnnouncedHash) BindToAnnouncement(UpdateAnnouncement? announcement, string? sourceUrl, string platformKey, UpdateOffer? offer)
    {
        if (announcement is null || offer is null)
        {
            return (false, null, null); // no session announcement recorded: nothing to bind against
        }

        var announcedRoot = CanonicalRoot(announcement.BaseUrl);
        if (announcedRoot is null || announcedRoot != CanonicalRoot(sourceUrl))
        {
            return (false, null, null); // the announcement vouches for its own root only — another root is the signature layer's decision
        }

        if (!string.Equals(announcement.Version, offer.Version, StringComparison.Ordinal))
        {
            return (true, $"the connected server announced v{announcement.Version} for this downloads root while the manifest offers v{offer.Version}", null);
        }

        if (announcement.Artifacts is null || !announcement.Artifacts.TryGetValue(platformKey, out var announced) || string.IsNullOrWhiteSpace(announced))
        {
            return (true, $"the connected server's announcement for this downloads root carries no artifact for {platformKey}", null);
        }

        announced = announced.Trim();
        return string.Equals(announced, offer.Sha256.Trim(), StringComparison.OrdinalIgnoreCase)
            ? (true, null, null)
            : (true, null, announced);
    }

    /// <summary>Comparable form of a downloads root: absolute http(s) only, scheme/host lower-cased and default port dropped by
    /// <see cref="Uri"/>, query/fragment cut, exactly one trailing slash. Null when it is not such a URL. Internal so
    /// <see cref="UpdateFeeds.IsOfficial"/> shares this ONE canonicalization rule — "is this root the official feed?"
    /// must never drift from what the announcement binding compares.</summary>
    internal static string? CanonicalRoot(string? url)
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
