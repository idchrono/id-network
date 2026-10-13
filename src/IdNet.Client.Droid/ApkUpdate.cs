using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Core.Protocol;

namespace IdNet.Client.Droid;

/// <summary>Pure (Android-free) half of the Android APK update flow — plan client-auto-update task 13. The Droid app cannot
/// reference IdNet.Client.Core (its AspNetCore framework reference is not consumable from net10.0-android), so this file
/// duplicates minimally what UpdateService does for desktop: announcement → offer selection for the "android" platform key,
/// SHA-256 verification of a downloaded artifact against the ANNOUNCEMENT hash only (never manifest.json — same trust model),
/// and the PackageInstaller session result mapping. Kept free of any Android type so it compiles into the host test project too
/// (tests/IdNet.Tests links this file) — real-device glue lives in UpdateFlow.cs / ApkInstaller.cs / MainActivity.</summary>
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

    /// <summary>Streams <paramref name="data"/> through SHA-256 and compares (case-insensitive) against the expected hex digest. True = verified,
    /// false = mismatch or malformed expectation — a caller that got false must discard the artifact. The ONLY accepted hash is the one from the
    /// authenticated registration announcement; this check is what makes swapping bytes on the unauthenticated BaseUrl detectable.</summary>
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
