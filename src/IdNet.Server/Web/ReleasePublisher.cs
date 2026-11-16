using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdNet.Core.Updates;
using IdNet.Server.Logging;

namespace IdNet.Server.Web;

/// <summary>Upload a staged artifact body into <c>&lt;dl-dir&gt;/.staging-&lt;version&gt;/</c> (streamed, SHA-256 computed on the fly, nothing buffered) — the disk write behind PUT /api/downloads/artifact/{version}/{name} (plan release-upload-web-ui). Returns the integrity data the client should see echoed back for its own manifest cross-check.</summary>
/// <param name="Sha256">Lowercase hex SHA-256 of the bytes as they were written.</param>
/// <param name="Size">Bytes written.</param>
public readonly record struct StagedArtifact(string Sha256, long Size);

/// <summary>An entry of the staging inventory (plan #83 item 7): the bytes an interrupted upload left in <c>&lt;dl-dir&gt;/.staging-&lt;suffix&gt;/</c>,
/// invisible to the catalog until the admin sees them reported.</summary>
/// <param name="Version">The dir name minus the <c>.staging-</c> prefix — a release stamp when the upload was for one, the raw suffix otherwise (unknown provenance, still bytes).</param>
/// <param name="SizeBytes">Recursive sum of the file sizes under the dir.</param>
public readonly record struct StagingLeftover(string Version, long SizeBytes);

/// <summary>400-style: the input is invalid or rejected — bad version stamp, artifact name outside the whitelist, cross-check mismatch, nothing staged (plan release-upload-web-ui). The message names the offending value so the endpoints never string-match the type for the response body.</summary>
public sealed class PublishRejectedException(string message) : ArgumentException(message);

/// <summary>409-style: a release version that is already published on disk (plan release-upload-web-ui).</summary>
public sealed class VersionAlreadyPublishedException(string version)
    : InvalidOperationException($"version {version} is already published");

/// <summary>409-style: a publish whose stamp is older than the newest published version dir (plan #132) — retention replaces only what a NEWER publish carries, so an old stamp would walk newest-first under a newer dir's claims and could never keep its own bytes.</summary>
public sealed class VersionOlderThanPublishedException(string version, string newestPublished)
    : InvalidOperationException($"version {version} is older than the newest published release {newestPublished}");

/// <summary>409-style: every staged artifact is byte-identical (SHA-256) to the retained latest artifact of its platform (plan #132) — publishing would mint a fresh stamp without changing one byte and re-offer the same builds, so it is nothing changed → no publish.</summary>
public sealed class NothingChangedToPublishException()
    : InvalidOperationException("staged artifacts are identical to the published ones — nothing to publish");

/// <summary>404-style: no such version dir on disk (plan release-upload-web-ui).</summary>
public sealed class ReleaseNotFoundException(string version)
    : KeyNotFoundException($"version {version} is not published");

/// <summary>409-style: a publish is already running (single-flight, the <c>BackupService.Running → 409</c> pattern).</summary>
public sealed class PublishInProgressException : InvalidOperationException
{
    public PublishInProgressException() : base("a publish is already running") { }
}

/// <summary>409-style: the delete would remove the only version dir left on disk (plan release-upload-web-ui, plan Approach 2).</summary>
public sealed class LastReleaseDeleteException(string version)
    : InvalidOperationException($"refusing to delete {version}: it is the only published release on disk");

