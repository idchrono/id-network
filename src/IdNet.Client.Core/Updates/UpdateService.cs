using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Core.Maintenance;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;

namespace IdNet.Client.Updates;

/// <summary>The outcome of ONE update check (spec #301): when it ran, which of <see cref="UpdateService"/>'s <c>Outcome*</c>
/// arms it ended in, and a human-readable detail — the root cause of a failed fetch (#203), the newest applicable version for
/// <c>not-newer</c>, the unavailable RID for <c>no-artifact</c>, the offered version for <c>ok</c>; null where the panel's own
/// state line already explains the outcome. A value type: equal content is equal, so the snapshot dedup treats a full
/// re-recording as silence (the stamp makes a genuinely new check a change — one frame per check, accepted in #301).
/// <para>A namespace-level sibling of <see cref="UpdateService"/> rather than a nested type: C# forbids a member named
/// <c>LastCheck</c> next to a nested type of the same name (CS0102), and the property name is the surface the API/UI code
/// reads, so the record keeps the simple name here instead.</para></summary>
public sealed record LastCheck(DateTimeOffset AtUtc, string Outcome, string? Detail);

/// <summary>The client-side update brain (plan client-auto-update): the manifest.json of the ONE selected update source
/// (<see cref="SourceProvider"/>, plan client-update-sources #38), fetched by <see cref="CheckAsync"/> whether or not a mesh
/// session is live, is the only origin of offers — it decides whether THIS machine has an offer and runs the verified download
/// pipeline. Announcements from a connected server no longer land offers: they are only recorded (<see cref="LastAnnouncement"/>)
/// while the host turns them into a source upsert + an immediate check. The offer carries the manifest's own hash: a swapped
/// artifact is caught by the check below and aborted with the staged file deleted. OS-neutral: install + restart live in a later
/// task's <c>IClientPlatform</c> member; this service only stages verified artifacts.</summary>
public sealed class UpdateService
{
    /// <summary>The state machine (plan client-auto-update): UpToDate | UpdateAvailable(version, sha256, url) | Error(msg).</summary>
    public enum Status { UpToDate, UpdateAvailable, Error }

    /// <summary>An offer for THIS machine: the version stamp to move to, its SHA-256 (the ONLY hash a download may be verified against — from the selected source's manifest), and where to fetch it.</summary>
    public sealed record Available(string Version, string Sha256, string Url, long Size = 0);

    /// <summary>Outcome: an offer landed — <see cref="IdNet.Client.Updates.LastCheck.Detail"/> is the offered version.</summary>
    public const string OutcomeOk = "ok";

    /// <summary>Outcome: no update source is selected, so nothing was fetched — detail is null (the panel's no-source line already names it).</summary>
    public const string OutcomeNoSource = "no-source";

    /// <summary>Outcome: the source answered nothing usable — the fetch threw (detail = the root cause, #203), answered no
    /// document (detail names the URL) or served a malformed one (detail names the parse failure). Never Error state.</summary>
    public const string OutcomeUnreachable = "unreachable";

    /// <summary>Outcome: the source publishes nothing for this machine — no published platform for this OS/arch (detail names
    /// that platform limit) or no artifact for the machine's RID in any release (detail names the RID).</summary>
    public const string OutcomeNoArtifact = "no-artifact";

    /// <summary>Outcome: this machine's platform IS published, but its newest artifact is not strictly newer than the running
    /// build — <see cref="IdNet.Client.Updates.LastCheck.Detail"/> is that version.</summary>
    public const string OutcomeNotNewer = "not-newer";

    /// <summary>Outcome: the spec #210 verification gate rejected the manifest — detail is null because the wording lives in
    /// <see cref="Error"/>, which the panel renders as the single reason.</summary>
    public const string OutcomeRejected = "rejected";

    private readonly object _gate = new();
    private readonly string _currentVersion;
    private Status _status = Status.UpToDate;
    private Available? _available;   // the last known offer — survives an Error so a failed run can be retried without a fresh announcement
    private string? _error;          // human-readable message while in Error state
    private string? _latestVersion;  // newest stamp seen in the selected source's manifest (monotonic until a reset) — the "latest" for the UI
    private string? _stagedFile;     // last verified staged artifact path, consumed by the install step
    private string? _downloadingPath; // in-flight download target (spec #237 S1) — non-null ⇔ IsDownloading
    private UpdateAnnouncement? _lastAnnouncement; // the connected server's latest announcement — recorded only, never an offer (plan #38)
    private LastCheck? _lastCheck;    // outcome of the last check (spec #301) — null until one ran, cleared on reset; part of the StateChanged snapshot
    private bool _errorFromRejection; // spec #316: the standing Error came from the #210 gate (RejectOffer), not from a failed download — a late download must never clear it; LandOffer / Reset clear the flag
    private volatile bool _lastDownloadDiscarded; // spec #316: the last DownloadAsync finished after its offer was withdrawn/replaced and threw its file away

    /// <param name="currentVersion">The build stamp announcements are compared against (<see cref="AppVersion.Current"/> by default). Tests pin a known value so the newer/equal/older matrix is deterministic.</param>
    public UpdateService(string? currentVersion = null) => _currentVersion = string.IsNullOrWhiteSpace(currentVersion) ? AppVersion.Current : currentVersion;

    /// <summary>This client's build stamp — what an announcement must be strictly NEWER than to trigger anything.</summary>
    public string CurrentVersion => _currentVersion;

    /// <summary>The newest version seen in the selected source's manifest so far (null until a manifest was read, cleared on reset) — the "latest" for the UI layer.</summary>
    public string? LatestVersion { get { lock (_gate) { return _latestVersion; } } }

    /// <summary>The outcome of the last check (spec #301) — null until a check ran, cleared by <see cref="Reset"/> (the
    /// recorded outcome belonged to the source that was replaced). Recorded on EVERY check path, silent ones included, so the
    /// UI can say why nothing was offered; it never moves <see cref="State"/> to Error — only a #210 rejection does that.</summary>
    public LastCheck? LastCheck { get { lock (_gate) { return _lastCheck; } } }

    /// <summary>The current state: UpToDate | UpdateAvailable | Error. Read any time.</summary>
    public Status State { get { lock (_gate) { return _status; } } }

    /// <summary>The offer behind an UpdateAvailable (kept visible through a failed run so it can be retried): version + manifest sha256 + download url. Null when no offer is known.</summary>
    public Available? Update { get { lock (_gate) { return _available; } } }

    /// <summary>The error message while in Error state — null otherwise.</summary>
    public string? Error { get { lock (_gate) { return _error; } } }

    /// <summary>The last verified staged artifact (after a successful download), or null. The install step consumes it and the process
    /// restarts, so nothing else does. Spec #237 S1: this is the manual flow's <c>staged</c> flag — the Download press fills it, the
    /// Install press (or the unattended run) applies it; the download half never touches it until the artifact is verified.</summary>
    public string? StagedFile { get { lock (_gate) { return _stagedFile; } } }

