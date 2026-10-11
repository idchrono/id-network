using System.Security.Cryptography;
using IdNet.Core;
using IdNet.Core.Protocol;

namespace IdNet.Client.Droid;

/// <summary>Pure (Android-free) half of the Android APK update flow — plan client-auto-update task 13. The Droid app cannot
/// reference IdNet.Client.Core (its AspNetCore framework reference is not consumable from net10.0-android), so this file
/// duplicates minimally what UpdateService does for desktop: announcement → offer selection for the "android" platform key,
/// SHA-256 verification of a downloaded artifact against the ANNOUNCEMENT hash only (never manifest.json — same trust model),
/// and the install-intent inputs. Kept free of any Android type so it compiles into the host test project too
/// (tests/IdNet.Tests links this file) — real-device glue lives in UpdateFlow.cs / MainActivity.</summary>
public static class ApkUpdate
{
    /// <summary>This platform's key in an announcement's artifact map (plan client-auto-update: linux-x64 | … | android).</summary>
    public const string PlatformKey = "android";

    /// <summary>The fixed file name the Android APK is published under — deploy-layout contract shared with scripts/build.sh
    /// (<c>artifacts/idnet-android.apk</c>) and the server's downloads dir: <c>&lt;BaseUrl&gt;/&lt;version&gt;/idnet-android.apk</c>.</summary>
    public const string ApkFileName = "idnet-android.apk";

    /// <summary>The authority of <see cref="IdnetUpdateProvider"/> — the content:// host that hands the staged APK to the system
    /// installer (a file:// URI is rejected since API 24). Const so both the provider attribute and the intent spec bind to one value.</summary>
    public const string ProviderAuthority = "network.idnet.app.updates";

    /// <summary>MIME type the install intent declares for the staged APK.</summary>
    public const string ApkMimeType = "application/vnd.android.package-archive";

    /// <summary><c>Intent.FLAG_GRANT_READ_URI_PERMISSION</c> (0x1 &lt;&lt; 26) as a literal int: the pure spec must be assertable on the host,
    /// where no Android binding exists to name it. The device side casts this value into the intent's flags.</summary>
    public const int GrantReadUriPermissionFlag = 1 << 26;

    /// <summary><c>Intent.ACTION_INSTALL_PACKAGE</c> as a literal — the API 22+ install action that accepts content:// URIs directly.</summary>
    public const string InstallPackageAction = "android.intent.action.INSTALL_PACKAGE";

    /// <summary>An offer for THIS app: announced version stamp, its ANNOUNCEMENT SHA-256 (the only hash a download may be verified
    /// against) and where to fetch the APK. Mirrors UpdateService.Available on desktop.</summary>
    public sealed record Offer(string Version, string Sha256, string Url);

    /// <summary>The pure inputs of the install intent — action, content:// URI for the staged file, MIME type and flags. MainActivity
    /// turns one of these into a real Intent; tests assert every field without a device.</summary>
    public sealed record InstallIntentSpec(string Action, string UriString, string MimeType, int Flags);

    /// <summary>The install-intent spec for the staged APK file (served by IdnetUpdateProvider under its fixed authority). The grant-read flag is what lets the
    /// unprivileged system installer read a URI from our non-exported provider; without it the installer sees a permission denial.</summary>
    public static InstallIntentSpec ForInstall(string apkFileName) =>
        new(InstallPackageAction, $"content://{ProviderAuthority}/{apkFileName}", ApkMimeType, GrantReadUriPermissionFlag);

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