/// <summary>500-style: every check passed but the underlying disk operation failed — e.g. an artifact tree rsynced in
/// by an external publishing step under another user, which the service user cannot recursively delete. The message carries the
/// OS reason so the admin UI shows WHY instead of a bare 500.</summary>
public sealed class PublishStorageException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// The release-publishing kernel (plan release-upload-web-ui, Approach 1): what the retired deploy script's publish step
/// does with rsync + jq + a bash prune, done in-process from an admin upload. Staging (<see cref="Stage"/>) streams an
/// artifact into <c>&lt;dl-dir&gt;/.staging-&lt;version&gt;/&lt;name&gt;</c> computing SHA-256 on the fly; <see cref="Publish"/>
/// moves the staging dir atomically into <c>&lt;dl-dir&gt;/&lt;version&gt;/</c>, retains one latest copy per platform across
/// the version dirs (plan #132 — a publish replaces, platform by platform, every older copy it carries), and rewrites the
/// root <c>manifest.json</c> merged with the trimmed older entries. <see cref="Delete"/>
/// is the rollback: drop the dir and the manifest entry, leaving <c>latest</c> for the catalog's fallback to re-announce.
/// Every manifest written here is signed with the deployment's update-signing key (spec #210) — the single write point is
/// what makes a UI or CLI publish structurally unable to go out unsigned.
/// </summary>
/// <remarks>Deliberately free of ASP.NET so tests drive it directly from a temp dir (the <see cref="DownloadsCatalog"/>
/// convention). Single-flight on Publish like <c>BackupService</c>; the error surface is typed exceptions that the
/// endpoints map to 400/404/409 without string-matching. Every rejection happens before any disk touch; a failed
/// Publish leaves the catalog, the manifest and &lt;dl-dir&gt; byte-identical with the staging dir cleaned. At
/// construction — server start — <c>.staging-*</c> dirs untouched for over 24 h are pruned as interrupted-upload
/// debris (plan #83 item 7); what survives is inventory-able via <see cref="EnumerateStaging"/>.</remarks>
public class ReleasePublisher
{
    /// <summary>The whitelist of artifact names — the five client names plus the two server names (spec #234); the array order is also the artifact order inside a manifest entry (the order <c>write_manifest</c> emits).</summary>
    public static readonly IReadOnlyList<string> ArtifactNames = ["idnet-client-linux-x64", "idnet-client-linux-arm64", "idnet-client-mac", "idnet-client-win.exe", "idnet-android.apk", "idnet-server-linux-x64", "idnet-server-linux-arm64"];

    /// <summary>The artifact-name → platform mapping, verbatim from the retired deploy script plus the <c>server-*</c> keys of spec #234 (the prefix is what keeps a server binary out of every client's own-key offer match). An unknown name maps to null → rejected.</summary>
    public static string? PlatformOf(string name) => name switch
    {
        "idnet-client-linux-x64" => "linux-x64",
        "idnet-client-linux-arm64" => "linux-arm64",
        "idnet-client-mac" => "osx-arm64",
        "idnet-client-win.exe" => "win-x64",
        "idnet-android.apk" => "android",
        "idnet-server-linux-x64" => "server-linux-x64",
        "idnet-server-linux-arm64" => "server-linux-arm64",
        _ => null,
    };

    /// <summary>Release-stamp shape (<c>date +%Y.%m.%d.%H%M%S</c>): lexicographically sortable, so name order is chronological. A stamp must match this AND <see cref="DownloadsCatalog.IsSafeName"/>.</summary>
    public static bool IsReleaseStamp(string version) =>
        ReleaseStampPattern.IsMatch(version) && DownloadsCatalog.IsSafeName(version); // digits and dots can't trip IsSafeName — belt and braces, and the plan's AC names it explicitly

