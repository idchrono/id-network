using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Core.Protocol;
using IdNet.Core.Updates;

namespace IdNet.Client.Droid;

/// <summary>Pure (Android-free) half of the Android APK update flow — plan client-auto-update task 13. The Droid app hosts the shared
/// DesktopApp via AppHost and DOES reference IdNet.Client.Core, but this file deliberately stays free of any Android type so it compiles
/// into the host test project too (tests/IdNet.Tests links this file): offer selection for the "android" platform key from either offer
/// source — a live session's announcement or an off-mesh manifest.json (plan #28 task 06) — SHA-256 verification of a downloaded artifact
/// against THE hash that offer carries (the authenticated announcement's while a session feeds offers; the TLS-fetched manifest's when
/// off-mesh — CA-validated TLS replaces channel trust there, same dual-source reality as desktop), and the PackageInstaller session result
/// mapping. Real-device glue lives in UpdateFlow.cs / ApkInstaller.cs / MainActivity.</summary>
public static class ApkUpdate
{
    /// <summary>This platform's key in an announcement's artifact map (plan client-auto-update: linux-x64 | … | android).</summary>
    public const string PlatformKey = "android";

    /// <summary>The fixed file name the Android APK is published under — deploy-layout contract shared with scripts/build.sh
    /// (<c>artifacts/idnet-android.apk</c>) and the server's downloads dir: <c>&lt;BaseUrl&gt;/&lt;version&gt;/idnet-android.apk</c>.</summary>
    public const string ApkFileName = "idnet-android.apk";

    /// <summary><c>PackageInstaller.EXTRA_STATUS</c> / <c>EXTRA_STATUS_MESSAGE</c> / <c>Intent.EXTRA_INTENT</c> as literals — the session result
    /// broadcast carries these, and the pure status mapping below must be assertable on the host where no Android binding exists.</summary>
    public const string ExtraStatus = "android.content.pm.extra.STATUS";
    public const string ExtraStatusMessage = "android.content.pm.extra.STATUS_MESSAGE";
    public const string ExtraIntent = "android.intent.extra.INTENT";

    /// <summary><c>PackageInstaller.STATUS_PENDING_USER_ACTION</c>: the result carries a confirmation activity in <see cref="ExtraIntent"/> to launch.</summary>
    public const int StatusPendingUserAction = -1;

    /// <summary><c>PackageInstaller.STATUS_SUCCESS</c>: installed (in practice our process is killed for the replace before this arrives).</summary>
    public const int StatusSuccess = 0;

    /// <summary><c>PackageInstaller.STATUS_FAILURE_ABORTED</c>: the user declined the system dialog — not an error worth a red line.</summary>
    public const int StatusFailureAborted = 3;

    /// <summary>An offer for THIS app: announced version stamp, its ANNOUNCEMENT SHA-256 (the only hash a download may be verified
    /// against) and where to fetch the APK. Mirrors UpdateService.Available on desktop.</summary>
    public sealed record Offer(string Version, string Sha256, string Url);

    /// <summary>Maps a session result to the user-facing failure text, or null when it is not a failure (pending user action, success, the user's own
    /// cancel). The system's STATUS_MESSAGE is appended verbatim — it names the exact reason (e.g. the signing-key conflict of a differently-signed build).</summary>
    public static string? DescribeInstallFailure(int status, string? message)
    {
        var reason = status switch
        {
            StatusPendingUserAction or StatusSuccess or StatusFailureAborted => null,
            1 => "install failed",                                                               // STATUS_FAILURE
            2 => "install blocked by the system",                                                // STATUS_FAILURE_BLOCKED
            4 => "the APK is invalid or corrupt",                                                // STATUS_FAILURE_INVALID
            5 => "conflicts with the installed app — usually a different signing key; uninstall idnet and install the new APK manually", // STATUS_FAILURE_CONFLICT
            6 => "not enough storage",                                                           // STATUS_FAILURE_STORAGE
            7 => "the APK is incompatible with this device",                                     // STATUS_FAILURE_INCOMPATIBLE
            _ => $"install failed (status {status})",
        };

        return reason is null ? null : string.IsNullOrWhiteSpace(message) ? reason : $"{reason}: {message}";
    }