    /// <summary>True while a download is in flight (spec #237 S1) — the web card renders the busy label from it and
    /// <see cref="SnapshotLocked"/> dedups <see cref="StateChanged"/> on this flip alongside the offer state.</summary>
    public bool IsDownloading => Volatile.Read(ref _downloadingPath) is not null;

    /// <summary>Spec #316: true when the last <see cref="DownloadAsync"/> verified its artifact but its offer had been rejected,
    /// reset or replaced in the meantime, so the file was deleted and nothing was staged; false after every other download
    /// outcome. The download route maps a null result with this set to its "withdrawn or replaced" answer instead of a failure.</summary>
    internal bool LastDownloadDiscarded => _lastDownloadDiscarded;

    /// <summary>Spec #316: whether two offers name the same artifact — same version (ordinal) and same sha256 (trimmed, case
    /// ignored — the comparison the download's hash check uses). URL and Size are not identity: the hash pins the bytes, so a
    /// mirror moving the URL of identical bytes is still the same artifact.</summary>
    private static bool SameArtifact(Available? a, Available? b) =>
        a is not null && b is not null
        && string.Equals(a.Version, b.Version, StringComparison.Ordinal)
        && string.Equals(a.Sha256.Trim(), b.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The file-name prefix <see cref="DownloadAsync"/> writes every artifact under (spec #237 S3): the one name
    /// of this debris class, exposed so the storage panel, the start sweep (<see cref="SelfInstall.SweepUpdateArtifacts"/>)
    /// and the writer itself can never disagree about what an update artifact is called.</summary>
    public const string ArtifactPrefix = "idnet-update-";

    /// <summary><see cref="ArtifactPrefix"/> as the win32 pattern the shared scanner matches against the temp root's
    /// top-level entries — the same list every recycler hands <c>TempFilesSource</c> (spec #237 S2/S3).</summary>
    public static IReadOnlyList<string> ArtifactPatterns { get; } = [ArtifactPrefix + "*"];

    /// <summary>The age floor of the artifact debris class (spec #237 S2/S3): an entry younger than this may belong to a
    /// download still streaming (this instance's or a concurrent one — a shared temp is shared), so the start sweep and
    /// the storage panel treat it as live work: never listed, never deleted. A caller may widen it, never shrink it.</summary>
    public static readonly TimeSpan ArtifactStaleAfter = TimeSpan.FromHours(1);

    /// <summary>The exact paths this service still holds (spec #237 S3): the staged artifact and the in-flight download
    /// target. The scanner skips these regardless of age — a staged artifact is only protected while it stands, so the
    /// panel's Live-path set is the single authority, never the timestamp alone.</summary>
    public IReadOnlyList<string> LiveTempPaths
    {
        get
        {
            List<string> paths = [];
            lock (_gate)
            {
                if (_stagedFile is { } staged)
                {
                    paths.Add(staged);
                }
            }

            if (Volatile.Read(ref _downloadingPath) is { } downloading)
            {
                paths.Add(downloading);
            }

            return paths;
        }
    }

    /// <summary>The OS-temp debris source for the shared scanner (spec #237 S3): top-level <see cref="ArtifactPrefix"/>*
    /// files in this instance's effective temp dir (the <see cref="TempDirectory"/> seam, else the OS temp), carrying the
    /// age floor and the exact <see cref="LiveTempPaths"/> skip — the source the storage panel lists and cleans through.</summary>
    public TempFilesSource ArtifactTempFiles => new(
        "update-downloads", "downloaded updates", EffectiveTempDirectory, ArtifactPatterns,
        Directories: false, StaleAfter: ArtifactStaleAfter, LivePaths: () => LiveTempPaths);

    /// <summary>Where <see cref="DownloadAsync"/> writes artifacts and where <see cref="ArtifactTempFiles"/> reads them —
    /// one resolution, so the writer and the inventory can never aim at different directories.</summary>
    private string EffectiveTempDirectory => TempDirectory ?? Path.GetTempPath();

    /// <summary>Bytes received in the current/last download run — optional progress surface for the UI (plan client-auto-update).</summary>
    public long DownloadedBytes { get; private set; }

    /// <summary>Raised when the observable snapshot (<see cref="State"/> / <see cref="Update"/> / <see cref="Error"/>) actually
    /// changes — plan update-push-on-publish task 03: the web SSE stream pushes an "update" frame from it so the Updates card
    /// refetches without waiting for its poll. Fires OUTSIDE <c>_gate</c>, on whichever thread performed the change; a no-op
    /// (content-equal announcement, equal-stamp landing over an unchanged snapshot, repeated null/reset) is silent —
    /// the same discipline as MeshNode.SetUpdate.</summary>
    public event Action? StateChanged;

    /// <summary>The auto-enable hook (plan client-auto-update, task 11): DesktopApp wires this to the EFFECTIVE autoUpdate value
    /// (explicit CLI flag > env IDNET_AUTO_UPDATE > update-settings.json). Task 12's unattended path consults it before applying an
    /// offer without user action; unwired/null reads as OFF — nothing is ever applied automatically by default.</summary>
    internal Func<bool>? AutoUpdateEnabled { get; set; }

    /// <summary>The auto-enable decision read: true only when a hook stands AND answers on. False with no hook wired.</summary>
    public bool IsAutoUpdateOn => AutoUpdateEnabled?.Invoke() == true;

    /// <summary>The install + restart step of the unattended path (plan client-auto-update task 12): DesktopApp wires this to its
    /// composed apply (mark one-shot reconnect → <c>Engine.Platform.InstallSelfUpdateAsync</c>). Null = nothing can be installed —
    /// an auto run then stops in Error state with a clear message instead of dying. Tests inject a recorder so CI never replaces a
    /// binary or restarts anything.</summary>
    internal Func<string, Task<string?>>? Installer { get; set; }

    private bool _autoRunning; // one unattended pipeline at a time — repeated announcements while one runs must not stack downloads

    private readonly SemaphoreSlim _pipelineGate = new(1, 1); // spec #316: ONE apply gate per service — the /api/update/download and /api/update/run presses (incl. the IClientUpdateHost branch) and the unattended run all hold it, so two installs of the same artifact can never overlap

    /// <summary>Spec #316: claims the one apply gate without waiting — false while another pipeline (a press or the unattended run)
    /// holds it, so the caller answers its in-progress 409 instead of queueing a second pipeline. Every true is paired with exactly
    /// one <see cref="ExitPipeline"/>.</summary>
    internal bool TryEnterPipeline() => _pipelineGate.Wait(0);

    /// <summary>Spec #316: releases the gate a <see cref="TryEnterPipeline"/> took, then re-kicks <see cref="TryStartAutoApply"/>
    /// (a no-op with auto-update off): an offer that landed while a manual press held the gate had its unattended run turned away
    /// silently, and this is where it gets its turn. The unattended run releases through its own path and re-kicks only after its
    /// download was discarded (the offer changed mid-stream), so a failed unattended run cannot loop into another one.
    /// <paramref name="rekick"/> false skips the re-kick — the /run press after a successful install, whose standing offer must not
    /// start a second install.</summary>
    internal void ExitPipeline(bool rekick = true)
    {
        _pipelineGate.Release();
        if (rekick)
        {
            TryStartAutoApply();
        }
    }

    private readonly SemaphoreSlim _downloadGate = new(1, 1); // spec #237 S1: single-flight DownloadAsync — at most one HTTP fetch of the offer at a time; a caller that arrives mid-flight waits it out and reads back the staged artifact instead of re-fetching

    // Test seams (house style, cf. Engine's internal seams): production keeps the real detection / the OS temp dir.

    /// <summary>Scripts which platform key this machine reports as — tests exercise every RID without running on that OS.</summary>
    internal Func<string?>? RidProvider { get; set; }

    /// <summary>The manifest fetch seam (<see cref="CheckAsync"/>): given a manifest URL, return its JSON text or null on ANY failure (HTTP error, TLS failure, timeout). Unset = the production bounded http(s) GET default.</summary>
    internal Func<string, Task<string?>>? ManifestFetcher { get; set; }

    /// <summary>The update source (a downloads root ending in <c>/</c>) — read at every <see cref="CheckAsync"/>; DesktopApp
    /// wires it to <c>UpdateSettings.Source ?? UpdateFeeds.OfficialRoot</c> (spec #378: the built-in official feed is the
    /// fallback when no server ever announced a source). Unset or a null answer = no update source → no fetch at all.</summary>
    internal Func<string?>? SourceProvider { get; set; }

    /// <summary>Spec #210: the pinned update-signing public key (hex) — DesktopApp wires it to the profile pin (learned from
    /// the server at join/registration); unset or a null answer = nothing pinned, which only matters when no announcement vouches
    /// for the checked source — then the check fails closed (the profile pin, task 06).</summary>
    internal Func<string?>? PinnedKeyProvider { get; set; }

    // Where tests stage downloads so cleanup assertions are deterministic against a known dir instead of the shared OS temp.
    internal string? TempDirectory { get; set; }

    /// <summary>Budget for one download run (connect + full body). A stalled stream must not hang the UI button forever.</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Budget for one manifest fetch: a small document over the public internet — short and explicit (cf. ClientConfig.FetchAsync), a check fired from a timer must never linger on a dead origin.</summary>
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(15);

    // ---- RID selection: how this machine maps onto an announcement's artifact map -------------------------------

    /// <summary>The platform key of THIS machine in an announcement's artifact map — derived from OS + arch (plan client-auto-update): linux-x64 | linux-arm64 | osx-arm64 | win-x64. Null when this machine has no published desktop artifact (macOS builds are arm64-only, Windows is x64-only) — such a client silently stays up-to-date.</summary>
    public static string? RidForThisMachine()
    {
        var arch = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsLinux())
        {
            return LinuxRidFor(arch, RuntimeInformation.RuntimeIdentifier); // musl → the OpenWrt artifact (spec #380); glibc → the desktop Linux one
        }

        if (OperatingSystem.IsMacOS())
        {
            return arch == Architecture.Arm64 ? "osx-arm64" : null;   // osx-arm64 is the only published macOS build (scripts/build.sh)
        }

        if (OperatingSystem.IsWindows())
        {
            return arch == Architecture.X64 ? "win-x64" : null;     // win-x64 is the only published Windows build
        }

        return null;
    }

    /// <summary>The Linux platform key from OS architecture + the runtime identifier (pure, exposed for tests): a
    /// <c>linux-musl-arm64</c> runtime is the OpenWrt client (spec #380 — <c>openwrt-arm64</c>; spec #387 dropped the
    /// x64 publish, so a <c>linux-musl-x64</c> runtime has no artifact — the <c>no-artifact</c> state of #301), a
    /// glibc runtime is the desktop Linux client (<c>linux-arm64</c> / <c>linux-x64</c>). Any other architecture has no
    /// published artifact (null — never guess one). Additive: the glibc keys are byte-identical to before.</summary>
    internal static string? LinuxRidFor(Architecture arch, string runtimeIdentifier)
    {
        var musl = runtimeIdentifier.StartsWith("linux-musl", StringComparison.Ordinal);
        return arch switch
        {
            Architecture.X64 => musl ? null : "linux-x64",   // a musl-x64 runtime has no published artifact (spec #387) — never guess one
            Architecture.Arm64 => musl ? "openwrt-arm64" : "linux-arm64",
            _ => null,
        };
    }

    /// <summary>The fixed file name a RID's artifact is published under — the deploy layout contract shared with scripts/build.sh --release (plan client-auto-update): idnet-client-linux-x64 / -linux-arm64 / -mac / -win.exe / -openwrt-arm64. The announcement carries hashes only, so this table decides what to fetch; keep it in sync when a platform lands (phase 3 adds "android" → idnet-client-android.apk, spec #380 the openwrt key, spec #387 the x64 one removed).</summary>
    public static string FileNameForRid(string rid) => rid switch
    {
        "linux-x64" => "idnet-client-linux-x64",
        "linux-arm64" => "idnet-client-linux-arm64",
        "osx-arm64" => "idnet-client-mac",
        "win-x64" => "idnet-client-win.exe",
        "openwrt-arm64" => "idnet-client-openwrt-arm64",
        _ => throw new ArgumentException($"no client artifact is published for platform '{rid}'"),
    };

    /// <summary>The machine's own OS + architecture in words for the null-RID <c>no-artifact</c> detail (spec #301): the OS from
    /// <see cref="OperatingSystem"/> and the architecture from <see cref="RuntimeInformation.OSArchitecture"/> lower-cased, e.g.
    /// "macOS x64" / "Windows arm64" / "Linux x64" — the same rule <see cref="RidForThisMachine"/> applies, said to the user.</summary>
    private static string PlatformLabel()
    {
        var os = OperatingSystem.IsMacOS() ? "macOS"
            : OperatingSystem.IsWindows() ? "Windows"
            : OperatingSystem.IsLinux() ? "Linux"
            : RuntimeInformation.OSDescription;
        return $"{os} {RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
    }

    /// <summary>Where a RID's artifact of a version lives on the server: BaseUrl (already ends in /downloads/) + stamp dir + fixed file name.</summary>
    public static string BuildDownloadUrl(string baseUrl, string version, string rid) => $"{baseUrl.TrimEnd('/')}/{version}/{FileNameForRid(rid)}";

    // ---- state machine ------------------------------------------------------------------------------------------

    /// <summary>Records the connected server's announcement (the engine forwards MeshNode.UpdateChanged; null = the server
    /// publishes nothing). Plan client-update-sources #38: an announcement is NOT an offer — the selected source's manifest is the
    /// only origin of new versions, so the state machine never moves here; the host upserts the server's source and runs
    /// <see cref="CheckAsync"/> instead. Kept for the announcement hash cross-check.</summary>
    public void OnAnnouncement(UpdateAnnouncement? announcement)
    {
        lock (_gate) { _lastAnnouncement = announcement; }
    }

    /// <summary>The last announcement recorded by <see cref="OnAnnouncement"/> (version, per-platform hashes, BaseUrl), or null. Public for
    /// Android's APK flow, which runs the same hash cross-check (plan #38).</summary>
    public UpdateAnnouncement? LastAnnouncement { get { lock (_gate) { return _lastAnnouncement; } } }

    /// <summary>The landing core: swap in the new offer — invalidating a previously staged artifact unless the new offer is the
    /// same artifact (spec #316) — move "latest", record the check's <c>ok</c> outcome, raise StateChanged on a real snapshot
    /// change and kick the unattended auto-apply, all outside <c>_gate</c>.</summary>
    private void LandOffer(string version, string sha256, string url, long size)
    {
        bool changed = false;
        lock (_gate)
        {
            var before = SnapshotLocked();
            NoteLatestLocked(version, ref _latestVersion);
            var offer = new Available(version, sha256, url, size);
            if (_stagedFile is { } stale && !SameArtifact(_available, offer)) // spec #316: a re-landing of the SAME artifact (every reconnect / timer check) keeps the verified file; any other offer (a different version, a rollback, another hash) invalidates it — never leave it behind
            {
                try { File.Delete(stale); } catch { /* best effort */ }
                _stagedFile = null;
            }

            _status = Status.UpdateAvailable;
            _available = offer;
            _error = null;
            _errorFromRejection = false;
            _lastCheck = new LastCheck(DateTimeOffset.UtcNow, OutcomeOk, version); // spec #301: the offer and its outcome arrive as ONE change (recorded before the snapshot comparison below)
            AppLog.Info($"update available: v{version} (this client is v{CurrentVersion})");
            changed = !before.Equals(SnapshotLocked()); // a content-equal repeat lands on the same snapshot — silent, cf. MeshNode.SetUpdate's dedup
        }

        if (changed) { StateChanged?.Invoke(); } // outside _gate: subscribers push SSE frames and must never run under the service lock

        // Task 12: an offer just landed and auto-update may be ON — kick the unattended pipeline OUTSIDE the lock. OFF (the default) reads as a no-op here, so state simply stays UpdateAvailable for the manual button.
        TryStartAutoApply();
    }

    // ---- the update check (plan #28; single selected source since plan #38) ------------------------------------------

    /// <summary>The update check: fetches <c>{selected source}manifest.json</c> and lands THIS machine's offer — strictly-newer
    /// stamp + an artifact for our RID → UpdateAvailable with the manifest's own sha256/url (+ the auto-apply kick); anything else
    /// leaves the offer exactly as it was. Silence IS the contract: no selected source, unreachable origin, TLS failure, malformed
    /// JSON, no artifact for this platform or an equal/older stamp produce at most a debug log and NEVER Error state — a client
    /// checking on a timer must not see noise when its source is down. Every path still records its outcome in
    /// <see cref="LastCheck"/> (spec #301 — a recorded outcome is observable, an Error state is not), which is how "nothing newer
    /// was published" is told apart from "the check never reached the source". Runs whether or not a mesh session is live; a selection
    /// that changed while the fetch was in flight drops the result (the new source gets its own check). The exception to the
    /// silence is the spec #210 verification gate: an offer the announcement vouches against (strict binding — version, platform
    /// or hash contradiction) or that fails the signature/fail-closed layers lands as Error via
    /// <see cref="UpdateOffers.VerifyOffer"/>, never as a silently dropped offer; a rejected manifest never feeds the download or
    /// the zero-click path. Caller cancellation propagates as OperationCanceledException.</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        var source = SourceProvider?.Invoke();
        if (string.IsNullOrWhiteSpace(source))
        {
            AppLog.Debug("update: no update source selected — nothing to check");
            RecordCheck(new LastCheck(DateTimeOffset.UtcNow, OutcomeNoSource, null));
            return;
        }

        var manifestBase = source.Trim().TrimEnd('/');
        string? fetchFailure = null; // spec #301: the root cause a null answer would otherwise hide — the recorded detail names it instead of only the URL
        Func<string, Task<string?>> fetch = ManifestFetcher ?? (url => FetchManifestAsync(url, ct, reason => fetchFailure = reason)); // test seam; production default is the bounded GET below
        string? json;
        try
        {
            json = await fetch($"{manifestBase}/manifest.json").ConfigureAwait(false);
        }
        catch (ManifestTooLargeException e) when (!ct.IsCancellationRequested)
        {
            RejectOffer(e.Message); // spec #278: an over-cap body is not the documented silence — it is an invalid manifest from a hostile or grossly misconfigured source, so Error names the cap
            return;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            AppLog.Debug($"update: fetching {manifestBase}/manifest.json failed — {WhyFailed(e)}");
            if (SourceMovedMidFetch(manifestBase))
            {
                return; // a superseded check records nothing at all — not even the cause it failed with
            }

            RecordCheck(new LastCheck(DateTimeOffset.UtcNow, OutcomeUnreachable, WhyFailed(e))); // #203: the innermost message, never .NET's "see inner exception" wrapper
            return; // whatever the seam or the wire threw — TLS failure, DNS, timeout: the silence rule treats it as "no manifest", never Error
        }

        if (json is null)
        {
            AppLog.Debug($"update: no manifest reachable at {manifestBase}/manifest.json — offer left as it was");
            if (SourceMovedMidFetch(manifestBase))
            {
                return;
            }

            RecordCheck(new LastCheck(DateTimeOffset.UtcNow, OutcomeUnreachable, fetchFailure ?? $"no usable manifest at {manifestBase}/manifest.json"));
            return;
        }

        if (SourceMovedMidFetch(manifestBase))
        {
            return; // an offer must never come from a source that is no longer selected (and no outcome is recorded for the source that replaced it — its own check will)
        }

        DownloadsManifest manifest;
        try
        {
            manifest = DownloadsManifest.Parse(json);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or NotSupportedException)
        {
            AppLog.Debug($"update: malformed manifest at {manifestBase}/manifest.json — {e.Message}");
            if (SourceMovedMidFetch(manifestBase))
            {
                return;
            }

            RecordCheck(new LastCheck(DateTimeOffset.UtcNow, OutcomeUnreachable, $"the manifest at {manifestBase}/manifest.json is malformed — {e.Message}"));
            return;
        }

        var newest = manifest.Versions.Where(v => v is not null && !string.IsNullOrWhiteSpace(v.Version)).Select(v => v.Version).MaxBy(v => v, StringComparer.Ordinal); // stamps sort lexicographically = chronologically
        if (newest is not null)
        {
            lock (_gate) { NoteLatestLocked(newest, ref _latestVersion); } // "latest" = what the selected source publishes, whether or not it applies here
        }

        var rid = (RidProvider ?? RidForThisMachine)(); // test seam — null in production, so this is the real OS + arch detection
        if (rid is null)
        {
            RecordCheck(new LastCheck(DateTimeOffset.UtcNow, OutcomeNoArtifact,
                $"no client build is published for this machine's platform ({PlatformLabel()})"));
            return; // this machine publishes no artifact — silently up-to-date
        }

        var offer = UpdateOffers.SelectOffer(manifest, manifestBase, rid, CurrentVersion);
        if (offer is null)
        {
            AppLog.Debug($"update: nothing to offer for '{rid}' from {manifestBase} (no artifact, or not newer than v{CurrentVersion})");
            var newestForPlatform = UpdateOffers.NewestForPlatform(manifest, manifestBase, rid); // spec #301: tells "not newer" from "no artifact" — the same pick, without the stamp gate
            RecordCheck(newestForPlatform is null
                ? new LastCheck(DateTimeOffset.UtcNow, OutcomeNoArtifact, $"the selected source publishes no client artifact for {rid}")
                : new LastCheck(DateTimeOffset.UtcNow, OutcomeNotNewer, newestForPlatform.Version));
            return;
        }

        var rejection = UpdateOffers.VerifyOffer(manifest, offer, manifestBase, rid, LastAnnouncement, UpdateFeeds.PinFor(manifestBase, PinnedKeyProvider?.Invoke())); // spec #378: the official feed verifies against the built-in release key, every other root against the profile pin — the #210 layers themselves unchanged
        if (rejection is not null)
        {
            RejectOffer(rejection); // records OutcomeRejected itself — the wording lives in Error
            return;
        }

        LandOffer(offer.Version, offer.Sha256, offer.Url, offer.Size); // staged-file invalidation, ok outcome + snapshot-dedup StateChanged, auto-apply kick
    }