    private static readonly Regex ReleaseStampPattern = new(@"^\d{4}\.\d{2}\.\d{2}\.\d{6}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private const string StagingPrefix = ".staging-"; // a staging dir lives INSIDE the dl dir (so Directory.Move stays same-filesystem) and the prefix keeps it out of the version-dir scans (the catalog checks manifest names; retention only counts release stamps)
    private const string ManifestFileName = "manifest.json";
    private const int StreamBufferSize = 81920;

    /// <summary>The interrupted-upload debris window (plan #83 item 7): one artifact upload is a single streamed PUT, so a <c>.staging-*</c> dir untouched for longer than this at construction can only be debris — the upload that made it died with the old process (its in-memory integrity table with it). Pruned on startup; anything fresher may still be streaming.</summary>
    private static readonly TimeSpan StaleStagingAge = TimeSpan.FromHours(24);

    /// <summary>0/1 single-flight gate for Publish (the <c>BackupService._creating</c> pattern).</summary>
    private int _publishing;

    private readonly string _downloadsDir;
    private readonly Action? _onChanged;
    private readonly object _stageGate = new();
    private readonly string? _signingKeyPath;
    private UpdateSigningKeyStore? _key;                 // minted/loaded on first signed write; the publish gate serializes publishes, the lock covers Delete racing one
    private readonly object _keyGate = new();

    // (version, artifact name) -> integrity data recorded at Stage time, consumed and cleared by a successful Publish.
    private readonly Dictionary<string, Dictionary<string, StagedArtifact>> _staged = new(StringComparer.Ordinal);

    /// <summary>true while a publish is in progress (the UI disables "publish" on it; a second concurrent <see cref="Publish"/> throws <see cref="PublishInProgressException"/> → 409).</summary>
    public bool Running => Volatile.Read(ref _publishing) != 0;

    /// <param name="downloadsDir">The <c>--dl-dir</c>: version dirs + root manifest.json live here. Created on construction (staging must live inside it, so the atomic move never crosses a filesystem boundary).</param>
    /// <param name="onChanged">Reload trigger invoked after a successful publish/delete (the endpoints wire it to the catalog holder's reload + the SSE event, plan task 03); null = silent.</param>
    /// <param name="signingKeyPath">The per-deployment update-signing key file (spec #210, <c>&lt;data&gt;/update-sign-key.json</c>): every manifest this publisher writes is signed with it — the single write point is what makes a UI or CLI publish structurally unable to go out unsigned. Loaded on first use, minted 0600 when absent (first publish mints). Null = a publisher deliberately opted out of signing (no production caller does — <see cref="Publish"/>/<see cref="Delete"/> then refuse).</param>
    public ReleasePublisher(string downloadsDir, Action? onChanged = null, string? signingKeyPath = null)
    {
        _downloadsDir = Path.GetFullPath(downloadsDir);
        _onChanged = onChanged;
        _signingKeyPath = signingKeyPath;
        Directory.CreateDirectory(_downloadsDir);
        PruneStaleStaging(); // server start (Program wires exactly one publisher per dl dir) is the safe point to reclaim interrupted-upload debris
    }

    /// <summary>The deployment's signing key — loaded or minted once. An unwired key path is a wiring bug refused loudly, never a silently unsigned manifest (spec #210: the manifest that vouched only for itself was the RCE); a corrupt key file throws its restore-or-rotate-on-purpose message here, before any release bytes move.</summary>
    private UpdateSigningKeyStore RequireKey()
    {
        if (_signingKeyPath is null)
        {
            throw new InvalidOperationException("this ReleasePublisher has no signing key wired — refusing to publish an unsigned manifest (spec #210); pass signingKeyPath (the server's data-dir update-sign-key.json)");
        }

        lock (_keyGate)
        {
            return _key ??= UpdateSigningKeyStore.LoadOrMint(_signingKeyPath, out _);
        }
    }

    // ---- stage ---------------------------------------------------------------------------

    /// <summary>Validate, then stream <paramref name="body"/> into <c>&lt;dl-dir&gt;/.staging-&lt;version&gt;/&lt;name&gt;</c> computing SHA-256 chunk by chunk (no full-artifact buffering). Validation (stamp shape, name whitelist) happens BEFORE any disk touch. A re-stage of the same (version, name) replaces the previous body and record. The partial file is removed if streaming fails mid-way, so a failed stage never looks like an artifact.</summary>
    /// <exception cref="PublishRejectedException">bad version stamp or artifact name outside the whitelist.</exception>
    /// <exception cref="VersionAlreadyPublishedException">the version is already published — staging into it would only end at the same 409 at publish time.</exception>
    /// <exception cref="PublishStorageException">the staged bytes could not be written to disk (permissions / IO).</exception>
    public StagedArtifact Stage(string version, string name, Stream body)
    {
        ValidateVersion(version);
        if (PlatformOf(name) is null)
        {
            throw new PublishRejectedException($"unknown artifact name '{name}' — allowed: {string.Join(", ", ArtifactNames)}");
        }

        if (Directory.Exists(VersionDir(version)))
        {
            throw new VersionAlreadyPublishedException(version);
        }

        var path = Path.Combine(StagingDir(version), name); // name is whitelist-only, version a validated stamp — nothing user-shaped is composed into the path
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var buffer = new byte[StreamBufferSize];
        long size = 0;
        try
        {
            using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = body.Read(buffer, 0, buffer.Length)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                size += read;
            }

            var artifact = new StagedArtifact(Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), size);
            lock (_stageGate)
            {
                if (!_staged.TryGetValue(version, out var names))
                {
                    _staged[version] = names = new Dictionary<string, StagedArtifact>(StringComparer.Ordinal);
                }

                names[name] = artifact;
            }

            return artifact;
        }
        catch (Exception e)
        {
            TryDeleteFile(path); // a half-streamed body is not an artifact — never leave it for a later publish to move
            throw StorageFailure(e, $"could not stage '{name}'");
        }
    }

    // ---- publish -------------------------------------------------------------------------

    /// <summary>Finalize a staged release (single-flight): move <c>.staging-&lt;version&gt;/</c> atomically into <c>&lt;dl-dir&gt;/&lt;version&gt;/</c>, retain one latest copy per platform across the version dirs (plan #132 — older copies of every artifact this publish carries are deleted, emptied dirs removed), then rewrite the root manifest: this release's entry (staged sha256/size + platform mapping) PLUS retained older entries trimmed to their surviving artifacts (entries that lost all of them drop), <c>latest</c> = the published version, sorted newest-first, written atomically (temp + <c>File.Move(overwrite)</c>). When <paramref name="expectedManifestJson"/> is the staged folder's own manifest.json, every staged artifact is cross-checked against it BEFORE the move; any mismatch aborts with nothing on disk touched and the staging cleaned.</summary>
    /// <returns>The merged manifest as written (the endpoints surface its entry for the published version as the artifact table).</returns>
    /// <exception cref="PublishRejectedException">bad stamp, nothing staged, unreadable expected manifest, or a cross-check mismatch (the message names the offending artifact).</exception>
    /// <exception cref="VersionAlreadyPublishedException">the version is already on disk — re-publishing is rejected, the endpoints map to 409.</exception>
    /// <exception cref="VersionOlderThanPublishedException">the stamp is older than the newest published dir — 409 (plan #132), the staging stays for a retry under a fresh stamp.</exception>
    /// <exception cref="NothingChangedToPublishException">every staged artifact equals the retained latest of its platform (SHA-256) — 409, nothing to publish (plan #132).</exception>
    /// <exception cref="PublishInProgressException">another publish holds the gate — 409.</exception>
    /// <exception cref="PublishStorageException">a disk failure during the move or the manifest rewrite; the staging dir is left in place so the upload can be retried once the cause is fixed.</exception>
    public DownloadsManifest Publish(string version, string? expectedManifestJson = null)
    {
        ValidateVersion(version);
        if (Interlocked.Exchange(ref _publishing, 1) != 0)
        {
            throw new PublishInProgressException();
        }

        try
        {
            var merged = PublishCore(version, expectedManifestJson);
            _onChanged?.Invoke(); // hot-reload after the manifest is the truth again (never after a failure)
            return merged;
        }
        finally
        {
            Interlocked.Exchange(ref _publishing, 0);
        }
    }

    /// <summary>The body of <see cref="Publish"/> with the single-flight slot held — virtual (the <c>BackupService.CreateCoreAsync</c> seam) so tests can hold the gate deterministically to prove the concurrent-publish 409.</summary>
    protected virtual DownloadsManifest PublishCore(string version, string? expectedManifestJson)
    {
        RequireKey(); // resolve/mint BEFORE any disk touch: an unwired or corrupt signing key rejects on the read, so a failed publish still leaves the catalog, the manifest and <dl-dir> byte-identical (class contract)

        if (Directory.Exists(VersionDir(version)))
        {
            throw new VersionAlreadyPublishedException(version); // BEFORE the staged-table check: a successful publish clears the table, so "re-publish" always looks like "nothing staged" — it must 409, not 400
        }

        // Stale stamps are rejected before anything else (plan #132): the newest stamp on disk anchors the retention walk, and a publish that sorts older could never retain its own bytes.
        var newestPublished = VersionDirsOnDisk().Max(StringComparer.Ordinal);
        if (newestPublished is not null && string.CompareOrdinal(version, newestPublished) < 0)
        {
            throw new VersionOlderThanPublishedException(version, newestPublished);
        }

        var staged = TakeStagedSnapshot(version);
        if (staged is null || staged.Count == 0)
        {
            throw new PublishRejectedException($"nothing staged for version {version}");
        }

        // Nothing changed → no publish (plan #132): identical bytes against the retained per-platform latest mint a stamp and re-offer the same builds for no reason. The staging stays in place like the other pre-move rejects.
        if (NothingChanged(staged))
        {
            throw new NothingChangedToPublishException();
        }

        // Cross-check BEFORE any move: an abort here leaves <dl-dir> exactly as it was — staging is cleaned so the stray bytes cannot linger either.
        if (expectedManifestJson is not null)
        {
            try
            {
                CrossCheck(version, staged, expectedManifestJson);
            }
            catch (PublishRejectedException)
            {
                DropStaging(version); // "staging cleaned" per plan: the abort is invisible on disk AND in the table
                throw;
            }
        }

        try
        {
            Directory.Move(StagingDir(version), VersionDir(version)); // atomic: staging lives inside the dl dir by construction
        }
        catch (Exception e)
        {
            throw StorageFailure(e, $"could not move staged release {version} into place");
        }

        var retained = RetainPerPlatform();
        var merged = WriteMergedManifest(version, staged, retained);

        lock (_stageGate)
        {
            _staged.Remove(version); // the bytes have a permanent home; the in-memory table must not outlive them
        }

        return merged;
    }

    /// <summary>Compares the staged integrity table against the staged folder's own manifest.json (both directions: every staged artifact must match an expected entry, and no expected artifact may be missing from staging). Throws with the staging left in place — the caller's abort path cleans it.</summary>
    private static void CrossCheck(string version, Dictionary<string, StagedArtifact> staged, string expectedManifestJson)
    {
        DownloadsManifest expected;
        try
        {
            expected = DownloadsManifest.Parse(expectedManifestJson);
        }
        catch (JsonException ex)
        {
            throw new PublishRejectedException($"expected manifest.json is not valid JSON: {ex.Message}");
        }

        var entry = expected.Versions.FirstOrDefault(v => v.Version == version);
        if (entry is null)
        {
            throw new PublishRejectedException($"expected manifest has no entry for version {version}");
        }

        foreach (var a in entry.Artifacts)
        {
            if (!staged.TryGetValue(a.File, out var got))
            {
                throw new PublishRejectedException($"expected artifact '{a.File}' was never staged");
            }

            if (!string.Equals(got.Sha256, a.Sha256, StringComparison.OrdinalIgnoreCase) || got.Size != a.Size)
            {
                throw new PublishRejectedException($"artifact '{a.File}' cross-check mismatch: staged sha256/size {got.Sha256}/{got.Size}, expected {a.Sha256}/{a.Size}");
            }
        }

        foreach (var name in staged.Keys)
        {
            if (!entry.Artifacts.Any(a => string.Equals(a.File, name, StringComparison.Ordinal)))
            {
                throw new PublishRejectedException($"staged artifact '{name}' is not in the expected manifest");
            }
        }
    }

    /// <summary>The nothing-changed gate (plan #132): true when every staged artifact's SHA-256 equals the currently retained latest artifact of its platform AND every staged platform already has one. The retained view is the pre-publish one — root manifest cross-checked against disk, same resolution as <see cref="DownloadsCatalog"/> (newest surviving release first, first artifact per platform wins). A manifest hash is only comparable to the bytes it describes, so this is also the moment the staged hashes (computed on the fly at Stage) are worth trusting. The first-ever publish can never trigger it.</summary>
    private bool NothingChanged(Dictionary<string, StagedArtifact> staged)
    {
        var retained = new Dictionary<string, string>(StringComparer.Ordinal); // platform key -> lowercase hex sha256
        foreach (var entry in DownloadsCatalog.Load(_downloadsDir).Versions) // already newest-first, disk cross-checked, names validated
        {
            foreach (var a in entry.Artifacts)
            {
                retained.TryAdd(a.Platform, a.Sha256);
            }
        }

        return retained.Count > 0
            && staged.All(kv => PlatformOf(kv.Key) is { } platform
                && retained.TryGetValue(platform, out var sha)
                && string.Equals(sha, kv.Value.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    // ---- delete --------------------------------------------------------------------------

    /// <summary>Rollback a release: remove <c>&lt;dl-dir&gt;/&lt;version&gt;/</c> and drop its manifest entry. <c>latest</c> is left as-is — the catalog's fallback (DownloadsCatalog) re-announces the newest surviving version. Refuses to remove the only version dir on disk (plan Approach 2: ≥1 remaining, or an empty catalog only when other dirs survive — empty itself is a supported state). Also clears any abandoned staging for the version.</summary>
    /// <returns>The rewritten manifest (unchanged document shape, minus the deleted entry).</returns>
    /// <exception cref="PublishRejectedException">bad stamp.</exception>
    /// <exception cref="ReleaseNotFoundException">no such version dir — 404.</exception>
    /// <exception cref="LastReleaseDeleteException">the delete would leave zero version dirs — 409.</exception>
    /// <exception cref="PublishStorageException">the version dir or the manifest could not be removed / rewritten on disk (permissions / IO) — e.g. an rsync-published tree owned by another user than the service account.</exception>
    public DownloadsManifest Delete(string version)
    {
        ValidateVersion(version);
        var dir = VersionDir(version);
        if (!Directory.Exists(dir))
        {
            throw new ReleaseNotFoundException(version);
        }

        var surviving = VersionDirsOnDisk().Where(d => d != version).ToList();
        if (surviving.Count == 0)
        {
            throw new LastReleaseDeleteException(version);
        }

        RequireKey(); // same posture as publish: the rewritten manifest must be signable before anything gets deleted

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception e)
        {
            // the production shape of this: an rsync-published tree owned by another user — the OS reason names it
            throw StorageFailure(e, $"could not remove the version dir of release {version}");
        }

        lock (_stageGate)
        {
            _staged.Remove(version);
        }

        DropStagingDir(version); // an abandoned .staging-<version> of the same stamp dies with the release

        // Rewrite the manifest the same way Publish does its merge — minus the deleted entry, latest untouched. Pruned-away dirs drop out too (the retained filter), so the file stays the truth of what is on disk.
        var manifest = LoadManifestOrNull() ?? new DownloadsManifest();
        var versions = manifest.Versions
            .Where(e => e.Version != version && surviving.Contains(e.Version))
            .OrderByDescending(e => e.Version, StringComparer.Ordinal)
            .ToList();
        var rewritten = new DownloadsManifest { Latest = manifest.Latest, Versions = versions };
        var written = WriteManifestAtomic(rewritten);
        _onChanged?.Invoke();
        return written;
    }

    // ---- staging inventory + startup prune (plan #83 item 7) --------------------------------

    /// <summary>The staging inventory: every <c>&lt;dl-dir&gt;/.staging-*&lt;/c&gt; dir with the recursive sum of its bytes — the leftovers of interrupted uploads, invisible to the catalog (its version-dir scan only counts release stamps). A dir whose suffix is not a valid release stamp is reported with that raw suffix: still bytes on the admin's disk. Release stamps first (newest first, ordinal), raw suffixes after. Static because <c>GET /api/downloads</c> answers even when no publisher is wired. Never throws — a missing or unreadable dl dir simply has nothing to report.</summary>
    public static IReadOnlyList<StagingLeftover> EnumerateStaging(string? downloadsDir)
    {
        if (string.IsNullOrEmpty(downloadsDir))
        {
            return [];
        }

        return ScanStaging(downloadsDir)
            .OrderBy(s => IsReleaseStamp(s.Version) ? 0 : 1)
            .ThenByDescending(s => s.Version, StringComparer.Ordinal)
            .Select(s => new StagingLeftover(s.Version, s.SizeBytes))
            .ToList();
    }

    /// <summary>Startup prune: delete <c>.staging-*</c> dirs whose last write is older than <see cref="StaleStagingAge"/> — interrupted-upload debris whose in-memory <c>_staged</c> records died with the old process, so nothing but a restart can reclaim the gigabytes. Conservative: nothing outside the <c>.staging-</c> prefix is ever named (a fresh dir from today's streaming upload survives, published dirs are nobody's business here); a dir that refuses to die only logs. Never throws — the server must start even when the dl dir is grumpy.</summary>
    private void PruneStaleStaging()
    {
        var cutoff = DateTime.UtcNow - StaleStagingAge;
        foreach (var (dir, _, lastWrite, sizeBytes) in ScanStaging(_downloadsDir))
        {
            if (lastWrite > cutoff)
            {
                continue; // touched within the window — an upload may still be streaming into it
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                ServerLog.Info($"pruned stale staging dir {Path.GetFileName(dir)} ({sizeBytes} bytes, last write {lastWrite:u})");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ServerLog.Warn($"could not prune stale staging dir {Path.GetFileName(dir)}: {e.Message}");
            }
        }
    }

    /// <summary>One pass over the <c>.staging-*</c> dirs: full path, the name minus the prefix, last write (UTC), recursive byte sum. An unreadable dir or entry (vanished mid-scan, permissions) contributes what could be read and never fails the scan — the numbers are a report, not an integrity claim.</summary>
    private static List<(string Dir, string Version, DateTime LastWriteUtc, long SizeBytes)> ScanStaging(string downloadsDir)
    {
        var found = new List<(string, string, DateTime, long)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(downloadsDir))
            {
                var name = Path.GetFileName(dir);
                if (name is null || !name.StartsWith(StagingPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                long size = 0;
                try
                {
                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        size += new FileInfo(file).Length;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // partial sum stands — the dir's bytes are reported as "at least this"
                }

                found.Add((dir, name[StagingPrefix.Length..], Directory.GetLastWriteTimeUtc(dir), size));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // dir absent or unreadable — what was collected stands
        }

        return found;
    }

    // ---- manifest merge (the retired deploy script's jq port) -------------------------------------

    /// <summary>Per-platform retention (plan #132, replaces the keep-newest-3 dirs prune): stamps sort chronologically, so a newest→oldest walk with first-claim on every whitelisted artifact file name IS the one-latest-copy-per-platform rule — the newest dir carrying a name keeps it, older copies of that name are deleted, and a version dir left without files is removed. Names outside the whitelist (release evidence, strays) are never named for deletion; they keep their dir alive, and the merged manifest drops whatever entries lose all their artifacts anyway. The freshly published dir always sorts newest once stale stamps are rejected before the move (plan #132), so a publish never loses its own bytes.</summary>
    /// <returns>The surviving version dir names.</returns>
    private List<string> RetainPerPlatform()
    {
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var version in VersionDirsOnDisk().OrderByDescending(v => v, StringComparer.Ordinal))
        {
            var dir = Path.Combine(_downloadsDir, version);
            foreach (var name in ArtifactNames)
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path))
                {
                    continue; // this dir carries no copy of that platform — nothing to claim or delete
                }

                if (claimed.Add(name))
                {
                    continue; // the newest claimant of this artifact name — the copy clients get
                }

                TryDeleteFile(path); // superseded by the newer dir that claimed this platform
            }

            if (!DirHasFiles(dir))
            {
                TryDeleteDir(dir); // every file was a superseded copy — the dir collapses with them
            }
        }

        return VersionDirsOnDisk();
    }

    /// <summary>Any file anywhere under the version dir (recursively — strays included)? An unreadable dir counts as having content: never delete what cannot be read.</summary>
    private static bool DirHasFiles(string dir)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>The jq merge (plan #132 trim): <c>{latest: $VERSION, versions: ([new] + [old | select(.version != $VERSION and in $retained) | trim to surviving artifacts]) | sort_by(.version) | reverse}</c>. Retained older entries keep only the artifacts whose files the retention pass left in their dirs (entries trimmed to nothing drop out) — the manifest stays the truth of what is served. A missing/corrupt old manifest degrades to just the new entry (the script's "unreadable/corrupt — replacing" note). Entry artifacts keep the whitelist order.</summary>
    private DownloadsManifest WriteMergedManifest(string version, Dictionary<string, StagedArtifact> staged, List<string> retained)
    {
        var old = LoadManifestOrNull(); // null (absent/corrupt) → merge starts from empty, same degradation as `old_json='{"versions":[]}'`
        var entry = new DownloadVersionEntry
        {
            Version = version,
            Artifacts = ArtifactNames
                .Where(staged.ContainsKey)
                .Select(name => new DownloadArtifact { Platform = PlatformOf(name)!, File = name, Sha256 = staged[name].Sha256, Size = staged[name].Size })
                .ToList(),
        };

        var versions = new List<DownloadVersionEntry> { entry };
        if (old?.Versions is { } oldVersions)
        {
            foreach (var older in oldVersions)
            {
                if (older is null || older.Version == version || !retained.Contains(older.Version))
                {
                    continue; // replaced by this publish, or its dir is gone from disk
                }

                var surviving = (older.Artifacts ?? [])
                    .Where(a => a is not null && DownloadsCatalog.IsSafeName(a.File) && File.Exists(Path.Combine(_downloadsDir, older.Version, a.File)))
                    .ToList();
                if (surviving.Count == 0)
                {
                    continue; // every artifact was superseded by a newer release — the entry collapses with its files
                }

                versions.Add(surviving.Count == older.Artifacts.Count ? older : older with { Artifacts = surviving });
            }
        }

        versions = versions.OrderByDescending(e => e.Version, StringComparer.Ordinal).ToList();

        var merged = new DownloadsManifest { Latest = version, Versions = versions };
        return WriteManifestAtomic(merged);
    }

    /// <summary>Temp file + <c>File.Move(overwrite)</c> — the repo store convention (cf. AccessRuleStore): a reader never sees a partial manifest.</summary>
    private DownloadsManifest WriteManifestAtomic(DownloadsManifest manifest)
    {
        // The single write point signs (spec #210): whatever Publish merged or Delete rewrote, the document that lands on disk is
        // signed by the deployment key — the vouch clients verify when no announcement binds for them. Re-signing clears any stale
        // signature carried by a loaded document before stamping the fresh one. The caller returns the SIGNED document: what was
        // written is what callers and the UI report.
        var signed = RequireKey().Sign(manifest with { Signature = null });
        var path = Path.Combine(_downloadsDir, ManifestFileName);
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, signed.ToJson());
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e)
        {
            TryDeleteFile(tmp); // no half-written temp left behind next to the truth
            throw StorageFailure(e, "could not rewrite manifest.json");
        }

        return signed;
    }

    /// <summary>Reads and parses the root manifest. Null when absent, unreadable or corrupt — the merge degrades to the new entry only.</summary>
    private DownloadsManifest? LoadManifestOrNull()
    {
        try
        {
            var path = Path.Combine(_downloadsDir, ManifestFileName);
            return File.Exists(path) ? DownloadsManifest.Parse(File.ReadAllText(path)) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ---- helpers -------------------------------------------------------------------------

    private string VersionDir(string version) => Path.Combine(_downloadsDir, version);

    private string StagingDir(string version) => Path.Combine(_downloadsDir, StagingPrefix + version);

    private Dictionary<string, StagedArtifact>? TakeStagedSnapshot(string version)
    {
        lock (_stageGate)
        {
            return _staged.TryGetValue(version, out var names) ? new Dictionary<string, StagedArtifact>(names, StringComparer.Ordinal) : null;
        }
    }

    /// <summary>The version dirs on disk: subdirectories named with a valid release stamp — the <c>ls -1d */</c> of the script, narrowed so staging dirs and strays can never join the prune.</summary>
    private List<string> VersionDirsOnDisk()
    {
        try
        {
            return Directory.EnumerateDirectories(_downloadsDir)
                .Select(Path.GetFileName)
                .Where(name => name is not null && IsReleaseStamp(name))
                .Select(name => name!)
                .ToList();
        }
        catch (IOException)
        {
            return [];
        }
    }

    private void DropStagingDir(string version)
    {
        TryDeleteDir(StagingDir(version));
    }

    /// <summary>Abandoned staging: the dir on disk and the in-memory integrity records go together — a record without bytes (or vice versa) must never survive an abort.</summary>
    private void DropStaging(string version)
    {
        DropStagingDir(version);
        lock (_stageGate)
        {
            _staged.Remove(version);
        }
    }

    private static void ValidateVersion(string version)
    {
        if (!IsReleaseStamp(version))
        {
            throw new PublishRejectedException($"'{version}' is not a release stamp (expected YYYY.MM.DD.HHMMSS)");
        }
    }

    /// <summary>Wraps the IO family (<see cref="IOException"/>, <see cref="UnauthorizedAccessException"/> — permissions, disk full, vanished dir) into the typed surface so the endpoints answer with the OS reason instead of a bare 500; anything else passes through untouched.</summary>
    private static Exception StorageFailure(Exception e, string what) =>
        e is IOException or UnauthorizedAccessException ? new PublishStorageException($"{what}: {e.Message}", e) : e;

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // a dir we cannot remove (someone else's race) stays; the catalog cross-check bounds the damage
        }
    }

    private static void TryDeleteFile(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
            // best effort — the .staging- dir is invisible to the catalog either way
        }
    }
}