    /// <summary>Picks THIS app's offer out of an announcement: null (silently up-to-date — no error state) when the server publishes
    /// nothing, announces no "android" entry, or the stamp is not STRICTLY newer than this build. Same rules as UpdateService.OnAnnouncement.</summary>
    public static Offer? SelectOffer(UpdateAnnouncement? announcement, string currentVersion)
    {
        if (announcement is null || !announcement.Artifacts.TryGetValue(PlatformKey, out var sha256) || string.IsNullOrWhiteSpace(sha256))
        {
            return null; // no artifacts / no android entry — silently up-to-date, exactly like a desktop machine with no published RID
        }

        if (AppVersion.Compare(announcement.Version, currentVersion) <= 0)
        {
            return null; // equal or older stamp: never offer a downgrade or a reinstall of the same build
        }

        var url = $"{announcement.BaseUrl.TrimEnd('/')}/{announcement.Version}/{ApkFileName}"; // BaseUrl already ends in /downloads/ — trim so no doubled separator
        return new Offer(announcement.Version, sha256.Trim(), url);
    }

    /// <summary>Resolves the manifest base for an off-mesh check against the profile-stamped origin (plan #28 task 06) — mirrors
    /// UpdateService.CheckOffMeshAsync's resolution verbatim: the stamped root wins (trailing slash trimmed), else best-effort the well-known
    /// path under the server host over HTTPS only, null when neither stands configured. The fetcher appends <c>/manifest.json</c>; a failed
    /// EXPLICIT source must never fall through to the guess.</summary>
    public static string? ManifestBaseUrl(string? downloadsUrl, string? serverHost) =>
        !string.IsNullOrWhiteSpace(downloadsUrl) ? downloadsUrl!.Trim().TrimEnd('/')
      : !string.IsNullOrWhiteSpace(serverHost) ? $"https://{serverHost!.Trim()}/downloads"
      : null;

    /// <summary>Picks THIS app's offer out of fetched manifest.json text (plan #28 task 06): the exact null-on-no-offer discipline of
    /// <see cref="SelectOffer"/> — missing/empty/malformed document, no "android" artifact in the offered release, equal/older stamp or a
    /// blank download root all answer null (silently up-to-date), and it NEVER throws across that surface. Delegates to Core's shared
    /// <see cref="UpdateOffers.SelectOffer(string?, string?, string, string)"/> with platform key <see cref="PlatformKey"/> so version comparison and release resolution can
    /// not drift from desktop's. Unlike the announcement side, which reconstructs the file name from the deploy contract, here the manifest
    /// names each release's files explicitly — <c>{manifestBase}/{version}/{file}</c> is honored as published.</summary>
    public static Offer? SelectOfferFromManifest(string? manifestJson, string? manifestBaseUrl, string currentVersion)
    {
        var offer = UpdateOffers.SelectOffer(manifestJson, manifestBaseUrl, PlatformKey, currentVersion); // malformed JSON included: selection degrades to null across that whole surface
        return offer is null ? null : new Offer(offer.Version, offer.Sha256, offer.Url);
    }

    /// <summary>Streams <paramref name="data"/> through SHA-256 and compares (case-insensitive) against the expected hex digest. True = verified,
    /// false = mismatch or malformed expectation — a caller that got false must discard the artifact. The ONLY accepted hash is the one carried by
    /// the update offer being applied: the authenticated registration announcement's while sessions feed offers, the TLS-fetched manifest's when
    /// off-mesh (plan #28). This check is what makes swapping bytes on the unauthenticated download URL detectable.</summary>
    public static bool Sha256Matches(Stream data, string expectedSha256Hex)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256Hex))
        {
            return false; // nothing to verify against — treat as mismatch, never as "ok"
        }

        var actual = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        return string.Equals(actual, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