    /// <summary>The supersession guard (spec #301): whether the selected source moved while <paramref name="manifestBase"/> was being
    /// fetched. A moved selection makes the check obsolete — neither its offer nor its outcome may be recorded, because both belong
    /// to a source that is no longer selected (the new source's own check records its own outcome). Every failure path that records
    /// an outcome runs this before <see cref="RecordCheck"/>; the two <see cref="RejectOffer"/> paths (the over-cap body and the
    /// verification gate) keep their pre-#301 Error behaviour and record <c>rejected</c> without it. A moved selection logs its drop
    /// once here.</summary>
    private bool SourceMovedMidFetch(string manifestBase)
    {
        if (string.Equals(SourceProvider?.Invoke()?.Trim().TrimEnd('/'), manifestBase, StringComparison.Ordinal))
        {
            return false;
        }

        AppLog.Debug($"update: the selected source changed while {manifestBase} was checked — result dropped");
        return true;
    }

    /// <summary>Records the outcome of the last check (spec #301) and raises <see cref="StateChanged"/> only when the observable
    /// snapshot really moved. A fresh <see cref="LastCheck"/> carries a fresh stamp, so every check that records an outcome is one
    /// frame (accepted in #301: one SSE frame per check beats a stale "last check" line); called OUTSIDE <c>_gate</c>, with the
    /// subscribers raised outside it too, like every other transition.</summary>
    private void RecordCheck(LastCheck check)
    {
        check = check with { Detail = RedactUserInfo(check.Detail) }; // spec #301: the ONE funnel — no detail becomes observable with credentials still in it
        bool changed;
        lock (_gate)
        {
            var before = SnapshotLocked();
            _lastCheck = check;
            changed = !before.Equals(SnapshotLocked());
        }

        if (changed) { StateChanged?.Invoke(); }
    }

    /// <summary>The userinfo pattern of <see cref="RedactUserInfo"/>: one URL scheme + <c>//</c>, then everything up to the <c>@</c>
    /// that ends the authority's userinfo — never crossing a <c>/</c>, so a path or query with an <c>@</c> is left alone.</summary>
    private static readonly System.Text.RegularExpressions.Regex UrlUserInfoPattern =
        new(@"([A-Za-z][A-Za-z0-9+.\-]*://)[^/@\s]*@", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Spec #301: a recorded detail can quote the URL the fetch failed on, and that URL can carry credentials in its
    /// userinfo (a legacy/manual <c>https://user:pass@host/downloads/</c> root, or a redirect the transport reported). The detail
    /// rides the GET snapshot and the SSE stream to the browser, so userinfo is stripped here — once, before it becomes observable:
    /// <c>scheme://user:pass@host/…</c> → <c>scheme://host/…</c>. Null stays null; a detail without such a URL is unchanged.</summary>
    private static string? RedactUserInfo(string? detail) =>
        detail is null ? null : UrlUserInfoPattern.Replace(detail, "$1");

    /// <summary>The verification gate (spec #210) rejected the manifest — announcement contradiction, bad/absent signature, or
    /// nothing to verify against — so its offer is NOT landed — Error naming the reason, and any standing offer + staged artifact
    /// dropped as well (they came from the same now-distrusted source), so neither the Download button nor the unattended path can
    /// fetch anything. A later check whose manifest verifies again lands its offer normally.</summary>
    private void RejectOffer(string message)
    {
        bool changed;
        lock (_gate)
        {
            var before = SnapshotLocked();
            SetErrorLocked(message); // deletes a staged artifact
            _errorFromRejection = true; // spec #316: a download finishing after this must not flip the rejection back to UpdateAvailable
            _available = null;
            _lastCheck = new LastCheck(DateTimeOffset.UtcNow, OutcomeRejected, null); // spec #301: the rejected outcome — the wording already rides Error
            changed = !before.Equals(SnapshotLocked()); // the Error transition and/or the new outcome — includes a repeat rejection, whose fresh stamp is still one frame
        }

        if (changed) { StateChanged?.Invoke(); } // outside _gate, cf. FailWith
    }

    /// <summary>The production default behind <see cref="ManifestFetcher"/>: a bounded http(s) GET with an explicit short timeout
    /// (cf. ClientConfig.FetchAsync's pattern). Plan #38 accepts cleartext sources too (the Updates card marks them as not protected
    /// by TLS); any other scheme is refused. Every failure (non-success status, TLS failure, timeout) answers null and lets the caller
    /// apply its silence rule; <paramref name="onFailure"/> hands the root-cause reason to that caller for its recorded check outcome
    /// (spec #301) without changing the null contract; only genuine caller cancellation propagates.</summary>
    private static async Task<string?> FetchManifestAsync(string url, CancellationToken ct, Action<string>? onFailure = null)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        try
        {
            using var client = new HttpClient { Timeout = ManifestTimeout };
            var res = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            using (res)
            {
                if (!res.IsSuccessStatusCode)
                {
                    return null; // 404/5xx from whatever stands at that path: no manifest, stay silent
                }

                if (res.Content.Headers.ContentLength > BoundedRead.ManifestCapBytes)
                {
                    throw new ManifestTooLargeException(BoundedRead.ManifestCapBytes); // the header already admits it — do not read a single byte (spec #278)
                }

                // Spec #278: a chunk-wise bounded read, never ReadAsStringAsync — a body longer than the cap aborts at
                // the limit instead of being materialized, so the 15 s timeout is no longer the only bound.
                return await BoundedRead.ReadUtf8CappedAsync(
                    await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), BoundedRead.ManifestCapBytes, ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is not ManifestTooLargeException && !ct.IsCancellationRequested)
        {
            var reason = WhyFailed(e);
            AppLog.Debug($"update: GET {url} failed — {reason}"); // the cert rejection / handshake alert is the whole diagnostic story
            onFailure?.Invoke(reason); // spec #301: the check records this root cause as its `unreachable` detail
            return null; // TLS/DNS/connect failure — exactly the silent case the check's contract is built around
        }
    }

    /// <summary>The task-12 trigger: when auto-update is ON and an offer stands (state UpdateAvailable), run the full pipeline
    /// UNATTENDED — download → verify → install/restart through <see cref="Installer"/> — no user action. Every step logs to AppLog;
    /// any failure lands in Error state + log WITHOUT touching the tunnel/session or exiting. One run at a time: while one is in
    /// flight (or none applies) this is a silent no-op, so repeated announcements never stack pipelines. The run holds the one apply
    /// gate (spec #316) for its whole length; while a manual press holds it this is a silent no-op too, and the press's
    /// <see cref="ExitPipeline"/> calls back here. Called on every offer landing, when the web toggle flips auto-update ON over a live
    /// offer, when a press releases the gate, and when an unattended run's download was discarded for a newer offer.</summary>
    public void TryStartAutoApply()
    {
        if (!IsAutoUpdateOn)
        {
            return; // OFF everywhere by default: nothing ever runs unattended — an UpdateAvailable state just waits for the button
        }

        lock (_gate)
        {
            if (_autoRunning || _status != Status.UpdateAvailable || _available is null)
            {
                return; // already running, or there is no live offer to apply (UpToDate / Error without a retryable offer landing right now)
            }

            if (!_pipelineGate.Wait(0))
            {
                return; // spec #316: a manual press holds the apply gate — its ExitPipeline re-kicks this once it is done, so the run follows it instead of overlapping it
            }

            _autoRunning = true;
        }

        _ = Task.Run(RunUnattendedAsync); // fire-and-forget: the announcement/control thread must never block on a download + install
    }

    private async Task RunUnattendedAsync() // one unattended pipeline run — every failure path ends in Error state + log, never an exit and never a tunnel teardown
    {
        var discarded = false; // spec #316: this run's download was thrown away because the offer changed mid-stream — the only case that follows up with another run
        try
        {
            var offer = Update;
            var staged = StagedFile; // spec #237 S1: an artifact the operator already downloaded is applied directly — the unattended run never re-fetches a standing offer
            if (staged is not null && !File.Exists(staged))
            {
                staged = null; // spec #316: a staged file that vanished from disk is not staged — DownloadAsync re-fetches it (the same File.Exists check it and the /run route make)
            }

            if (staged is null)
            {
                AppLog.Info($"update(auto): applying v{offer?.Version} — download started from {offer?.Url}"); // step 1: the run begins (bytes/hash-ok are logged by DownloadAsync itself)
                staged = await DownloadAsync().ConfigureAwait(false); // streams + verifies against the offer's own hash (from the selected source's manifest); a mismatch aborts, deletes the temp file and sets Error with the reason already logged
                if (staged is null)
                {
                    discarded = LastDownloadDiscarded;
                    return; // either a failure (state Error with an actionable message — tunnel/session untouched, no exit; the offer survives for a retry on the next announcement/reconnect) or, spec #316, a discard (the offer was rejected/reset/replaced mid-download — the state is what that change set)
                }
            }
            else
            {
                AppLog.Info($"update(auto): applying v{offer?.Version} — installing the already-downloaded artifact at {staged}"); // spec #237 S1: no fetch, straight to the platform installer
            }

            var installer = Installer;
            if (installer is null)
            {
                FailWith("auto-update: no platform install step is wired into this process — apply the update manually"); // staged artifact deleted by SetErrorLocked; nothing to restart through (only exotic hosts without a platform reach here)
                return;
            }

            AppLog.Info($"update(auto): installing over {SelfInstall.CurrentExecutablePath() ?? "<unknown executable>"} via the platform installer"); // step 3: install target — the runner inside each platform logs its exact restart command as it triggers it
            var err = await installer(staged).ConfigureAwait(false);   // null = installed + restart triggered (the service manager / re-exec brings the new binary up; in tests a recorder stands in and nothing exits)
            if (err is not null)
            {
                FailWith($"auto-update: install failed — {err}"); // step 4a: actionable error, state Error + log only — no exit, tunnel untouched
                return;
            }

            AppLog.Info($"update(auto): installed v{Update?.Version} — restart triggered, this instance hands over to the new binary now"); // success normally never returns here in production: the process is on its way out via service manager / re-exec
        }
        catch (Exception e) // an unattended run must NEVER take the tunnel down with it — log and settle into Error state instead
        {
            FailWith($"auto-update failed: {WhyFailed(e)}");
        }
        finally
        {
            lock (_gate) // free the slot so a later announcement (or toggle) can retry after a failure
            {
                _autoRunning = false;
                _pipelineGate.Release(); // spec #316: the gate TryStartAutoApply took, released together with the slot (TryStartAutoApply checks both under _gate) so no landing can fall between the two steps
            }

            if (discarded)
            {
                TryStartAutoApply(); // spec #316: the offer changed mid-download and its landing was turned away by this run — follow up now. A discard only follows an offer change, so this cannot loop; a failed run (Error) never re-kicks
            }
        }
    }

    /// <summary>Back to the initial state, deleting any staged artifact: the selected update source changed, so the standing offer,
    /// "latest" and the recorded check outcome (spec #301) all belonged to the old source (plan #38 — DesktopApp calls this on a
    /// selection change; a session end no longer resets).</summary>
    public void Reset()
    {
        bool changed;
        lock (_gate)
        {
            var before = SnapshotLocked();
            ResetLocked();
            changed = !before.Equals(SnapshotLocked()); // a reset from an already-idle service is silent — only real transitions notify
        }

        if (changed) { StateChanged?.Invoke(); } // outside _gate, cf. OnAnnouncement
    }

    private (Status Status, Available? Offer, string? Error, bool Staged, bool Downloading, LastCheck? LastCheck) SnapshotLocked() => (_status, _available, _error, _stagedFile is not null, Volatile.Read(ref _downloadingPath) is not null, _lastCheck); // caller holds _gate — the observable surface StateChanged dedups on (Available and LastCheck are records: content equality, so re-announcing an identical offer never counts as a change; spec #301's fresh check stamp is one frame per check, accepted there); spec #237 S1 adds the staged/downloading phases: their flips are observable too (the card swaps Download↔Install, shows "downloading…")

    /// <summary>The install step consumed the staged artifact (spec #237 S1): POST /api/update/run calls this after the platform
    /// installer answered success — the snapshot stops reporting <c>staged</c> even though the offer stands (the new binary takes
    /// over), and the staged flip raises StateChanged. Deletes nothing itself: removing the file on the install success path is
    /// the install path's job (#237 S2) and the start sweep collects what a crash left behind.</summary>
    internal void ClearStagedFile()
    {
        bool changed;
        lock (_gate)
        {
            var before = SnapshotLocked();
            _stagedFile = null;
            changed = !before.Equals(SnapshotLocked());
        }

        if (changed) { StateChanged?.Invoke(); } // outside _gate, cf. FailWith
    }

    private static void NoteLatestLocked(string version, ref string? latest) // caller holds _gate
    {
        if (latest is null || AppVersion.Compare(version, latest) > 0)
        {
            latest = version; // monotonic: a rollback announcement must not move "latest" backwards within this process's view
        }
    }

    private void ResetLocked() // caller holds _gate
    {
        if (_stagedFile is { } staged)
        {
            try { File.Delete(staged); } catch { /* best effort */ }
        }

        _status = Status.UpToDate;
        _available = null;
        _error = null;
        _latestVersion = null;
        _stagedFile = null;
        _lastCheck = null; // spec #301: the recorded outcome belonged to the source that was replaced
        _errorFromRejection = false;
    }

    private bool SetErrorLocked(string message) // caller holds _gate — the offer itself stays in _available so a failed run can be retried; returns whether the observable snapshot changed (the caller raises StateChanged OUTSIDE the gate via FailWith's pattern)
    {
        var before = SnapshotLocked();
        if (_stagedFile is { } staged)
        {
            try { File.Delete(staged); } catch { /* best effort */ }
        }

        _status = Status.Error;
        _error = message;
        _stagedFile = null; // a failed run leaves nothing usable on disk
        AppLog.Error($"update: {message}");
        return !before.Equals(SnapshotLocked()); // the same error twice in a row is silent — only new content notifies (plan update-push-on-publish task 03)
    }

    private void FailWith(string message) // every failure path of the download / auto-apply pipelines funnels here: set Error state, then raise StateChanged OUTSIDE _gate so SSE subscribers never run under the lock
    {
        bool changed;
        lock (_gate) { changed = SetErrorLocked(message); }
        if (changed) { StateChanged?.Invoke(); }
    }

    /// <summary>The actionable reason behind a failed HTTP attempt: .NET wraps the real cause in a generic outer message
    /// (TLS failures read "The SSL connection could not be established, see inner exception." — a dead end in the card and the log,
    /// reported by users on macOS 2026-11), and the innermost message names what actually died (the rejected certificate, the TLS
    /// alert, DNS, the refused port). Same convention as the Android UpdateFlow's download failures. A blank root message (exotic
    /// exception types) renders as the type name, so a failure line never reads "download failed:  from …".
    /// A timed-out attempt is the one exception to "name the innermost message" (#376): <see cref="HttpClient"/>.Timeout cancels the
    /// request and its chain bottoms out at an unactionable bare "A task was canceled." (connect phase) or a socket "Operation
    /// canceled" (response phase), so the timeout is named as the timeout instead of surfacing that bare string.</summary>
    private static string WhyFailed(Exception e)
    {
        if (IsTimeout(e))
        {
            return $"the update source did not answer within {ManifestTimeout.TotalSeconds:0} s — the connection timed out";
        }

        var root = e.GetBaseException();
        return string.IsNullOrWhiteSpace(root.Message) ? root.GetType().Name : root.Message;
    }

    /// <summary>True when <paramref name="e"/> is an <see cref="HttpClient"/> request timeout (#376). HttpClient.Timeout answers a
    /// request that got no answer in time by cancelling it, so the top of the chain is a <see cref="TaskCanceledException"/> (an
    /// <see cref="OperationCanceledException"/>); the connect-phase shape also nests a <see cref="TimeoutException"/>. This is the
    /// only cancellation that reaches the failure lines — every fetch / download / check catch filters a genuine caller cancellation
    /// with <c>!ct.IsCancellationRequested</c>, and the unattended run holds no token — so a cancellation here IS the timeout, and
    /// naming it beats the bare "A task was canceled." / "Operation canceled" the innermost message would otherwise show.</summary>
    private static bool IsTimeout(Exception e)
    {
        if (e is OperationCanceledException) { return true; }
        for (var x = e.InnerException; x is not null; x = x.InnerException)
        {
            if (x is TimeoutException) { return true; }
        }

        return false;
    }

    // ---- download pipeline --------------------------------------------------------------------------------------

    /// <summary>The download half of the two-step flow (spec #237 S1): fetches the current offer and verifies it against the hash the OFFER itself carries — the selected
    /// source manifest's (never a hash taken from anywhere
    /// else): HTTP GET streamed to a temp file while incrementally hashing SHA-256. Returns the staged temp path on success — state stays
    /// UpdateAvailable, with <see cref="StagedFile"/> set for the install step; null on failure, with the Error state carrying
    /// why (a hash mismatch aborts and deletes the temp file). Single-flight: with a verified artifact already staged on disk this returns
    /// it without any HTTP fetch, and concurrent callers queue on <see cref="_downloadGate"/> so exactly one fetch of the offer runs at a
    /// time (the second one reads back what the first staged). <see cref="StateChanged"/> fires on the downloading flip at the start and on
    /// the staged flip at the end. Spec #316: a verified artifact whose offer was rejected, reset or replaced while it streamed is
    /// deleted instead of staged — null with <see cref="LastDownloadDiscarded"/> set and the state left as that change set it.
    /// A caller cancellation propagates as OperationCanceledException.</summary>
    public async Task<string?> DownloadAsync(CancellationToken ct = default)
    {
        await _downloadGate.WaitAsync(ct).ConfigureAwait(false); // single-flight (spec #237 S1): mid-flight a repeat waits it out and gets the staged artifact, never a second fetch
        try
        {
            _lastDownloadDiscarded = false; // spec #316: only the discard path below sets it — every other outcome of this run reads false
            Available? target;
            string? alreadyStaged;
            lock (_gate) { target = _available; alreadyStaged = _stagedFile; } // retryable from Error state: the offer outlives a failed run
            if (target is null)
            {
                FailWith("no update available — nothing to download");
                return null;
            }

            if (alreadyStaged is not null && File.Exists(alreadyStaged))
            {
                return alreadyStaged; // a verified artifact stands: a repeat press answers what is on disk — zero additional fetches (spec #237 S1)
            }

            var tempPath = Path.Combine(EffectiveTempDirectory, $"{ArtifactPrefix}{target.Version}-{Guid.NewGuid():N}");
            Volatile.Write(ref _downloadingPath, tempPath);
            StateChanged?.Invoke(); // downloading flipped false→true — the SSE "update" frame carries it, the card reads "downloading…" (spec #237 S1)
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct); // one wall-clock budget for connect + full body — HttpClient.Timeout does not reliably bound streaming reads, so a stalled stream is bounded here instead (cf. ClientConfig.FetchAsync's explicit timeout)
            budget.CancelAfter(DownloadTimeout);

            var succeeded = false;
            void FailDownload(string message) // every failure path clears the phase BEFORE FailWith so the pushed frame never lies about downloading
            {
                Volatile.Write(ref _downloadingPath, null);
                FailWith(message);
            }

            try
            {
                using var client = new HttpClient { Timeout = DownloadTimeout }; // same wall-clock budget as the linked token (which starts first and wins the race deterministically) — cf. ClientConfig.FetchAsync's bounded client; .NET rejects Zero here, so no "infinite" second clock
                HttpResponseMessage res;
                try
                {
                    res = await client.GetAsync(target.Url!, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
                { throw new TimeoutException($"downloading the update timed out after {(int)DownloadTimeout.TotalMinutes} min from {target.Url!}"); }

                using (res)
                {
                    if (!res.IsSuccessStatusCode)
                    {
                        FailDownload($"download failed: HTTP {(int)res.StatusCode} from {target.Url} — try again, or download manually from the server's /downloads page");
                        return null;
                    }

                    DownloadedBytes = 0; // optional progress surface (plan client-auto-update): bytes received so far in this run
                    using var sha256 = SHA256.Create();
                    await using var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    var stream = await res.Content.ReadAsStreamAsync(budget.Token).ConfigureAwait(false);
                    await using var body = stream;
                    var buffer = new byte[81_920];
                    int read; long total = 0;
                    var artifactCap = target.Size > 0 ? target.Size + BoundedRead.ArtifactMarginBytes : (long?)null; // spec #278: the manifest's declared Size + a small margin bounds the stream — an on-path drip can no longer grow the temp file without limit before the hash check runs; Size 0 (unknown) applies no cap
                    while ((read = await body.ReadAsync(buffer.AsMemory(), budget.Token).ConfigureAwait(false)) > 0)
                    {
                        sha256.TransformBlock(buffer, 0, read, null, 0); // hash incrementally — the artifact is verified as it lands, never after the fact
                        await file.WriteAsync(buffer.AsMemory(0, read), budget.Token).ConfigureAwait(false);
                        total += read;
                        DownloadedBytes = total;
                        if (artifactCap is { } cap && total > cap)
                        {
                            FailDownload($"download aborted: the artifact at {target.Url} exceeded its manifest-declared size of {target.Size:N0} bytes by more than the {BoundedRead.ArtifactMarginBytes / (1024 * 1024)} MiB margin (got {total:N0} bytes) — the rest was not read, the partial file was discarded"); // the finally deletes it
                            return null;
                        }
                    }

                    sha256.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    var actual = Convert.ToHexString(sha256.Hash!).ToLowerInvariant(); // the ONLY hash this run is verified against: the one carried by the offer, i.e. the selected source manifest's
                    if (!string.Equals(actual, target.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        FailDownload($"download failed: sha256 mismatch — expected {target.Sha256} (from the update offer) but got {actual}; the file was discarded. Try again, or download manually from the server's /downloads page");
                        return null; // finally deletes tempPath below — an unverified artifact must not survive on disk
                    }

                    bool committed;
                    lock (_gate)
                    {
                        // Spec #316: commit only while the offer this run fetched still stands — a reject (#210), a Reset (source
                        // changed) or a newer landing during the (up to 10 min) download means the file belongs to no offer.
                        committed = SameArtifact(_available, target) && !(_status == Status.Error && _errorFromRejection);
                        if (committed)
                        {
                            _stagedFile = tempPath;
                            if (_status == Status.Error)
                            {
                                _status = Status.UpdateAvailable; // a successful run clears the previous DOWNLOAD failure on this same offer — the offer is live again, now with a verified artifact staged
                                _error = null;
                            }
                        }
                    }

                    if (!committed)
                    {
                        Volatile.Write(ref _downloadingPath, null);
                        _lastDownloadDiscarded = true;
                        AppLog.Info($"update: v{target.Version} downloaded after its offer was withdrawn/replaced — discarded");
                        StateChanged?.Invoke(); // downloading flipped true→false; the rest of the state is what the reject / reset / new offer set, so no FailWith
                        return null; // succeeded stays false: the finally deletes tempPath
                    }

                    Volatile.Write(ref _downloadingPath, null);
                    succeeded = true;
                    StateChanged?.Invoke(); // staged flipped false→true (and downloading true→false, error line cleared when one stood) — the card swaps Download for Install (spec #237 S1)
                    AppLog.Info($"update: downloaded + hash-verified v{target.Version} ({total:N0} bytes, sha256 ok) -> staged at {tempPath}");
                    return tempPath;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
            { FailDownload($"download timed out after {(int)DownloadTimeout.TotalMinutes} min from {target.Url!}"); return null; } // a stalled stream is not "cancelled by the user" — surface it as an error, never hang
            catch (Exception e) when (!ct.IsCancellationRequested)
            { FailDownload($"download failed: {WhyFailed(e)} from {target.Url!} — try again, or download manually from the server's /downloads page"); return null; } // network/IO/TLS failure mid-download: the REAL reason (the rejected certificate, the TLS alert — not .NET's generic wrapper) + the URL are the whole diagnosis; a visible error beats an unobserved fault in the UI button flow (a caller cancellation still propagates as OperationCanceledException)
            finally
            {
                if (Volatile.Read(ref _downloadingPath) is not null)
                {
                    Volatile.Write(ref _downloadingPath, null); // a caller cancellation propagated through the catch filters — settle the phase flip too…
                    StateChanged?.Invoke(); // …the card must leave "downloading…" on whatever pushed this frame
                }

                if (!succeeded)
                {
                    try { File.Delete(tempPath); } catch { /* not created yet, or already gone */ } // every failure path — HTTP error, timeout, mismatch, IO fault, cancellation — leaves no partial artifact behind
                }
            }
        }
        finally
        {
            _downloadGate.Release();
        }
    }
}
